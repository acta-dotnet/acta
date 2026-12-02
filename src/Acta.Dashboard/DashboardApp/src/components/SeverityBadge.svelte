<script lang="ts">
  import { statusClass } from '../format';
  let { severity }: { severity: string } = $props();
</script>

<span class="badge {statusClass(severity)}">{severity}</span>
