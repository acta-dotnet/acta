<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import { api, type Paged } from '../api.ts';
  import { readAllPages } from '../lib/pagedWalk.ts';
  import { useControlMutation } from '../lib/useControlMutation.ts';
  import { capabilitiesQuery, can, Permission } from '../query.ts';
  import { displayFormatter, plural } from '../format.ts';
  import { outboxControlMessage } from '../lib/controlMessages.ts';
  import ConfirmAction from './ConfirmAction.svelte';
  import DataTable from './DataTable.svelte';
  import RelativeTime from './RelativeTime.svelte';

  // One relay source line from outbox/sources: what the sys.outbox slot's last successful tick left.
  // backlog, quarantineTotal and lastTickAtUtc are null before that first tick, never zero-faked.
  interface OutboxSourceView {
    jobNamespace: string;
    jobRef: string;
    lastTickAtUtc: string | null;
    backlog: number | null;
    quarantineTotal: number | null;
    isLocal: boolean;
  }

  interface OutboxControlResponse {
    action: string;
    pendingSinceUtc: string | null;
  }

  let {
    sources = [],
    onChanged = () => {}
  }: {
    sources?: OutboxSourceView[];
    onChanged?: () => void;
  } = $props();

  const capabilities = createQuery(() => capabilitiesQuery());
  let canControlNow = $derived(can(capabilities.data, Permission.control));
  let canAdminNow = $derived(can(capabilities.data, Permission.admin));
  // Requeue needs control and discard admin; the column shows for either.
  let canActNow = $derived(canControlNow || canAdminNow);

  let message = $state('');
  let messageKind = $state('');
  type Verb = 'requeue' | 'discard';
  // The most rows one command names. A longer quarantine is discarded a part at a time, and requeued whole.
  const NAMED_ROWS = 1000;
  // What a confirmation acts on. refs are the quarantined rows listed as the dialog opened, and the command names
  // those and no other; more says the list went on past them. Null refs are a requeue of whatever is quarantined when
  // the relay applies it: of a source this host runs no relay for, which it cannot list, or of a list too long to name.
  interface Target {
    verb: Verb;
    jobNamespace: string;
    refs: string[] | null;
    more: boolean;
  }
  let confirming = $state<Target | null>(null);
  let listing = $state(false);

  // Requeue/discard park a durable command on the source's relay slot; 202 accepted means "the next
  // relay pass applies it", so success invalidates the overview snapshot rather than expecting the
  // counters to have moved already.
  const mutation = useControlMutation<Target & { reason?: string }, OutboxControlResponse>({
    path: (vars) => `outbox/${vars.jobNamespace}/${vars.verb}`,
    body: (vars) => (vars.refs ? { jobRefs: vars.refs } : {}),
    notFound: () => ({ action: 'not-found', pendingSinceUtc: null }),
    invalidateKeys: () => [['overview']] as const
  });
  let busy = $derived(mutation.isPending);

  // The count on the row is as old as the last relay tick, so the rows are read again here: the dialog states how
  // many it found, and a row quarantined after this read is in no command it sends.
  async function open(verb: Verb, source: OutboxSourceView) {
    if (listing) return;
    message = '';
    if (!source.isLocal) {
      confirming = { verb, jobNamespace: source.jobNamespace, refs: null, more: false };
      return;
    }
    listing = true;
    try {
      const listed = await readAllPages(
        (cursor) => api<Paged<{ jobRef: string }>>(`outbox/${source.jobNamespace}/quarantined`, { pageSize: 100, cursor }),
        NAMED_ROWS
      );
      const more = listed.length > NAMED_ROWS;
      if (listed.length === 0) {
        messageKind = 'ok';
        message = 'No row of ' + source.jobNamespace + ' is quarantined now.';
        onChanged();
      } else {
        const refs = more && verb === 'requeue' ? null : listed.slice(0, NAMED_ROWS).map((row) => row.jobRef);
        confirming = { verb, jobNamespace: source.jobNamespace, refs, more };
      }
    } catch (e) {
      message = (e as Error).message;
      messageKind = 'bad';
    } finally {
      listing = false;
    }
  }

  const rows = (count: number) => plural(count, 'quarantined row');

  async function run(target: Target, reason: string) {
    confirming = null;
    message = '';
    try {
      const result = await mutation.mutateAsync({ ...target, reason });
      // Accepted is the verb's success: parked, applied by the next relay pass. Rejected (a pending
      // command already parked) is a warning carrying its park instant, never a hard error.
      messageKind = result.action === 'accepted' ? 'ok' : 'warn';
      message =
        result.pendingSinceUtc && result.action === 'rejected'
          ? outboxControlMessage(target.verb, result.action) + ' Pending since ' + displayFormatter.timestamp(result.pendingSinceUtc) + '.'
          : outboxControlMessage(target.verb, result.action);
      if (result.action === 'accepted') onChanged();
    } catch (e) {
      message = (e as Error).message;
      messageKind = 'bad';
    }
  }
</script>

<div class="panel">
  <h2>Outbox relays</h2>
  <!-- The shared four-column grid has no width for a fifth column, so with the Actions column the table sizes itself. -->
  <DataTable ledger={!canActNow}>
    <caption class="sr-only">Outbox relay sources</caption>
    <thead>
      <tr>
        <th>Namespace</th>
        <th>Backlog</th>
        <th>Quarantined</th>
        <th>Last tick</th>
        {#if canActNow}<th class="actions-col">Actions</th>{/if}
      </tr>
    </thead>
    <tbody>
      {#each sources as source}
        <tr class:trouble={(source.quarantineTotal ?? 0) > 0}>
          <td>{source.jobNamespace}</td>
          <td>{source.backlog === null ? '-' : displayFormatter.number(source.backlog)}</td>
          <td>{source.quarantineTotal === null ? '-' : displayFormatter.number(source.quarantineTotal)}</td>
          <td class="tick">{#if source.lastTickAtUtc}<RelativeTime value={source.lastTickAtUtc} />{:else}<span class="dim">no successful tick yet</span>{/if}</td>
          {#if canActNow}
            <td class="actions-col">
              <!-- Buttons stay enabled only when there is something quarantined to act on. While the rows are
                   read a button is busy, never disabled, so it keeps the focus it was pressed with. -->
              {#if canControlNow}
                <button aria-busy={listing} disabled={busy || (source.quarantineTotal ?? 0) === 0} onclick={() => open('requeue', source)}>
                  Requeue
                </button>
              {/if}
              {#if canAdminNow && source.isLocal}
                <button
                  class="danger-outline"
                  aria-busy={listing}
                  disabled={busy || (source.quarantineTotal ?? 0) === 0}
                  onclick={() => open('discard', source)}>
                  Discard
                </button>
              {/if}
            </td>
          {/if}
        </tr>
      {/each}
    </tbody>
  </DataTable>
  {#if canAdminNow && sources.some((source) => !source.isLocal)}
    <p class="dim panel-note">Discard is offered on a host that runs the namespace's relay, where the rows it deletes can be listed first.</p>
  {/if}
  {#if message}
    <p class="control-message {messageKind}" role="status">{message}</p>
  {/if}
</div>

{#if confirming}
  {@const target = confirming}
  {@const { jobNamespace, refs, more } = target}
  {#if refs && target.verb === 'discard'}
    <ConfirmAction
      title="Discard quarantined outbox rows?"
      body={`The next relay pass deletes ${more ? 'the first' : 'these'} ${rows(refs.length)} of ${jobNamespace}${more ? ', by job ref,' : ''} from the producer's staging table, payloads included. ${more ? 'More are quarantined: discard again for the rest.' : 'It leaves alone any row quarantined since this list was read.'} The relay job's audit event keeps the count and up to ten of the refs.`}
      confirmLabel={'Discard ' + rows(refs.length)}
      danger={true}
      confirmPhrase={jobNamespace}
      onConfirm={(reason) => run(target, reason)}
      onCancel={() => (confirming = null)} />
  {:else if refs}
    <ConfirmAction
      title="Requeue quarantined outbox rows?"
      body={`The next relay pass returns these ${rows(refs.length)} of ${jobNamespace} to pending with a fresh delivery budget. It leaves alone any row quarantined since this list was read.`}
      confirmLabel={'Requeue ' + rows(refs.length)}
      onConfirm={(reason) => run(target, reason)}
      onCancel={() => (confirming = null)} />
  {:else}
    <ConfirmAction
      title="Requeue every quarantined outbox row?"
      body={`${more ? `More than ${rows(NAMED_ROWS)} of ${jobNamespace} are too many to name in one command.` : `This host runs no relay for ${jobNamespace}, so it cannot list the rows.`} The next relay pass returns every row quarantined at that moment to pending with a fresh delivery budget, which can be more rows than the count shown now.`}
      confirmLabel="Requeue all"
      onConfirm={(reason) => run(target, reason)}
      onCancel={() => (confirming = null)} />
  {/if}
{/if}

<style>
  /* The one column that takes what the others leave, so the Actions column sits at the panel's edge at any width. */
  .tick {
    width: 100%;
  }
  .actions-col {
    text-align: right;
    white-space: nowrap;
  }
  .control-message,
  .panel-note {
    margin: 8px 0 0;
    font-size: var(--text-sm);
  }
</style>
