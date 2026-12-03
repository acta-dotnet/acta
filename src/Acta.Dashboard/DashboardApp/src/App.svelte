<script lang="ts">
  import { onMount } from 'svelte';
  import { hashParams, hashPath, route } from './router';
  import { scope } from './scope';
  import { api, online, permissionRefused, sessionExpired } from './api';
  import ScopeSelector from './components/ScopeSelector.svelte';
  import AppearanceMenu from './components/AppearanceMenu.svelte';
  import QuickSearch from './components/QuickSearch.svelte';
  import Icon from './components/Icon.svelte';
  import LogoMark from './components/LogoMark.svelte';
  import { sidebarRail, toggleSidebarRail } from './theme/sidebar.ts';
  import Overview from './routes/Overview.svelte';
  import JobsList from './routes/JobsList.svelte';
  import JobDetail from './routes/JobDetail.svelte';
  import EnqueueJob from './routes/EnqueueJob.svelte';
  import EventsList from './routes/EventsList.svelte';
  import DefinitionsList from './routes/DefinitionsList.svelte';
  import DefinitionDetail from './routes/DefinitionDetail.svelte';
  import SchedulesList from './routes/SchedulesList.svelte';
  import ScheduleDetail from './routes/ScheduleDetail.svelte';
  import CalendarsList from './routes/CalendarsList.svelte';
  import CalendarDetail from './routes/CalendarDetail.svelte';
  import WorkersList from './routes/WorkersList.svelte';
  import WorkerDetail from './routes/WorkerDetail.svelte';
  import AlertsList from './routes/AlertsList.svelte';
  import AlertDetail from './routes/AlertDetail.svelte';
  import NamespacesList from './routes/NamespacesList.svelte';
  import NamespaceDetail from './routes/NamespaceDetail.svelte';
  import TenantsList from './routes/TenantsList.svelte';
  import TenantDetail from './routes/TenantDetail.svelte';
  import NotFound from './routes/NotFound.svelte';
  import { navigationGroups, navigationHref, routeMetadata, routes } from './routes.ts';
  import { QueryClientProvider, createQuery } from '@tanstack/svelte-query';
  import { createAppQueryClient, capabilitiesQuery, canWriteAny, ENABLE_CONTROLS_HINT, keys } from './query';

  const queryClient = createAppQueryClient();
  // App renders the QueryClientProvider in its own markup, so it is not itself inside that context.
  // Pass the client explicitly (same instance the provider gets) so this top-level fetch shares the
  // one cache key every child later reads from context - one fetch, not two.
  const capabilities = createQuery(() => capabilitiesQuery(), () => queryClient);

  let currentMetadata = $derived(routeMetadata[$route.name]);
  // A detail or a form belongs to the list its nav entry names, and the context row links back to it.
  let parentList = $derived.by(() => {
    const nav = currentMetadata.activeNav;
    return nav && nav !== currentMetadata.name ? routeMetadata[nav] : null;
  });
  // The jobs list serves three nav entries (Jobs / Permanent jobs / Job history); the baked-in
  // view param decides which one lights up. hashchange re-runs this via $route.
  let activeNavName = $derived.by(() => {
    const base = currentMetadata.activeNav;
    if (base !== 'jobs' || $route.name !== 'jobs') return base;
    const view = hashParams().get('view');
    return view === 'permanent' ? 'jobs-permanent' : view === 'history' ? 'jobs-history' : 'jobs';
  });

  // Every control surface gates on can(capabilities.data, permission) over its own createQuery of the
  // same cache key. The chip shows when no control is open to this caller: the host maps none, or the
  // caller holds no permission that changes anything. "Unknown while loading" is not evidence either
  // way, so the chip waits for the successful response.
  let readOnlyHost = $derived(capabilities.isSuccess && !canWriteAny(capabilities.data));
  let controlsOff = $derived(capabilities.data?.controlsEnabled !== true);
  // A 403 from any other call may mean a grant was revoked, so read the caller's permissions again.
  onMount(() => permissionRefused.subscribe((count) => {
    if (count > 0) queryClient.invalidateQueries({ queryKey: keys.capabilities });
  }));
  let mobileNavOpen = $state(false);
  let navToggle: HTMLButtonElement | undefined = $state();
  // The drawer is an overlay: closing it gives focus back to the toggle that opened it.
  function closeDrawer() {
    if (!mobileNavOpen) return;
    mobileNavOpen = false;
    navToggle?.focus();
  }
  // It closes with the page it was opened over, since Search can leave that page from under it. A namespace picked
  // in the drawer changes the hash's query and not its page, and the drawer stays.
  let page = hashPath();
  function leavePage() {
    const next = hashPath();
    if (next !== page) closeDrawer();
    page = next;
  }
  // Only the phone layout has a drawer. A window that grows out of it would keep the page inert behind a drawer
  // nothing can close, so the drawer goes with the stylesheet's own condition (shell.css).
  onMount(() => {
    const phone = matchMedia('(max-width: 800px)');
    const leaveDrawer = () => { if (!phone.matches) mobileNavOpen = false; };
    phone.addEventListener('change', leaveDrawer);
    return () => phone.removeEventListener('change', leaveDrawer);
  });
  let quickSearch: { openPalette(): void } | undefined = $state();

  // While the backend is unreachable, probe a cheap endpoint so the strip clears on its own when the
  // process returns - even on a page that is not actively polling. Backs off 2s -> 4s -> ... -> 30s
  // rather than hammering once a second, and idles (no timer) while online.
  let heartbeat: ReturnType<typeof setTimeout> | undefined;
  let delay = 2000;
  let asked: AbortController | undefined;
  function probe() {
    // One question at a time: a probe still unanswered when the next is due is withdrawn. A backend that takes
    // requests and never answers holds one connection, and is asked again.
    asked?.abort();
    asked = new AbortController();
    api('overview', {}, { signal: asked.signal }).catch(() => {});
    delay = Math.min(delay * 2, 30_000);
    heartbeat = setTimeout(probe, delay);
  }
  // Retry asks at once and starts the backoff over.
  function retry() {
    clearTimeout(heartbeat);
    delay = 2000;
    probe();
  }
  onMount(() => {
    const unsub = online.subscribe((up) => {
      if (up) {
        clearTimeout(heartbeat);
        heartbeat = undefined;
      } else if (heartbeat === undefined) {
        delay = 2000;
        heartbeat = setTimeout(probe, delay);
      }
    });
    return () => {
      unsub();
      clearTimeout(heartbeat);
    };
  });
</script>

<svelte:window onhashchange={leavePage} />
<QueryClientProvider client={queryClient}>
<div class="app">
  <button
    class="mobile-nav-toggle iconly"
    bind:this={navToggle}
    aria-label={mobileNavOpen ? 'Close navigation' : 'Open navigation'}
    aria-controls="dashboard-navigation"
    aria-expanded={mobileNavOpen}
    onclick={() => (mobileNavOpen ? closeDrawer() : (mobileNavOpen = true))}>
    <Icon name={mobileNavOpen ? 'x' : 'menu'} />
  </button>
  {#if mobileNavOpen}<button class="nav-scrim" aria-label="Close navigation" onclick={closeDrawer}></button>{/if}

  <nav id="dashboard-navigation" class="side" class:rail={$sidebarRail} class:mobile-open={mobileNavOpen} aria-label="Dashboard sections">
    <a class="brand" href={routes.overview({ namespace: $scope })} aria-label="Acta: go to Overview" onclick={closeDrawer}>
      <span class="brand-mark"><LogoMark /></span><span class="nav-label">Acta<span class="brand-dot">.</span></span>
    </a>
    <div class="side-scope"><ScopeSelector /></div>
    <!-- Keep the navigation groups together in one independently scrollable column. -->
    <div class="side-scroll">
      {#each navigationGroups as group}
        <section class="nav-group" aria-labelledby={'nav-' + group.label.toLowerCase()}>
          <h2 class="nav-group-label" id={'nav-' + group.label.toLowerCase()}>{group.label}</h2>
          {#each group.routes as item}
            <a
              href={navigationHref(item, $scope)}
              class:active={activeNavName === item.name}
              aria-current={activeNavName === item.name ? 'page' : undefined}
              title={$sidebarRail ? item.label : undefined}
              onclick={closeDrawer}>
              {#if item.icon}<Icon name={item.icon} />{/if}<span class="nav-label">{item.label}</span>
            </a>
          {/each}
        </section>
      {/each}
    </div>
    <div class="side-foot">
      <AppearanceMenu />
      <button
        class="side-collapse"
        onclick={toggleSidebarRail}
        title={$sidebarRail ? 'Expand sidebar' : 'Collapse sidebar'}
        aria-label={$sidebarRail ? 'Expand sidebar' : 'Collapse sidebar'}
        aria-expanded={!$sidebarRail}>
        <Icon name={$sidebarRail ? 'chevrons-right' : 'chevrons-left'} />
      </button>
    </div>
  </nav>

  <!-- Behind the open drawer the page is out of reach of the keyboard as it is of the pointer. -->
  <div class="main-pane" inert={mobileNavOpen}>
    <!-- A host notice belongs to the main pane: the sidebar keeps its full height beside it. -->
    {#if $sessionExpired}
      <div class="host-strip warn" role="alert">
        <p><strong>Session ended</strong><span aria-hidden="true">·</span>Reload to sign in again.</p>
        <button onclick={() => location.reload()}>Reload</button>
      </div>
    {:else if !$online}
      <div class="host-strip bad" role="status">
        <p><strong>Backend offline</strong><span aria-hidden="true">·</span>Dashboard process is not responding — reconnecting automatically.</p>
        <button onclick={retry}>Retry</button>
      </div>
    {/if}
    <main class:fill-page={currentMetadata.fullHeight}>
      <!-- The context row scrolls away with the page: where this screen sits, and Search. -->
      <div class="ctx-bar">
        {#if readOnlyHost}
          <!-- A host mode, not a message: never dismissible, and quiet by design - read-only is
               the safe default, so it states itself in the dashboard's own label voice. -->
          <div
            class="mode-chip"
            role="status"
            aria-label={controlsOff
              ? 'Read-only host: controls are disabled. Reads work everywhere. ' + ENABLE_CONTROLS_HINT
              : 'Read-only: your sign-in holds no permission that changes anything. Reads work everywhere.'}
            title={controlsOff
              ? 'Controls are disabled on this host. Reads work everywhere. ' + ENABLE_CONTROLS_HINT
              : 'Your sign-in holds no permission that changes anything. Reads work everywhere.'}
          >
            <Icon name="lock" />Read only
          </div>
        {/if}
        {#if parentList}
          <nav class="ctx-trail" aria-label="Breadcrumb">
            <a href={navigationHref(parentList, $scope)}><Icon name="chevron-left" />{parentList.label}</a>
          </nav>
        {/if}
        <button class="ctx-search" aria-keyshortcuts="Control+K" onclick={() => quickSearch?.openPalette()}>
          <Icon name="magnifying-glass" /><span class="ctx-search-label">Search</span><kbd class="nav-kbd">Ctrl K</kbd>
        </button>
      </div>
    {#if $route.name === 'overview'}
      <Overview />
    {:else if $route.name === 'jobs'}
      <JobsList />
    {:else if $route.name === 'job-detail' && $route.jobRef}
      {#key $route.jobRef}
        <JobDetail jobRef={$route.jobRef} />
      {/key}
    {:else if $route.name === 'enqueue'}
      <EnqueueJob />
    {:else if $route.name === 'events'}
      <EventsList />
    {:else if $route.name === 'definitions'}
      <DefinitionsList />
    {:else if $route.name === 'definition-detail' && $route.defNamespace && $route.defName}
      {#key $route.defNamespace + '/' + $route.defName}
        <DefinitionDetail jobNamespace={$route.defNamespace} jobName={$route.defName} />
      {/key}
    {:else if $route.name === 'schedules'}
      <SchedulesList />
    {:else if $route.name === 'schedule-detail' && $route.scheduleNamespace && $route.scheduleJobName && $route.scheduleName}
      {#key $route.scheduleNamespace + '/' + $route.scheduleJobName + '/' + $route.scheduleName}
        <ScheduleDetail
          jobNamespace={$route.scheduleNamespace}
          jobName={$route.scheduleJobName}
          scheduleName={$route.scheduleName} />
      {/key}
    {:else if $route.name === 'calendars'}
      <CalendarsList />
    {:else if $route.name === 'calendar-detail' && $route.calendarNamespace && $route.calendarName}
      {#key $route.calendarNamespace + '/' + $route.calendarName}
        <CalendarDetail jobNamespace={$route.calendarNamespace} calendarName={$route.calendarName} />
      {/key}
    {:else if $route.name === 'workers'}
      <WorkersList />
    {:else if $route.name === 'worker-detail' && $route.workerRef}
      {#key $route.workerRef}
        <WorkerDetail workerRef={$route.workerRef} />
      {/key}
    {:else if $route.name === 'alerts'}
      <AlertsList />
    {:else if $route.name === 'alert-detail' && $route.alertRef}
      {#key $route.alertRef}
        <AlertDetail alertRef={$route.alertRef} />
      {/key}
    {:else if $route.name === 'namespaces'}
      <NamespacesList />
    {:else if $route.name === 'namespace-detail' && $route.namespaceName}
      {#key $route.namespaceName}
        <NamespaceDetail namespaceName={$route.namespaceName} />
      {/key}
    {:else if $route.name === 'tenants'}
      <TenantsList />
    {:else if $route.name === 'tenant-detail'}
      {#key $route.tenantName}
        <TenantDetail tenantName={$route.tenantName} />
      {/key}
    {:else if $route.name === 'tenant-new'}
      <TenantDetail />
    {:else}
      <NotFound />
    {/if}
    </main>
  </div>
</div>
<QuickSearch bind:this={quickSearch} />
</QueryClientProvider>
