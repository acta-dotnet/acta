<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import { capabilitiesQuery, namespaceNamesQuery, onlyNamespace } from '../query.ts';
  import { hashParams, updateHashParams } from '../router';
  import { scope, setScope } from '../scope';
  import Page from '../components/Page.svelte';
  import ActaGrid from '../components/grid/ActaGrid.svelte';
  import StateView from '../components/StateView.svelte';
  import ScheduleRelease from '../components/ScheduleRelease.svelte';
  import ScheduleStatus from '../components/ScheduleStatus.svelte';
  import RelativeTime from '../components/RelativeTime.svelte';
  import ListToolbar from '../components/ListToolbar.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { now } from '../time';
  import { createUrlFilters } from '../urlFilters.ts';
  import { schedulesListSql } from '../lib/copyAsSql.ts';
  import { routes } from '../routes.ts';
  import type { ColumnDef } from '../components/grid/types.ts';

  interface ScheduleRow {
    jobNamespace: string;
    jobName: string;
    scheduleName: string;
    status: string;
    expressionKind: string;
    expression: string;
    availabilityCalendarName: string | null;
    timeZoneId: string;
    misfireStrategy: string;
    nextOccurrenceAtUtc: string | null;
    nextEvaluationAtUtc: string | null;
    evaluationStatus: string;
    pausedUntilUtc: string | null;
    origin?: string;
    tenantName?: string | null;
    hasInput?: boolean;
  }

  const initial = hashParams();
  const filters = createUrlFilters({ jobName: 'jobName', live: 'live', origin: 'origin' }, { jobName: '', live: '1', origin: '' });
  const shown = [{ value: '1', label: 'Live' }, { value: '0', label: 'All' }];
  // A job name is looked up within one namespace: the scope, or the only one there is.
  const namespaceNames = createQuery(() => namespaceNamesQuery());
  let lookupNamespace = $derived($scope || onlyNamespace(namespaceNames.data));
  let jobName = $derived($filters.jobName.trim());
  let originFilter = $derived($filters.origin === 'declared' || $filters.origin === 'dynamic' ? $filters.origin : '');
  // Until the namespace is known, a job name filter lists nothing rather than every schedule.
  let jobNameWaits = $derived(jobName !== '' && !lookupNamespace);

  // liveOnly is a view toggle rather than a removable filter, so it has no chip.
  let activeChips = $derived(
    [
      $scope ? { label: 'Namespace', value: $scope, onRemove: () => setScope('') } : null,
      jobName ? { label: 'Job name', value: jobName, onRemove: () => filters.patch({ jobName: '' }) } : null,
      originFilter ? { label: 'Origin', value: originFilter, onRemove: () => filters.patch({ origin: '' }) } : null
    ].filter((chip): chip is { label: string; value: string; onRemove: () => void } => chip !== null)
  );
  // Not clear(): that would also reset Live or All, which is a view.
  function clearAllFilters() {
    filters.patch({ jobName: '', origin: '' });
    setScope('');
  }

  const capabilities = createQuery(() => capabilitiesQuery());

  // The applied filters as ad-hoc SQL against the schedules operator view (mirrors the grid filters below; a job
  // name with no namespace yet matches in every one).
  let copySql = $derived(
    schedulesListSql(
      { namespace: jobName ? lookupNamespace : $scope, jobName, liveOnly: $filters.live !== '0', origin: originFilter || undefined },
      { provider: capabilities.data?.provider, schema: capabilities.data?.schema }
    )
  );

  const columns: ColumnDef<ScheduleRow>[] = [
    { key: 'scheduleName', header: 'Schedule' },
    { key: 'status', header: 'Status' },
    { key: 'job', header: 'Job' },
    { key: 'expression', header: 'Source' },
    { key: 'timeZoneId', header: 'Time zone', class: 'mobile-hide' },
    { key: 'misfireStrategy', header: 'Misfire', class: 'mobile-hide' },
    { key: 'nextOccurrenceAtUtc', header: 'Next occurrence' }
  ];

  function isDueSoon(schedule: ScheduleRow, nowMs: number): boolean {
    return !!schedule.nextOccurrenceAtUtc && new Date(schedule.nextOccurrenceAtUtc).getTime() - nowMs < 900000;
  }

  // A schedule whose next evaluation is already past is one the admitter should have reached - flag it
  // so a namespace with no live worker is obvious at a glance. The engine leaves the instant empty while
  // a schedule waits for its firing or its limit, or is paused for good.
  function isOverdue(schedule: ScheduleRow, nowMs: number): boolean {
    return !!schedule.nextEvaluationAtUtc && new Date(schedule.nextEvaluationAtUtc).getTime() < nowMs;
  }

  // Every evaluation status but the normal ones is worth a badge; the two the engine cannot get past warn.
  const QUIET_EVALUATIONS = ['scheduled', 'resumed', 'unspecified'];
  const WARN_EVALUATIONS = ['failing', 'job-unavailable'];

  function jobsHref(schedule: ScheduleRow): string {
    return routes.jobs({ jobName: schedule.jobName, namespace: schedule.jobNamespace });
  }

  function detailHref(schedule: ScheduleRow): string {
    return routes.schedule(schedule.jobNamespace, schedule.jobName, schedule.scheduleName);
  }
</script>

<Page title="Schedules">

  <div class="panel fill">
    <ListToolbar
      chips={activeChips}
      onClearAll={clearAllFilters}
      search={{
        label: 'Job name',
        placeholder: lookupNamespace ? 'job name' : 'needs a namespace scope',
        disabled: !lookupNamespace,
        value: $filters.jobName,
        onChange: (jobName) => filters.patch({ jobName })
      }}
      sql={copySql}>
      {#snippet choice()}
        <Segmented label="Schedules shown" options={shown} value={$filters.live === '0' ? '0' : '1'} onChange={(live) => filters.patch({ live })} />
      {/snippet}
      {#snippet drawer()}
        <label>
          Origin
          <select value={originFilter} onchange={(event) => filters.patch({ origin: event.currentTarget.value })}>
            <option value="">All</option>
            <option value="declared">Declared</option>
            <option value="dynamic">Dynamic</option>
          </select>
        </label>
      {/snippet}
      {#snippet note()}
        Declared schedules come from <span class="mono">[Schedule]</span> attributes or <span class="mono">AddSchedule</span> at startup;
        dynamic schedules are created and updated at runtime via <span class="mono">ISchedules.UpsertAsync</span>, the HTTP API, or
        <span class="mono">jobs schedule upsert</span>.
      {/snippet}
    </ListToolbar>

    {#snippet scheduleCell(schedule: ScheduleRow)}
      <a href={detailHref(schedule)}>{schedule.scheduleName}</a>
      {#if schedule.origin}<span class="badge schedule-meta" class:ok={schedule.origin === 'dynamic'}>{schedule.origin}</span>{/if}
      {#if schedule.tenantName}<a class="badge schedule-meta" href={routes.tenant(schedule.tenantName, { namespace: schedule.jobNamespace })}>{schedule.tenantName}</a>{/if}
    {/snippet}
    {#snippet statusCell(schedule: ScheduleRow)}<ScheduleStatus status={schedule.status} />{/snippet}
    {#snippet jobCell(schedule: ScheduleRow)}
      <a href={jobsHref(schedule)}>{schedule.jobNamespace} / {schedule.jobName}</a>
    {/snippet}
    {#snippet sourceCell(schedule: ScheduleRow)}
      {#if schedule.expressionKind === 'calendar'}<span class="dim">calendar</span>{' '}{/if}<span class="mono">{schedule.expression}</span>
      {#if schedule.availabilityCalendarName}<span class="dim source-availability">in {schedule.availabilityCalendarName}</span>{/if}
    {/snippet}
    {#snippet nextOccurrenceCell(schedule: ScheduleRow)}
      {#if schedule.status === 'paused'}
        <ScheduleRelease pausedUntilUtc={schedule.pausedUntilUtc} />
      {:else}
        <RelativeTime value={schedule.nextOccurrenceAtUtc} />
        {#if isOverdue(schedule, $now)}<span class="badge warn">overdue</span>{/if}
        {#if !QUIET_EVALUATIONS.includes(schedule.evaluationStatus)}
          <span class="badge" class:warn={WARN_EVALUATIONS.includes(schedule.evaluationStatus)}>{schedule.evaluationStatus.replaceAll('-', ' ')}</span>
        {/if}
      {/if}
    {/snippet}

    {#if jobNameWaits}
      <StateView
        loading={namespaceNames.isPending}
        error={namespaceNames.error?.message ?? null}
        loadingText="Loading schedules..."
        emptyText="Select a namespace scope to filter by job name, or remove the job name filter."
        onRetry={() => namespaceNames.refetch()} />
    {:else}
      <ActaGrid
        rowKey={(schedule: ScheduleRow) => `${schedule.jobNamespace}/${schedule.jobName}/${schedule.scheduleName}`}
        endpoint="schedules"
        mobileCards={true}
        {columns}
        filters={() => ({
          jobName,
          liveOnly: $filters.live !== '0',
          jobNamespace: jobName ? lookupNamespace : $scope,
          origin: originFilter || undefined
        })}
        includeTotal={true}
        initialPageSize={Number(initial.get('pageSize') ?? '50') || 50}
        onPageSizeChange={(size) => updateHashParams({ pageSize: String(size) })}
        loadingText="Loading schedules..."
        emptyText="No schedules match these filters. Declare one with [Schedule] or AddSchedule, or register a dynamic schedule via ISchedules.UpsertAsync, HTTP PUT, or jobs schedule upsert."
        cells={{ scheduleName: scheduleCell, status: statusCell, job: jobCell, expression: sourceCell, nextOccurrenceAtUtc: nextOccurrenceCell }}
        rowClass={(schedule: ScheduleRow) =>
          schedule.status === 'paused'
            ? 'held'
            : isOverdue(schedule, $now)
              ? 'overdue'
              : isDueSoon(schedule, $now)
                ? 'due'
                : ''} />
    {/if}
  </div>
</Page>

<style>
  .source-availability { font-size: var(--text-xs); }
  .schedule-meta { margin-left: 6px; text-decoration: none; }
</style>
