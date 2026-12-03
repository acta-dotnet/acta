<script lang="ts">
  import Icon from '../components/Icon.svelte';
  import JobRef from '../components/JobRef.svelte';
  import { get } from 'svelte/store';
  import { createQuery, useQueryClient } from '@tanstack/svelte-query';
  import { api } from '../api';
  import { capabilitiesQuery, can, namespaceNamesQuery, onlyNamespace, Permission } from '../query.ts';
  import { hashParams, updateHashParams } from '../router';
  import { scope, setScope } from '../scope';
  import Page from '../components/Page.svelte';
  import ActaGrid from '../components/grid/ActaGrid.svelte';
  import StateView from '../components/StateView.svelte';
  import StatusBadge from '../components/StatusBadge.svelte';
  import RelativeTime from '../components/RelativeTime.svelte';
  import ListToolbar from '../components/ListToolbar.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { createUrlFilters } from '../urlFilters.ts';
  import { parseTagTokens } from '../lib/tagTokens.ts';
  import { parseRef } from '../lib/refs.ts';
  import { jobsListSql } from '../lib/copyAsSql.ts';
  import { routes } from '../routes.ts';
  import type { ColumnDef } from '../components/grid/types.ts';
  import { consecutiveFailuresText, displayFormatter, JOB_STATUSES, TERMINAL_STATUSES } from '../format.ts';

  interface JobRow {
    jobRef: string;
    jobName: string;
    jobNamespace: string;
    status: string;
    tenantName: string | null;
    createdAtUtc: string;
    nextRunAtUtc: string | null;
    executionNumber: number;
    failureCount: number;
  }

  // The statuses an operator asks for most stand as segments, and the rest are in the picker beside them.
  const segmentStatuses = ['failed', 'executing', 'ready', 'paused', 'succeeded'];
  const moreStatuses = JOB_STATUSES.filter((status) => !segmentStatuses.includes(status));
  const statusLabel = (status: string) => status.charAt(0).toUpperCase() + status.slice(1);
  const segments = [{ value: '', label: 'All' }, ...segmentStatuses.map((status) => ({ value: status, label: statusLabel(status) }))];
  const initial = hashParams();
  const filters = createUrlFilters(
    { status: 'status', jobName: 'jobName', correlationKey: 'correlationKey', tenantName: 'tenantName', lane: 'lane', tags: 'tags', view: 'view' },
    { status: '', jobName: '', correlationKey: '', tenantName: '', lane: '', tags: '', view: '' }
  );
  // Nav-alias views: the sidebar's Permanent jobs / Job history entries are this screen with a
  // baked-in view filter (permanent slot rows / terminal rows).
  let view = $derived($filters.view === 'permanent' || $filters.view === 'history' ? $filters.view : '');
  let pageTitle = $derived(view === 'permanent' ? 'Permanent jobs' : view === 'history' ? 'Job history' : 'Jobs');
  function clearView() {
    // patch pushes a new hash, so hashchange fires and the sidebar's alias highlight follows;
    // the other filters survive, keeping the chip contract of removing exactly its own filter.
    filters.patch({ view: '' });
  }
  const capabilities = createQuery(() => capabilitiesQuery());
  let canControlNow = $derived(can(capabilities.data, Permission.enqueue));
  // A job name or an idempotency key is looked up within one namespace: the scope, or the only one there is.
  const queryClient = useQueryClient();
  const namespaceNames = createQuery(() => namespaceNamesQuery());
  let lookupNamespace = $derived($scope || onlyNamespace(namespaceNames.data));
  let jobName = $derived($filters.jobName.trim());
  // Until the namespace is known, a job name filter lists nothing rather than every job.
  let jobNameWaits = $derived(jobName !== '' && !lookupNamespace);
  let idempotencyKey = $state('');
  let lookupError = $state('');

  const columns: ColumnDef<JobRow>[] = [
    { key: 'jobRef', header: 'Ref', class: 'shrink' },
    { key: 'job', header: 'Job', class: 'grow' },
    { key: 'status', header: 'Status' },
    { key: 'jobNamespace', header: 'Namespace', class: 'mobile-hide', dimRepeats: true },
    { key: 'tenant', header: 'Tenant', class: 'mobile-hide' },
    { key: 'createdAtUtc', header: 'Age' },
    { key: 'nextRunAtUtc', header: 'Next run', class: 'mobile-hide' },
    { key: 'attempts', header: 'Executions', align: 'right' }
  ];

  function clearTenant() {
    filters.patch({ tenantName: '' });
  }

  // Active-filter chips: the namespace scope reads as a filter here (it narrows the list) and each
  // chip removes exactly its own filter.
  let activeChips = $derived(
    [
      view ? { label: 'View', value: view === 'permanent' ? 'Permanent' : 'History', onRemove: clearView } : null,
      $scope ? { label: 'Namespace', value: $scope, onRemove: () => setScope('') } : null,
      $filters.status ? { label: 'Status', value: $filters.status, onRemove: () => filters.patch({ status: '' }) } : null,
      jobName ? { label: 'Job name', value: jobName, onRemove: () => filters.patch({ jobName: '' }) } : null,
      $filters.correlationKey.trim() ? { label: 'Correlation', value: $filters.correlationKey.trim(), onRemove: () => filters.patch({ correlationKey: '' }) } : null,
      $filters.tenantName ? { label: 'Tenant', value: $filters.tenantName, onRemove: clearTenant } : null,
      $filters.lane ? { label: 'Lane', value: $filters.lane, onRemove: () => filters.patch({ lane: '' }) } : null,
      $filters.tags.trim() ? { label: 'Tags', value: $filters.tags.trim(), onRemove: () => filters.patch({ tags: '' }) } : null
    ].filter((chip): chip is { label: string; value: string; onRemove: () => void } => chip !== null)
  );

  function clearAllFilters() {
    filters.clear();
    setScope('');
  }

  // The applied filters as ad-hoc SQL against the jobs operator view (mirrors the grid filters below;
  // tags are omitted, they are not a jobs_view column, and a job name with no namespace yet matches in every one).
  let copySql = $derived(
    jobsListSql(
      {
        namespace: jobName ? lookupNamespace : $scope,
        status: $filters.status,
        jobName,
        correlationKey: $filters.correlationKey.trim(),
        tenantName: $filters.tenantName,
        lane: $filters.lane
      },
      { provider: capabilities.data?.provider, schema: capabilities.data?.schema }
    )
  );

  // The search box filters by job name, and opens a pasted job ref, bare or addressed: the one place a ref is pasted.
  function search(value: string) {
    if (parseRef(value)?.kind === 'job') {
      location.hash = routes.job(value, { namespace: get(scope) });
    } else {
      filters.patch({ jobName: value });
    }
  }

  // Opens the job that holds the key, whatever the key looks like: a key may have a job ref's shape. The key is
  // resolved within the lookup namespace. Without a scope it waits for the namespaces, then reads the scope again:
  // one picked meanwhile is where to look, even when that read failed.
  async function openByIdempotencyKey() {
    lookupError = '';
    const value = idempotencyKey.trim();
    if (!value) {
      return;
    }
    try {
      let names: string[] = [];
      if (!get(scope)) {
        try {
          names = await queryClient.fetchQuery(namespaceNamesQuery());
        } catch (e) {
          if (!get(scope)) throw e;
        }
      }
      const jobNamespace = get(scope) || onlyNamespace(names);
      if (!jobNamespace) {
        lookupError = 'Select a namespace scope to look up an idempotency key.';
        return;
      }
      const job = await api<{ jobRef: string }>('jobs/by-idempotency-key', { jobNamespace, idempotencyKey: value });
      location.hash = routes.job(job.jobRef, { namespace: get(scope) });
    } catch (e) {
      lookupError = e instanceof Error ? e.message : String(e);
    }
  }
</script>

<Page title={pageTitle}>
  {#snippet actions()}
    {#if canControlNow}
      <a class="primary-action" href={routes.enqueue({ namespace: $scope })}><Icon name="plus" />Enqueue job</a>
    {/if}
  {/snippet}
  <div class="panel fill">
    <ListToolbar
      search={{ label: 'Job name or job ref', placeholder: 'job name or job ref', value: $filters.jobName, onChange: search }}
      chips={activeChips}
      onClearAll={clearAllFilters}
      sql={copySql}>
      {#snippet choice()}
        <Segmented label="Status" options={segments} value={$filters.status} onChange={(status) => filters.patch({ status })} />
        <select
          aria-label="More statuses"
          class:on={moreStatuses.includes($filters.status)}
          value={moreStatuses.includes($filters.status) ? $filters.status : ''}
          onchange={(event) => filters.patch({ status: event.currentTarget.value })}>
          <option value="">More…</option>
          {#each moreStatuses as status}
            <option value={status}>{statusLabel(status)}</option>
          {/each}
        </select>
      {/snippet}
      {#snippet drawer()}
        <label>
          Correlation id
          <input
            placeholder="trace / request / order id"
            value={$filters.correlationKey}
            onchange={(event) => filters.patch({ correlationKey: event.currentTarget.value.trim() })} />
        </label>
        <label>
          Tags
          <input
            placeholder="env:prod team"
            value={$filters.tags}
            onchange={(event) => filters.patch({ tags: event.currentTarget.value.trim() })} />
        </label>
        <label>
          Idempotency key
          <input
            placeholder="exact key, Enter to open"
            bind:value={idempotencyKey}
            onkeydown={(e) => e.key === 'Enter' && openByIdempotencyKey()} />
        </label>
        {#if lookupError}<span class="filter-error" role="alert">{lookupError}</span>{/if}
      {/snippet}
    </ListToolbar>

    {#snippet refCell(job: JobRow)}
      <JobRef value={job.jobRef} href={routes.job(job.jobRef, { namespace: $scope })} />
    {/snippet}
    {#snippet jobCell(job: JobRow)}
      {#if job.jobName?.startsWith('sys.')}
        <a href={routes.job(job.jobRef, { namespace: $scope })} title={job.jobName + ', a system job Acta runs itself'}><span class="sys-prefix">sys.</span>{job.jobName.slice(4)}</a>
      {:else}
        <a href={routes.job(job.jobRef, { namespace: $scope })} title={job.jobName}>{job.jobName}</a>
      {/if}
    {/snippet}
    {#snippet statusCell(job: JobRow)}<StatusBadge status={job.status} />{/snippet}
    {#snippet tenantCell(job: JobRow)}
      {#if job.tenantName}<a href={routes.tenant(job.tenantName, { namespace: $scope })} class="mono">{job.tenantName}</a>{:else}<span class="dim">·</span>{/if}
    {/snippet}
    {#snippet ageCell(job: JobRow)}<RelativeTime value={job.createdAtUtc} />{/snippet}
    {#snippet nextRunCell(job: JobRow)}<RelativeTime value={TERMINAL_STATUSES.includes(job.status) ? null : job.nextRunAtUtc} />{/snippet}
    {#snippet attemptsCell(job: JobRow)}{displayFormatter.number(job.executionNumber)}{job.failureCount > 0 ? ' (' + consecutiveFailuresText(job.failureCount) + ')' : ''}{/snippet}

    {#if jobNameWaits}
      <StateView
        loading={namespaceNames.isPending}
        error={namespaceNames.error?.message ?? null}
        loadingText="Loading jobs..."
        emptyText="Select a namespace scope to filter by job name, or remove the job name filter."
        onRetry={() => namespaceNames.refetch()} />
    {:else}
      <ActaGrid
        rowKey={(job: JobRow) => job.jobRef}
        endpoint="jobs"
        mobileCards={true}
        {columns}
        filters={() => ({
          status: $filters.status,
          jobName,
          correlationKey: $filters.correlationKey.trim(),
          jobNamespace: jobName ? lookupNamespace : $scope,
          tenantName: $filters.tenantName,
          lane: $filters.lane,
          tag: parseTagTokens($filters.tags),
          finished: view === 'history' ? 'true' : '',
          kind: view === 'permanent' ? 'permanent' : ''
        })}
        countMode="on-demand"
        initialPageSize={Number(initial.get('pageSize') ?? '50') || 50}
        onPageSizeChange={(size) => updateHashParams({ pageSize: String(size) })}
        loadingText="Loading jobs..."
        emptyText={activeChips.length > 0
          ? 'No jobs match the filters in force. Open Filters to remove one.'
          : 'No jobs yet. Mark a handler method with [Job("name")] and call jobs.EnqueueAsync(input); the row appears here the moment the enqueue commits.'}
        cells={{ jobRef: refCell, job: jobCell, status: statusCell, tenant: tenantCell, createdAtUtc: ageCell, nextRunAtUtc: nextRunCell, attempts: attemptsCell }}
        rowClass={(job: JobRow) => (job.status === 'failed' ? 'trouble' : job.status === 'paused' ? 'held' : '')} />
    {/if}
  </div>
</Page>
