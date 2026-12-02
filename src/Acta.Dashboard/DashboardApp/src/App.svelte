<script lang="ts">
  import { onMount } from 'svelte';
  import { hashParams, route } from './router';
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
  let quickSearch: { openPalette(): void } | undefined = $state();

  // While the backend is unreachable, probe a cheap endpoint so the banner clears on its own when the
  // process returns - even on a page that is not actively polling. Backs off 2s -> 4s -> ... -> 30s
  // rather than hammering once a second, and idles (no timer) while online.
  let heartbeat: ReturnType<typeof setTimeout> | undefined;
  onMount(() => {
    let delay = 2000;
    function probe() {
      api('overview').catch(() => {});
      delay = Math.min(delay * 2, 30_000);
      heartbeat = setTimeout(probe, delay);
    }
    const unsub = online.subscribe((up) => {
      if (up) {
        clearTimeout(heartbeat);
        heartbeat = undefined;
        delay = 2000;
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

<QueryClientProvider client={queryClient}>
{#if $sessionExpired}
  <div class="session-banner" role="alert">
    <span>Your session has ended. Reload to sign in again.</span>
    <button onclick={() => location.reload()}>Reload</button>
  </div>
{:else if !$online}
  <div class="offline-banner" role="status">
    Acta dashboard backend offline: the dashboard process is not responding. Reconnecting automatically.
  </div>
{/if}

<div class="app">
  <button
    class="mobile-nav-toggle iconly"
    aria-label={mobileNavOpen ? 'Close navigation' : 'Open navigation'}
    aria-controls="dashboard-navigation"
    aria-expanded={mobileNavOpen}
    onclick={() => (mobileNavOpen = !mobileNavOpen)}>
    {mobileNavOpen ? '×' : '☰'}
  </button>

  <div class="shell">
    {#if mobileNavOpen}<button class="nav-scrim" aria-label="Close navigation" onclick={() => (mobileNavOpen = false)}></button>{/if}
    <nav id="dashboard-navigation" class="side" class:rail={$sidebarRail} class:mobile-open={mobileNavOpen} aria-label="Dashboard sections">
      <div class="brand-q">
        <a class="brand" href={routes.overview({ namespace: $scope })} aria-label="Acta: go to Overview" onclick={() => (mobileNavOpen = false)}>
          <span class="brand-mark"><LogoMark /></span><span class="nav-label">Acta<span class="brand-dot">.</span></span>
        </a>
        <div class="brand-sub">operator dashboard</div>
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
            <svg viewBox="0 0 12 12" aria-hidden="true"><rect x="2" y="5" width="8" height="5.5" rx="1" /><path d="M4 5V3.6a2 2 0 0 1 4 0V5" fill="none" /></svg>
            read-only
          </div>
        {/if}
      </div>
      <div class="side-scope"><ScopeSelector /></div>
      <button
        class="side-search"
        onclick={() => { mobileNavOpen = false; quickSearch?.openPalette(); }}
        title={$sidebarRail ? 'Search (Ctrl+K)' : undefined}>
        <Icon name="magnifying-glass" /><span class="nav-label">Search</span><kbd class="nav-kbd">Ctrl K</kbd>
      </button>
      <!-- Keep the navigation groups together in one independently scrollable column. -->
      <div class="side-scroll">
        {#each navigationGroups as group}
          <section class="nav-group" aria-labelledby={'nav-' + group.label.toLowerCase()}>
            <h2 class="nav-group-label" id={'nav-' + group.label.toLowerCase()}>{group.label}</h2>
            {#each group.routes as item}
              <a
                href={navigationHref(item, $scope)}
                class:active={activeNavName === item.name}
                title={$sidebarRail ? item.label : undefined}
                onclick={() => (mobileNavOpen = false)}>
                {#if item.icon}<Icon name={item.icon} />{/if}<span class="nav-label">{item.label}</span>
              </a>
            {/each}
          </section>
        {/each}
      </div>
      <button
        class="side-collapse"
        onclick={toggleSidebarRail}
        title={$sidebarRail ? 'Expand sidebar' : 'Collapse sidebar'}
        aria-label={$sidebarRail ? 'Expand sidebar' : 'Collapse sidebar'}
        aria-expanded={!$sidebarRail}>
        <Icon name={$sidebarRail ? 'chevron-right' : 'chevron-left'} />
      </button>
      <div class="side-theme"><AppearanceMenu /></div>
    </nav>
    <main class:fill-page={currentMetadata.fullHeight}>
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
