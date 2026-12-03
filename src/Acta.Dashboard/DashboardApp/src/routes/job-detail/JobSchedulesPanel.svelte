<script lang="ts">
  import { type JobScheduleView } from '../../api.ts';
  import ScheduleRelease from '../../components/ScheduleRelease.svelte';
  import ScheduleStatus from '../../components/ScheduleStatus.svelte';
  import ScheduleControls from '../../components/ScheduleControls.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import StateView from '../../components/StateView.svelte';
  import { routes } from '../../routes.ts';
  import { displayFormatter } from '../../format.ts';

  // The schedules attached to this job's recurring slot, fed from the aggregate detail read (the
  // /schedules list filters by jobNamespace + jobName, and the detail read carries that set with
  // liveOnly: false so an orphaned schedule still shows). A control action asks
  // JobDetail to refetch the detail query (onChanged). The job page shows this section when schedules exist.
  // `total` is the filter-wide count: the detail read caps this list, so a total above the array
  // length means this is a preview.
  let {
    schedules = [],
    total = null,
    onChanged = () => {}
  }: { schedules?: JobScheduleView[]; total?: number | null; onChanged?: () => void } = $props();

  let truncated = $derived(total !== null && total > schedules.length);
</script>

<section class="detail-panel" aria-label="Job schedules">
  <h2>Schedules</h2>
  {#if schedules.length > 0}
    <p class="detail-help">
      Recurring schedules bound to this permanent job. Pause, resume, or trigger each one; open a schedule for
      its full timing detail and change history.
    </p>
    <div class="schedule-list">
      {#each schedules as schedule (schedule.jobNamespace + '/' + schedule.jobName + '/' + schedule.scheduleName)}
        <div class="schedule-item">
          <div class="schedule-head">
            <a class="mono" href={routes.schedule(schedule.jobNamespace, schedule.jobName, schedule.scheduleName)}>{schedule.scheduleName}</a>
            <span><ScheduleStatus status={schedule.status} />{#if schedule.status === 'paused'}{' '}<ScheduleRelease pausedUntilUtc={schedule.pausedUntilUtc} />{/if}</span>
          </div>
          <dl class="schedule-meta">
            <div><dt>Expression</dt><dd class="mono">{schedule.expression}</dd></div>
            <div><dt>Kind</dt><dd>{schedule.expressionKind}</dd></div>
            <div><dt>Next occurrence</dt><dd><RelativeTime value={schedule.nextOccurrenceAtUtc} /></dd></div>
          </dl>
          <ScheduleControls
            jobNamespace={schedule.jobNamespace}
            jobName={schedule.jobName}
            scheduleName={schedule.scheduleName}
            status={schedule.status}
            onChanged={onChanged} />
        </div>
      {/each}
    </div>
    {#if truncated}
      <p class="detail-help">
        Showing {displayFormatter.number(schedules.length)} of {displayFormatter.number(total ?? 0)}.
        <a href={routes.schedules({ namespace: schedules[0].jobNamespace })}>Open the schedules list</a> for the rest.
      </p>
    {/if}
  {:else}
    <StateView emptyText="No schedules are bound to this job." />
  {/if}
</section>

<style>
  .schedule-list { display: flex; flex-direction: column; gap: 14px; }
  .schedule-item {
    padding: 14px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
  }
  .schedule-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 8px;
    margin-bottom: 8px;
  }
  .schedule-meta { display: flex; flex-wrap: wrap; gap: 6px 24px; margin: 0 0 12px; }
  .schedule-meta dt { color: var(--muted); font-size: var(--text-xs); font-family: var(--mono); font-weight: 500; letter-spacing: 0.02em; }
  .schedule-meta dd { margin: 2px 0 0; }
</style>
