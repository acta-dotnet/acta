<script lang="ts">
  import { createQuery } from '@tanstack/svelte-query';
  import { api, retireDefinition, updateDefinitionOverrides, type DefinitionPolicyOverrides, type Paged } from '../api';
  import { capabilitiesQuery, can, ENABLE_CONTROLS_HINT, keys, Permission } from '../query';
  import Page from '../components/Page.svelte';
  import DetailActions from '../components/DetailActions.svelte';
  import DetailLayout from '../components/DetailLayout.svelte';
  import FocusDisclosure from '../components/FocusDisclosure.svelte';
  import DataTable from '../components/DataTable.svelte';
  import StateView from '../components/StateView.svelte';
  import StatusBadge from '../components/StatusBadge.svelte';
  import ChangeHistory from '../components/ChangeHistory.svelte';
  import ConfirmAction from '../components/ConfirmAction.svelte';
  import { mergeHistory, type HistoryEvent } from '../components/changeHistory.ts';
  import { definitionControlMessage } from '../lib/controlMessages.ts';
  import PageFreshness from '../components/PageFreshness.svelte';
  import TagEditor from '../components/TagEditor.svelte';
  import DefinitionPerformancePanel from './definition-detail/DefinitionPerformancePanel.svelte';
  import { routes } from '../routes';
  import { displayFormatter } from '../format';

  let { jobNamespace, jobName }: { jobNamespace: string; jobName: string } = $props();

  type OverrideKey = keyof DefinitionPolicyOverrides;
  type OverrideKeyOf<V> = { [K in OverrideKey]: DefinitionPolicyOverrides[K] extends V ? K : never }[OverrideKey];
  // A field's kind follows its member's wire type: 'int' only on a number member.
  type PolicyField =
    | { key: OverrideKeyOf<number | null>; label: string; kind: 'int' }
    | { key: OverrideKeyOf<string | null>; label: string; kind: 'enum' | 'str' };
  type EffectivePolicy = { [K in OverrideKey as `${K}Effective`]: DefinitionPolicyOverrides[K] };

  interface DefinitionView extends DefinitionPolicyOverrides, EffectivePolicy {
    jobNamespace: string;
    jobName: string;
    version: number;
    status: string;
    inputTypeName: string | null;
    resultTypeName: string | null;
    createdDeploymentVersion: string | null;
    scheduledDelivery: string;
    firingFailurePolicy: string;
    eventRecordingEffective: string;
    overrides: DefinitionPolicyOverrides;
  }

  // The definition subresource root; every read and the tag editor hang off it.
  let definitionPath = $derived(`definitions/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}`);

  // The override fields, in the entity's policy order. `key` names the declared and effective members of the
  // read (key / keyEffective), the member of its `overrides`, and the PUT payload field. `kind` drives parsing on save.
  const FIELDS: PolicyField[] = [
    { key: 'priority', label: 'Priority', kind: 'enum' },
    { key: 'maxAttempts', label: 'Max attempts', kind: 'int' },
    { key: 'concurrencyLimit', label: 'Concurrency per key', kind: 'int' },
    { key: 'rateLimit', label: 'Rate limit', kind: 'str' },
    { key: 'backoff', label: 'Backoff', kind: 'str' },
    { key: 'executionTimeoutSeconds', label: 'Exec timeout (s)', kind: 'int' },
    { key: 'deadlineSeconds', label: 'Deadline (s)', kind: 'int' },
    { key: 'deadlineBehavior', label: 'Deadline behavior', kind: 'enum' },
    { key: 'jobRetentionSeconds', label: 'Retention (s)', kind: 'int' },
    { key: 'eventRecording', label: 'Event recording', kind: 'enum' },
    { key: 'alertProfile', label: 'Alert profile', kind: 'enum' },
    { key: 'alertChannelName', label: 'Alert channel', kind: 'str' },
    { key: 'runbookUrl', label: 'Runbook URL', kind: 'str' },
    { key: 'displayName', label: 'Display name', kind: 'str' },
    { key: 'description', label: 'Description', kind: 'str' }
  ];

  const HISTORY_CODES = ['definition.overrides-updated', 'definition.retired'];

  // An editor must never have its in-progress inputs clobbered by a background refresh, so this
  // query neither polls nor refetches on window focus or network reconnect; it refetches only after a successful save.
  const detail = createQuery(() => ({
    queryKey: keys.detail('definitions', definitionPath),
    queryFn: async ({ signal }) => {
      // Natural-key read (GET /api/definitions/{ns}/{name}); a 404 surfaces its "Definition not found." title.
      const def = await api<DefinitionView>(definitionPath, {}, { signal });
      let history: HistoryEvent[] = [];
      try {
        // definition_id on events is job lineage: it is stamped on every execution event for jobs
        // under this definition, not just definition-change events. An unfiltered read is the
        // definition's jobs' timelines, not its history. The definition-change family is the two
        // codes below, and the wire filter takes one code per read, so each gets its own small
        // query and the pages merge newest-first.
        const pages = await Promise.all(
          HISTORY_CODES.map((eventCode) =>
            api<Paged<HistoryEvent>>(definitionPath + '/events', { eventCode, pageSize: 20 }, { signal }).then((page) => page.items)
          )
        );
        history = mergeHistory(pages);
      } catch (e) {
        if (typeof e === 'object' && e !== null && 'name' in e && e.name === 'AbortError') throw e;
        // history is best-effort; the editor still works without it
      }
      return { def, history };
    },
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    refetchInterval: false
  }));

  let def = $derived(detail.data?.def ?? null);
  let history = $derived(detail.data?.history ?? []);
  let loading = $derived(detail.isPending);
  let error = $derived(detail.error ? (detail.error instanceof Error ? detail.error.message : String(detail.error)) : '');
  // The performance panel owns its reads; set only while its disclosure is open.
  let performancePanel: { refresh(): void } | undefined = $state();

  function reload() {
    void detail.refetch();
    performancePanel?.refresh();
  }

  let saving = $state(false);
  let message = $state('');
  let messageKind = $state('');
  let note = $state('');
  let retiring = $state(false);
  // Retire starts from the Actions menu, so its outcome shows beside the definition's state, not in the overrides form.
  let retireMessage = $state('');
  let retireMessageKind = $state('');
  let confirmingRetire = $state(false);
  // Overrides and retire are admin; without it the page reads the policy and changes nothing.
  const capabilities = createQuery(() => capabilitiesQuery());
  let canAdminNow = $derived(can(capabilities.data, Permission.admin));
  // The editable override inputs, keyed by field key. '' = inherit (clear the override).
  let inputs: Record<string, string> = $state({});

  // Reseed whenever a fresh definition arrives (initial load and post-save refetch).
  $effect(() => {
    if (def) seedInputs(def);
  });

  function seedInputs(d: DefinitionView) {
    const next: Record<string, string> = {};
    for (const f of FIELDS) {
      const v = d.overrides[f.key];
      next[f.key] = v === null || v === undefined ? '' : String(v);
    }
    inputs = next;
  }

  // [Job(JobRetention = "never")] is stored as the largest retention the column holds.
  const NEVER_RETENTION_SECONDS = 2147483647;

  function displayPolicyValue(field: PolicyField, value: string | number | null) {
    if (value === null || value === undefined) return '·';
    if (field.key === 'jobRetentionSeconds' && value === NEVER_RETENTION_SECONDS) return 'never';
    return field.kind === 'int' && typeof value === 'number' ? displayFormatter.number(value) : value;
  }

  async function save() {
    if (!def) return;
    message = '';
    // The PUT requires every member of `overrides`: a blank field is sent as null, which clears that override.
    const overrides: DefinitionPolicyOverrides = { ...def.overrides };
    for (const f of FIELDS) {
      const raw = (inputs[f.key] ?? '').trim();
      if (f.kind === 'int') {
        // Digits only. A lenient parse read "86,400" as 86 and "30d" as 30 and saved them as the policy.
        if (raw !== '' && !/^\d+$/.test(raw)) {
          message = `${f.label} takes a whole number, or leave it blank to inherit.`;
          messageKind = 'warn';
          return;
        }
        overrides[f.key] = raw === '' ? null : Number(raw);
      } else {
        overrides[f.key] = raw === '' ? null : raw; // enum (kebab wire name) or string
      }
    }
    saving = true;
    try {
      const res = await updateDefinitionOverrides(def.jobNamespace, def.jobName, def.version, overrides, note);
      message = definitionControlMessage('overrides', res.action);
      messageKind = res.action === 'applied' ? 'ok' : 'warn';
      if (res.action === 'applied') {
        note = '';
        await detail.refetch(); // refresh version + effective values
      }
    } catch (e) {
      message = e instanceof Error ? e.message : String(e);
      messageKind = 'warn';
    } finally {
      saving = false;
    }
  }

  function clearAll() {
    const next: Record<string, string> = {};
    for (const f of FIELDS) next[f.key] = '';
    inputs = next;
  }

  async function retire(reason: string) {
    confirmingRetire = false;
    if (!def) return;
    retiring = true;
    retireMessage = '';
    try {
      const res = await retireDefinition(def.jobNamespace, def.jobName, def.version, reason);
      retireMessage = definitionControlMessage('retire', res.action);
      retireMessageKind = res.action === 'applied' ? 'ok' : 'warn';
      if (res.action === 'applied') {
        note = '';
        await detail.refetch(); // refresh status + version + the change history
      }
    } catch (e) {
      retireMessage = e instanceof Error ? e.message : String(e);
      retireMessageKind = 'warn';
    } finally {
      retiring = false;
    }
  }

  const jobsHref = (d: DefinitionView) => routes.jobs({ jobName: d.jobName, namespace: d.jobNamespace });
</script>

<Page title={def ? def.jobName : 'Definition'}>
  {#snippet actions()}
    <PageFreshness
      dataUpdatedAt={detail.dataUpdatedAt}
      isFetching={detail.isFetching}
      isError={!!detail.error}
      onRefresh={reload} />

    {#if def && canAdminNow && def.status !== 'retired'}
      <DetailActions>
        <section class="detail-panel">
          <h2>Actions</h2>
          <p class="detail-help">Registration state and contract identity are owned by the deployed job manifest. Edit operator policy overrides in the form.</p>
          <div class="detail-danger-actions">
            <button class="danger-outline" onclick={() => (confirmingRetire = true)} disabled={saving || retiring}>Retire definition</button>
          </div>
        </section>

      </DetailActions>
    {/if}
  {/snippet}

  {#if loading || error || !def}
    <div class="panel">
      <StateView {loading} {error} loadingText="Loading definition..." emptyText="Definition not found." onRetry={() => detail.refetch()} />
    </div>
  {:else}
    <section class="entity-summary" aria-label="Definition identity">
      <StatusBadge status={def.status} />
      <a href={routes.namespace(def.jobNamespace, { namespace: def.jobNamespace })}>{def.jobNamespace}</a>
    </section>
    {#if retireMessage}<div class="control-message {retireMessageKind}" role="status">{retireMessage}</div>{/if}

    <DetailLayout>
      {#snippet related()}
        <a href={jobsHref(def)}>Jobs</a>
      {/snippet}

      <FocusDisclosure title="Effective policy" hint="Defaults with overrides applied" open={true}>
      <section class="detail-panel" aria-label="Effective policy">
        {#if def.descriptionEffective}<p class="focus-context">{def.descriptionEffective}</p>{/if}
        <dl class="detail-readonly detail-readonly-grid">
          {#each FIELDS.filter((field) => ['priority', 'maxAttempts', 'backoff', 'executionTimeoutSeconds'].includes(field.key)) as field}
            <div><dt>{field.label}</dt><dd>{displayPolicyValue(field, def[`${field.key}Effective` as const])}</dd></div>
          {/each}
        </dl>
      </section>
      </FocusDisclosure>

      <FocusDisclosure title="Performance" hint="Durations, failure rate and deployments" open={true} lazy={true}>
        <DefinitionPerformancePanel
          bind:this={performancePanel}
          {definitionPath}
          jobNamespace={def.jobNamespace}
          eventRecording={def.eventRecordingEffective} />
      </FocusDisclosure>

      <FocusDisclosure title="Policy overrides" hint="Defaults, overrides and effective values">
      <section class="detail-panel">
        <p class="detail-help">
          Each policy field shows the code default, operator override, and effective value. Blank overrides inherit the default;
          identity, contract, and formats remain code-owned.
        </p>

        <DataTable>
          <caption class="sr-only">Definition policy defaults, overrides, and effective values</caption>
          <thead>
            <tr><th>Policy field</th><th>Default</th><th>Override</th><th>Effective</th></tr>
          </thead>
          <tbody>
            {#each FIELDS as f}
              <tr>
                <td>{f.label}</td>
                <td class="mono dim">{displayPolicyValue(f, def[f.key])}</td>
                <td><input class="ovr-in" bind:value={inputs[f.key]} placeholder="inherit" disabled={!canAdminNow} /></td>
                <td class="mono">{displayPolicyValue(f, def[`${f.key}Effective` as const])}</td>
              </tr>
            {/each}
          </tbody>
        </DataTable>

        {#if canAdminNow}
          <label class="detail-field">
            <span>Audit note</span>
            <input bind:value={note} placeholder="Why are you changing this?" disabled={saving} />
          </label>
          <div class="detail-form-actions">
            <button class="primary" onclick={save} disabled={saving || retiring}>{saving ? 'Saving...' : 'Save overrides'}</button>
            <button onclick={clearAll} disabled={saving || retiring}>Clear all</button>
          </div>
        {:else if capabilities.isSuccess}
          <p class="dim">
            {capabilities.data?.controlsEnabled
              ? 'Changing overrides or retiring a definition needs the acta.admin permission.'
              : 'Definition controls are disabled on this host. ' + ENABLE_CONTROLS_HINT}
          </p>
        {/if}
        {#if message}<div class="control-message {messageKind}" role="status">{message}</div>{/if}
      </section>
      </FocusDisclosure>

      <TagEditor path={definitionPath + '/tags'} permission={Permission.admin} />
      <ChangeHistory {history} emptyText="No recorded policy changes." />
      <FocusDisclosure title="Metadata" hint="Contract and version">
        <section class="detail-panel">
          <h2>Contract</h2>
          <dl class="detail-readonly">
            <div><dt>Input</dt><dd class="mono">{def.inputTypeName ?? '·'}</dd></div>
            <div><dt>Result</dt><dd class="mono">{def.resultTypeName ?? '·'}</dd></div>
            <div><dt>Introduced in</dt><dd class="mono">{def.createdDeploymentVersion ?? '·'}</dd></div>
            <div><dt>Version</dt><dd class="mono">{def.version}</dd></div>
            <!-- Code-owned like the contract: what a [Schedule] on this definition delivers, and what a firing that
                 fails for good does to its schedules. -->
            <div><dt>Scheduled delivery</dt><dd>{def.scheduledDelivery}</dd></div>
            <div><dt>Failed firing</dt><dd>{def.firingFailurePolicy}</dd></div>
          </dl>
        </section>
      </FocusDisclosure>
    </DetailLayout>
  {/if}
</Page>

{#if confirmingRetire && def}
  <ConfirmAction
    title={'Retire ' + def.jobName + '?'}
    body="Marks the definition retired and cancels its queued, suspended, and paused jobs. A running attempt finishes; enqueue is rejected until a build that still carries the definition registers again."
    confirmLabel="Retire and cancel queued jobs"
    danger={true}
    requireReason={true}
    onConfirm={retire}
    onCancel={() => (confirmingRetire = false)} />
{/if}

<style>
  /* Inline override inputs sit in the policy table cells, so they keep a compact local style rather
     than the labeled .detail-field grid the rest of the form uses. */
  .ovr-in {
    box-sizing: border-box; width: 100%;
    padding: 6px 10px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--panel);
    color: var(--ink);
    font: inherit;
  }
  .ovr-in:hover { border-color: var(--accent); }
</style>
