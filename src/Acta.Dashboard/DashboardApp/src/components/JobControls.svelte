<script module lang="ts">
  import { SvelteSet } from 'svelte/reactivity';
  // A job page renders its controls twice, the primary action beside the state and the rest in the Actions
  // menu; a request in flight from either instance holds every button of that job.
  const inflight = new SvelteSet<string>();
</script>

<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import { useControlMutation } from '../lib/useControlMutation.ts';
  import { capabilitiesQuery, can, ENABLE_CONTROLS_HINT, Permission } from '../query.ts';
  import type { JobControlResponse } from '../api.ts';
  import { jobControlMessage, jobControlSucceeded } from '../lib/controlMessages.ts';
  import { displayFormatter, parseUtcDateTimeInput } from '../format.ts';
  import type { JobExplanation } from '../routes/job-detail/types.ts';
  import { jobControlState } from './jobControlState.ts';
  import ConfirmAction from './ConfirmAction.svelte';
  import Icon from './Icon.svelte';

  let { jobRef, status, version, descendantsMayRemain = false, kind = 'ordinary', priority = null, explanation = null, mode = 'all', onChanged = () => {}, onOutcome }: {
    jobRef: string;
    status: string;
    // The job's version as the page read it with the status, which a restart and the cancel of a Cancelled job's
    // descendants name.
    version: number;
    // Whether the page's read leaves room for a descendant that has not finished.
    descendantsMayRemain?: boolean;
    kind?: string;
    priority?: string | null;
    // The page's explanation, whose failed steps a restart's confirmation names.
    explanation?: JobExplanation | null;
    mode?: 'all' | 'primary' | 'secondary';
    onChanged?: () => void;
    // Hands what a control did to the page, which says it beside the state: there it outlives this control, which the
    // page replaces when the job's state changes, and a closed Actions menu.
    onOutcome: (text: string, kind: string) => void;
  } = $props();

  let confirming = $state<string | null>(null);
  // The version the page showed when a confirmation opened. A restart sent with it answers a conflict when the job's
  // version moved since, so no step it runs again failed after the read the dialog names its steps from. The page reads
  // the job again while the dialog is up, and the cancel of the descendants must not be handed a newer version it read
  // there.
  let versionAtOpen = 0;
  let reschedulingOpen = $state(false);
  let reprioritizingOpen = $state(false);
  let nextRunAtUtcInput = $state('');
  let rescheduleWireToConfirm = $state<string | null>(null);
  let newPriority = $state('normal');

  const capabilities = createQuery(() => capabilitiesQuery());
  let canControlNow = $derived(can(capabilities.data, Permission.control));

  const priorities = ['bulk', 'normal', 'high', 'critical', 'realtime'];

  // The server stays authoritative on legality; this only hides obviously inapplicable buttons.
  let { canPause, canResume, canRestart, canCancel, canCancelDescendants, canReschedule, canReprioritize } = $derived(
    jobControlState(status, descendantsMayRemain)
  );
  let slot = $derived(kind === 'permanent');
  let primaryAction = $derived(canResume ? 'resume' : status === 'failed' ? 'restart' : slot && canReschedule ? 'runNow' : null);
  // A menu with no button to show and no form still open renders no section. Change run time shows whenever
  // a reschedule applies, so it stands for Run now.
  let menuEmpty = $derived(
    mode !== 'primary' && canControlNow && !reschedulingOpen && !reprioritizingOpen &&
      !(canPause || canReschedule || canReprioritize || canCancel || canCancelDescendants ||
        (canResume && (mode === 'all' || primaryAction !== 'resume')) ||
        (canRestart && (mode === 'all' || primaryAction !== 'restart')))
  );

  const text: Record<
    string,
    { title: string; body: string; label: string; danger: boolean; requireReason: boolean; warning: string; showReason?: boolean }
  > = {
    pause: {
      title: 'Pause job?',
      body: 'The job stays persisted but is skipped by claims until resumed.',
      label: 'Pause job',
      danger: false,
      requireReason: false,
      warning: ''
    },
    resume: {
      title: 'Resume job?',
      body: 'The job becomes claimable again.',
      label: 'Resume job',
      danger: false,
      requireReason: false,
      warning: ''
    },
    restart: {
      title: 'Run this job again?',
      body: 'Re-arms the same job id to run again from its persisted input. A job in a lane waits until the job running in its lane finishes. Prior attempts and events stay in the audit timeline.',
      label: 'Run again',
      danger: true,
      requireReason: true,
      warning: 'This job may execute again. External side effects performed by an earlier attempt may be repeated.'
    },
    cancel: {
      title: 'Cancel job?',
      body: 'Marks this job cancelled if the transition is legal and cascades to its non-terminal descendants. Already-finished descendants are unaffected.',
      label: 'Cancel job',
      danger: true,
      requireReason: true,
      warning: ''
    },
    // The endpoint writes nothing for the job, and what a descendant's cancel records is its ancestor's cancel, so a
    // reason typed here would be recorded nowhere.
    'cancel-descendants': {
      title: 'Cancel remaining descendants of job?',
      body: 'This job is cancelled, but a cancel that was cut short can leave some of its descendants running. This cancels every descendant that has not finished. Finished descendants are unaffected.',
      label: 'Cancel remaining descendants',
      danger: true,
      requireReason: false,
      warning: '',
      showReason: false
    },
    reschedule: {
      title: 'Change next execution time?',
      body: 'Moves the next-run instant. A paused job is re-armed ready so the new time actually fires.',
      label: 'Change run time',
      danger: false,
      requireReason: false,
      warning: ''
    },
    runNow: {
      title: 'Run now?',
      body: 'Runs the job at once: a scheduled job with no firing outstanding takes a manual firing and returns to idle when it settles; a waiting job moves its next run to now.',
      label: 'Run now',
      danger: false,
      requireReason: false,
      warning: ''
    },
    reprioritize: {
      title: 'Change job priority?',
      body: 'Changes priority for future claims. An attempt already running is unaffected.',
      label: 'Change priority',
      danger: false,
      requireReason: false,
      warning: ''
    }
  };

  // A recurring job's slot is never re-run directly: a restart or a resume returns it to Idle, where its next due
  // schedule finds it.
  const slotText: Record<string, Partial<(typeof text)[string]>> = {
    restart: {
      body: "Resets this permanent job's failure budget and returns it to Idle; its next due schedule runs it. Run now runs it at once.",
      label: 'Reset permanent job',
      warning: ''
    },
    resume: {
      body: 'Returns this permanent job to Idle for its next due schedule, or, if it was paused mid-firing, lets that firing run.'
    }
  };
  // A failed step is an at-most-once one, which a restart runs again and no retry does. The explanation holds the newest
  // steps alone, so a failed one it left out cannot be named.
  let failedSteps = $derived((explanation?.steps ?? []).filter((step) => step.status === 'failed').map((step) => `"${step.name}"`));
  let restartNotices = $derived([
    failedSteps.length > 0 ? `Failed at-most-once steps will run again: ${failedSteps.join(', ')}. Reconcile each one first.` : '',
    explanation?.stepsHasMore ? `Steps older than the newest ${explanation.steps.length} were not checked: a failed at-most-once step among them will run again.` : ''
  ]);
  let copy = $derived.by(() => {
    if (!confirming) return null;
    const words = { ...text[confirming], ...(slot ? slotText[confirming] : undefined) };
    return confirming === 'restart' ? { ...words, warning: [words.warning, ...restartNotices].filter(Boolean).join(' ') } : words;
  });

  // Echo back both readings so the operator can see the UTC entry is not their local clock -
  // same pattern as ScheduleControls' pause-until preview.
  let parsedReschedule = $derived(parseUtcDateTimeInput(nextRunAtUtcInput));
  let reschedulePreview = $derived(
    parsedReschedule.ok
      ? { wire: parsedReschedule.wire, local: displayFormatter.timestamp(parsedReschedule.wire) }
      : null
  );
  let rescheduleBody = $derived(
    rescheduleWireToConfirm
      ? `Moves the next-run instant to ${displayFormatter.timestamp(rescheduleWireToConfirm)} (UTC ${rescheduleWireToConfirm}). A paused job is re-armed ready so the new time actually fires.`
      : text.reschedule.body
  );
  let reprioritizeBody = $derived(`Changes claim priority to "${newPriority}". ${text.reprioritize.body}`);

  function openReprioritize() {
    newPriority = priority ?? 'normal';
    reprioritizingOpen = true;
  }

  function continueReschedule() {
    if (!parsedReschedule.ok) return;
    rescheduleWireToConfirm = parsedReschedule.wire;
    confirming = 'reschedule';
  }

  function cancelConfirmation() {
    confirming = null;
    rescheduleWireToConfirm = null;
  }

  // Each button renders only under canControlNow and its own can* flag, so the action is legal here.
  function openAction(action: string): void {
    if (action === 'reschedule') reschedulingOpen = true;
    else if (action === 'reprioritize') openReprioritize();
    else {
      versionAtOpen = version;
      confirming = action;
    }
  }

  // Every verb lives at jobs/{jobRef}/{action}, cancel-descendants at the cancel route under the name its outcome is
  // worded by, and returns JobControlResponse; invalidating the
  // single-element 'jobs' key prefix covers both the job-detail query (['jobs','detail',ref]) and
  // every jobs-list query (['jobs', filters]).
  const mutation = useControlMutation<
    { jobRef: string; action: string; reason?: string; extra?: Record<string, unknown> },
    JobControlResponse
  >({
    path: (vars) => `jobs/${vars.jobRef}/${vars.action === 'cancel-descendants' ? 'cancel' : vars.action}`,
    body: (vars) => vars.extra ?? {},
    notFound: () => ({ action: 'not-found', status: null }),
    invalidateKeys: () => [['jobs']] as const
  });
  let busy = $derived(mutation.isPending || inflight.has(jobRef));

  async function run(action: string, reason: string, extra?: Record<string, unknown>) {
    confirming = null;
    rescheduleWireToConfirm = null;
    reschedulingOpen = false;
    reprioritizingOpen = false;
    onOutcome('', '');
    inflight.add(jobRef);
    try {
      const result = await mutation.mutateAsync({ jobRef, action, reason, extra });
      onOutcome(jobControlMessage(action, result.action), jobControlSucceeded(action, result.action) ? 'ok' : 'warn');
      onChanged();
    } catch (e) {
      onOutcome((e as Error).message, 'bad');
    } finally {
      inflight.delete(jobRef);
    }
  }

  function confirmAction(reason: string) {
    const action = confirming;
    if (!action) return;

    if (action === 'reschedule') {
      const nextRunAtUtc = rescheduleWireToConfirm;
      if (!nextRunAtUtc) {
        cancelConfirmation();
        return;
      }
      void run(action, reason, { nextRunAtUtc });
      return;
    }

    // Sent with the version the confirmation opened on. A cancel with no version would cancel a job that was restarted
    // since the page read it as Cancelled; with the version it answers a conflict, as a restart does.
    if (action === 'cancel-descendants' || action === 'restart') {
      void run(action, reason, { expectedVersion: versionAtOpen });
      return;
    }

    // Run now is a reschedule with no instant: the server takes its own clock.
    if (action === 'runNow') {
      void run('reschedule', reason, {});
      return;
    }

    void run(action, reason, action === 'reprioritize' ? { priority: newPriority } : undefined);
  }
</script>

{#if !menuEmpty}
<section class="detail-panel">
  {#if mode !== 'primary'}<h2>Job actions</h2>{/if}
  <div class="control-row">
    {#if mode === 'primary'}
      {#if canControlNow && primaryAction}
        <button class="primary" disabled={busy} onclick={() => openAction(primaryAction!)}><Icon name={primaryAction === 'restart' ? 'reload' : 'play'} />{primaryAction === 'resume' ? 'Resume' : primaryAction === 'runNow' ? 'Run now' : slot ? 'Reset' : 'Run again'}</button>
      {/if}
    {:else if canControlNow}
      {#if canPause}<button disabled={busy} onclick={() => openAction('pause')}><Icon name="pause" />Pause</button>{/if}
      {#if canResume && (mode === 'all' || primaryAction !== 'resume')}<button disabled={busy} onclick={() => openAction('resume')}><Icon name="play" />Resume</button>{/if}
      {#if canRestart && (mode === 'all' || primaryAction !== 'restart')}<button disabled={busy} onclick={() => openAction('restart')}><Icon name="reload" />{slot ? 'Reset' : 'Run again'}</button>{/if}
      {#if canReschedule && (mode === 'all' || primaryAction !== 'runNow')}<button disabled={busy} onclick={() => openAction('runNow')}><Icon name="lightning-bolt" />Run now</button>{/if}
      {#if canReschedule}<button disabled={busy} onclick={() => openAction('reschedule')}><Icon name="clock" />Change run time</button>{/if}
      {#if canReprioritize}<button disabled={busy} onclick={() => openAction('reprioritize')}><Icon name="chevron-right" />Change priority</button>{/if}
      {#if canCancel || canCancelDescendants}
        <div class="detail-danger-actions">
          {#if canCancel}
            <button class="danger-outline" disabled={busy} onclick={() => openAction('cancel')}><Icon name="x" />Cancel job</button>
          {:else}
            <button class="danger-outline" disabled={busy} onclick={() => openAction('cancel-descendants')}><Icon name="x" />Cancel remaining descendants</button>
          {/if}
        </div>
      {/if}
    {:else if capabilities.data?.controlsEnabled === true}
      <span class="dim">No action on this job is open to your sign-in.</span>
    {:else}
      <span class="dim">Job controls are disabled on this host. {ENABLE_CONTROLS_HINT}</span>
    {/if}
  </div>

  {#if reschedulingOpen}
    <div class="until">
      <label class="until-field">
        <span class="until-text">Next run at</span>
        <input
          type="text"
          bind:value={nextRunAtUtcInput}
          inputmode="numeric"
          autocomplete="off"
          placeholder="YYYY-MM-DD HH:mm[:ss]"
          aria-label="Next run at (UTC, YYYY-MM-DD HH:mm with optional seconds)"
          aria-invalid={nextRunAtUtcInput !== '' && !parsedReschedule.ok} />
        <span class="until-zone">UTC</span>
      </label>
      <button disabled={!parsedReschedule.ok} onclick={continueReschedule}>Continue</button>
      <button onclick={() => { reschedulingOpen = false; nextRunAtUtcInput = ''; rescheduleWireToConfirm = null; }}>Cancel</button>
    </div>
    {#if nextRunAtUtcInput && !parsedReschedule.ok}
      <div class="field-error" role="alert">{parsedReschedule.error}</div>
    {/if}
    {#if reschedulePreview}
      <div class="until-preview dim">
        Wire instant <span class="mono">{reschedulePreview.wire}</span> · in your local time {reschedulePreview.local}
      </div>
    {/if}
  {/if}

  {#if reprioritizingOpen}
    <div class="until">
      <label class="until-field">
        <span class="until-text">New priority</span>
        <select bind:value={newPriority}>
          {#each priorities as p}<option value={p}>{p}</option>{/each}
        </select>
      </label>
      <button onclick={() => (confirming = 'reprioritize')}>Continue</button>
      <button onclick={() => (reprioritizingOpen = false)}>Cancel</button>
    </div>
  {/if}
</section>
{/if}

{#if copy}
  <ConfirmAction
    title={copy.title.replace('job?', 'job ' + jobRef + '?')}
    body={confirming === 'reschedule' ? rescheduleBody : confirming === 'reprioritize' ? reprioritizeBody : copy.body}
    confirmLabel={copy.label}
    danger={copy.danger}
    requireReason={copy.requireReason}
    showReason={copy.showReason}
    warning={copy.warning}
    onConfirm={confirmAction}
    onCancel={cancelConfirmation} />
{/if}

<style>
  .until {
    display: flex;
    gap: 8px;
    align-items: center;
    flex-wrap: wrap;
    margin-top: 12px;
  }
  .until-field {
    display: inline-flex;
    align-items: center;
    gap: 8px;
    color: var(--muted);
  }
  .until-field input,
  .until-field select {
    padding: 5px 8px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background-color: var(--panel);
    color: var(--ink);
    font: inherit;
  }
  .until-field select { padding-right: 28px; }
  .until-field input:hover,
  .until-field select:hover { border-color: var(--accent); }
  .until-field input:focus-visible,
  .until-field select:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
  .until-zone {
    font-size: var(--text-sm);
    color: var(--muted);
    letter-spacing: 0.04em;
  }
  .until-preview {
    font-size: var(--text-sm);
    margin-top: 6px;
  }
  .field-error {
    color: var(--bad);
    font-size: var(--text-sm);
    margin-top: 6px;
  }
</style>
