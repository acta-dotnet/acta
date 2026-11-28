<script lang="ts">
  import RelativeTime from '../../components/RelativeTime.svelte';
  import JobRef from '../../components/JobRef.svelte';
  import type { JobExplanation } from './types.ts';
  import { routes } from '../../routes.ts';
  import { activeWaitLabel } from './jobDetailState.ts';

  let {
    jobNamespace = null,
    explanation = null
  }: {
    jobNamespace?: string | null;
    explanation?: JobExplanation | null;
  } = $props();
</script>

{#if explanation}
  <section class="panel explain" id="job-explain" aria-labelledby="job-diagnosis-heading">
    <h2 id="job-diagnosis-heading">Evidence</h2>

    <dl class="kv">
      {#if explanation.activeWait}
        {@const wait = activeWaitLabel(explanation.activeWait.kind, explanation.activeWait.name, explanation.activeWait.childJobRef)}
        <dt>Waiting on</dt>
        <dd id="job-wait-evidence">{wait.kind} <span class="mono">{wait.name}</span>{#if explanation.activeWait.dueAtUtc}{' '}<span class="dim">· due <RelativeTime value={explanation.activeWait.dueAtUtc} /></span>{/if}</dd>
      {/if}
      {#if explanation.lease}
        <dt>Worker</dt>
        <dd id="job-worker-evidence">{#if explanation.lease.workerRef}<JobRef value={explanation.lease.workerRef} href={routes.worker(explanation.lease.workerRef, { namespace: jobNamespace })} />{#if explanation.lease.workerVersion}{' '}<span class="dim">· version {explanation.lease.workerVersion}</span>{/if}{:else}<span class="dim">worker is no longer registered</span>{/if}{#if explanation.lease.expired}{' '}<span class="dim">· lease expired <RelativeTime value={explanation.lease.expiresAtUtc} /></span>{/if}{#if explanation.lease.workerLastSeenAtUtc}{' '}<span class="dim">· last heartbeat <RelativeTime value={explanation.lease.workerLastSeenAtUtc} /></span>{/if}
          {#if explanation.lease.expired}<div class="dim">{explanation.lease.recoveryExpectation}</div>{/if}</dd>
      {:else if explanation.lastExecutedBy}
        <!-- The explanation words it as the worker's ref, then "(version x)" when one is recorded. -->
        {@const [workerRef, version] = explanation.lastExecutedBy.split(/ \(version (.*)\)$/)}
        <dt>Worker</dt><dd class="dim">last executed on <JobRef value={workerRef} href={routes.worker(workerRef, { namespace: jobNamespace })} />{#if version}{' '}· version {version}{/if}</dd>
      {/if}
      {#if explanation.steps.length > 0}
        <dt>Steps</dt>
        <dd id="job-step-evidence">{#each explanation.steps as step}<div><span class="mono">{step.name}</span>: {step.explanation}</div>{/each}{#if explanation.stepsHasMore}<div class="dim">Older steps not shown.</div>{/if}</dd>
      {/if}
      {#if explanation.reason}
        <dt>Reason</dt><dd id="job-reason-evidence" class="dim">{explanation.reason}</dd>
      {/if}
    </dl>
  </section>
{/if}
