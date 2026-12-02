<script lang="ts">
  import type { ComponentProps } from 'svelte';
  import { createQuery, keepPreviousData } from '@tanstack/svelte-query';
  import { api, type AlertDetailView, type JobScheduleView, type Paged } from '../api';
  import { keys } from '../query';
  import { livePaused, listRefetchInterval } from '../polling';
  import { displayFormatter } from '../format';
  import { scope } from '../scope';
  import Page from '../components/Page.svelte';
  import FreshnessIndicator from '../components/FreshnessIndicator.svelte';
  import DataTable from '../components/DataTable.svelte';
  import StateView from '../components/StateView.svelte';
  import WorkerStatus from '../components/WorkerStatus.svelte';
  import SeverityBadge from '../components/SeverityBadge.svelte';
  import Icon from '../components/Icon.svelte';
  import MetricCard from '../components/MetricCard.svelte';
  import RelativeTime from '../components/RelativeTime.svelte';
  import { routes } from '../routes';
  import JobRef from '../components/JobRef.svelte';
  import OutboxPanel from '../components/OutboxPanel.svelte';
  import { SCHEDULE_LAG_ENVELOPE_SECONDS } from '../components/scheduleControlState';
  import { direction, keepSamples, type OverviewSample } from './overviewState';

  interface OverviewCounts {
    readyCount: number;
    oldestReadyAgeSeconds: number | null;
    executingCount: number;
    executorCapacity: number;
    failedCount: number;
    unresolvedAlertCount: number;
    unresolvedCriticalAlertCount: number;
    deadWorkerCount: number;
    staleWorkerCount: number;
    dueSoonScheduleCount: number;
    scheduleLagSeconds: number | null;
  }

  interface FailedJobRow {
    jobRef: string;
    jobName: string;
    jobNamespace: string;
    modifiedAtUtc: string;
  }

  interface WorkerRow {
    workerRef: string;
    jobNamespace: string;
    status: string;
    stale: boolean;
    lastSeenAtUtc: string;
  }

  type OutboxSource = NonNullable<ComponentProps<typeof OutboxPanel>['sources']>[number];

  // One composite snapshot query: the six reads land together so the verdict, metric cards, and
  // panels always describe the same instant. Scope changes swap the key, so caching is per-scope.
  const snapshot = createQuery(() => {
    const ns = $scope;
    return {
      queryKey: keys.list('overview', { jobNamespace: ns }),
      queryFn: async ({ queryKey, signal, client }) => {
        const [overview, failedJobs, criticalAlerts, workers, schedules, outbox] = await Promise.all([
          api<OverviewCounts>('overview', { jobNamespace: ns }, { signal }),
          api<Paged<FailedJobRow>>('jobs', { status: 'failed', pageSize: 10, jobNamespace: ns }, { signal }),
          api<Paged<AlertDetailView>>('alerts', { unresolvedOnly: true, severityAtLeast: 'critical', pageSize: 10, jobNamespace: ns }, { signal }),
          api<Paged<WorkerRow>>('workers', { pageSize: 10, jobNamespace: ns }, { signal }),
          api<Paged<JobScheduleView>>('schedules', { pageSize: 10, jobNamespace: ns }, { signal }),
          api<{ items: OutboxSource[] }>('outbox/sources', { jobNamespace: ns }, { signal })
        ]);
        // Each poll that answers joins the samples of its scope, kept with the snapshot they describe: a pause
        // or a failed poll adds none, and another scope has its own.
        const samples = keepSamples(client.getQueryData<{ samples: OverviewSample[] }>(queryKey)?.samples ?? [], {
          atMs: Date.now(),
          readyCount: overview.readyCount,
          // No ready job is a wait of zero, so a queue that empties points down and one that fills points up.
          oldestReadyAgeSeconds: overview.oldestReadyAgeSeconds ?? 0
        });
        return { overview, failedJobs, criticalAlerts, workers, schedules, outbox, samples };
      },
      refetchInterval: $livePaused ? false : listRefetchInterval,
      placeholderData: keepPreviousData
    };
  });

  let overview = $derived(snapshot.data?.overview ?? null);
  let failedJobs = $derived(snapshot.data?.failedJobs ?? null);
  let criticalAlerts = $derived(snapshot.data?.criticalAlerts ?? null);
  let workers = $derived(snapshot.data?.workers ?? null);
  let schedules = $derived(snapshot.data?.schedules ?? null);
  let outboxSources = $derived(snapshot.data?.outbox?.items ?? []);
  let samples = $derived(snapshot.data?.samples ?? []);
  let readyDirection = $derived(direction(samples, 'readyCount', displayFormatter.number));
  let oldestReadyDirection = $derived(direction(samples, 'oldestReadyAgeSeconds', displayFormatter.duration));
  let error = $derived(snapshot.error ? snapshot.error.message : null);
  let loading = $derived(snapshot.isPending);

  let verdict = $derived(buildVerdict(overview, outboxSources, $scope));

  // Triage verdict from the overview snapshot. Workers are ephemeral, so a dead/stale worker is only a
  // soft signal; the real "act now" worker problem is no capacity - due jobs sitting with nothing
  // executing while the head ages.
  // One relay tick moves at most this many source rows; a backlog beyond it cannot clear in the
  // next tick, which is what "lagging outbox" means here. Below it, backlog is between-tick drift.
  const OUTBOX_TICK_ENVELOPE = 5120;

  function buildVerdict(o: OverviewCounts | null, outboxLines: OutboxSource[], ns: string) {
    if (!o) {
      return null;
    }
    const plural = (n: number, word: string) => displayFormatter.number(n) + ' ' + word + (n === 1 ? '' : 's');
    // executorCapacity separates the two diagnoses the old proxy had to guess between: no capacity at
    // all is a deployment problem, while executors sitting idle beside a due backlog is the worse one -
    // workers are up and not claiming.
    const stalled = o.readyCount > 0 && o.executingCount === 0 && (o.oldestReadyAgeSeconds ?? 0) > 60;

    const urgent: { text: string; href?: string }[] = [];
    if (o.unresolvedCriticalAlertCount > 0) {
      urgent.push({ text: plural(o.unresolvedCriticalAlertCount, 'critical alert'), href: routes.alerts({ namespace: ns }) });
    }
    if (o.readyCount > 0 && o.executorCapacity === 0) {
      urgent.push({ text: plural(o.readyCount, 'ready job') + ' with no live workers', href: routes.workers({ namespace: ns }) });
    } else if (stalled) {
      // The stall is told by its oldest wait: the ready count also holds recurring slots not yet due. Across
      // all namespaces the idle slots may belong to workers that cannot claim the stalled namespace's jobs,
      // so only one namespace's view blames its idle slots.
      const waiting = 'oldest ready job waiting ' + displayFormatter.duration(o.oldestReadyAgeSeconds);
      urgent.push({
        text: ns
          ? waiting + ' while ' + plural(o.executorCapacity, 'executor') + ' sit idle'
          : waiting + ' with nothing executing',
        href: routes.jobs({ namespace: ns, status: 'ready' })
      });
    }

    // A dead worker is not an incident: a crashed one is gone, and one cut off by an outage turns Active
    // on its next heartbeat. Real lost capacity surfaces as the stalled backlog above, so dead workers
    // do not feed the verdict at all.
    const soft: { text: string; href?: string }[] = [];
    if ((o.oldestReadyAgeSeconds ?? 0) > 300 && !stalled) {
      soft.push({ text: 'oldest ready job waiting ' + displayFormatter.duration(o.oldestReadyAgeSeconds), href: routes.jobs({ namespace: ns, status: 'ready' }) });
    }
    // A schedule that stops firing moves nothing else on this snapshot: no job is enqueued, so ready,
    // failed and the workers all stay quiet while the verdict would otherwise read clean.
    if ((o.scheduleLagSeconds ?? 0) > SCHEDULE_LAG_ENVELOPE_SECONDS) {
      soft.push({ text: 'schedule overdue by ' + displayFormatter.duration(o.scheduleLagSeconds), href: routes.schedules({ namespace: ns }) });
    }
    if (o.failedCount > 0) soft.push({ text: plural(o.failedCount, 'failed job'), href: routes.jobs({ namespace: ns, status: 'failed' }) });
    if (o.staleWorkerCount > 0) soft.push({ text: plural(o.staleWorkerCount, 'stale worker'), href: routes.workers({ namespace: ns }) });
    if (o.unresolvedAlertCount > 0 && o.unresolvedCriticalAlertCount === 0) {
      soft.push({ text: plural(o.unresolvedAlertCount, 'unresolved alert'), href: routes.alerts({ namespace: ns }) });
    }
    for (const line of outboxLines ?? []) {
      if ((line.backlog ?? 0) > OUTBOX_TICK_ENVELOPE) {
        soft.push({ text: 'outbox lagging ' + displayFormatter.number(line.backlog ?? 0) + ' rows' + (ns ? '' : ' in ' + line.jobNamespace) });
      }
      // Quarantined rows never clear themselves: they sit in the producer's staging table until an
      // operator requeues or discards them, so any nonzero count is a standing operator task.
      if ((line.quarantineTotal ?? 0) > 0) {
        soft.push({ text: plural(line.quarantineTotal ?? 0, 'quarantined outbox row') + (ns ? '' : ' in ' + line.jobNamespace) });
      }
    }

    if (urgent.length > 0) {
      return { label: 'Action needed', tone: 'bad', reasons: urgent.concat(soft) };
    }
    if (soft.length > 0) {
      return { label: 'Degraded', tone: 'warn', reasons: soft };
    }
    // Deliberately not "Healthy": these are limited signals, so claim only the absence of visible
    // trouble, not system health.
    return { label: 'No immediate issues detected', tone: 'ok', reasons: [] };
  }
</script>

<Page title="Overview">
  {#snippet actions()}
    <FreshnessIndicator
      dataUpdatedAt={snapshot.dataUpdatedAt}
      isFetching={snapshot.isFetching}
      isError={!!snapshot.error}
      onRefresh={() => snapshot.refetch()} />
  {/snippet}

  {#if loading}
    <StateView loading={true} loadingText="Loading overview..." />
  {:else if error}
    <div class="panel"><StateView {error} onRetry={() => snapshot.refetch()} /></div>
  {:else if overview && failedJobs && criticalAlerts && workers && schedules}
    {#if verdict}
      <div class="verdict {verdict.tone}">
        <span class="verdict-label"><Icon name={verdict.tone === 'ok' ? 'check-circle' : verdict.tone === 'bad' ? 'x-circle' : 'warn'} />{verdict.label}</span>
        <span class="verdict-reason">
          {#each verdict.reasons as reason, i}
            {#if i > 0}{' · '}{/if}
            {#if reason.href}<a href={reason.href}>{reason.text}</a>{:else}{reason.text}{/if}
          {:else}
            No critical alerts, no stuck backlog, no stale workers.
          {/each}
        </span>
      </div>
    {/if}

    <div class="metrics">
      <MetricCard
        label="Ready" icon="clock"
        value={overview.readyCount}
        direction={readyDirection}
        href={routes.jobs({ namespace: $scope, status: 'ready' })} />
      <MetricCard
        label="Oldest ready" icon="stopwatch"
        value={displayFormatter.duration(overview.oldestReadyAgeSeconds)}
        tone={(overview.oldestReadyAgeSeconds ?? 0) > 300 ? 'warn' : ''}
        hint="How long the oldest due job has been waiting for a worker"
        direction={oldestReadyDirection} />
      <MetricCard
        label="Executing" icon="lightning-bolt"
        value={overview.executingCount}
        note={overview.executorCapacity > 0 ? ' · ' + displayFormatter.number(overview.executorCapacity) + ' executors' : ''}
        hint={overview.executorCapacity > 0
          ? 'Claimed jobs, including finished ones whose completion is queued for its write, so the count can pass the ' + displayFormatter.number(overview.executorCapacity) + ' executors across live workers'
          : 'No live workers, so nothing can be claimed'}
        href={routes.jobs({ namespace: $scope, status: 'executing' })} />
      <MetricCard
        label="Failed" icon="x-circle"
        value={overview.failedCount}
        tone={overview.failedCount > 0 ? 'bad' : 'ok'}
        href={routes.jobs({ namespace: $scope, status: 'failed' })} />
      <MetricCard
        label="Unresolved alerts" icon="bell"
        value={overview.unresolvedAlertCount}
        tone={overview.unresolvedCriticalAlertCount > 0 ? 'bad' : overview.unresolvedAlertCount > 0 ? 'warn' : 'ok'}
        hint={displayFormatter.number(overview.unresolvedCriticalAlertCount) + ' critical'}
        href={routes.alerts({ namespace: $scope })} />
      <MetricCard
        label="Dead workers" icon="person"
        value={overview.deadWorkerCount}
        tone={overview.deadWorkerCount > 0 ? 'warn' : 'ok'}
        hint={displayFormatter.number(overview.staleWorkerCount) + ' stale'}
        href={routes.workers({ namespace: $scope, status: 'dead' })} />
      <MetricCard
        label="Due soon" icon="calendar"
        value={overview.dueSoonScheduleCount}
        hint="Live schedules due within the next hour"
        href={routes.schedules({ namespace: $scope })} />
      <MetricCard
        label="Schedule lag" icon="calendar"
        value={displayFormatter.duration(overview.scheduleLagSeconds)}
        tone={(overview.scheduleLagSeconds ?? 0) > SCHEDULE_LAG_ENVELOPE_SECONDS ? 'warn' : ''}
        hint="How far past due the most overdue live schedule is; a schedule that stops firing moves no other number here"
        href={routes.schedules({ namespace: $scope })} />
    </div>

    <div class="overview-attention">
      <div class="panel overview-status" class:empty={failedJobs.items.length === 0}>
        {#if failedJobs.items.length === 0}
          <span class="overview-status-icon" aria-hidden="true"><Icon name="check-circle" /></span>
        {/if}
        <h2>Recent failed jobs</h2>
        {#if failedJobs.items.length === 0}
          <StateView emptyText="No failed jobs." />
        {:else}
          <DataTable ledger>
            <caption class="sr-only">Recent failed jobs</caption>
            <thead><tr><th>Job</th><th>Name</th><th>Namespace</th><th>Failed</th></tr></thead>
            <tbody>
              {#each failedJobs.items as job}
                <tr class="trouble">
                  <td><JobRef value={job.jobRef} href={routes.job(job.jobRef, { namespace: job.jobNamespace })} /></td>
                  <td>{job.jobName}</td>
                  <td class="dim">{job.jobNamespace}</td>
                  <td><RelativeTime value={job.modifiedAtUtc} /></td>
                </tr>
              {/each}
            </tbody>
          </DataTable>
        {/if}
      </div>

      <div class="panel overview-status" class:empty={criticalAlerts.items.length === 0}>
        {#if criticalAlerts.items.length === 0}
          <span class="overview-status-icon" aria-hidden="true"><Icon name="check-circle" /></span>
        {/if}
        <h2>Unresolved critical alerts</h2>
        {#if criticalAlerts.items.length === 0}
          <StateView emptyText="No unresolved critical alerts." />
        {:else}
          <DataTable ledger>
            <caption class="sr-only">Unresolved critical alerts</caption>
            <thead><tr><th>Alert</th><th>Severity</th><th>Namespace</th><th>Created</th></tr></thead>
            <tbody>
              {#each criticalAlerts.items as alert}
                <tr class="trouble">
                  <!-- The job ref rides with the title rather than taking its own column, so this
                       panel keeps the same four columns as the others without losing the link. -->
                  <td>
                    <a href={routes.alert(alert.alertRef, { namespace: alert.jobNamespace ?? $scope })}>{alert.title}</a>
                    {#if alert.jobRef}<JobRef value={alert.jobRef} href={routes.job(alert.jobRef, { namespace: alert.jobNamespace ?? $scope })} />{/if}
                  </td>
                  <td><SeverityBadge severity={alert.severity} /></td>
                  <td class="dim">{alert.jobNamespace ?? $scope}</td>
                  <td><RelativeTime value={alert.createdAtUtc} /></td>
                </tr>
              {/each}
            </tbody>
          </DataTable>
        {/if}
      </div>
    </div>

    <!-- Only deployments that declared a relay have sources; everyone else never sees the panel. -->
    {#if outboxSources.length > 0}
      <OutboxPanel sources={outboxSources} onChanged={() => snapshot.refetch()} />
    {/if}

    <div class="panel">
      <h2>Workers</h2>
      {#if workers.items.length === 0}
        <StateView emptyText="No workers seen." />
      {:else}
        <DataTable ledger>
          <caption class="sr-only">Workers</caption>
          <thead><tr><th>Worker</th><th>Status</th><th>Namespace</th><th>Last heartbeat</th></tr></thead>
          <tbody>
            {#each workers.items as worker}
              <tr class:trouble={worker.status === 'dead'} class:stale={worker.stale}>
                <td><JobRef value={worker.workerRef} href={routes.worker(worker.workerRef, { namespace: worker.jobNamespace })} /></td>
                <td><WorkerStatus status={worker.status} stale={worker.stale} /></td>
                <td>{worker.jobNamespace}</td>
                <td><RelativeTime value={worker.lastSeenAtUtc} /></td>
              </tr>
            {/each}
          </tbody>
        </DataTable>
      {/if}
    </div>

    <div class="panel">
      <h2>Next schedules</h2>
      {#if schedules.items.length === 0}
        <StateView emptyText="No live schedules." />
      {:else}
        <DataTable ledger>
          <caption class="sr-only">Next schedules</caption>
          <thead><tr><th>Schedule</th><th>Expression</th><th>Namespace</th><th>Next occurrence</th></tr></thead>
          <tbody>
            {#each schedules.items as schedule}
              <tr>
                <!-- Schedule name is the identity; the job it fires rides with it so the panel
                     keeps the shared four columns. -->
                <td>
                  <a href={routes.schedule(schedule.jobNamespace, schedule.jobName, schedule.scheduleName)}>{schedule.scheduleName}</a>
                  <a class="dim" href={routes.jobs({ namespace: schedule.jobNamespace, jobName: schedule.jobName })}>{schedule.jobName}</a>
                </td>
                <td class="mono">{schedule.expression}</td>
                <td class="dim">{schedule.jobNamespace}</td>
                <td><RelativeTime value={schedule.nextOccurrenceAtUtc} /></td>
              </tr>
            {/each}
          </tbody>
        </DataTable>
      {/if}
    </div>
  {/if}
</Page>
