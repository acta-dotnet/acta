<script lang="ts">
  import { downloadPayload } from '../../api.ts';

  // A stored payload saved as a file. It reads as the link it replaced, and is a button because the body is fetched:
  // a link the browser follows itself can name no ledger.
  let { path, fileName, label }: { path: string; fileName: string; label: string } = $props();

  let saving = $state(false);
  let failed = $state<string | null>(null);

  async function save() {
    if (saving) return;
    saving = true;
    failed = null;
    try {
      await downloadPayload(path, fileName);
    } catch (error) {
      failed = error instanceof Error ? error.message : String(error);
    } finally {
      saving = false;
    }
  }
</script>

<!-- Busy, not disabled, while it reads: a disabled button would drop the keyboard focus it was pressed with. -->
<button class="payload-download" aria-busy={saving} aria-label={'Download ' + label} data-download={fileName} onclick={save}>Download</button>
{#if failed}<span class="payload-download-failed" role="alert">{failed}</span>{/if}

<style>
  .payload-download {
    padding: 0;
    border: 0;
    border-radius: 2px;
    background: none;
    color: var(--accent);
    font: inherit;
    cursor: pointer;
  }
  .payload-download:hover { background: none; text-decoration: underline; }
  .payload-download[aria-busy='true'] { cursor: progress; opacity: 0.6; }
  :global(.dim) > .payload-download { text-decoration: underline; }
  .payload-download-failed { margin-left: 8px; color: var(--bad); }
</style>
