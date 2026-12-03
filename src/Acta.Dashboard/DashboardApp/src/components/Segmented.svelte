<script lang="ts">
  // A choice among a few values: native radios drawn as one joined control and named by its label. The chosen one
  // carries weight, a tint and an underline, so the choice never rests on colour alone. None is chosen while the
  // value is none of them. On a narrow screen the control breaks into rows of equal segments.
  let {
    label,
    options,
    value,
    onChange
  }: {
    label: string;
    options: readonly { value: string; label: string }[];
    value: string;
    onChange: (value: string) => void;
  } = $props();

  const name = $props.id();
</script>

<div class="segmented" role="radiogroup" aria-label={label}>
  {#each options as option (option.value)}
    <label>
      <input type="radio" {name} value={option.value} checked={option.value === value} onchange={() => onChange(option.value)} />
      <span>{option.label}</span>
    </label>
  {/each}
</div>

<style>
  .segmented {
    display: inline-flex;
    flex-wrap: wrap;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--panel);
    overflow: hidden;
  }
  /* Each segment rules its right and bottom edge, and the control's own border clips the outermost of them. */
  label {
    position: relative;
    flex: 1 0 auto;
    margin: 0 -1px -1px 0;
    border: solid var(--line-subtle);
    border-width: 0 1px 1px 0;
  }
  input { position: absolute; inset: 0; width: 100%; height: 100%; margin: 0; opacity: 0; cursor: pointer; }
  span { display: block; padding: 5px 12px; color: var(--muted); font-size: var(--text-sm); text-align: center; white-space: nowrap; }
  input:hover + span { color: var(--ink); }
  input:checked + span { background: var(--accent-soft); color: var(--ink); font-weight: 500; box-shadow: inset 0 -2px 0 var(--accent); }
  /* A ring outside a segment would lie over its neighbour. */
  input:focus-visible + span { outline: 2px solid var(--accent); outline-offset: -2px; }
  @media (max-width: 800px) {
    .segmented { display: grid; grid-template-columns: repeat(auto-fit, minmax(7.4em, 1fr)); width: 100%; }
  }
</style>
