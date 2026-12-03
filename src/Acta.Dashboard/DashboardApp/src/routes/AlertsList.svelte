<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import Icon from '../components/Icon.svelte';
  import { hashParams, updateHashParams } from '../router';
  import { scope, setScope } from '../scope';
  import { capabilitiesQuery, can, Permission } from '../query.ts';
  import { useControlMutation } from '../lib/useControlMutation.ts';
  import type { AlertControlResponse } from '../api.ts';
  import { alertStateBucket, alertStateMatches, alertStateQuery, type AlertStateBucket } from './alertStateFilter.ts';
  import Page from '../components/Page.svelte';
  import ActaGrid from '../components/grid/ActaGrid.svelte';
  import SeverityBadge from '../components/SeverityBadge.svelte';
  import StatusBadge from '../components/StatusBadge.svelte';
  import RelativeTime from '../components/RelativeTime.svelte';
  import CopyButton from '../components/CopyButton.svelte';
  import ListToolbar from '../components/ListToolbar.svelte';
  import Segmented from '../components/Segmented.svelte';
  import ConfirmAction from '../components/ConfirmAction.svelte';
  import { createUrlFilters } from '../urlFilters.ts';
  import { routes } from '../routes.ts';
  import JobRef from '../components/JobRef.svelte';
  import type { ColumnDef } from '../components/grid/types.ts';
  import { displayFormatter } from '../format.ts';

  interface AlertRow {
    alertRef: string;
    severity: string;
    title: string;
    message: string;
    jobNamespace: string;
    jobRef: string | null;
    occurrenceCount: number;
    deliveryStatus: string;
    createdAtUtc: string;
    acknowledgedAtUtc: string | null;
    resolvedAtUtc: string | null;
  }

  const severities = ['', 'info', 'warning', 'error', 'critical'];
  const states: { value: AlertStateBucket; label: string }[] = [
    { value: 'unacknowledged', label: 'Unacknowledged' },
    { value: 'acknowledged', label: 'Acknowledged' },
    { value: 'resolved', label: 'Resolved' }
  ];
  const initial = hashParams();
  const filters = createUrlFilters({ state: 'state', severity: 'sev' }, { state: 'unacknowledged', severity: '' });
  let stateFilter = $derived($filters.state as AlertStateBucket);

  const capabilities = createQuery(() => capabilitiesQuery());
  let canControlNow = $derived(can(capabilities.data, Permission.control));

  const columns: ColumnDef<AlertRow>[] = [
    { key: 'severity', header: 'Severity' },
    { key: 'state', header: 'State' },
    { key: 'title', header: 'Alert', class: 'grow' },
    { key: 'job', header: 'Job' },
    { key: 'occurrenceCount', header: 'Count', class: 'mobile-hide', align: 'right' },
    { key: 'deliveryStatus', header: 'Delivery', class: 'mobile-hide' },
    { key: 'latest', header: 'Latest', class: 'mobile-hide' },
    { key: 'copy', header: '', class: 'mobile-hide' },
    { key: 'actions', header: '', class: 'col-actions' }
  ];
  // A host that takes no actions has no column for them: empty, it would still take its room from the alert's title.
  let shownColumns = $derived(canControlNow ? columns : columns.filter((column) => column.key !== 'actions'));

  // The state bucket is a required view selector (one of three), not a removable filter, so it stays
  // out of the chips; namespace scope and the severity floor are the removable ones.
  let activeChips = $derived.by(() => {
    const chips: { label: string; value: string; onRemove: () => void }[] = [];
    if ($scope) chips.push({ label: 'Namespace', value: $scope, onRemove: () => setScope('') });
    if ($filters.severity) {
      chips.push({
        label: 'Severity ≥',
        value: $filters.severity,
        onRemove: () => filters.patch({ severity: '' })
      });
    }
    return chips;
  });
  // Not clear(): that would also reset the state shown, which is a view.
  function clearAllFilters() {
    filters.patch({ severity: '' });
    setScope('');
  }

  // Both verbs live at alerts/{alertRef}/{action} and return AlertControlResponse; invalidating
  // the 'alerts' key prefix refreshes every cached alerts list/page.
  const mutation = useControlMutation<
    { alertRef: string; action: 'acknowledge' | 'resolve'; reason?: string },
    AlertControlResponse
  >({
    path: (vars) => `alerts/${vars.alertRef}/${vars.action}`,
    notFound: () => ({ action: 'not-found' }),
    invalidateKeys: () => [['alerts']] as const
  });
  let busy = $derived(mutation.isPending);
  let message = $state('');
  let messageKind = $state('');
  let confirming = $state<{ alertRef: string; action: 'acknowledge' | 'resolve'; title: string } | null>(null);

  async function act(alertRef: string, action: 'acknowledge' | 'resolve', note: string) {
    confirming = null;
    message = '';
    try {
      const result = await mutation.mutateAsync({ alertRef, action, reason: note });
      // Only 'applied' is green; anything else (not-found, or a future non-applied action) is a warning,
      // never a false success - same guard as JobControls' `result.action === 'applied' ? 'ok' : 'warn'`.
      const applied = result.action === 'applied';
      message = applied ? (action === 'acknowledge' ? 'Acknowledged.' : 'Resolved.') : 'Alert not found.';
      messageKind = applied ? 'ok' : 'warn';
    } catch (e) {
      message = (e as Error).message;
      messageKind = 'bad';
    }
  }
</script>

<Page title="Alerts">

  <div class="panel fill">
    <ListToolbar chips={activeChips} onClearAll={clearAllFilters}>
      {#snippet choice()}
        <Segmented label="State" options={states} value={$filters.state} onChange={(state) => filters.patch({ state })} />
        <label>
          Severity at least
          <select class:on={!!$filters.severity} value={$filters.severity} onchange={(event) => filters.patch({ severity: event.currentTarget.value })}>
            {#each severities as s}
              <option value={s}>{s === '' ? 'Any' : s}</option>
            {/each}
          </select>
        </label>
      {/snippet}
    </ListToolbar>

    {#if message}
      <div class="control-message {messageKind}" role="status">{message}</div>
    {/if}

    {#snippet severityCell(alert: AlertRow)}<SeverityBadge severity={alert.severity} />{/snippet}
    {#snippet stateCell(alert: AlertRow)}
      {@const bucket = alertStateBucket(alert)}
      <span class="badge {bucket === 'resolved' ? 'ok' : bucket === 'acknowledged' ? 'held' : 'warn'}">
        {bucket === 'resolved' ? 'Resolved' : bucket === 'acknowledged' ? 'Acknowledged' : 'Open'}
      </span>
    {/snippet}
    <!-- The title, then the message, on one line that ends in an ellipsis; the alert page shows both whole. -->
    {#snippet titleCell(alert: AlertRow)}
      <a href={routes.alert(alert.alertRef, { namespace: alert.jobNamespace })}>{alert.title}</a> <span class="dim">{alert.message}</span>
    {/snippet}
    {#snippet jobCell(alert: AlertRow)}
      {#if alert.jobRef}<JobRef value={alert.jobRef} href={routes.job(alert.jobRef, { namespace: alert.jobNamespace })} copy />{:else}<span class="dim">·</span>{/if}
    {/snippet}
    {#snippet deliveryCell(alert: AlertRow)}<StatusBadge status={alert.deliveryStatus} />{/snippet}
    {#snippet latestCell(alert: AlertRow)}
      {@const latest = alert.resolvedAtUtc ?? alert.acknowledgedAtUtc ?? alert.createdAtUtc}
      <RelativeTime value={latest} title={`Created ${displayFormatter.timestamp(alert.createdAtUtc)}${alert.acknowledgedAtUtc ? ` · Acknowledged ${displayFormatter.timestamp(alert.acknowledgedAtUtc)}` : ''}${alert.resolvedAtUtc ? ` · Resolved ${displayFormatter.timestamp(alert.resolvedAtUtc)}` : ''}`} />
    {/snippet}
    {#snippet copyCell(alert: AlertRow)}<CopyButton value={alert.title + ' - ' + alert.message} label="Copy details" />{/snippet}
    {#snippet actionsCell(alert: AlertRow)}
      {#if canControlNow}
        {#if !alert.acknowledgedAtUtc}
          <button disabled={busy} onclick={() => (confirming = { alertRef: alert.alertRef, action: 'acknowledge', title: alert.title })}><Icon name="check-circle" />Acknowledge</button>
        {/if}
        {#if !alert.resolvedAtUtc}
          <button disabled={busy} onclick={() => (confirming = { alertRef: alert.alertRef, action: 'resolve', title: alert.title })}><Icon name="check-circle" />Resolve</button>
        {/if}
      {/if}
    {/snippet}

    <ActaGrid
      rowKey={(alert: AlertRow) => alert.alertRef}
      endpoint="alerts"
      mobileCards={true}
      columns={shownColumns}
      filters={() => ({ ...alertStateQuery(stateFilter), severityAtLeast: $filters.severity, jobNamespace: $scope })}
      rowFilter={(alert: AlertRow) => alertStateMatches(stateFilter, alert)}
      countMode={stateFilter === 'resolved' ? 'none' : 'on-demand'}
      initialPageSize={Number(initial.get('pageSize') ?? '50') || 50}
      onPageSizeChange={(size) => updateHashParams({ pageSize: String(size) })}
      loadingText="Loading alerts..."
      emptyText="No alerts match the filters."
      cells={{
        severity: severityCell,
        state: stateCell,
        title: titleCell,
        job: jobCell,
        deliveryStatus: deliveryCell,
        latest: latestCell,
        copy: copyCell,
        actions: actionsCell
      }}
      rowClass={(alert: AlertRow) => (alert.severity === 'critical' && !alert.resolvedAtUtc ? 'trouble' : '')} />
  </div>
</Page>

{#if confirming}
  {@const target = confirming}
  <ConfirmAction
    title={(target.action === 'acknowledge' ? 'Acknowledge' : 'Resolve') + ' alert?'}
    body={
      target.action === 'acknowledge'
        ? `Marks “${target.title}” as seen while keeping it open for follow-up.`
        : `Marks “${target.title}” resolved. This records an operator event but does not change the job.`
    }
    confirmLabel={target.action === 'acknowledge' ? 'Acknowledge alert' : 'Resolve alert'}
    requireReason={target.action === 'resolve'}
    onConfirm={(note) => act(target.alertRef, target.action, note)}
    onCancel={() => (confirming = null)} />
{/if}
