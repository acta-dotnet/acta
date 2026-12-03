<script lang="ts">
  import { tick } from 'svelte';
  import {
    ACCENTS,
    TABLE_DENSITIES,
    TEXT_SIZES,
    TIMESTAMPS,
    appearance,
    resetAppearance,
    resolveTheme,
    setAccent,
    setMatchOs,
    setTableDensity,
    setTextSize,
    setTheme,
    setTimestamps,
  } from '../theme/appearance';
  import { accentSwatch } from '../theme/accents';
  import { THEMES } from '../theme/themes';

  let open = $state(false);
  let rootElement: HTMLElement | null = $state(null);
  let triggerElement: HTMLButtonElement | null = $state(null);
  let themeInputs: HTMLInputElement[] = $state([]);

  let selectedAccent = $derived(ACCENTS.find((accent) => accent.id === $appearance.accent));
  // The theme on screen: the stored one, or the one the OS setting picks while Match OS is on.
  let activeTheme = $derived(resolveTheme($appearance.theme));

  async function toggle(): Promise<void> {
    open = !open;
    if (open) {
      await tick();
      themeInputs[THEMES.findIndex((theme) => theme.id === activeTheme)]?.focus();
    }
  }

  function close(options: { restoreFocus: boolean }): void {
    if (!open) return;
    open = false;
    if (options.restoreFocus) {
      triggerElement?.focus();
    }
  }

  function handleWindowPointerDown(event: PointerEvent): void {
    if (
      open
      && rootElement
      && event.target instanceof Node
      && !rootElement.contains(event.target)
    ) {
      close({ restoreFocus: false });
    }
  }

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (event.key === 'Escape' && open) {
      event.preventDefault();
      close({ restoreFocus: true });
    }
  }
</script>

<svelte:window
  onpointerdown={handleWindowPointerDown}
  onkeydown={handleWindowKeyDown}
/>

<div class="appearance-menu" bind:this={rootElement}>
  <button
    type="button"
    class="trigger"
    bind:this={triggerElement}
    aria-label="Appearance"
    aria-haspopup="dialog"
    aria-controls="appearance-popover"
    aria-expanded={open}
    onclick={toggle}
  >
    <!-- The accent dot stands in the icon column of the nav rows above, so "Appearance" starts where their labels do. -->
    <span
      class="trigger-dot"
      style:background={selectedAccent ? accentSwatch(selectedAccent.id, activeTheme) : undefined}
      aria-hidden="true"
    ></span>
    <span class="trigger-copy">Appearance</span>
  </button>

  {#if open}
    <div
      id="appearance-popover"
      class="popover"
      role="dialog"
      aria-modal="false"
      aria-labelledby="appearance-title"
    >
      <div class="head">
        <span class="title" id="appearance-title">Appearance</span>
        <label class="match-os">
          Match OS
          <input
            type="checkbox"
            role="switch"
            checked={$appearance.theme === 'system'}
            onchange={(event) => setMatchOs(event.currentTarget.checked)}
          />
        </label>
      </div>

      <div class="group" role="radiogroup" aria-labelledby="appearance-theme">
        <div class="group-head">
          <span id="appearance-theme">Theme</span>
          <span class="current" aria-hidden="true">{THEMES.find((theme) => theme.id === activeTheme)?.label}</span>
        </div>
        <div class="theme-grid">
          {#each THEMES as theme, index}
            <label class="theme-card" class:selected={activeTheme === theme.id}>
              <!-- A click, not a change: choosing the theme Match OS already shows changes no radio, and still has
                   to make that theme the stored one. Space on a checked radio sends no click, so the key is read too,
                   on its release, where a radio acts. -->
              <input
                bind:this={themeInputs[index]}
                type="radio"
                name="appearance-theme"
                value={theme.id}
                checked={activeTheme === theme.id}
                onclick={() => setTheme(theme.id)}
                onkeyup={(event) => { if (event.key === ' ') setTheme(theme.id); }}
              />
              <!-- The theme's own shell in small: its rail and its sheet, with the chosen accent as it reads there. -->
              <span
                class="theme-preview"
                style:--preview-sheet={theme.preview.background}
                style:--preview-rail={theme.preview.sidebar}
                style:--preview-bar={theme.preview.border}
                style:--preview-accent={accentSwatch($appearance.accent, theme.id)}
                aria-hidden="true"
              >
                <span class="preview-rail"><span></span><span></span><span></span></span>
                <span class="preview-sheet"><span></span><span></span><span></span></span>
              </span>
              <span class="theme-meta">
                <span class="theme-label">{theme.label}</span>
                <span class="theme-description">{theme.description}</span>
              </span>
            </label>
          {/each}
        </div>
      </div>

      <div class="group" role="radiogroup" aria-labelledby="appearance-accent">
        <div class="group-head">
          <span id="appearance-accent">Accent</span>
          <span class="current" aria-hidden="true">{selectedAccent?.label}</span>
        </div>
        <div class="swatch-row">
          {#each ACCENTS as accent}
            <label
              class="swatch"
              class:selected={$appearance.accent === accent.id}
              title={accent.label}
              style:background={accentSwatch(accent.id, activeTheme)}
            >
              <input
                type="radio"
                name="appearance-accent"
                value={accent.id}
                checked={$appearance.accent === accent.id}
                onchange={() => setAccent(accent.id)}
              />
              <span class="sr-only">{accent.label}</span>
            </label>
          {/each}
        </div>
      </div>

      <div class="group" role="radiogroup" aria-labelledby="appearance-text-size">
        <div class="group-head"><span id="appearance-text-size">Text size</span></div>
        <div class="segments">
          {#each TEXT_SIZES as size}
            <label class:selected={$appearance.textSize === size.id}>
              <input
                type="radio"
                name="appearance-text-size"
                value={size.id}
                checked={$appearance.textSize === size.id}
                onchange={() => setTextSize(size.id)}
              />
              {size.label}
            </label>
          {/each}
        </div>
      </div>

      <div class="group" role="radiogroup" aria-labelledby="appearance-table-density">
        <div class="group-head"><span id="appearance-table-density">Table density</span></div>
        <div class="segments">
          {#each TABLE_DENSITIES as density}
            <label class:selected={$appearance.tableDensity === density.id}>
              <input
                type="radio"
                name="appearance-table-density"
                value={density.id}
                checked={$appearance.tableDensity === density.id}
                onchange={() => setTableDensity(density.id)}
              />
              {density.label}
            </label>
          {/each}
        </div>
      </div>

      <div class="group" role="radiogroup" aria-labelledby="appearance-timestamps">
        <div class="group-head"><span id="appearance-timestamps">Timestamps</span></div>
        <div class="segments">
          {#each TIMESTAMPS as choice}
            <label class:selected={$appearance.timestamps === choice.id}>
              <input
                type="radio"
                name="appearance-timestamps"
                value={choice.id}
                checked={$appearance.timestamps === choice.id}
                onchange={() => setTimestamps(choice.id)}
              />
              {choice.label}
            </label>
          {/each}
        </div>
      </div>

      <button type="button" class="restore" onclick={resetAppearance}>Restore defaults</button>
    </div>
  {/if}
</div>

<style>
  .appearance-menu { position: relative; flex: 1; min-width: 0; }
  /* A nav row in everything but its target: the same height, inset and hover. */
  .trigger {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    min-height: 33px;
    padding: 0 10px;
    border: 0;
    background: none;
    color: var(--muted);
    font-size: var(--text-sm);
    text-align: left;
  }
  .trigger:hover:not(:disabled) { background: var(--panel-hover); color: var(--ink); }
  /* Paper draws a button as ink on the sheet; this row keeps the fill the navigation rows show. */
  :global(:root[data-theme='paper']) .appearance-menu .trigger:hover:not(:disabled) { background-color: var(--panel-hover); }
  .trigger-dot {
    width: 10px;
    height: 10px;
    margin: 0 2.5px;
    border-radius: 50%;
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--line) 70%, transparent);
    flex: none;
  }
  @media (min-width: 801px) {
    :global(nav.side.rail) .trigger { justify-content: center; padding: 0; }
    :global(nav.side.rail) .trigger-copy { display: none; }
  }

  .popover {
    position: absolute;
    left: 0;
    bottom: calc(100% + 8px);
    z-index: 20;
    width: 372px;
    max-width: calc(100vw - 28px);
    max-height: calc(100dvh - 96px);
    overflow-y: auto;
    overscroll-behavior: contain;
    padding: 16px;
    display: flex;
    flex-direction: column;
    gap: 14px;
    background: var(--panel);
    border: 1px solid var(--line);
    border-radius: var(--radius-panel);
    box-shadow: 0 8px 30px var(--shadow);
  }
  .head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding-bottom: 10px;
    border-bottom: 1px solid var(--line-subtle);
  }
  .title { color: var(--ink); font-size: var(--text-sm); font-weight: 500; }

  label { cursor: pointer; }
  label:has(input:focus-visible) { outline: 2px solid var(--accent); outline-offset: 2px; }
  input[type='radio'] {
    position: absolute;
    width: 1px;
    height: 1px;
    margin: -1px;
    opacity: 0;
  }

  /* The whole label is the target, so the track itself can stay slim. */
  .match-os {
    display: inline-flex;
    align-items: center;
    gap: 8px;
    min-height: 24px;
    color: var(--muted);
    font-size: var(--text-xs);
    border-radius: 99px;
  }
  .match-os input {
    appearance: none;
    position: relative;
    width: 32px;
    height: 18px;
    margin: 0;
    border-radius: 99px;
    background: color-mix(in srgb, var(--muted) 70%, var(--panel));
    cursor: pointer;
    transition: background-color 140ms ease;
  }
  .match-os input::after {
    content: '';
    position: absolute;
    top: 2px;
    left: 2px;
    width: 14px;
    height: 14px;
    border-radius: 50%;
    background: var(--panel);
    transition: transform 140ms ease;
  }
  .match-os input:checked { background: var(--accent); }
  .match-os input:checked::after { transform: translateX(14px); }
  /* The label draws the ring. */
  .match-os input:focus-visible { outline: none; }

  .group { min-width: 0; display: flex; flex-direction: column; gap: 7px; }
  /* What the group sets, and at the other end of the line what is chosen. */
  .group-head { display: flex; justify-content: space-between; color: var(--muted); font-size: var(--text-xs); }
  .current { color: var(--ink); font-weight: 500; }

  .theme-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
  .theme-card {
    min-width: 0;
    padding: 7px;
    display: flex;
    flex-direction: column;
    gap: 6px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--panel-subtle);
  }
  .theme-card:hover { border-color: var(--line-strong); }
  .theme-card.selected { border-color: var(--accent); box-shadow: 0 0 0 1px var(--accent); }
  .theme-preview {
    height: 40px;
    display: grid;
    grid-template-columns: 28% 1fr;
    /* One hairline that shows on every theme's sheet, the lightest and the darkest alike. */
    border: 1px solid rgba(128, 128, 128, 0.22);
    border-radius: 5px;
    background: var(--preview-sheet);
    overflow: hidden;
  }
  .preview-rail, .preview-sheet { display: flex; flex-direction: column; }
  .preview-rail { gap: 3px; padding: 5px; background: var(--preview-rail); }
  .preview-rail span { width: 14px; height: 3px; border-radius: 2px; background: var(--preview-bar); }
  .preview-rail span:first-child { width: 10px; background: var(--preview-accent); }
  .preview-rail span:last-child { width: 12px; }
  .preview-sheet { gap: 4px; padding: 5px 6px; }
  .preview-sheet span { width: 65%; height: 4px; border-radius: 2px; background: var(--preview-bar); }
  .preview-sheet span:nth-child(2) { width: 100%; height: 6px; opacity: 0.7; }
  .preview-sheet span:last-child { width: 38%; background: var(--preview-accent); }
  .theme-meta { display: flex; align-items: baseline; justify-content: space-between; gap: 6px; }
  .theme-label { color: var(--ink); font-size: var(--text-xs); font-weight: 500; }
  .theme-description { color: var(--muted); font-size: var(--text-2xs); white-space: nowrap; }

  .swatch-row { display: flex; align-items: center; gap: 10px; }
  .swatch {
    width: 24px;
    height: 24px;
    border-radius: 50%;
    /* An edge against the popover, which a dark swatch on a dark theme would otherwise lack. */
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--ink) 22%, transparent);
  }
  .swatch.selected { box-shadow: 0 0 0 2px var(--panel), 0 0 0 3.5px var(--ink); }

  .segments {
    display: grid;
    grid-auto-flow: column;
    grid-auto-columns: 1fr;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--panel-subtle);
  }
  .segments label {
    min-height: 28px;
    display: flex;
    align-items: center;
    justify-content: center;
    color: var(--muted);
    font-size: var(--text-xs);
  }
  .segments label + label { border-left: 1px solid var(--line-subtle); }
  .segments label:hover { color: var(--ink); }
  .segments label.selected {
    background: var(--accent-soft);
    color: var(--ink);
    font-weight: 500;
    box-shadow: inset 0 -2px 0 var(--accent);
  }
  /* The end segments take the row's inner corners, so their fill and their ring follow its curve. */
  .segments label:first-child { border-radius: calc(var(--radius-control) - 1px) 0 0 calc(var(--radius-control) - 1px); }
  .segments label:last-child { border-radius: 0 calc(var(--radius-control) - 1px) calc(var(--radius-control) - 1px) 0; }
  /* A ring outside a segment would lie over its neighbour. */
  .segments label:has(input:focus-visible) { outline-offset: -2px; }

  .restore { width: 100%; }

  @media (max-width: 800px) {
    .popover {
      position: fixed;
      left: 14px;
      right: 14px;
      bottom: 14px;
      width: auto;
      max-width: none;
      max-height: calc(100dvh - 83px);
    }
  }
</style>
