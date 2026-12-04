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
  - Full 3-layer verification: `svelte-check` (`0` errors/warnings), pure TypeScript helper tests (`node --test`), Vitest component tests, and Playwright smoke + WCAG 2.2 AA scans in every built-in theme.

## Target Layer Map & Dependency Rules

```text
src/
├── design/             # Visual system only (zero business logic, zero fetches)
│   ├── tokens.css          # Every colour derived from a theme's inputs (--t-*), density/type tokens
│   ├── base.css            # Reset, typography, focus rings, themed <select> chevrons
│   ├── shell.css           # Fixed full-height sidebar, icon rail, host notice strip, context row, main canvas, mobile drawer
│   ├── surfaces.css        # Panels, the detail frame and its rows, 2px status rules, tables, toolbars, drawers
│   └── appearance.svelte.ts# Themes as data, the accent of each, text size, table density, timestamps persistence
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
│   ├── Page.svelte         # Heading + freshness + actions, under the context row the shell renders
│   ├── ListToolbar.svelte  # 2-zone bar: status segments left; search + Filters + View SQL toggles right
│   ├── SqlQueryDrawer.svelte # Collapsible recessed monospace SQL preview + Copy SQL + close
│   ├── DataGrid.svelte     # Keyset virtualized table + anchored bottom pager
│   ├── DetailShell.svelte  # One framed layout for every detail screen, Job Detail included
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

- **One ledger per page, named in a header:** every request goes to the host's own `/api/v1/...`, and `send()` in `api.ts`, the one place a call ends in `fetch`, names the page's ledger in `X-Acta-Ledger`. `ledger.ts` holds the ledgers the host lists (`GET /v1/ledgers`, read first and with no header) and the one the page is on, bound at load from the address's `ledger` parameter. A ledger with no name is called with no header.
- **A switch is a reload:** an address that names another listed ledger loads the page again (`followLedger` in `App.svelte`), so the query cache, open forms and pending controls of one ledger never meet another's, and no cache key carries a ledger. Only Global overview and the Ledger Selector ask several ledgers from one page, and their keys start with `fleet` and the ledger's name.
- **Isolate per-ledger faults from host-level state:** never let one ledger's `401`, `403`, `502` or refusal flip the app-wide session or offline notice. A `401` that carries the relay mark (`X-Acta-Ledger` on the response) is that ledger's, and one without it ends the host's session; the shell's heartbeat asks the host's own list of ledgers. `lib/ledgerFault.ts` maps a ledger's fault to `unreachable` / `unauthorized` / `mismatch`.

### 2. Single Source of Truth for URL State (`data/router.ts`)
- Unify route path, active ledger, namespace scope (`ns`), and list filters behind one reactive URL layer.
- A `'replace'` update notifies router, scope, and filter subscribers the same way a `'push'` does: `history.replaceState` fires no `hashchange` of its own, so `updateHashParams` dispatches one.

### 3. Ordered `design/` Modules
- `main.ts` imports `tokens.css` → `base.css` → `shell.css` → `surfaces.css` in that order, and a rule lives in the file of its layer. Adopt the v4 surface rules from `site/prototypes/design-system/` and [DESIGN.md](./DESIGN.md) as each screen is ported.
- Style every `<select>` with `appearance: none` and `background-color` (never shorthand `background`) so custom themed chevrons work consistently in every theme.
- Keep component-specific CSS minimal and avoid global selectors overriding Svelte scoped styles.

### 4. Split `api.ts` and Eliminate Duplicate Inline DTOs
- Split the 939-line `api.ts` into `data/client.ts` (HTTP transport, `ApiError`, ProblemDetails, control verbs), `data/types.ts` (shared wire interfaces), and lean `data/endpoints/*.ts` modules.
- Delete private inline row copies (`JobRow`, `DefinitionRow`, `AlertRow`, etc.) duplicated inside route `.svelte` files so every list, detail view, and quick-search probe reads the exact same wire types.

### 5. Convention-Driven List & Detail Composition
- **`ListToolbar` + `SqlQueryDrawer`:** replace duplicated `FilterBar` + `ActiveFilters` + icon-only `CopyButton` SQL wiring across `Jobs`, `Definitions`, `Events`, `Alerts`, `Schedules`, and `Calendars` with one declarative 2-zone toolbar (segmented status buttons left, search + expandable `Filters` drawer + collapsible `View SQL` drawer right).
- **`DetailShell`:** unify detail header, identity strip, straight `2px` status verdict banner, freshness/actions, and error/loading handling across entity detail screens, in one framed mode: every section of a loaded page is a row of one bordered frame, Job Detail included. The frame is shared today, in `surfaces.css` and `DetailLayout.svelte`; the header, identity strip, state, and error and loading handling are still each screen's own.
- **Break down oversized multi-concern views:** split `CalendarDetail.svelte` (~680 LOC) and `QuickSearch.svelte` (~440 LOC) into focused subfolders matching `job-detail/` and `definition-detail/`.

### 6. One TypeScript & Svelte 5 Reactivity Standard
- **100% `<script lang="ts">`:** every `.svelte` file with a script block is typed, so `svelte-check` covers every component and screen.
- **Standardize on Svelte 5 runes:** prefer `.svelte.ts` rune state modules (`$state` / `$derived`) over legacy Svelte 4 `writable`/`readable` stores (`get(...)`, `svelte-ignore state_referenced_locally`) wherever state modules are refactored.

## Recommended Incremental Execution Order

Keep the build and all test suites green at every step (no big-bang rewrite):

1. **Ledger-aware `data/` layer:** split `api.ts` into `data/{client,types,query,endpoints}`, prefix all cache keys with ledger identity, and separate host session errors from per-ledger faults.
2. **Declarative `ui/` primitives & screen slim-down:** introduce `ListToolbar`, `SqlQueryDrawer`, and `DetailShell`; port Jobs, Definitions, Events, Alerts, Schedules, Calendars, Job Detail (compact `Diagram`-first + single-line `Waterfall`), and Definition Detail, each in the one framed layout; split `CalendarDetail` and `QuickSearch`.
3. **Multi-Ledger UI:** `GlobalOverview`, the Ledger Selector, the icon-only `17px` earth root breadcrumb (`🌐 / EU · Frankfurt eu`), and `@ledger` search, where a bare reference asks the page's ledger.
