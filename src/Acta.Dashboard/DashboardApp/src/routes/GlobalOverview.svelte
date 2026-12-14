<script lang="ts">
  import { createQueries, useQueryClient } from '@tanstack/svelte-query';
  import { api, type Capabilities } from '../api';
  import { displayFormatter } from '../format';
  import { ledgers } from '../ledger.ts';
  import { ledgerFault } from '../lib/ledgerFault.ts';
  import { livePaused } from '../polling';
  import { FLEET_REFETCH_MS, fleetOverviewKey } from '../query';
  import { onLedger, routes } from '../routes';
  import DataTable from '../components/DataTable.svelte';
  import FreshnessIndicator from '../components/FreshnessIndicator.svelte';
  import Icon from '../components/Icon.svelte';
  import MetricCard from '../components/MetricCard.svelte';
  import Page from '../components/Page.svelte';
  import LedgerAttention from './LedgerAttention.svelte';
  import { buildVerdict, type OverviewCounts } from './overviewState';

  // Every ledger the host lists, each asked for itself: who it is and its counts. A ledger that does not answer is a
  // row that says so. It holds up no other row, it is left out of the totals, and the next read asks it again.
  const queryClient = useQueryClient();
  const asked = createQueries(() => ({
    queries: ledgers().map((item) => ({
      queryKey: fleetOverviewKey(item.ledgerName),
      queryFn: async ({ signal }: { signal: AbortSignal }) => {
        const on = { signal, ledger: item.ledgerName };
        const [capabilities, counts] = await Promise.all([
          api<Capabilities>('capabilities', {}, on),
          api<OverviewCounts>('overview', {}, on)
        ]);
        return { capabilities, counts };
      },
      retry: false,
      refetchInterval: $livePaused ? (false as const) : FLEET_REFETCH_MS
    }))
  }));

  // Trouble first, then what cannot be read, then the quiet ones; by name within each.
  const RANK = { bad: 0, mismatch: 1, error: 1, unreachable: 2, warn: 3, unauthorized: 4, pending: 5, ok: 6 } as const;

  let rows = $derived(
    ledgers()
      .map((item, index) => {
        const name = item.ledgerName ?? '';
        const result = asked[index];
        // A read that failed speaks for the ledger now, whatever an earlier one answered.
        const fault = result.isError ? ledgerFault(result.error) : null;
        const data = fault ? null : (result.data ?? null);
        const verdict = data ? buildVerdict(data.counts, [], '') : null;
        const state: keyof typeof RANK = fault ? fault.kind : verdict ? (verdict.tone as 'bad' | 'warn' | 'ok') : 'pending';
        return { name, isHome: item.isHome, fault, data, verdict, state, to: (address: string) => onLedger(address, name) };
      })
      .sort((a, b) => RANK[a.state] - RANK[b.state] || a.name.localeCompare(b.name))
  );
  let counted = $derived(rows.filter((row) => row.data));
  let notCounted = $derived(rows.filter((row) => row.fault));
  let quiet = $derived(rows.filter((row) => row.state === 'ok'));
  let loud = $derived(rows.filter((row) => row.state !== 'ok'));
  // The quiet ledgers fold away only when there is trouble to read first.
  let folded = $derived(loud.length > 0 && quiet.length > 0);
  let quietOpen = $state(false);

  const sum = (pick: (counts: OverviewCounts) => number) => counted.reduce((total, row) => total + pick(row.data!.counts), 0);
  let executors = $derived(sum((c) => c.executorCapacity));
  let critical = $derived(sum((c) => c.unresolvedCriticalAlertCount));
  let alerts = $derived(sum((c) => c.unresolvedAlertCount));
  let failed = $derived(sum((c) => c.failedCount));
  let dead = $derived(sum((c) => c.deadWorkerCount));

  const number = displayFormatter.number;
</script>

{#snippet ledgerRow(row: (typeof rows)[number])}
  {@const description = row.data?.capabilities.ledger?.description}
  {@const reasons = row.data && row.verdict ? row.verdict.reasons : []}
  <tr class:trouble={row.state === 'bad' || row.state === 'mismatch' || row.state === 'error'} class:stale={row.state === 'warn' || row.state === 'unreachable'}>
    <th scope="row">
      <a class="fleet-ledger" href={row.to(routes.overview())}>
        {#if row.data?.capabilities.ledger?.displayName}<span>{row.data.capabilities.ledger.displayName}</span>{/if}
        <span class="fleet-name">{row.name}</span>
      </a>
      {#if row.isHome}<span class="fleet-home">This host</span>{/if}
    </th>
    {#if row.fault}
      <td data-label="State"><span class="fleet-state {row.fault.tone}">{row.fault.word}</span></td>
      <td colspan="5" class="dim">{row.fault.reason}</td>
    {:else if row.data && row.verdict}
      {@const counts = row.data.counts}
      <td data-label="State">
        <span class="fleet-state {row.verdict.tone}">{row.verdict.tone === 'ok' ? 'Quiet' : row.verdict.label}</span>
      </td>
      <td class="dim" data-label="Provider">{row.data.capabilities.provider ?? ''}</td>
      <td class="col-num num" data-label="Executing"><a href={row.to(routes.jobs({ status: 'executing' }))}>{number(counts.executingCount)}</a></td>
      <td class="col-num num" data-label="Ready"><a href={row.to(routes.jobs({ status: 'ready' }))}>{number(counts.readyCount)}</a></td>
      <td class="col-num num" data-label="Failed"><a class:bad={counts.failedCount > 0} href={row.to(routes.jobs({ status: 'failed' }))}>{number(counts.failedCount)}</a></td>
      <td class="col-num num" data-label="Alerts"><a class:bad={counts.unresolvedCriticalAlertCount > 0} href={row.to(routes.alerts())}>{number(counts.unresolvedAlertCount)}</a></td>
    {:else}
      <td colspan="6" class="dim">Asking…</td>
    {/if}
  </tr>
  {#if description || reasons.length > 0}
    <tr class="fleet-attention">
      <td colspan="7">
        {#if description}<p class="fleet-description" title={description}>{description}</p>{/if}
        {#if reasons.length > 0}
          <p class="fleet-reasons">
            {#each reasons as reason, index (reason.text)}{index > 0 ? ', ' : ''}{#if reason.href}<a href={row.to(reason.href)}>{reason.text}</a>{:else}{reason.text}{/if}{/each}
          </p>
        {/if}
        {#if row.data && (row.data.counts.failedCount > 0 || row.data.counts.unresolvedCriticalAlertCount > 0)}
          <LedgerAttention ledger={row.name} failedCount={row.data.counts.failedCount} criticalCount={row.data.counts.unresolvedCriticalAlertCount} />
        {/if}
      </td>
    </tr>
  {/if}
{/snippet}

<Page title="Global overview">
  {#snippet actions()}
    <FreshnessIndicator
      dataUpdatedAt={Math.max(0, ...asked.map((result) => result.dataUpdatedAt))}
      isFetching={asked.some((result) => result.isFetching)}
      isError={asked.length > 0 && asked.every((result) => result.isError)}
      onRefresh={() => queryClient.refetchQueries({ queryKey: ['fleet'], type: 'active' })} />
  {/snippet}

  <div class="metrics fleet-metrics">
    <MetricCard label="Ready" icon="clock" value={sum((c) => c.readyCount)} />
    <MetricCard
      label="Executing" icon="lightning-bolt"
      value={sum((c) => c.executingCount)}
      note={executors > 0 ? ' · up to ' + number(executors) + ' executors' : ''} />
    <MetricCard label="Failed" icon="x-circle" value={failed} tone={failed > 0 ? 'bad' : 'ok'} />
    <MetricCard
      label="Unresolved alerts" icon="bell"
      value={alerts}
      tone={critical > 0 ? 'bad' : alerts > 0 ? 'warn' : 'ok'}
      note={' · ' + number(critical) + ' critical'} />
    <MetricCard
      label="Dead workers" icon="person"
      value={dead}
      tone={dead > 0 ? 'warn' : 'ok'}
      note={' · ' + number(sum((c) => c.staleWorkerCount)) + ' stale'} />
  </div>
  {#if notCounted.length > 0}
    <p class="fleet-note dim">
      The totals count {counted.length} of {rows.length} ledgers. Not counted: {notCounted.map((row) => row.name).join(', ')}.
    </p>
  {/if}

  <div class="panel fleet-table">
    <h2>Ledgers</h2>
    <DataTable mobileCards>
      <caption class="sr-only">The ledgers this host reaches, trouble first</caption>
      <thead>
        <tr>
          <th scope="col">Ledger</th>
          <th scope="col">State</th>
          <th scope="col">Provider</th>
          <th scope="col" class="col-num">Executing</th>
          <th scope="col" class="col-num">Ready</th>
          <th scope="col" class="col-num">Failed</th>
          <th scope="col" class="col-num">Alerts</th>
        </tr>
      </thead>
      <tbody>
        {#each folded ? loud : rows as row (row.name)}
          {@render ledgerRow(row)}
        {/each}
        {#if folded}
          <tr>
            <td colspan="7">
              <button class="fleet-fold-toggle" aria-expanded={quietOpen} onclick={() => (quietOpen = !quietOpen)}>
                <Icon name="chevron-right" />
                {quiet.length === 1 ? '1 quiet ledger' : number(quiet.length) + ' quiet ledgers'}
                <span class="dim">{quiet.map((row) => row.name).join(', ')}</span>
              </button>
            </td>
          </tr>
          {#if quietOpen}
            {#each quiet as row (row.name)}
              {@render ledgerRow(row)}
            {/each}
          {/if}
        {/if}
      </tbody>
    </DataTable>
  </div>
</Page>
