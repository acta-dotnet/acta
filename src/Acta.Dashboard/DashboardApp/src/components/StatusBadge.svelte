<script lang="ts">
  import { statusClass } from '../format';
  let { status }: { status: string } = $props();
</script>

<span class="badge {statusClass(status)}">{status}</span>
