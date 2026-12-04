<script lang="ts">
  import { tick } from 'svelte';
  import Icon from './Icon.svelte';
  import {
    TABLE_DENSITIES,
    TEXT_SIZES,
    TIMESTAMPS,
    accentIndex,
    activeTheme,
    appearance,
    removeCustomTheme,
    resetAppearance,
    saveCustomTheme,
    setAccent,
    setTableDensity,
    setTextSize,
    setTheme,
    setTimestamps,
  } from '../theme/appearance';
  import { compareThemeNames, draftTheme, exportTheme, importTheme } from '../theme/custom';
  import { BUILTIN_THEMES, SCHEME_DEFAULTS, type Theme } from '../theme/themes';

  let open = $state(false);
  let rootElement: HTMLElement | null = $state(null);
  let triggerElement: HTMLButtonElement | null = $state(null);
  let listElement: HTMLElement | null = $state(null);
  let textElement: HTMLTextAreaElement | null = $state(null);
  let fileElement: HTMLInputElement | null = $state(null);
  /** A theme being written as JSON, in the list's place and at the list's height, so nothing under it moves. */
  let editor: { editingId?: string; json: string; height: number; error?: string } | null = $state(null);
  let copied = $state(false);

  let theme = $derived(activeTheme($appearance));
  let accent = $derived(theme.accents[accentIndex($appearance, theme)]);
  // Dark themes, then light ones. In each group the built-in themes stand in their own order, the custom ones by name.
  let groups = $derived(
    (['dark', 'light'] as const).map((scheme): Theme[] => [
      ...BUILTIN_THEMES.filter((item) => item.scheme === scheme),
      ...$appearance.customThemes.filter((item) => item.scheme === scheme).sort(compareThemeNames),
    ]),
  );

  /** A theme's shell in small: its rail, its sheet in its own ink and face, and the accent chosen for it. */
  function tile(item: Theme): Record<string, string> {
    const ink = item.ink ?? SCHEME_DEFAULTS[item.scheme].ink;
    return {
      sheet: item.scheme === 'light' ? item.base : (item.surface ?? item.base),
      ink,
      rail: item.sidebar
        ?? (item.scheme === 'light' ? `color-mix(in oklab, ${ink} 6%, ${item.base})` : `color-mix(in oklab, black 28%, ${item.base})`),
      accent: item.accents[accentIndex($appearance, item)].color,
      font: item.font === 'serif' ? 'var(--font-serif)' : 'var(--font-sans)',
    };
  }

  /** Puts the keyboard on the theme on screen, and that theme in view where the list has scrolled past it. */
  async function focusTheme(): Promise<void> {
    await tick();
    const chosen = listElement?.querySelector<HTMLInputElement>('input:checked');
    chosen?.focus();
    // The row, not the radio: the radio is out of the flow, so the list would not scroll for it.
    chosen?.closest('.theme-row')?.scrollIntoView({ block: 'nearest' });
  }

  async function toggle(): Promise<void> {
    open = !open;
    editor = null;
    if (open) await focusTheme();
  }

  function close(options: { restoreFocus: boolean }): void {
    if (!open) return;
    open = false;
    editor = null;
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

  /** Escape closes what is innermost: the editor while it is open, else the popover. */
  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || !open) return;
    event.preventDefault();
    if (editor) {
      void cancel();
    } else {
      close({ restoreFocus: true });
    }
  }

  async function copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(exportTheme(theme));
      copied = true;
      setTimeout(() => (copied = false), 1500);
    } catch {
      // No clipboard on an insecure origin: the button stays as it is.
    }
  }

  /** Opens the editor on a theme's JSON. A new theme's is selected whole, so a paste replaces it. */
  async function write(json: string, editingId?: string): Promise<void> {
    editor = { editingId, json, height: listElement?.offsetHeight ?? 0 };
    await tick();
    textElement?.focus();
    if (!editingId) textElement?.select();
  }

  async function load(): Promise<void> {
    const file = fileElement?.files?.[0];
    const reading = editor;
    if (!file || !reading) return;
    // The same file can be chosen again after an edit.
    fileElement!.value = '';
    // A theme is a few hundred bytes. A wrong file must not fill the page.
    if (file.size > 64 * 1024) {
      reading.error = 'That file is too large to be a theme.';
      return;
    }
    const json = await file.text().catch(() => undefined);
    // The editor this file was chosen in has closed.
    if (editor !== reading) return;
    if (json === undefined) {
      reading.error = 'That file could not be read.';
      return;
    }
    reading.json = json;
    reading.error = undefined;
    textElement?.focus();
  }

  async function save(): Promise<void> {
    if (!editor) return;
    try {
      saveCustomTheme(importTheme(editor.json, $appearance.customThemes, editor.editingId));
    } catch (error) {
      editor.error = error instanceof Error ? error.message : String(error);
      return;
    }
    editor = null;
    await focusTheme();
  }

  async function cancel(): Promise<void> {
    editor = null;
    await focusTheme();
  }

  async function remove(themeId: string): Promise<void> {
    removeCustomTheme(themeId);
    await focusTheme();
  }

  async function restore(): Promise<void> {
    const editing = editor !== null;
    editor = null;
    resetAppearance();
    // The editor took the keyboard with it where a pressed button does not take the focus, as in Safari.
    if (editing) await focusTheme();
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
    <!-- The accent swatch stands in the icon column of the nav rows above, so "Appearance" starts where their labels
         do. It is a rhombus: a circle is a status dot. -->
    <span class="trigger-swatch" aria-hidden="true"></span>
    <span class="trigger-copy">Appearance</span>
  </button>

  {#if open}
    <div
      id="appearance-popover"
      class="popover"
      role="dialog"
      aria-modal="false"
      aria-label="Appearance"
    >
      <div class="group">
        <div class="group-head">
          <span id="appearance-theme">{editor ? (editor.editingId ? 'Edit theme' : 'New theme') : 'Theme'}</span>
          {#if !editor}
            <span class="actions">
              <button type="button" class="mini" aria-label={copied ? 'Copied theme' : 'Copy theme'} title="Copy this theme as JSON" onclick={copy}>{copied ? 'Copied' : 'Copy'}</button>
              <button type="button" class="mini" aria-label="New theme" title="Write a theme as JSON, starting from this one" onclick={() => write(draftTheme(theme, $appearance.customThemes))}>New</button>
            </span>
          {/if}
        </div>
        {#if editor}
        <div class="theme-editor" style:height="{editor.height}px">
          <textarea
            bind:this={textElement}
            bind:value={editor.json}
            aria-labelledby="appearance-theme"
            aria-invalid={editor.error ? 'true' : undefined}
            aria-describedby={editor.error ? 'appearance-theme-error' : undefined}
            spellcheck="false"
            autocomplete="off"
            autocapitalize="off"
          ></textarea>
          {#if editor.error}<p id="appearance-theme-error" class="editor-error" role="alert">{editor.error}</p>{/if}
          <div class="editor-foot">
            <button type="button" class="mini" onclick={() => fileElement?.click()}>Load .json</button>
            <input bind:this={fileElement} type="file" accept=".json,application/json" hidden onchange={load} />
            <span class="actions">
              <button type="button" class="mini" onclick={cancel}>Cancel</button>
              <button type="button" class="mini primary" onclick={save}>Save</button>
            </span>
          </div>
        </div>
        {:else}
        <div class="theme-list" role="radiogroup" aria-labelledby="appearance-theme" bind:this={listElement}>
          {#each groups as group, groupIndex}
            {#if groupIndex > 0}<div class="theme-sep"></div>{/if}
            {#each group as item (item.id)}
              {@const look = tile(item)}
              <div class="theme-row" class:selected={item.id === theme.id}>
                <label class="theme-pick">
                  <input
                    type="radio"
                    name="appearance-theme"
                    value={item.id}
                    checked={item.id === theme.id}
                    onchange={() => setTheme(item.id)}
                  />
                  <span
                    class="theme-tile"
                    style:background={look.sheet}
                    style:color={look.ink}
                    style:font-family={look.font}
                    style:--tile-rail={look.rail}
                    style:--tile-accent={look.accent}
                    aria-hidden="true"
                  >Aa</span>
                  <span class="theme-name">{item.name}</span>
                </label>
                {#if item.custom}
                  <!-- The list is one stop for the Tab key, at the theme on screen, and so are its row's two buttons. -->
                  <button type="button" class="row-action" aria-label="Edit {item.name}" title="Edit" tabindex={item.id === theme.id ? 0 : -1} onclick={() => write(exportTheme(item), item.id)}><Icon name="pencil" /></button>
                  <button type="button" class="row-action remove" aria-label="Remove {item.name}" title="Remove" tabindex={item.id === theme.id ? 0 : -1} onclick={() => remove(item.id)}><Icon name="x" /></button>
                {/if}
              </div>
            {/each}
          {/each}
        </div>
        {/if}
      </div>

      <!-- Always here, a theme of one accent included, so nothing under it moves from theme to theme. -->
      <div class="group" role="radiogroup" aria-labelledby="appearance-accent">
        <div class="group-head">
          <span id="appearance-accent">Accent</span>
          <!-- An accent with no name of its own is named by its colour, which the swatch already shows. -->
          {#if accent.name !== accent.color}<span class="current" aria-hidden="true">{accent.name}</span>{/if}
        </div>
        <div class="accent-row">
          {#each theme.accents as item, index}
            <label class="accent" class:selected={item === accent} title={item.name} style:--swatch={item.color}>
              <input
                type="radio"
                name="appearance-accent"
                value={index}
                checked={item === accent}
                onchange={() => setAccent(index)}
              />
              <span class="sr-only">{item.name}</span>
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

      <button type="button" class="restore" onclick={restore}>Restore defaults</button>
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
  .trigger-swatch {
    width: 9px;
    height: 9px;
    margin: 0 3px;
    border-radius: min(2px, var(--radius-small));
    background: var(--accent);
    transform: rotate(45deg);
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
    width: 332px;
    max-width: calc(100vw - 28px);
    max-height: calc(100dvh - 96px);
    overflow-y: auto;
    overscroll-behavior: contain;
    padding: 14px;
    display: flex;
    flex-direction: column;
    gap: 11px;
    background: var(--panel-elevated);
    border: 1px solid var(--line);
    border-radius: var(--radius-panel);
    box-shadow: 0 8px 30px var(--shadow);
  }

  label { cursor: pointer; }
  label:has(input:focus-visible) { outline: 2px solid var(--accent); outline-offset: 2px; }
  input[type='radio'] {
    position: absolute;
    width: 1px;
    height: 1px;
    margin: -1px;
    opacity: 0;
  }

  .group { min-width: 0; display: flex; flex-direction: column; gap: 6px; }
  /* What the group sets, and at the other end of the line what is chosen or what can be done. The line is as tall
     as a button on it, so it stands the same with one and without. */
  .group-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    min-height: 24px;
    color: var(--muted);
    font-size: var(--text-xs);
  }
  .current { color: var(--ink); font-weight: 500; }
  .actions { display: inline-flex; align-items: center; gap: 5px; }
  /* A button of the popover's own scale, at the height a pointer target may not go under. */
  .mini {
    min-height: 24px;
    padding: 0 8px;
    border-radius: var(--radius-small);
    color: var(--muted);
    font-size: var(--text-xs);
  }
  .mini:hover:not(:disabled) { border-color: var(--line); background: var(--panel-hover); color: var(--ink); }
  .mini.primary { padding: 0 11px; color: var(--on-accent); }
  .mini.primary:hover:not(:disabled) { border-color: var(--accent-solid); background: var(--accent-solid); color: var(--on-accent); }

  /* About eight rows, then the list scrolls inside itself. */
  .theme-list {
    display: flex;
    flex-direction: column;
    gap: 2px;
    max-height: 278px;
    padding: 4px;
    overflow-y: auto;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--recessed);
  }
  .theme-sep { flex: none; height: 1px; margin: 3px 6px; background: var(--line); }
  .theme-row {
    flex: none;
    display: flex;
    align-items: center;
    gap: 2px;
    height: 32px;
    border-radius: var(--radius-small);
  }
  .theme-row:hover { background: var(--panel-hover); }
  .theme-row.selected {
    background: var(--accent-soft);
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--accent) 32%, transparent);
  }
  .theme-pick {
    flex: 1;
    min-width: 0;
    height: 100%;
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 0 8px;
    border-radius: var(--radius-small);
  }
  /* The list clips what leaves it, so a row's ring is drawn inside the row. */
  .theme-pick:has(input:focus-visible) { outline-offset: -2px; }
  /* A picture of the theme, so its sizes are its own and do not follow the text size. It takes no press of its own:
     the radio lies under its corner, and a press aimed at the radio has to land on it. */
  .theme-tile {
    position: relative;
    pointer-events: none;
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 32px;
    height: 20px;
    padding-left: 7px;
    overflow: hidden;
    border: 1px solid color-mix(in srgb, var(--ink) 20%, transparent);
    border-radius: var(--radius-small);
    font-size: 10.5px;
    font-weight: 500;
    letter-spacing: -0.02em;
    line-height: 1;
  }
  .theme-tile::before {
    content: '';
    position: absolute;
    inset: 0 auto 0 0;
    width: 7px;
    background: var(--tile-rail);
    border-right: 1px solid color-mix(in srgb, var(--ink) 12%, transparent);
  }
  .theme-tile::after {
    content: '';
    position: absolute;
    inset: auto 0 0 0;
    height: 2px;
    background: var(--tile-accent);
  }
  /* A custom theme's name is the user's text: one line, cut with an ellipsis. */
  .theme-name {
    min-width: 0;
    overflow: hidden;
    color: var(--ink);
    font-size: var(--text-sm);
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .theme-row.selected .theme-name { font-weight: 500; }
  .row-action {
    flex: none;
    justify-content: center;
    width: 24px;
    height: 24px;
    padding: 0;
    border: 0;
    border-radius: var(--radius-small);
    background: none;
    color: var(--muted);
  }
  .row-action:last-child { margin-right: 4px; }
  .row-action:hover:not(:disabled) { background: var(--panel-hover); color: var(--ink); }
  .row-action.remove:hover:not(:disabled) { background: var(--badge-bad-bg); color: var(--bad); }
  .row-action :global(.ic) { width: 13px; height: 13px; }

  /* The list's own frame, at least as tall as the built-in themes' list. */
  .theme-editor {
    display: flex;
    flex-direction: column;
    gap: 7px;
    min-height: 221px;
    padding: 8px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--recessed);
  }
  .theme-editor textarea {
    flex: 1;
    min-height: 0;
    width: 100%;
    padding: 7px 8px;
    resize: none;
    border: 1px solid var(--line);
    border-radius: var(--radius-small);
    background: var(--panel);
    color: var(--ink);
    font-family: var(--mono);
    font-size: 11px;
    line-height: 1.45;
  }
  .editor-error { flex: none; margin: 0; color: var(--bad); font-size: var(--text-2xs); line-height: 1.3; }
  .editor-foot { flex: none; display: flex; align-items: center; justify-content: space-between; gap: 6px; }

  .accent-row { display: flex; align-items: center; gap: 4px; min-height: 26px; padding: 0 2px; }
  .accent {
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 26px;
    border-radius: var(--radius-small);
  }
  .accent::before {
    content: '';
    width: 11px;
    height: 11px;
    border-radius: min(2px, var(--radius-small));
    background: var(--swatch);
    transform: rotate(45deg);
    transition: transform 110ms ease;
  }
  .accent:hover::before { transform: rotate(45deg) scale(1.15); }
  .accent.selected::before { box-shadow: 0 0 0 2px var(--panel-elevated), 0 0 0 3.3px var(--ink); }

  .segments {
    display: grid;
    grid-auto-flow: column;
    grid-auto-columns: 1fr;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--recessed);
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
