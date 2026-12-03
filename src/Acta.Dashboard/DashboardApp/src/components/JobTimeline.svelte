<script lang="ts">
  import type { EventItem } from '../api.ts';
  import { displayFormatter } from '../format';
  import { appearance } from '../theme/appearance';
  import { eventFacts } from '../lib/eventFacts.ts';
  import {
    failedTimelineAttempts,
    matchesTimelineCategory,
    stepsLineView,
    timelineActor,
    timelineAttemptNumbers,
    timelinePresentation,
    type ExecutionStep,
    type TimelineCategory
  } from './jobTimelineState.ts';
  import { routes } from '../routes.ts';
  import Icon from './Icon.svelte';
  import RelativeTime from './RelativeTime.svelte';
  import StepName from './StepName.svelte';

  type JobTimelineEvent = Pick<EventItem, 'eventId' | 'eventCode' | 'createdAtUtc' | 'executionNumber' | 'durationMs'> &
    Partial<Pick<EventItem, 'jobNamespace' | 'entity' | 'jobRef' | 'actor' | 'message' | 'detailsText'>>;

  let {
    events = [],
    // The steps each execution began, by execution number, for the line under its name.
    stepLines = new Map(),
    nextRunAtUtc = null,
    nextRunLabel = 'Next run',
    hasMore = false,
    loadingMore = false,
    onLoadMore = () => {},
    initialAttempt = null
  }: {
    events?: JobTimelineEvent[];
    stepLines?: Map<number, ExecutionStep[]>;
    nextRunAtUtc?: string | null;
    nextRunLabel?: string;
    hasMore?: boolean;
    loadingMore?: boolean;
    onLoadMore?: () => void;
    initialAttempt?: number | null;
  } = $props();

  // Job detail remounts the timeline when an execution deep link changes.
  // svelte-ignore state_referenced_locally
  let attemptFilter = $state(initialAttempt != null ? String(initialAttempt) : 'all');
  let categoryFilter: TimelineCategory = $state('all');
  let eventFilter = $state('');
  // The executions whose steps line shows every step.
  let expandedSteps: Record<number, boolean> = $state({});

  let attemptNumbers = $derived(timelineAttemptNumbers(events));
  let failedAttempts = $derived(failedTimelineAttempts(events));

  // A preset attempt (deep link) may not exist in the loaded events: fall back to 'all' rather
  // than leaving the select blank over an empty rail.
  $effect(() => {
    if (attemptFilter !== 'all' && events.length > 0 && !attemptNumbers.includes(Number(attemptFilter))) {
      attemptFilter = 'all';
    }
  });
  let filteredEvents = $derived(
    events.filter(
      (evt) =>
        (attemptFilter === 'all' || String(evt.executionNumber ?? 0) === attemptFilter) &&
        matchesTimelineCategory(evt, categoryFilter) &&
        (!eventFilter.trim() || String(evt.eventCode).toLowerCase().includes(eventFilter.trim().toLowerCase()))
    )
  );

  let attempts = $derived(group(filteredEvents));
  // The newest visible event is the rail's one bold moment when it is a settled outcome. Events
  // arrive newest-first, so the head of the filtered list is the chronological tail of the rail
  // (a terminal job.cancelled lives in the Lifecycle group, not the highest attempt).
  let terminalEventId = $derived.by(() => {
    const newest = filteredEvents[0];
    if (!newest) return null;
    const tone = timelinePresentation(newest).tone;
    return tone === 'ok' || tone === 'bad' ? newest.eventId : null;
  });

  function jumpToFailedAttempt() {
    if (failedAttempts.length > 0) attemptFilter = String(failedAttempts[0]);
  }

  function group(items: JobTimelineEvent[]) {
    const byAttempt = new Map<number, JobTimelineEvent[]>();
    for (const evt of [...items].reverse()) {
      const key = evt.executionNumber ?? 0;
      if (!byAttempt.has(key)) {
        byAttempt.set(key, []);
      }
      byAttempt.get(key)?.push(evt);
    }
    return [...byAttempt.entries()].sort((a, b) => a[0] - b[0]);
  }
</script>

<div class="timeline-tools" aria-label="Timeline filters">
  <label>
    Execution
    <select bind:value={attemptFilter}>
      <option value="all">All loaded executions</option>
      {#each attemptNumbers as attempt}
        <option value={String(attempt)}>{attempt === 0 ? 'Lifecycle' : 'Execution ' + displayFormatter.number(attempt)}</option>
      {/each}
    </select>
  </label>
  <label>
    Kind
    <select bind:value={categoryFilter}>
      <option value="all">All events</option>
      <option value="failure">Failures</option>
      <option value="control">Operator controls</option>
      <option value="signal">Signals</option>
      <option value="schedule">Schedules</option>
    </select>
  </label>
  <label>
    Event code
    <input bind:value={eventFilter} placeholder="e.g. job.execution" />
  </label>
  {#if failedAttempts.length > 0}
    <button onclick={jumpToFailedAttempt}>Jump to latest failed execution</button>
  {/if}
</div>

{#if attempts.length === 0}
  <p class="dim">No loaded events match these filters.</p>
{:else}
  <div class="timeline">
    {#each attempts as [attempt, steps]}
      <div class="timeline-attempt" id={'attempt-' + attempt}>
        <div class="timeline-eyebrow">
          <span>{attempt === 0 ? 'Lifecycle' : 'Execution ' + displayFormatter.number(attempt)}</span>
        </div>
        {#if stepLines.get(attempt)?.length}
          {@const view = stepsLineView(stepLines.get(attempt) ?? [], !!expandedSteps[attempt])}
          <div class="timeline-steps">
            <span id={'attempt-' + attempt + '-steps'}>steps</span>
            <ul aria-labelledby={'attempt-' + attempt + '-steps'}>
              {#if view.earlier > 0}
                <li>
                  <button class="timeline-steps-earlier" aria-expanded={!!expandedSteps[attempt]} onclick={() => (expandedSteps[attempt] = !expandedSteps[attempt])}>
                    {expandedSteps[attempt] ? 'show fewer' : '+' + displayFormatter.number(view.earlier) + ' earlier'} <span class="sr-only">steps</span>
                  </button>
                </li>
              {/if}
              {#each view.shown as step (step.name)}
                <li>
                  <StepName name={step.name} idempotencyKey={step.idempotencyKey} />
                  {#if step.state === 'succeeded'}<span class="t-ok timeline-step-check"><Icon name="check" /><span class="sr-only">succeeded</span></span>{:else}<span>started</span>{/if}
                  {#if step.recordedIn != null}<span>· recorded in execution {displayFormatter.number(step.recordedIn)}</span>{/if}
                </li>
              {/each}
            </ul>
          </div>
        {/if}
        <ol class="rail">
          {#each steps as evt (evt.eventId)}
            {@const p = timelinePresentation(evt)}
            {@const facts = eventFacts(evt.detailsText)}
            {@const actor = timelineActor(evt)}
            <li class={'t-' + p.tone}>
              <span class="rail-node" class:terminal={evt.eventId === terminalEventId}><Icon name={p.icon} /></span>
              <div class="rail-body">
                <div class="rail-title">
                  {p.title}
                  {#if evt.durationMs != null}<span class="rail-chip">{displayFormatter.milliseconds(evt.durationMs)}</span>{/if}
                </div>
                {#if evt.message || facts.reason || actor}
                  <div class="rail-reason">
                    {#if facts.reason}<span class="mono">{facts.reason}</span>{/if}{#if facts.reason && evt.message}&nbsp;·&nbsp;{/if}{evt.message ?? ''}{#if actor}{#if facts.reason || evt.message}&nbsp;·&nbsp;{/if}by {actor}{/if}{#if facts.child}&nbsp;·&nbsp;<a href={routes.job(facts.child, { namespace: evt.jobNamespace })}>open the child</a>{/if}
                  </div>
                {/if}
              </div>
              <span class="rail-when"><RelativeTime value={evt.createdAtUtc} /><span class="rail-code">{evt.eventCode}</span></span>
            </li>
          {/each}
          {#if nextRunAtUtc && attempt === attempts[attempts.length - 1][0]}
            <li class="t-neutral future">
              <span class="rail-node ghost"><Icon name="clock" /></span>
              <div class="rail-body">
                <div class="rail-title">{nextRunLabel}</div>
                <div class="rail-code">due {displayFormatter.instant(nextRunAtUtc, displayFormatter.instantZone($appearance.timestamps))}</div>
              </div>
              <span class="rail-when"><RelativeTime value={nextRunAtUtc} distance /></span>
            </li>
          {/if}
        </ol>
      </div>
    {/each}
  </div>
{/if}

{#if hasMore}
  <div class="timeline-more">
    <button disabled={loadingMore} onclick={() => onLoadMore()}>{loadingMore ? 'Loading older history...' : 'Load older history'}</button>
    <span class="dim">{displayFormatter.number(events.length)} events loaded</span>
  </div>
{:else if events.length > 0}
  <p class="dim timeline-complete">Full retained history loaded · {displayFormatter.number(events.length)} events</p>
{/if}
