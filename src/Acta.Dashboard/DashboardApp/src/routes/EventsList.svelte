<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import type { EventItem } from '../api.ts';
  import { capabilitiesQuery } from '../query.ts';
  import { scope, setScope } from '../scope';
  import { displayFormatter } from '../format';
  import { now } from '../time';
  import { appearance } from '../theme/appearance';
  import Page from '../components/Page.svelte';
  import ActaGrid from '../components/grid/ActaGrid.svelte';
  import TimeCell from '../components/TimeCell.svelte';
  import EventDetails from '../components/EventDetails.svelte';
  import ClippedValue from '../components/ClippedValue.svelte';
  import ListToolbar from '../components/ListToolbar.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { createUrlFilters } from '../urlFilters.ts';
  import { eventsListSql } from '../lib/copyAsSql.ts';
  import { routes } from '../routes.ts';
  import JobRef from '../components/JobRef.svelte';
  import type { ColumnDef } from '../components/grid/types.ts';

  // Kebab codes the backend's events filter accepts (EventCode, and the EntityCode kinds an event can
  // have as its subject), less the never-written 'unspecified'.
  // Hardcoded rather than fetched: the code families are compile-time enums with no list endpoint.
  const EVENT_CODES = [
    'tenant.suspended', 'tenant.resumed', 'tenant.updated',
    'namespace.suspended', 'namespace.resumed', 'namespace.updated', 'namespace.deployed',
    'definition.overrides-updated', 'definition.retired',
    'job.execution-succeeded', 'job.execution-failed', 'job.execution-orphaned', 'job.execution-yielded', 'job.failed',
    'job.suspended', 'job.slept', 'job.rescheduled', 'job.cancelled', 'job.paused', 'job.resumed',
    'job.restarted', 'job.reprioritized', 'job.input-updated',
    'job.signal-raised', 'job.state-reset', 'job.signal-cleared', 'job.wait-expired', 'job.note-recorded',
    'schedule.paused', 'schedule.resumed', 'schedule.pause-expired', 'schedule.triggered',
    'schedule.admitted', 'schedule.skipped', 'schedule.retimed', 'schedule.evaluation-failed', 'schedule.orphaned',
    'schedule.upserted', 'schedule.removed',
    'calendar.draft-saved', 'calendar.published', 'calendar.archived',
    'worker.started', 'worker.stopped', 'worker.died',
    'alert.acknowledged', 'alert.resolved',
    'outbox.requeued', 'outbox.discarded'
  ];
  const subjects = [
    { value: '', label: 'All' },
    ...['alert', 'calendar', 'definition', 'job', 'namespace', 'tenant', 'worker'].map((kind) => ({ value: kind, label: kind.charAt(0).toUpperCase() + kind.slice(1) }))
  ];

  // tenantName and jobRef arrive only by link (a tenant's or a job's page); the bar edits the rest.
  const filters = createUrlFilters(
    { eventCode: 'eventCode', entity: 'entity', tenantName: 'tenantName', jobRef: 'jobRef', createdFrom: 'from', createdTo: 'to' },
    { eventCode: '', entity: '', tenantName: '', jobRef: '', createdFrom: '', createdTo: '' }
  );

  // The address keeps From and To as UTC wall-clock, so a copied link names one instant to every reader: append 'Z'
  // to read the wire instant the backend filters on.
  function toUtcIso(value: string): string {
    if (!value) return '';
    const date = new Date(value + 'Z');
    return Number.isNaN(date.getTime()) ? '' : date.toISOString();
  }

  // The two fields show and take a time in the zone the page writes its times in: UTC, or the browser's own. The note
  // line names that zone, and describes each field to a reader that lands on it.
  let zone = $derived(displayFormatter.instantZone($appearance.timestamps));
  function shownInZone(utcWallClock: string): string {
    if (!utcWallClock || zone === 'UTC') return utcWallClock;
    const instant = new Date(utcWallClock + 'Z');
    return Number.isNaN(instant.getTime()) ? '' : new Date(instant.getTime() - instant.getTimezoneOffset() * 60_000).toISOString().slice(0, 19);
  }
  function readInZone(typed: string): string {
    if (!typed || zone === 'UTC') return typed;
    // A wall-clock with no zone parses in the browser's.
    const instant = new Date(typed);
    return Number.isNaN(instant.getTime()) ? '' : instant.toISOString().slice(0, 19);
  }

  let grid: { refresh(): void } | undefined;
  let newCount = $state(0);
  let newLabel = $state('0');

  let requestFilters = $derived({
    jobNamespace: $scope,
    eventCode: $filters.eventCode,
    entity: $filters.entity,
    tenantName: $filters.tenantName,
    jobRef: $filters.jobRef,
    createdFromUtc: toUtcIso($filters.createdFrom),
    createdToUtc: toUtcIso($filters.createdTo)
  });

  const capabilities = createQuery(() => capabilitiesQuery());

  let copySql = $derived(
    eventsListSql(
      {
        namespace: $scope,
        eventCode: $filters.eventCode,
        entity: $filters.entity,
        jobRef: $filters.jobRef,
        tenantName: $filters.tenantName,
        createdFromUtc: toUtcIso($filters.createdFrom),
        createdToUtc: toUtcIso($filters.createdTo)
      },
      { provider: capabilities.data?.provider, schema: capabilities.data?.schema }
    )
  );

  // The namespace scope reads as a filter here (it narrows the feed); each chip removes only its own.
  let activeChips = $derived(
    [
      $scope ? { label: 'Namespace', value: $scope, onRemove: () => setScope('') } : null,
      $filters.eventCode ? { label: 'Event', value: $filters.eventCode, onRemove: () => filters.patch({ eventCode: '' }) } : null,
      $filters.entity ? { label: 'Subject', value: $filters.entity, onRemove: () => filters.patch({ entity: '' }) } : null,
      $filters.jobRef ? { label: 'Job', value: $filters.jobRef, onRemove: () => filters.patch({ jobRef: '' }) } : null,
      $filters.tenantName ? { label: 'Tenant', value: $filters.tenantName, onRemove: () => filters.patch({ tenantName: '' }) } : null,
      $filters.createdFrom ? { label: 'From', value: shownInZone($filters.createdFrom).replace('T', ' '), onRemove: () => filters.patch({ createdFrom: '' }) } : null,
      $filters.createdTo ? { label: 'To', value: shownInZone($filters.createdTo).replace('T', ' '), onRemove: () => filters.patch({ createdTo: '' }) } : null
    ].filter((chip) => chip !== null)
  );

  function clearAllFilters() {
    filters.clear();
    setScope('');
  }

  const columns: ColumnDef<EventItem>[] = [
    { key: 'createdAtUtc', header: 'Time' },
    { key: 'eventCode', header: 'Event' },
    { key: 'subject', header: 'Subject', class: 'shrink' },
    { key: 'jobName', header: 'Name', dimRepeats: true },
    { key: 'jobNamespace', header: 'Namespace', dimRepeats: true },
    { key: 'executionNumber', header: 'Execution', align: 'right' },
    { key: 'detailsText', header: 'Details', class: 'grow' }
  ];
</script>

<Page title="Events">

  <div class="panel fill">
    <ListToolbar chips={activeChips} onClearAll={clearAllFilters} sql={copySql}>
      {#snippet choice()}
        <Segmented label="Subject" options={subjects} value={$filters.entity} onChange={(entity) => filters.patch({ entity })} />
      {/snippet}
      {#snippet drawer()}
        <label>
          Event
          <select value={$filters.eventCode} onchange={(event) => filters.patch({ eventCode: event.currentTarget.value })}>
            <option value="">Any</option>
            {#each EVENT_CODES as code}<option value={code}>{code}</option>{/each}
          </select>
        </label>
        <label>
          From
          <input type="datetime-local" step="1" aria-describedby="events-zone" value={shownInZone($filters.createdFrom)} onchange={(event) => filters.patch({ createdFrom: readInZone(event.currentTarget.value) })} />
        </label>
        <label>
          To
          <input type="datetime-local" step="1" aria-describedby="events-zone" value={shownInZone($filters.createdTo)} onchange={(event) => filters.patch({ createdTo: readInZone(event.currentTarget.value) })} />
        </label>
      {/snippet}
      {#snippet note()}
        {#if $scope}
          Latest events for namespace <span class="mono">{$scope}</span>.
        {:else}
          Latest events across all namespaces.
        {/if}
        Scroll down for history; new events surface as a jump-to-top pill. <span id="events-zone">{displayFormatter.zoneNote($now, displayFormatter.instantZone($appearance.timestamps))}</span>.
      {/snippet}
      {#snippet aside()}
        {#if newCount > 0}
          <button class="chip feed-new" onclick={() => grid?.refresh()}>{newLabel} new - jump to top</button>
        {/if}
      {/snippet}
    </ListToolbar>

    {#snippet timeCell(evt: EventItem)}
      <TimeCell value={evt.createdAtUtc} />
    {/snippet}
    <!-- A job, worker, or alert subject links by its ref, a named one shows its name or path, and one whose row is gone its kind and id. -->
    {#snippet subjectCell(evt: EventItem)}
      {#if evt.entity === 'job' && evt.subject}
        <JobRef value={evt.subject} href={routes.job(evt.subject, { namespace: evt.jobNamespace })} copy />
      {:else if evt.entity === 'worker' && evt.subject}
        <JobRef value={evt.subject} href={routes.worker(evt.subject, { namespace: evt.jobNamespace })} />
      {:else if evt.entity === 'alert' && evt.subject}
        <JobRef value={evt.subject} href={routes.alert(evt.subject, { namespace: evt.jobNamespace })} />
      {:else if evt.subject}
        <ClippedValue value={evt.subject} label="Subject" />
      {:else}
        <span class="dim">{evt.entity} #{evt.entityId}</span>
      {/if}
    {/snippet}
    {#snippet nameCell(evt: EventItem)}
      {#if evt.jobName}<a href={routes.jobs({ jobName: evt.jobName, namespace: evt.jobNamespace })}>{evt.jobName}</a>{:else}<span class="dim">·</span>{/if}
    {/snippet}
    {#snippet detailsCell(evt: EventItem)}{#if evt.message || evt.actor || evt.detailsText}<EventDetails message={evt.message} actor={evt.actor} details={evt.detailsText} />{:else}<span class="dim">·</span>{/if}{/snippet}
    {#snippet attemptCell(evt: EventItem)}{evt.executionNumber == null ? '·' : displayFormatter.number(evt.executionNumber)}{/snippet}

    <ActaGrid
      rowKey={(event) => event.eventId}
      bind:this={grid}
      endpoint="events"
      mode="feed"
      {columns}
      filters={() => requestFilters}
      onNewCount={(count, label) => { newCount = count; newLabel = label; }}
      loadingText="Loading events..."
      emptyText={activeChips.length > 0
        ? 'No events match the filters in force. Open Filters to remove one.'
        : 'No events retained for this scope.'}
      cells={{ createdAtUtc: timeCell, subject: subjectCell, jobName: nameCell, executionNumber: attemptCell, detailsText: detailsCell }} />
  </div>
</Page>

