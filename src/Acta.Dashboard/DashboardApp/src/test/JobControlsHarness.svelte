<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import JobControls from '../components/JobControls.svelte';
  import type { JobExplanation } from '../routes/job-detail/types.ts';

  let { status, version, descendantsMayRemain = false, kind = 'ordinary', explanation = null, onChanged = () => {} }: {
    status: string;
    version: number;
    descendantsMayRemain?: boolean;
    kind?: string;
    explanation?: JobExplanation | null;
    onChanged?: () => void;
  } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // Said as the job page says it.
  let outcome = $state({ text: '', kind: '' });
</script>

<QueryClientProvider {client}>
  {#snippet children()}
    {#if outcome.text}<div class="control-message {outcome.kind}" role="status">{outcome.text}</div>{/if}
    <JobControls jobRef="job_test" {status} {version} {descendantsMayRemain} {kind} {explanation} {onChanged} onOutcome={(text, kind) => (outcome = { text, kind })} />
  {/snippet}
</QueryClientProvider>
