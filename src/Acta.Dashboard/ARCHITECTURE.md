# Acta Dashboard Frontend Architecture & Conventions

This document defines the frontend architecture, layer boundaries, and code conventions for `src/Acta.Dashboard/DashboardApp`. Read it alongside [DESIGN.md](./DESIGN.md) and the approved visual prototype in `site/prototypes/design-system/`.

## Principles

- **KISS, lean and mean:** prefer deleting duplicated ceremony over adding generic frameworks. Only extract a shared abstraction when two or more screens share the exact contract.
- **Strict separation of Design, Data, and View:** visual styling, HTTP/cache/URL state, dumb UI primitives, and screen wiring never blur together.
- **Convention over boilerplate:** every list screen follows one declarative toolbar + grid convention; every detail screen follows one detail shell + disclosure convention. Standard screens should stay around **80–150 lines**.
- **Preserve non-negotiable delivery constraints:**
  - Embedded single JS + single CSS output (`vite.config.ts`, enforced by `scripts/size-budget.mjs`).
  - Reverse-proxy `<base href>` path-base safety and hash routing.
  - Strict CSP (`connect-src 'self'`).
  - Full 3-layer verification: `svelte-check` (`0` errors/warnings), pure TypeScript helper tests (`node --test`), Vitest component tests, and Playwright smoke + WCAG 2.2 AA scans across all four themes.

## Target Layer Map & Dependency Rules

```text
src/
├── design/             # Visual system only (zero business logic, zero fetches)
│   ├── tokens.css          # 4 themes (Graphite, Midnight, Light, Paper), 6 accents, density/type tokens
│   ├── base.css            # Reset, typography, focus rings, themed <select> chevrons
│   ├── shell.css           # Fixed full-height sidebar, icon rail, main canvas, mobile drawer
│   ├── surfaces.css        # Panels, flat book-page sheets, 2px status rules, tables, toolbars, drawers
│   └── appearance.svelte.ts# Theme, accent, text size, table density, timestamps persistence
│
├── data/               # Pure TypeScript transport, cache, routing & DTOs (zero .svelte imports)
│   ├── client.ts           # Ledger-aware fetch, ProblemDetails, control verbs, host vs per-ledger faults
│   ├── query.ts            # Single QueryClient, ledger-scoped cache keys, jittered backoff polling
│   ├── router.ts           # Hash routing + ledger/namespace/filter URL state (single source of truth)
│   ├── types.ts            # Shared wire DTOs (one source of truth per API response)
│   ├── format.ts           # Invariant locale formatting, durations, timestamps, refs
│   └── endpoints/          # Small resource query/mutation builders (jobs.ts, definitions.ts, ...)
│
├── ui/                 # Reusable dumb primitives (props, snippets, callbacks only — zero fetch/router)
│   ├── Page.svelte         # Non-sticky breadcrumb + top-right Search trigger + heading + freshness + actions
│   ├── ListToolbar.svelte  # 2-zone bar: status segments left; search + Filters + View SQL toggles right
│   ├── SqlQueryDrawer.svelte # Collapsible recessed monospace SQL preview + Copy SQL + close
│   ├── DataGrid.svelte     # Keyset virtualized table + anchored bottom pager
│   ├── DetailShell.svelte  # Supports 'flat' (Job Detail) and 'framed' (Definition Detail) layouts
│   ├── FocusDisclosure.svelte
│   ├── StatusDot.svelte
│   ├── RefLink.svelte
│   ├── TimeText.svelte
│   ├── ConfirmDialog.svelte
│   └── ...
│
└── screens/            # Thin declarative screen wiring (~80-150 LOC per screen)
    ├── GlobalOverview.svelte
    ├── Overview.svelte
    ├── JobsScreen.svelte
    ├── DefinitionsScreen.svelte
    ├── job-detail/         # Focused screen subfolder for complex multi-panel views
    ├── definition-detail/
    ├── calendar-detail/    # Split CalendarDetail out of a single 680-line file
    └── quick-search/       # Split QuickSearch parsing/probing/view cleanly
```

### Hard Dependency Rules

1. **`design/` imports nothing from `data/`, `ui/`, or `screens/`.** Vite bundles the ordered CSS modules into the same single CSS asset, eliminating global vs scoped specificity fights.
2. **`data/` never imports `.svelte` components.** Every transport, cache-key, router, SQL-builder, and state helper remains pure TypeScript testable directly with `node --test`.
3. **`ui/` never calls `fetch`, `api()`, or `location.hash` directly.** Primitives receive data via props/snippets and emit callbacks, making them trivial to test and reuse across screens.
4. **`screens/` avoid ad-hoc `<style>` blocks.** Layout and surface styling come from `design/` and `ui/`. Keep local `<style>` strictly for bespoke visualizations (charts, lineage diagram, weekly calendar editor).

## Required Architectural Fixes (v4 + Multi-Ledger Pass)

### 1. Replace Single-Ledger Global Singletons in `data/`
Before wiring Multi-Ledger screens, remove the single-ledger assumptions in `api.ts` and `query.ts`:

- **Ledger-scoped URLs:** route requests through a ledger-aware client (`/api/v1/...` for home/single-ledger, `/api/ledgers/{ledger}/v1/...` for named ledgers, `/api/v1/global/...` for on-demand global reads).
- **Ledger-prefixed cache keys:** every TanStack Query key (`list`, `feed`, `detail`, `namespace-names`, `capabilities`) must include the ledger identifier (`[ledger, entity, ...]`) so switching ledgers never serves stale rows via `keepPreviousData` or `staleTime`.
- **Isolate per-ledger faults from host-level state:** never let a single peer ledger's `401`, `403`, or network timeout flip the app-wide `sessionExpired` or `online` banner for healthy ledgers. Separate host session/connectivity from per-ledger `unreachable` / `unauthorized` / `identity-mismatch` states.

### 2. Single Source of Truth for URL State (`data/router.ts`)
- Unify route path, active ledger, namespace scope (`ns`), and list filters behind one reactive URL layer.
- A `'replace'` update notifies router, scope, and filter subscribers the same way a `'push'` does: `history.replaceState` fires no `hashchange` of its own, so `updateHashParams` dispatches one.

### 3. Ordered `design/` Modules
- `main.ts` imports `tokens.css` → `base.css` → `shell.css` → `surfaces.css` in that order, and a rule lives in the file of its layer. Adopt the v4 surface rules from `site/prototypes/design-system/` and [DESIGN.md](./DESIGN.md) as each screen is ported. Shell rules still inside `surfaces.css` (the mobile block, Paper's rail) move to `shell.css` with the v4 shell.
- Style every `<select>` with `appearance: none` and `background-color` (never shorthand `background`) so custom themed chevrons work consistently in all four themes.
- Keep component-specific CSS minimal and avoid global selectors overriding Svelte scoped styles.

### 4. Split `api.ts` and Eliminate Duplicate Inline DTOs
- Split the 939-line `api.ts` into `data/client.ts` (HTTP transport, `ApiError`, ProblemDetails, control verbs), `data/types.ts` (shared wire interfaces), and lean `data/endpoints/*.ts` modules.
- Delete private inline row copies (`JobRow`, `DefinitionRow`, `AlertRow`, etc.) duplicated inside route `.svelte` files so every list, detail view, and quick-search probe reads the exact same wire types.

### 5. Convention-Driven List & Detail Composition
- **`ListToolbar` + `SqlQueryDrawer`:** replace duplicated `FilterBar` + `ActiveFilters` + icon-only `CopyButton` SQL wiring across `Jobs`, `Definitions`, `Events`, `Alerts`, `Schedules`, and `Calendars` with one declarative 2-zone toolbar (segmented status buttons left, search + expandable `Filters` drawer + collapsible `View SQL` drawer right).
- **`DetailShell`:** unify detail header, identity strip, straight `2px` status verdict banner, freshness/actions, and error/loading handling across entity detail screens, supporting both `flat` (Job Detail book-page hairlines) and `framed` (Definition Detail uniform bordered disclosure stack) modes.
- **Break down oversized multi-concern views:** split `CalendarDetail.svelte` (~680 LOC) and `QuickSearch.svelte` (~440 LOC) into focused subfolders matching `job-detail/` and `definition-detail/`.

### 6. One TypeScript & Svelte 5 Reactivity Standard
- **100% `<script lang="ts">`:** every `.svelte` file with a script block is typed, so `svelte-check` covers every component and screen.
- **Standardize on Svelte 5 runes:** prefer `.svelte.ts` rune state modules (`$state` / `$derived`) over legacy Svelte 4 `writable`/`readable` stores (`get(...)`, `svelte-ignore state_referenced_locally`) wherever state modules are refactored.

## Recommended Incremental Execution Order

Keep the build and all test suites green at every step (no big-bang rewrite):

1. **v4 shell:** in `design/shell.css`, port the Full Operator Suite `Appearance`, pure `Acta.` sidebar + bottom `Appearance` / `«` footer, and top-right `Search` (`Ctrl K`) in the non-sticky context bar.
2. **Ledger-aware `data/` layer:** split `api.ts` into `data/{client,types,query,endpoints}`, prefix all cache keys with ledger identity, and separate host session errors from per-ledger faults.
3. **Declarative `ui/` primitives & screen slim-down:** introduce `ListToolbar`, `SqlQueryDrawer`, and `DetailShell`; port Jobs, Definitions, Events, Alerts, Schedules, Calendars, Job Detail (compact `Diagram`-first + single-line `Waterfall`), and Definition Detail (uniform bordered disclosure stack); split `CalendarDetail` and `QuickSearch`.
4. **Multi-Ledger UI:** add `GlobalOverview`, 2-column Ledger Selector popover, icon-only `17px` earth root breadcrumb (`🌐 / EU · Frankfurt eu`), and `@ledger` / bare-UUID search.
