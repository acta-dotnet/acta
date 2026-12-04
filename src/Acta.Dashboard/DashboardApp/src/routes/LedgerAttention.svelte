<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import { api, type AlertDetailView, type Paged } from '../api';
  import { displayFormatter } from '../format';
  import { livePaused } from '../polling';
  import { FLEET_REFETCH_MS } from '../query';
  import { onLedger, routes } from '../routes';
  import JobRef from '../components/JobRef.svelte';
  import RelativeTime from '../components/RelativeTime.svelte';

  // What needs a look in one ledger of Global overview's table: its newest critical alerts and failed jobs, a few of
  // each, read only for a ledger whose counts say there are some. A ref of a named ledger is addressed, so each link
  // opens on that ledger by itself.
  let { ledger, failedCount, criticalCount }: { ledger: string; failedCount: number; criticalCount: number } = $props();

  interface FailedJob {
    jobRef: string;
    jobName: string;
    jobNamespace: string;
    modifiedAtUtc: string;
  }

  const SHOWN = 3;
  const attention = createQuery(() => ({
    // The counts are in the key: when one moves, the lists under it are read again.
    queryKey: ['fleet', ledger, 'attention', failedCount, criticalCount],
    queryFn: async ({ signal }) => {
      const on = { signal, ledger };
      const [alerts, failed] = await Promise.all([
        criticalCount > 0
          ? api<Paged<AlertDetailView>>('alerts', { unresolvedOnly: true, severityAtLeast: 'critical', pageSize: SHOWN }, on)
          : null,
        failedCount > 0 ? api<Paged<FailedJob>>('jobs', { status: 'failed', pageSize: SHOWN }, on) : null
      ]);
      return { alerts: alerts?.items ?? [], failed: failed?.items ?? [] };
    },
    retry: false,
    refetchInterval: $livePaused ? (false as const) : FLEET_REFETCH_MS
  }));
</script>

{#if attention.data}
  <div class="attention">
    {#if attention.data.alerts.length > 0}
      <section>
        <h3>Critical alerts</h3>
        <ul>
          {#each attention.data.alerts as alert}
            <li>
              <a href={routes.alert(alert.alertRef)}>{alert.title}</a>
              {#if alert.jobRef}<JobRef value={alert.jobRef} href={routes.job(alert.jobRef)} />{/if}
              <span class="dim">{alert.jobNamespace}</span>
              <span class="dim"><RelativeTime value={alert.createdAtUtc} /></span>
            </li>
          {/each}
        </ul>
        <a class="all" href={onLedger(routes.alerts(), ledger) + '&sev=critical'}>Critical alerts in {ledger}</a>
      </section>
    {/if}
    {#if attention.data.failed.length > 0}
      <section>
        <h3>Recent failed jobs</h3>
        <ul>
          {#each attention.data.failed as job}
            <li>
              <JobRef value={job.jobRef} href={routes.job(job.jobRef)} />
              <span>{job.jobName}</span>
              <span class="dim">{job.jobNamespace}</span>
              <span class="dim"><RelativeTime value={job.modifiedAtUtc} /></span>
            </li>
          {/each}
        </ul>
        <a class="all" href={onLedger(routes.jobs({ status: 'failed' }), ledger)}>All {displayFormatter.number(failedCount)} failed jobs in {ledger}</a>
      </section>
    {/if}
  </div>
{/if}

<style>
  .attention { display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 8px 32px; padding: 4px 0 10px; }
  h3 { margin: 0 0 6px; color: var(--muted); font-size: var(--text-xs); font-weight: 500; }
  ul { margin: 0 0 6px; padding: 0; list-style: none; }
  li { display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 10px; padding: 3px 0; font-size: var(--text-sm); }
  .all { color: var(--muted); font-size: var(--text-xs); }
  .all:hover { color: var(--ink); }
</style>
