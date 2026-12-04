<script lang="ts">
  import { get } from 'svelte/store';
  import Icon from '../components/Icon.svelte';
  import Page from '../components/Page.svelte';
  import ActaGrid from '../components/grid/ActaGrid.svelte';
  import StatusBadge from '../components/StatusBadge.svelte';
  import ListToolbar from '../components/ListToolbar.svelte';
  import Segmented from '../components/Segmented.svelte';
  import { scope } from '../scope.ts';
  import type { NamespaceListItem } from '../api.ts';
  import { createUrlFilters } from '../urlFilters.ts';
  import { parseTagTokens } from '../lib/tagTokens.ts';
  import { routes } from '../routes.ts';


  // Namespace names are always lowercase kebab, so the name filter lowercases input to match the
  // server-side nameContains match without a 400 on a stray capital.
  const filters = createUrlFilters({ name: 'name', status: 'status', tags: 'tags' }, { name: '', status: '', tags: '' });
  const statuses = [{ value: '', label: 'All' }, { value: 'active', label: 'Active' }, { value: 'suspended', label: 'Suspended' }];

  let activeChips = $derived(
    [
      $filters.name ? { label: 'Name', value: $filters.name, onRemove: () => filters.patch({ name: '' }) } : null,
      $filters.status ? { label: 'Status', value: $filters.status, onRemove: () => filters.patch({ status: '' }) } : null,
      $filters.tags.trim() ? { label: 'Tags', value: $filters.tags.trim(), onRemove: () => filters.patch({ tags: '' }) } : null
    ].filter((chip): chip is { label: string; value: string; onRemove: () => void } => chip !== null)
  );

  const columns = [
    { key: 'jobNamespace', header: 'Name', class: 'mono' },
    { key: 'status', header: 'Status' },
    { key: 'ownerTeam', header: 'Owner team' },
    { key: 'description', header: 'Description', class: 'mobile-hide' },
    { key: 'actions', header: '', class: 'col-open' }
  ];

  function detailHref(namespace: { jobNamespace: string }): string {
    const selected = get(scope);
    return routes.namespace(namespace.jobNamespace, { namespace: selected });
  }
</script>

<Page title="Namespaces">

  <div class="panel fill">
    <ListToolbar
      search={{ label: 'Namespace name', placeholder: 'name contains…', value: $filters.name, onChange: (name) => filters.patch({ name }) }}
      chips={activeChips}
      onClearAll={() => filters.clear()}>
      {#snippet choice()}
        <Segmented label="Status" options={statuses} value={$filters.status} onChange={(status) => filters.patch({ status })} />
      {/snippet}
      {#snippet drawer()}
        <label>Tags <input placeholder="env:prod team" value={$filters.tags} onchange={(event) => filters.patch({ tags: event.currentTarget.value.trim() })} /></label>
      {/snippet}
    </ListToolbar>

    {#snippet nameCell(namespace: NamespaceListItem)}<a href={detailHref(namespace)}>{namespace.jobNamespace}</a>{/snippet}
    {#snippet statusCell(namespace: NamespaceListItem)}<StatusBadge status={namespace.status} />{/snippet}
    {#snippet actionsCell(namespace: NamespaceListItem)}
      <a
        class="icon-action"
        href={detailHref(namespace)}
        title={'Open namespace ' + namespace.jobNamespace}
        aria-label={'Open namespace ' + namespace.jobNamespace}><Icon name="chevron-right" /></a>
    {/snippet}

    <ActaGrid
      rowKey={(namespace: NamespaceListItem) => namespace.jobNamespace}
      endpoint="namespaces"
      mobileCards={true}
      {columns}
      filters={() => ({ nameContains: $filters.name.trim().toLowerCase(), status: $filters.status, tag: parseTagTokens($filters.tags) })}
      includeTotal={true}
      loadingText="Loading namespaces..."
      emptyText="No namespaces match the filters."
      cells={{ jobNamespace: nameCell, status: statusCell, actions: actionsCell }} />
  </div>
</Page>
