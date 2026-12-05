<script lang="ts">
  import { createQuery, useQueryClient } from '@tanstack/svelte-query';
  import type { Capabilities } from '../api';
  import { ledgers, pageLedger } from '../ledger.ts';
  import { ledgerFault } from '../lib/ledgerFault.ts';
  import { bounded, ledgerRow, needsAttention, troubleFirst, type LedgerAnswer, type LedgerRow } from '../lib/ledgerRows.ts';
  import { capabilitiesQuery, FLEET_REFETCH_MS, fleetOverviewKey, ledgerCapabilitiesQuery } from '../query';
  import { onLedger, routes } from '../routes.ts';
  import Dropdown from './Dropdown.svelte';
  import Icon from './Icon.svelte';

  // Which ledger the page is on, and the way to another: the one choice in the sidebar that crosses to another
  // database, so it reads as more than the filter under it. Picking a ledger opens `target` on it, which loads the page
  // again there; picking all of them opens Global overview, where (`all`) none is the picked one.
  let { target, all = false }: { target: string; all?: boolean } = $props();

  const queryClient = useQueryClient();
  // No ledger's name, so it stands for all of them in the list.
  const ALL = '*';
  // How many ledgers are asked at once, however often the list is opened: a fleet of hundreds is asked a few at a time.
  const gate = bounded(6);

  // The page's own ledger is known from the answer every screen already reads, and is never asked here.
  const own = createQuery(() => capabilitiesQuery());
  const isOwn = (name: string | null): boolean => !all && name === pageLedger();
  // What each other ledger last said of itself, by name. A ledger is asked only once the list is open: one that is
  // down costs the page nothing until someone looks.
  let answers: Record<string, LedgerAnswer> = $state({});

  let rows = $derived(
    ledgers().map((item) =>
      ledgerRow(item, isOwn(item.ledgerName) ? { capabilities: own.data, error: own.error ?? undefined } : answers[item.ledgerName ?? ''])
    )
  );
  let current = $derived(all ? null : (rows.find((row) => row.name === pageLedger()) ?? null));

  let open = $state(false);
  // The rows' order and their headings are those of the moment the list opened, so no row moves from under the
  // pointer as the answers arrive: a ledger found in trouble while the list is open says so in its own row.
  let order: string[] = $state(ledgers().map((item) => item.ledgerName ?? ''));
  let troubled: string[] = $state([]);
  let options = $derived([
    { value: ALL, label: 'All ledgers', search: 'global overview' },
    ...order.map((name) => ({
      value: name,
      label: name,
      search: rowOf(name)?.displayName ?? '',
      group: troubled.includes(name) ? 'Needs attention' : 'Ledgers'
    }))
  ]);
  const rowOf = (name: string): LedgerRow | undefined => rows.find((row) => row.name === name);

  // Global overview asks every ledger as it polls, so what it holds of one, while fresh, is the answer here too. Its
  // poll reads more than who the ledger is, so of its errors only a ledger's own fault speaks here: one that did not
  // answer, sits behind a URL that leads elsewhere, or does not take the sign-in fails every request alike.
  function polled(name: string): LedgerAnswer | undefined {
    const state = queryClient.getQueryState<{ capabilities: Capabilities }>(fleetOverviewKey(name));
    if (!state || Date.now() - Math.max(state.dataUpdatedAt, state.errorUpdatedAt) >= FLEET_REFETCH_MS) return undefined;
    if (state.status === 'success' && state.data) return { capabilities: state.data.capabilities };
    const fault = state.status === 'error' ? ledgerFault(state.error) : null;
    return fault && fault.kind !== 'error' ? { error: state.error } : undefined;
  }

  async function ask(name: string): Promise<void> {
    try {
      // An answer still fresh is read from the cache; a ledger that was in trouble is asked again.
      answers[name] = { capabilities: await queryClient.fetchQuery(ledgerCapabilitiesQuery(name)) };
    } catch (error) {
      answers[name] = { error };
    }
  }

  let opening = 0;
  function opened(): void {
    const mine = ++opening;
    const others = ledgers().map((item) => item.ledgerName ?? '').filter((name) => !isOwn(name));
    const unknown = others.filter((name) => {
      const known = polled(name);
      if (known) answers[name] = known;
      return !known;
    });
    const sorted = troubleFirst(rows);
    order = sorted.map((row) => row.name);
    troubled = sorted.filter(needsAttention).map((row) => row.name);
    // A ledger whose turn comes after the list closed, or after it opened again, is left to that opening.
    for (const name of order.filter((name) => unknown.includes(name))) void gate(() => (open && mine === opening ? ask(name) : Promise.resolve()));
  }
</script>

{#snippet dot(row: LedgerRow | null)}
  <span class="dot {row?.state ?? 'unknown'}" aria-hidden="true"></span>
{/snippet}

<div class="ledger-selector">
  <Dropdown
    {options}
    bind:open
    value={all ? ALL : (pageLedger() ?? '')}
    label="Ledger"
    onopen={opened}
    onchange={(name) => (location.hash = (name === ALL ? routes.global() : onLedger(target, name)).slice(1))}>
    {#snippet face()}
      <span class="face">
        {#if all}<Icon name="globe" />{:else}{@render dot(current)}{/if}
        <span class="face-text">
          <span class="sr-only">Ledger:</span>
          {#if all}
            <span class="face-name">All ledgers</span>
            <span class="face-sub">{ledgers().length} ledgers</span>
          {:else}
            <span class="face-name" class:mono={!current?.displayName}>{current?.displayName ?? pageLedger()}</span>
            <span class="face-sub {current?.fault?.tone ?? ''}" class:asking={current?.state === 'unknown'}>
              {#if current?.fault}{current.fault.word}{:else if current?.state === 'unknown'}Asking…{:else if current?.displayName}<span class="mono">{current.name}</span>{:else if current?.isHome}This host{:else}{current?.provider ?? ''}{/if}
            </span>
          {/if}
        </span>
        <Icon name="chevrons-up-down" />
      </span>
    {/snippet}
    {#snippet row(option)}
      {@const ledger = rowOf(option.value)}
      <span class="row">
        {#if ledger}
          {@render dot(ledger)}
          <span class="row-name mono">{ledger.name}</span>
          <span class="row-also">{#if ledger.displayName}<span>{ledger.displayName}</span>{/if}{#if ledger.isHome}<span class="row-home">This host</span>{/if}</span>
          <span class="row-state {ledger.fault?.tone ?? ''}">{ledger.fault?.word ?? ledger.provider ?? ''}</span>
        {:else}
          <Icon name="globe" />
          <span class="row-name">All ledgers</span>
          <span class="row-also"></span>
        {/if}
        <span class="row-picked">{#if option.value === (all ? ALL : pageLedger())}<Icon name="check" />{/if}</span>
      </span>
    {/snippet}
  </Dropdown>
</div>

<style>
  /* The control: two lines and a state, where the namespace filter under it is one line. */
  .ledger-selector :global(.dropdown .trigger) {
    min-height: 48px;
    padding: 6px 9px 6px 11px;
    background-image: none;
    white-space: normal;
  }
  .face { display: flex; align-items: center; gap: 10px; width: 100%; min-width: 0; text-align: left; }
  .face > :global(.ic) { flex: none; color: var(--muted); }
  .face-text { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 1px; }
  .face-name, .face-sub { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .face-name { color: var(--ink); font-weight: 500; }
  .face-sub { min-height: 1lh; color: var(--muted); font-size: var(--text-xs); }
  /* A ledger that answers at once never shows the word: it stands only once the wait is long enough to read. */
  .face-sub.asking { animation: face-asking 0s 400ms both; }
  @keyframes face-asking { from { visibility: hidden; } }
  .mono { font-family: var(--mono); }

  /* What a ledger last said: it answered, it needs a look, it does not take this sign-in, or it has not been asked. */
  .dot { flex: none; width: 8px; height: 8px; border-radius: 50%; border: 1.5px solid var(--line-strong); }
  .dot.ok { border-color: var(--ok); background: var(--ok); }
  .dot.unreachable { border-color: var(--warn); background: var(--warn); }
  .dot.mismatch, .dot.error { border-color: var(--bad); background: var(--bad); }
  .dot.unauthorized { border-color: var(--muted); }
  .warn { color: var(--warn); }
  .bad { color: var(--bad); }

  /* The list is wider than the sidebar it opens from, so a name, what the ledger is called and its state fit a line. */
  .ledger-selector :global(.listbox) { right: auto; width: 328px; max-width: calc(100vw - 24px); max-height: min(64dvh, 520px); }
  .ledger-selector :global(.option) { padding: 8px; font-family: inherit; }
  .ledger-selector :global(.option.selected) { color: var(--ink); font-weight: 400; }
  .row { display: flex; align-items: center; gap: 10px; width: 100%; min-width: 0; }
  .row > :global(.ic) { flex: none; margin: 0 -3px; color: var(--muted); }
  .row-name { flex: none; max-width: 60%; overflow: hidden; text-overflow: ellipsis; }
  .row-also { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; color: var(--muted); font-size: var(--text-xs); }
  .row-also span + .row-home { margin-left: 8px; }
  .row-state { flex: none; color: var(--muted); font-size: var(--text-xs); }
  .row-picked { flex: none; width: 15px; display: inline-flex; color: var(--accent); }

  /* The collapsed sidebar keeps the way to another ledger: the state alone, and the same list beside it. */
  @media (min-width: 801px) {
    :global(nav.side.rail) .ledger-selector :global(.dropdown .trigger) { min-height: 40px; padding: 0; }
    :global(nav.side.rail) .face { justify-content: center; }
    :global(nav.side.rail) .face > :global(.ic:last-child:not(:first-child)) { display: none; }
    /* Out of sight and still the control's name. */
    :global(nav.side.rail) .face-text { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); }
  }
</style>
