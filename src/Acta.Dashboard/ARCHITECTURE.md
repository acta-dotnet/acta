# Acta Dashboard frontend architecture

How the source of `src/Acta.Dashboard/DashboardApp` is laid out, and the conventions its code keeps.
[DESIGN.md](./DESIGN.md) says how the screens look and behave, and [CONTRIBUTING.md](../../CONTRIBUTING.md#dashboard-development) how to build and test them.

## Delivery

- The build is one JavaScript file and one CSS file, embedded in the `Acta.Dashboard` assembly.
  `vite.config.ts` says why, and `scripts/size-budget.mjs` fails a build with more files or over the size budget.
- The host writes a `<base href>` into the page, a reverse proxy's path base included, so every URL the app builds is relative to it.
- The screen and its state are in the address's hash, so the host serves one page.
- The page's content security policy takes scripts, styles, and connections from its own origin only.

## Layout

```text
src/
├── main.ts          # Applies the stored appearance, imports the stylesheets, mounts App
├── App.svelte       # The shell: sidebar, context row, host notices, and the screen the route names
├── api.ts           # Every request, its errors, the session's state, and the shared wire types
├── query.ts         # The one QueryClient, the cache keys, shared queries, and permission checks
├── polling.ts       # Refetch intervals, and the pause that stops the polling
├── ledger.ts        # The ledgers the host lists, and the one the page is on
├── router.ts        # The hash read as a route, and its parameters
├── routes.ts        # The screens, their navigation entries, and the links to them
├── scope.ts         # The namespace scope, held in the hash
├── urlFilters.ts    # A screen's filters, held in the hash
├── format.ts        # Numbers, durations, sizes, and times as text
├── time.ts          # The clocks that relative times read
├── design/          # The stylesheets every screen shares
├── theme/           # The themes as data, the stored appearance, and whether the sidebar is collapsed
├── lib/             # Helpers with no markup: refs, SQL text, event facts, control calls, ledger faults
├── components/      # What the shell and the screens draw with; grid/ is the lists' table, calendar/ the calendars' parts
├── routes/          # One file for each screen, with definition-detail/ and job-detail/ for their panels
└── test/            # The harnesses that mount a component for a test
```

- `fetch` is called in one place, `send()` in `api.ts`.
  A read goes through `api()`, as a rule in a TanStack query whose key `query.ts` makes, and a control goes through `controlRequest`, which sends the confirmation header.
- The modules in `lib/` and at the root of `src/` import no `.svelte` file, `main.ts` apart, so `node --test` loads them without the Svelte compiler.
  A component keeps logic worth testing in a `.ts` file beside it, as `jobControlState.ts` is to `JobControls.svelte`.
- A wire type that several files read is in `api.ts`, or in `routes/job-detail/types.ts` for a job; a list declares the row it draws.

## Ledgers

- **One ledger per page, named in a header.**
  Every request goes to the host's own `/api/v1/...`, and `send()` names the page's ledger in `X-Acta-Ledger`.
  `ledger.ts` holds the ledgers the host lists (`GET /v1/ledgers`, read first and with no header) and the one the page is on, bound at load from the address's `ledger` parameter.
  A ledger with no name is called with no header.
- **A switch is a reload.**
  An address that names another listed ledger loads the page again (`followLedger` in `App.svelte`), so the query cache, open forms, and pending controls of one ledger never meet another's.
  Only Global overview and the Ledger Selector ask several ledgers from one page, and only their cache keys carry a ledger: `fleet`, then its name.
- **A ledger's fault is its own.**
  A `401` that carries the relay mark (`X-Acta-Ledger` on the response) is that ledger's, and one without it ends the host's session.
  The shell's heartbeat asks the host's own list of ledgers, and `lib/ledgerFault.ts` turns a ledger's error into the word a screen shows.

## The address

- The hash holds the route, the ledger, the namespace scope (`ns`), and a screen's filters, so a copied address opens the same view.
- `updateHashParams` changes the parameters.
  `history.replaceState` fires no `hashchange`, so a `'replace'` update dispatches one, and the route, the scope, and the filters follow it as they follow a `'push'`.

## Screens

- **A list** is a `Page` with a `ListToolbar` over an `ActaGrid`.
  The toolbar holds the list's main choice, its search, and the drawers for its lesser filters and, where it offers one, its SQL; the grid reads the pages, virtualizes the rows, and draws the pager.
- **A detail screen** is a `Page` with its sections in a `DetailLayout`, one bordered frame, and `FocusDisclosure` for what opens on request.
  The header, the state, and the loading and error handling are each screen's own.

## Styles

- `main.ts` imports `tokens.css`, `base.css`, `shell.css`, and `surfaces.css` in that order, and a rule lives in the file of its layer: the variables, the bare elements, the shell, and what screens draw on.
- A component's `<style>` block holds the rules for what that component alone draws.
- Every `<select>` draws its chevron as a background image, so a rule that colours one sets `background-color`, never the `background` shorthand.

## TypeScript and state

- Every `.svelte` file with a script declares `lang="ts"`, so `svelte-check` covers it.
- Components use Svelte's runes, and shared state that changes while the page is open is a store from `svelte/store`.

## Tests

- `*.test.ts` files run under `node --test`.
  The `test:helpers` script in `package.json` lists them, so a new one is added there.
- `*.component.test.ts` files run under Vitest in jsdom.
- `e2e/` holds the Playwright smoke suite, which runs against the built bundle and scans every screen for accessibility in each built-in theme.
