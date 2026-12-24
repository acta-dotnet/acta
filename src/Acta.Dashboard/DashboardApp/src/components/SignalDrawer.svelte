<script lang="ts">
  import { tick } from 'svelte';
  import { createQuery } from '@tanstack/svelte-query';
  import { focusState } from '../lib/focusState.ts';
  import { useControlMutation } from '../lib/useControlMutation.ts';
  import { capabilitiesQuery, can, ENABLE_CONTROLS_HINT, Permission } from '../query.ts';
  import type { JobControlResponse } from '../api.ts';
  import { jobControlMessage } from '../lib/controlMessages.ts';
  import { RawJson } from '../lib/rawJson.ts';
  import { validateSignalName, validateSignalPayload } from './signalDrawerState.ts';

  let {
    jobRef,
    suggestedName = '',
    inline = false,
    onSent = () => {},
    onOutcome
  }: {
    jobRef: string;
    suggestedName?: string;
    inline?: boolean;
    onSent?: () => void;
    // The page says an outcome beside the state: the Actions menu may be closed by then, and the page replaces the
    // sender beside the state when the job leaves its wait.
    onOutcome: (text: string, kind: string) => void;
  } = $props();

  let open = $state(false);
  let name = $state('');
  let payloadText = $state('');

  const capabilities = createQuery(() => capabilitiesQuery());
  let canControlNow = $derived(can(capabilities.data, Permission.control));

  let nameError = $derived(name ? validateSignalName(name) : null);
  let payloadResult = $derived(validateSignalPayload(payloadText));
  let canSend = $derived(name.trim() !== '' && !nameError && payloadResult.ok);

  // Same shape as every other job verb (jobs/{jobRef}/{verb} -> JobControlResponse), but the body
  // is the caller's own JSON payload verbatim - not a reason-merged object - so this uses rawBody
  // rather than body: an empty payloadText resolves to `undefined`, which controlRequest sends as a
  // request with zero body bytes (presence-only signal); any JSON text goes through verbatim.
  const mutation = useControlMutation<{ jobRef: string; name: string; payload: string | undefined }, JobControlResponse>({
    path: (vars) => `jobs/${vars.jobRef}/signals/${vars.name}`,
    rawBody: (vars) => (vars.payload === undefined ? undefined : new RawJson(vars.payload)),
    notFound: () => ({ action: 'not-found', status: null }),
    invalidateKeys: () => [['jobs']] as const
  });
  let busy = $derived(mutation.isPending);

  // The form stands in its opener's place, so whichever of the two leaves the page would drop keyboard focus on the
  // page body: each swap hands the focus on.
  let opener: HTMLButtonElement | undefined = $state();
  let nameField: HTMLInputElement | undefined = $state();

  function openForm() {
    if (busy) {
      return;
    }
    name = suggestedName;
    payloadText = '';
    onOutcome('', '');
    open = true;
    void tick().then(() => nameField?.focus());
  }

  function cancel() {
    open = false;
    onOutcome('', '');
    void tick().then(() => opener?.focus());
  }

  async function send() {
    if (!canSend) {
      return;
    }
    const vars = { jobRef, name: name.trim(), payload: payloadResult.json };
    open = false;
    onOutcome('', '');
    // Beside the state the page replaces the sender once the signal ends the job's wait, so focus goes to the state,
    // which says what the signal did. In the Actions menu the opener stays and takes it back.
    void tick().then(() => {
      if (!inline || !focusState()) {
        opener?.focus();
      }
    });
    try {
      const result = await mutation.mutateAsync(vars);
      onOutcome(jobControlMessage('signal', result.action, result.reason), result.action === 'applied' ? 'ok' : 'warn');
      onSent();
    } catch (e) {
      onOutcome((e as Error).message, 'bad');
    }
  }
</script>

<section class="detail-panel">
  {#if !inline}<h2>Signals</h2>{/if}
  {#if !open}
    <div class="control-row">
      {#if canControlNow}
        <!-- Busy, never disabled: a disabled button cannot hold the focus a send gives back to it. -->
        <button bind:this={opener} class:primary={inline} aria-busy={busy} onclick={() => openForm()}>Raise signal</button>
      {:else if capabilities.data?.controlsEnabled === true}
        <span class="dim">Raising a signal needs the acta.control permission.</span>
      {:else}
        <span class="dim">Signal controls are disabled on this host. {ENABLE_CONTROLS_HINT}</span>
      {/if}
    </div>
  {:else}
    <label class="detail-field">
      <span>Signal name</span>
      <input bind:this={nameField} bind:value={name} placeholder="e.g. payment-received" aria-invalid={!!nameError} />
    </label>
    {#if nameError}<div class="field-error">{nameError}</div>{/if}

    <label class="detail-field">
      <span>JSON payload <span class="field-hint">optional: leave empty for a presence-only signal</span></span>
      <textarea class="mono" rows="5" bind:value={payloadText} placeholder={'{ "key": "value" }'}></textarea>
    </label>
    {#if !payloadResult.ok}<div class="field-error">{payloadResult.error}</div>{/if}

    <div class="detail-form-actions">
      <button class="primary" disabled={busy || !canSend || !canControlNow} onclick={send}>Send signal</button>
      <button onclick={cancel}>Cancel</button>
    </div>
  {/if}
</section>

<style>
  .control-row button[aria-busy='true'] { cursor: progress; opacity: 0.6; }
  .field-error {
    color: var(--bad);
    font-size: var(--text-sm);
    margin: 6px 0 0;
  }
  /* Normal-weight, muted sub-label inline in the field's bold label row. */
  .field-hint { font-weight: 400; color: var(--muted); }
  /* .detail-field's `font: inherit` on inputs would otherwise drop the mono family for the JSON body. */
  .detail-field textarea.mono { font-family: var(--mono); }
</style>
