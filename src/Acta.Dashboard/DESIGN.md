# Acta Dashboard UI and UX specification

This is the maintained UI and UX specification for Acta.Dashboard and its DashboardApp frontend. Use it when building new screens, changing existing interfaces, and reviewing dashboard changes.

Keep this specification in source control alongside the project. Update it whenever a design decision is adopted or revised, together with the implementation and its verification.

The approved visual and interactive reference prototype lives at `site/prototypes/design-system/` (`index.html`, `tokens.css`, `styles.css`, `app.js`, `data.js`). Frontend layer boundaries, file organization, and refactoring conventions are defined in [ARCHITECTURE.md](./ARCHITECTURE.md). Implement shared patterns through the `design/`, `data/`, and `ui/` layers and keep conventions consistent across overview, lists, forms, and detail screens.

## Direction

Acta should feel calm, technically precise, modern, and readable. Focus is the dashboard's interface model, with clear hierarchy, contextual actions, full-width detail pages, and information revealed when needed.

- Use flat surfaces, fine borders, and restrained depth.
- Use one surface model: crisp single-layer visual panels on Overview and main list grids, and on every detail page one bordered frame whose rows are that page's sections (see Focus detail pages), so structure stays scannable without visual clutter.
- Draw status banners and verdicts with a flat straight 2px vertical semantic rule directly on the canvas — never thick `border-left` rules on rounded boxes or left-edge inset bars on table rows, which curve awkwardly at rounded corners.
- Keep typographic weight calm: 400 for body copy and 500 for headings, labels, and metric figures.
- Give status, the current problem, and the relevant next action the strongest hierarchy.
- Make secondary information available through clearly named disclosures.
- Preserve the operational meaning of every status, permission, control, and read.
- Use an 8px spacing rhythm, a 44px default table row rhythm, and consistent line icons. A theme sets the corner radius, 8px unless it says otherwise: a panel takes 2px more, a control 1px less, and the smallest parts 3px less.
- A table row's height follows text size and table density: 38px, 44px, and 50px for `Small`, `Default`, and `Large` at `Comfortable`, and 6px lower for each at `Compact`. A list row holds one line and stands at that height whatever the line holds: an in-row button stands at the 24px target floor, a control taller than the text beside it gives the difference back in margin, and a second fact joins the first on its line. A row is taller only where its content is meant to take the room: a cell whose prose wraps, as a message or a reason does, a row that holds a form field, and a row whose stored value is opened in place.
- Use one lightweight outline icon family throughout the dashboard. Keep the copy glyph slightly finer and smaller.
- Keep animation minimal and respect reduced-motion preferences.

## Colors and themes

- The main website supports light and dark themes. Paper was removed from the website.
- A dashboard theme is data: a name, a base colour and a short list of accents, and where it wants them a surface, a sidebar, an ink, the five status colours, a trouble tint, a corner radius and a serif face (`src/theme/themes.ts`). `design/tokens.css` derives every other colour from those inputs, so every theme has the same component structure. No rule is written for one theme or for one face: a theme that needs a look of its own gets a field every theme can set, or a derivation every theme takes.
- The built-in themes are named for Slovenian places and listed dark first: **Črna prst** (neutral carbon, and what a page with no usable choice shows: `#0D0E11` canvas, `#15161A` surfaces, `#101114` sidebar, `#E5E7EC` text), **Jadran** (deep blue: `#090E18`, `#0F1624`, `#0B111D`), **Korita** (dark teal: `#031113`, `#031A1D`, `#041416`), **Triglav** (daylight: `#FFFFFF` canvas and surfaces, `#F4F6F9` sidebar, `#172031` text), **Kras** (warm paper under dark umber ink, set in the reading serif: `#F4EEE2`, `#F8F3E9`, `#E7DFD0`, `#2C241C`) and **Soča** (pale river green: `#E7F6F2`, `#F5FCFA`, `#D6ECE6`).
- The three dark themes stand on one ground: the same lightness for the canvas, for the sidebar a step above it and for the surfaces a step above that, each in its own tint. A change of dark theme changes colour and never contrast. The steps are small and the tint is faint, so a panel reads as a sheet on the page and not as a lit box.
- A theme's scheme, dark or light, follows from its base and sets how the rest is derived. Muted text is the ink mixed toward the canvas (66% ink on a dark theme, 72% on a light one). Panels, hovers and the recessed ground are small mixes of the ink, or of white, into the canvas. Hairlines are the ink at 7%, 11.5% and 19%. A wash is its colour at 12% on a dark theme and at 8% on a light one, where dark text has less contrast to give away.
- One colour mixed into another is mixed in `oklab`; a hairline and a wash are their colour made part transparent. Where a browser reads one colour from another (`oklab(from ...)`), a theme that names no ink takes one from its base, and a filled control takes its accent at a fixed lightness; the plain mixes stay as what an older browser shows.
- The trouble tint (`--badge-bad-bg`) is the failure colour mixed into a neutral near-black or near-white, not laid over the panel: over a teal panel a red wash cancels to grey.
- The prototype predates this engine. Its theme list, its accent set and its `Match OS` switch are superseded by this section.
- No dashboard theme draws ambient radial gradients, corner arcs, or decorative glows behind operational data. Keep soft shadows strictly for floating menus and dialogs, and for the capsules of the lineage diagram, whose stage and dot grid are a drawing surface, not a decoration behind data (see Job lineage).
- A light theme's body text, code, labels, and technical values must remain dark enough to read comfortably.
- Website light code samples follow the readability of a Visual Studio light palette.
- Each theme carries its own accents and remembers the one chosen for it; the first is its default. Primary filled buttons use a satin deep tone of the accent (`--accent-solid`) under a near-white label (`--on-accent`), or the fill and the label an accent names for itself, as the pale `Steel` of the dark themes does with dark ink. Every pairing clears WCAG AA (`>= 4.5:1`) with zero neon glare.
- What stands on the accent's wash (`--accent-soft`: a chosen segment, an open toggle, the calendar version on show) is set in ink, in the accent, or in a status tone. Muted text does not read there.
- Status badges in every theme use a quiet leading dot + neutral text idiom: a crisp 7.5px semantic circle (or hollow ring for neutral states) beside neutral `--ink` text, with no pill border or tinted pill fill. A calendar version's badge keeps its status mark in the dot's place, in the same tone.
- The five status colours differ in lightness as well as in hue, so no two read alike to an eye that cannot tell red from green. Success, warning and failure are also set as text, and read at 4.5:1 on every surface that carries them, their own wash on the canvas included. Running and held are a dot, a wire or a mark, and read at 3:1.
- Anvil uses the same visual refinement with a white-only theme.

## Typography and brand

- Use a modern sans-serif stack led by Inter or Geist, with system fallbacks (`Segoe UI Variable Text` on Windows 11), set at weight 400 for body copy and 500 for headings and metric values.
- A theme may ask for the reading serif (`Sitka Text` on Windows, `Iowan Old Style` or `Charter` on macOS, then `Cambria`), which sets all but code and identifiers. A serif theme's figures are lining and tabular throughout, since a serif's old-style zero reads as the letter o; a rule that asks for tabular figures asks for lining ones too, so none is written for the serif.
- Reserve monospaced typography for identifiers, expressions, code, and payloads.
- Use tabular numbers where values are compared.
- Keep the Acta mark aligned optically with the wordmark's capital height.
- The dashboard's wordmark closes on a dot in the accent colour, drawn as a shape on the baseline. Set as a full stop, a dot that small loses its colour to a screen's text smoothing.
- Align the website header and footer brand to the same horizontal position.
- Every website page carries the same header and footer, and one 1328px frame holds the header, the content, and the footer, so nothing moves between pages. The benchmark page is generated with that frame.
- Theme controls must preserve scroll position.

## Application shell

- Use a seamless edge-to-edge split with a full-height fixed 248px sidebar that never scrolls with the main content canvas, separated by a single 1px vertical hairline with zero outer frame margins or nested viewport boxes.
- Keep the grouped Operate, Configure, and Admin navigation with zero counts or numeric badges in the navigation rail.
- Highlight the active navigation item with a subtle accent wash (`--nav-active-bg`) and full-contrast ink text.
- Keep the `Acta.` brand area clean at the top of the rail with no subtitle underneath; pin the single-row sidebar footer to the bottom of the full-height rail with `Appearance` left-aligned on the left, led by a small rhombus in the accent colour (a circle would read as a status dot), and a quiet icon-only double-chevron (`«` / `»`, `Collapse sidebar` / `Expand sidebar`) on the right (stacking `»` directly above the Appearance rhombus when collapsed).
- Provide a Full Operator Suite inside the `Appearance` popover, with no heading bar over it: `Theme`, a list of the themes in a dark group and a light group, each row an `Aa` tile drawn in that theme's own sidebar, sheet, ink, face and chosen accent beside its name; `Accent`, the rhombus swatches of the theme on screen with the chosen one's name, always present so nothing under it moves from theme to theme; `Text size` (`Small`, `Default`, `Large`), `Table density` (`Comfortable`, `Compact`), `Timestamps` (`Relative`, `UTC`, `Local`), and `Restore defaults`.
- No switch follows the OS. A first visit takes `Triglav` where the OS asks for light and `Črna prst` otherwise, once, and `Restore defaults` asks again.
- Open tabs follow each other: what one stores, the others show at once. A tab that kept its own settings would write them over a theme saved in another.
- A user adds themes of their own as JSON. `Copy` over the list puts the theme on screen on the clipboard. `New` opens an editor in the list's place, at the list's height so nothing in the popover moves, on a copy of that theme under a free name, selected whole so a paste replaces it. `Load .json` reads a file into it, `Cancel` or Escape closes the editor alone, and `Save` lists the theme in its scheme's group, after the built-in ones and by name, and shows it. A custom row carries quiet `Edit` and `Remove` icon buttons, in the Tab order while its theme is the one on screen; an edited theme keeps its place under a new name. There are no colour pickers and no radius control: a theme's fields live in its JSON.
- An import reads every colour as `#rrggbb` or `#rgb` and refuses anything else by the field's name, in the editor and only on `Save`. It takes the scheme from the base, never from the file. An optional colour that would not read at 4.5:1 is left out and derived, and the theme is kept: an ink, a surface or sidebar of the other scheme, a status colour, a trouble tint, an accent's own fill and label. A built-in theme's name takes a number, a custom theme's name takes that theme's place, a browser keeps at most 16 custom themes, and a name is cut at 32 characters and drawn as text on one line.
- Stored appearance that cannot be read never breaks the page. Settings that are not settings, and a theme that no longer exists, show `Črna prst`; an accent a theme does not have shows that theme's first; and each setting that still reads is kept.
- When multi-ledger fleet navigation is enabled, omit a redundant `Global overview` sidebar row: clicking the `Acta.` brand mark, the icon-only `17px` earth root breadcrumb (`🌐 / EU · Frankfurt eu`, `aria-label="All ledgers"`, with no cylinder icon before the ledger name) in the top context bar, or the `Global overview` footer link inside the 2-column Ledger Selector (`Name` and `State` in column 2) returns to Global overview, which renders `🌐 All ledgers` in the context bar and visual KPI cards over a bordered fleet table with expanded attention sub-bands. On single-ledger hosts, the earth root crumb is omitted and `Acta.` links straight to `Overview`.
- Place the `Search` (`Ctrl K`) command trigger in the upper-right of the page context/breadcrumb row so the left rail stays dedicated to navigation and scope and search remains reachable when collapsed or on narrow screens. Let the context/breadcrumb row scroll naturally with the main canvas — do not add a fixed or sticky top bar.
- Lead the context row with a `Read only` mark on a host whose controls are off, then one link from a detail or a form back to its list. On narrow screens the row starts beside the navigation toggle, a host notice makes room for the toggle instead, and the open drawer carries the toggle beside it so it never covers the brand.
- Render host-level `Offline` and `Session ended` notices as a slim (`~38–40px`) calm tinted strip pinned to the top of the main pane only — never spanning over or pushing down the fixed full-height left sidebar, and never using a solid bright red/amber fill. Use a soft semantic wash (`--bad-bg` for offline, `--warn-bg` for session ended), a subtle `1px` bottom hairline (`color-mix`), a leading status dot beside crisp neutral `--ink-heading` text (`Backend offline · Dashboard process is not responding — reconnecting automatically.` with a quiet `Retry` button; `Session ended · Reload to sign in again.` with a `Reload` button). Per-ledger connectivity or auth faults on multi-ledger hosts stay scoped to the affected ledger's screen/row (straight `2px` rule) and never trigger the host-level strip.
- Preserve namespace selection, search, sidebar collapse, mobile navigation, and keyboard access.
- Share typography, surfaces, borders, action styles, and spacing across overview, lists, forms, and details.
- Keep content readable at desktop widths and usable on narrow screens and larger text settings.

## Focus detail pages

- Use one full-width content column (no narrow `max-width` cap). Every detail page, Job Detail included, is built the same way: its sections are the rows of one bordered frame, ruled off from each other by hairlines. A row is a section that is always open or a named disclosure, and no section draws a box of its own, inside a row or outside the frame. A page that gains or drops a section keeps its shape. A page that is loading, was not found or could not be read has no frame: one panel says so.
- Definition Detail's rows are `Effective policy` and `Performance`, both open until closed, then `Policy overrides`, `Tags`, `Change history`, and `Metadata`, which holds the contract, so none reads as visually different from its siblings.
- A page that is one form (Enqueue job, Register tenant) is the same frame: the form is an open row, and the note on what sending it does is an open row under it, read with the form and never behind a disclosure.
- A row's text starts at one edge: a disclosure's chevron hangs before its title, its hint follows the title, and an open section's heading stands where a title would. A disclosure's title is its section's heading, and the body under it repeats no heading of the same name, shown or hidden. On a narrow screen the edge is the frame's own: a section's content and a disclosure's chevron start there, and only a disclosure's title stands after its chevron. A disclosure inside a row's body is a ruled line of that body, not a second frame. The frame is not clipped, so a card that a row floats is never cut, and a summary's focus ring lies inside its row.
- Show the entity name once as the page heading.
- Put status, scope, and a compact reference directly under the heading.
- Present the current state or problem before secondary facts, framed by a straight 2px vertical semantic rule rather than a boxed card. It stands on the canvas above the frame, never as a row of it. A page says its state there, once: the identity row above it names where the entity lives and its reference, and carries no badge for a status the block states. The block's heading carries the status in the word its list and filter use: a dead worker reads "Dead: the worker is offline".
- Keep a relevant primary action beside the state when one applies.
- Put secondary and destructive actions in a compact Actions menu in the page header. Preserve confirmations and audit-reason requirements.
- Hide action controls that do not apply or that the operator cannot use. Once an operator could act on a page, keep its controls mounted, so a request refused by a revoked permission still shows its message.
- Show the outcome of an action started from the Actions menu beside the state, never only inside the menu, which may be closed.
- A control rendered in two places, beside the state and in the menu, shares one in-flight guard: a pending request disables both.
- The menu leaves out only the action the state panel actually shows. When the panel holds something else, such as a failed child or a signal sender, the menu keeps every control.
- Keep a confirmation's own clicks and Escape inside it, so the menu that opened it stays open and focus returns to the opener.
- Use named disclosures for activity, stored data, tags, policy editing, metadata, and technical details.
- Tags are a disclosure of their own on every entity page, just before the technical details, with the tag count as its hint. Operators label and find work by them, so they never hide among identifiers. Leave the disclosure out when the entity has no tags and the operator cannot add one.
- Render schedules, checkpoints, lineage, and bindings only when relevant data exists.
- Keep related links as a compact footer row of subtle outlined jump chips with trailing diagonal arrows (`↗`). The arrow is drawn, not written: it is no part of a link's name.
- Keep explanatory copy close to the control or fact it explains.
- A choice among a few views is a row of native radio inputs drawn as one joined, bordered control and named by its visible label. The chosen one carries weight, a tint, and an underline, so the choice never rests on colour alone.
- Avoid large circular status emblems and repeated status panels.

## References and dates

- Use one compact display format consisting of the type without its underscore, an ellipsis, and the final eight hexadecimal digits. Examples include `job…72c9e1a4`, `wrk…72c9e1a4`, and `alr…72c9e1a4`. Render references in neutral ink at rest (with muted type prefix and ellipsis) and shift to accent on hover so technical IDs never compete visually with job names or status indicators.
- Keep full references available on hover, through accessible labels, full-value inspection, and copy controls.
- On a named ledger a reference is an address: the reference, `@`, and the ledger's name, as in `job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu`. Its compact label is the bare reference's, `job…72c9e1a4`. Its card shows the whole address, its accessible name is the whole address, and its copy control copies it.
- Copy the complete reference as the server gave it, including its underscore and any address. Use it as given in navigation, API calls, and search.
- Copy SQL takes a reference's bare identity, so an address and its bare reference copy the same statement.
- Stored text, such as an event's details, its actor, or a checkpoint's name, holds the bare reference. A comparison between a reference from the API and one read from stored text ignores the ledger name.
- Treat the condensed text as a display label. Eight trailing hexadecimal digits can collide. Keep the complete identifier available to inspect.
- Show copy controls on hover and keyboard focus, and keep them visible on touch screens.
- Use a small, light-outline copy glyph. Keep its visual weight below the reference text, and centre it on the reference's digits, beside the compact reference and in the full-reference popover alike.
- Schedules currently use readable namespace, job, and schedule names as their public keys.
- Put Created, Modified, row versions, correlation keys, and other audit metadata in technical details.
- Show operationally relevant times such as deadlines, heartbeats, and next runs near their context.
- Show relative times by default, and honor the operator's `Timestamps` preference (`Relative`, `UTC`, or `Local`) across lists and details while keeping the exact timestamp available on hover and through keyboard-accessible inspection.
- A time an operator types (the Events feed's `From` and `To`) is read in the zone the page writes its times in. The list's note line names that zone once, with the drawer shut or open, and is each field's accessible description; the field and its chip are labeled `From` and `To` alone. On a narrow screen such a field takes the row under its label. The address and the SQL keep UTC, so a copied link names one instant to every reader.
- A time's card states the instant in the browser's zone and, marked `UTC`, the value as the API returned it: for a stored time, the database's own.
- A time written out is the date and time in the chosen zone: `2026-07-15 06:26:52Z` in UTC, and `2026-07-15 12:11:52` in the browser's zone, with no offset, which is noise repeated down a column. Its card names the zone and adds how far away the instant is. A sentence that states one instant on its own names the zone in it, as in `due 2026-07-15 12:11:52 +05:45`. A time beside an instant that is already written out stays a distance, and a page that states a zone states the one its times are written in.
- A compact reference or time opens its full value in a small card just below itself, never in the middle of the screen. Resting the mouse shows the card, and leaving both hides it; a click, a tap, or Enter pins it until Escape or a click elsewhere.
- Inspectable references and times grow their hit area to the 24px target floor without changing the line they sit on, and add no space before the punctuation that follows them. A copy control does the same around its glyph.

## Job detail

- Use the Focus single-page structure.
- Show failure reasons, active waits, deadlines, blocked dependencies, and useful recovery actions near the top.
- Say a job's state once. The status sentence names the wait and when it times out, so no line beneath it repeats them. In the lineage's child inspector a sentence that only repeats the badge beside it, such as "Succeeded.", is left out, and one that says more stays.
- An executing job past its lease, whose worker stopped heartbeating, carries a "Lease lapsed" mark in its identity row, in small text in the warning colour, so it does not pass for a live one until crash recovery reclaims it.
- Show a successful result prominently when one exists.
- Collapse Activity, stored input and checkpoints, attached schedules, and technical details independently.
- Keep execution history and timeline filters available within Activity.
- Draw the activity timeline as the website draws its execution record: a soft round mark for each event, a hairline between two marks that touches neither, the event's title in the running weight with its reason beneath, and the time with the event's code at the right. Name each execution ("Execution N", never "Attempt N": the number counts claims, so a resume or a bounce adds one) in a plain line above its events. The mark alone carries the tone, and only the newest settled outcome takes a solid mark.
- Under an execution's name, one line lists the steps that execution began, each name in the running weight: a step that succeeded with a check and its word for a screen reader, and one with no success with "started". The page places a step by the execution number its row keeps, never by its times, since two workers' clocks need not agree. A step whose outcome a later execution recorded, as when a worker died inside it and the next execution finished it, says so after its mark, "send-receipt ✓ · recorded in execution 2", and appears under no other execution. A step is never drawn as failed, since the execution's error may have come from code between steps, and a step reused from an earlier execution is not listed again. A step whose execution has no events in view appears only in the Evidence list. The steps are the first page of the job's steps read, read with the timeline, again when the job's read says they may have changed, and on a refresh the operator asks for, since a step's start does not touch the job; never on a poll of their own. A line past eight steps keeps the newest eight, so an unfinished last step stays beside the execution's error, and folds the earlier ones behind "+N earlier" at its start, a button that unfolds them in place and folds them again.
- A step's name opens its idempotency key in a small card just below it, as a compact reference opens its full value: the whole key in monospace with the copy control a reference's card has. The line shows no key itself. Each name is a target grown to the 24px floor, so the rows of a wrapped line stand 8px apart and no target covers the one above it.
- An event the job's own handler caused, such as a state reset, records the job's ref as its actor; the timeline reads it as "by the job", never as the ref. A child's landing links to the child its details name.
- Showing execution history puts the execution summaries in focus. Walking an execution returns to its filtered event timeline.
- Preserve existing section and execution deep links by opening their matching disclosures.
- Keep input update, signals, clone, tags, incident copying, and all existing job controls available under their permissions.
- A stored payload, the input, the result, or a checkpoint's value, is shown one way: a tools row over a body box. The job's read states its format and size, and its body is read from its own route only at or under the display limit: JSON as its exact text, any other format as a hex preview. Over the limit, by the job's read or by the answer's own length, nothing is held and the line reads "Payload is 400.0 KB; too large to display." with its Download right after it. An answer that is neither of the two payload shapes is an error with Retry, never bytes on screen.
- Every payload that exists offers a Download link named for what it saves ("Download result"), a plain link to its route, so the browser streams the file and the page never holds it. Copy and Edit act only on a body that is current.
- The result is read as the page appears; its box holds the loading line at the height of a short body, so a short result lands without moving anything and a long one grows the box once. The input is read when the stored-data disclosure first opens. Each is read again when the job's read says it may have changed, and the previous body stays in view, without Copy or Edit, until the newer one lands.
- The input editor opens only on an input whose body was read, keeps its draft while a newer body loads, and saves as a compare-and-set on the version that body was read at; a conflict keeps the draft open and says so. An input past the limit says it is too large to edit here.
- A checkpoint's row states its value's format and size, with its Download beside them. The value is read only while its row is open, again when a poll brings a newer write, and a reopened row shows the last value read while it catches up.
- A finished job's signal, or a permanent job's between firings, clears from its row in the checkpoints panel behind a confirmation; a system job's signals carry no Clear. Once the job has shown checkpoints the panel stays, so clearing the last one keeps its outcome in view.
- Preserve permanent-job firing and attempt-budget semantics. A retrying job states its budget beside its failures: "fails permanently at N", or "each firing gets N attempts" on a permanent job.
- When a job turns terminal, the timeline reads its newest events once more, since the last poll can precede them.
- A not-found page names the reference that was requested. When the server's answer says what may have happened to a job that held that ref, when the ref was minted and the causes that fit, the page shows that sentence after it. A panel whose read finds the job gone reads the same way: "Job not found.", then that sentence. A job, worker, or alert page opened by a reference addressed to another ledger keeps its ordinary heading and shows the server's own sentence on the refusal where the not-found line stands, with no Retry, since the server refuses it the same way every time.

## Job lineage

- Pair a **Diagram** view (primary, default) and a **Waterfall** view (secondary) behind a one-click segmented toggle, persisting the operator's choice.
- In `Diagram`, render the current job ("This job") and direct children as HTML capsules linked by Cubic-Bezier SVG curves colored by child state at a compact intrinsic width (never stretched across the full viewport). Each child is a real, selectable button. This job's capsule is not a control: the page is its detail, and the lineage path leads back from an explored branch.
- Stand the diagram on a recessed stage (`--recessed`, a hairline border, the panel's radius) with a faint dot grid at an 18px pitch, so a capsule reads as a figure on its ground in every theme, a white capsule on Triglav included. A capsule carries a tight shadow and a 1px top highlight, a little deeper on hover, in every theme.
- A wire ends in a 3px port where it leaves the parent and where it enters its child, in the wire's tone; the parent's port takes the most pressing tone among the wires drawn. A wire with nothing to report, to a child that succeeded or has not begun, is drawn at half strength.
- An executing child's wire is dashed and stands still. Nothing in the lineage moves by itself: a state that lasts is drawn, not animated.
- A capsule's two lines are the name and the status, then the job name and the compact reference; capsules are equally tall at every text size, so a wire meets the middle of its capsule's edge.
- In `Waterfall`, pair a clean single-line indented execution tree (leading status dot + child name) with full-width synchronized proportional span bars derived from `createdAtUtc` and `modifiedAtUtc` (and live elapsed time for active children), with full details in the selected-child strip below. The status word follows its dot at one width, so the names stand in a column. Bars share one axis over the lines drawn, which begins with this job; a job that has not finished runs to now and ends in a round head. A bar takes its place at once, with no easing, one of no length still shows where it lies, and its length is written beside it in two figures.
- Include a 4px segmented proportional progress bar, settled children first, `All` / `Problems` / `Active` filter pills with their counts once a job has more than four children, and smart `Collapse succeeded` clustering whenever 3 or more children have succeeded: they are drawn as one capsule or line. Opening it shows every one of them, past the line limit too, and moves keyboard focus to the first. Under a filter that keeps no succeeded child, `Collapse succeeded` is not offered.
- The selected child is always drawn on its own: no filter hides it, no cluster takes it, and `Show more` does not cut it, since its inspector stays open while its status moves.
- Make failed children easy to spot and inspect.
- Show ancestors as a navigable path. An explored branch's path starts below this job: the API lists ancestors farthest first.
- Lead every child node with the name its parent gave it, then its job name and compact reference, since siblings often share a job name. A wait on a child names it the same way.
- Inspect a child's real state within the page and load its details on demand. A changed parent read refreshes the inspected child and the explored branch.
- Allow drilling into descendants and returning through the lineage path. Inspecting this job's failed child leaves an explored branch.
- Use a readable vertical stack on narrow screens: in the diagram the children stand under their parent, joined by one rule, with no wires; in the waterfall a job takes the whole line and its bar the line under it, beside its length. There the name a parent gave tells its children apart, and a child without one keeps its compact reference.
- State when an API read is capped. Derive descendant information from actual reads.

## Other detail screens

- Schedules emphasize their expression, time zone, current state, and next occurrence. A paused schedule's status is the badge alone, and its release (`resumes` and the time, or `until resumed`) stands once, where the next occurrence would. Advanced delivery policy and editing use disclosures. An active schedule whose evaluation is past due by more than the Overview's schedule-lag envelope leads with "Overdue for evaluation".
- Calendars emphasize the shown definition and forecast. Keep version navigation compact and show bound schedules when present. The state says which version is current, or in the warning tone that none is, and, where the shown version is a draft the operator may publish, what the publication changes and the `Publish` action under it. The forecast marks a window the shown version adds or removes with the word (`added`, `removed`) at the row's end, so the mark never rests on colour; the row is tinted as a flagged row is, with no edge bar, and a removed window's time is struck through. Where no version is current nothing is marked: every window would be.
- Definitions emphasize effective policy and recent performance. Place the full override editor, contract, and supporting metadata behind disclosures. A retention of 2,147,483,647 seconds, what `JobRetention = "never"` stores, reads "never".
- Workers emphasize health, heartbeat, and execution capacity. Keep process identity, exact audit times, and runtime versions in technical details.
- Alerts emphasize the incident and acknowledgment or resolution. Show delivery problems clearly and keep routine delivery metadata secondary.
- Namespaces and tenants emphasize current availability and human context. Use disclosures for editing and supporting metadata.

## Lists, tables, and overview

- Preserve filtering, sorting, paging, selection, virtualization, bulk controls, export, and navigation behavior.
- Use a calm 2-zone single-row toolbar above list grids: direct segmented status buttons on the left (e.g. `All | Failed | Executing | Ready | Paused | Succeeded` plus a compact `More…` picker for rarer statuses on Jobs; `All | Active | Retired` on Definitions) and a right-aligned search/jump input plus quiet `Filters` and `View SQL` toggles on the right. Every list carries `Filters`.
- Tuck secondary filters (such as correlation ID, tags, and idempotency key lookup) into an expandable drawer under the toolbar triggered by `Filters`, and reveal the live-formatted operator-view SQL query in a recessed monospace drawer triggered by `View SQL` with `Copy SQL` and close (`×`) controls (shared across Jobs, Events, Schedules, and Calendars) instead of a bare copy icon. On a narrow screen the drawer's sentence wraps and its two controls keep one line.
- The search input filters by the list's name, and on Jobs it opens a pasted job ref instead: the one place a ref is pasted. The Jobs drawer's `Idempotency key` field looks a key up and opens its job, and takes nothing else. The filters in force stand as chips in the `Filters` drawer, under its fields, each removing its own filter, with the one `Clear all` and `Copy link`; with none in force the drawer says so.
- A choice a list is never without is not a filter: Alerts' state, which has no `All`, and Schedules' `Live` or `All` are not counted on the toggle, have no chip, and `Clear all` leaves them as chosen. What can be taken away is a filter, the Jobs `View` that a navigation link sets among them.
- Only the `Filters` toggle shows or hides filters. A choice made in the row, a scope picked, or an address that carries filters opens nothing and moves no row of the table: the toggle lights and carries the count of every filter in force, the scope among them.
- Where a window is too short for both zones on one row, the search narrows first, and then the end zone takes a row of its own. On a narrow screen each zone takes its own rows, and the segments break into rows of equal width.
- A list's standing help is one muted line under the toolbar's row. What a list announces there (the Events feed's new-rows pill) ends that line, so its arrival moves nothing. A second choice that is one picker (the Alerts severity floor) stands beside the segments.
- A list's table scrolls inside its panel while the window is tall enough. In a window too short for a handful of rows between the toolbar and the pager, at any width, the list keeps that room and the page scrolls to the pager.
- A list's panel is flush: its toolbar, its table, and its pager are bands that reach the panel's edges and pad themselves, and the table's outer cells start and end where the bands' text does.
- Anchor bottom pagination inside each list panel (`<` / `>` standing together as a pair, page indicator, `Page size`, `Showing first N · more available`, and on-demand `Calculate exact count`), and style every `<select>` with themed custom chevrons (`appearance: none` + `background-color`) in every theme.
- Left-align row-header cells (`tbody th`) cleanly under their column headings; use low-contrast row separators and clear column headings. A table's column headings stand on a band of the subtle panel colour, the pager's, and its rows on the panel's own. Highlight flagged rows with a uniform soft semantic tint rather than a left-edge inset bar. The tint stays under the pointer, and on a narrow screen it is the card's. A table whose every row would be flagged, as the Overview's failed jobs, flags none.
- Keep technical references consistent and long text safely inspectable.
- Tell a system job by its reserved `sys.` prefix, set in the muted tone before the rest of the name, as a reference's type is. Put no mark after a name in its cell: text of varying length gives it a different place on each row, and the column's ellipsis hides it first.
- The events feed names each event's subject by its public identity: a job, a worker, or an alert by its compact reference, linking to its page, and a namespace, tenant, definition, or calendar by its name or `namespace/name` path, which links nowhere and opens in full in its card. A subject whose row is gone reads its kind and internal id, dimmed (`job #4242`).
- A table never scrolls sideways for one long value. The value ends in an ellipsis on its row and opens in full in its card.
- A list's row actions stay in view at a 1440px window. Its prose cell gives way first: an alert's title and message share one cell that ends in an ellipsis, and the alert page shows both whole.
- A list's name column gives way first and keeps twelve characters in any font: where the other columns need more room than the window has, the table scrolls sideways and the name still reads.
- Use compact empty-state rows with an icon, heading, and short message.
- Use small section icons for Workers and Outbox relays.
- Give operational problems prominence while keeping healthy and empty states compact.
- A metric card says which way its value is moving with an arrow in its icon's place, and how far in its hint. A screen reader reads a link's hint as its description; a card that is no link carries the same words hidden in its label. The direction puts nothing beside the value: words there wrap under a long value and lift it off the line its neighbours share. The arrow takes the card's tone as the icon does and no colour of its own, and a value that only jitters shows none.
- Freshness is one framed instrument of cells parted by hairlines: reload, then pause, and before them a status cell only for a state worth reading. Beside a page's action it takes that action's height. It is never a ticking counter. A view that polls in good order shows no status at all: the two buttons already say it is live, and a mark that is always there, moving or still, is noise in the corner of the eye. While a read is in flight reload turns; a read that answers at once never starts the turn. A state worth reading is a dot beside its words: hollow and muted for `Paused`, solid in the failure colour for `Update failed`, `Offline · 2m ago`, and `Session ended`. Keep the offline freshness copy compact, with the full timestamp on hover/inspection, rather than stretching the control into a full sentence already stated in the top host strip. A view that does not refresh itself shows no dot and no pause: its data's age to the minute, and reload. A reader who asked for less motion gets a still reload too. On a list it stands in the page head, before the page's actions, and never in a row of its own above the table.
- Links inside a warning or failure banner use the text colour with an underline. The accent reads as healthy there.

## Charts

- Draw charts by hand from the design tokens: bars, rules, and marks are HTML placed by percentage, lines are one SVG stretched over the plot with strokes that keep their width, and every word is HTML, so a chart follows the theme, the text size, and the zoom.
- Colour names the outcome: succeeded marks take the ok colour and failed marks the bad colour, never both in one distribution. Execution counts are neutral.
- Every mark that carries a value, a bar, column, line, percentile rule, or marker, reads at 3:1 or better against the panel in each theme. Gridlines, washes, and stems are furniture below that, and no value is read from them alone.
- Durations share one scale across charts: linear from 0 to 10 ms and logarithmic above, which lays the duration bins side by side at equal width and gives a zero-millisecond execution a place. Ticks come from the 1-2-5 series of each unit, and a narrow chart keeps every other one.
- A trend joins its intervals into lines, p50 strong and p95 and p99 fine above it with a wash up to p99, when its outcome has 100 executions or more in the window. Under that each interval stands alone as a range mark, a dot at p50 and ticks at p95 and p99, since lines through intervals of one or two executions read as scribble.
- Labels that would sit on each other merge into one that names them all.
- A deployment that changed the version is an ink hairline across the trend and its count strip at its instant, with its version above the plot. Versions take their room from the newest back, each running to the next hairline and ending in an ellipsis there, and one with too little room is not drawn. The readout names the latest deployment of the interval it reads, cut short when it ends in a commit hash, and the Values table lists every one with the version it replaced. Ink keeps it apart from the outcome colours and the accent.
- A readout of two fixed lines above each plot names what the pointer is on, and pointer events drive it, so touch reads it too. With nothing pointed at it names a resting value, so it is never empty and the plot never moves. Nothing floats over a chart.
- A chart is a figure whose plot is an image named by a sentence of its main values. A Values disclosure holds the same numbers in tables, the keyboard and screen-reader path; they run their full length rather than scroll inside a box.
- Tabular figures in a chart are for its axis ticks only.

## Accessibility

- The target is WCAG 2.2 AA in every theme.
- A control's accessible name contains the words shown on it. A label never replaces a control's own text, and a dropdown is named by its label and its value, as in "Namespace: billing". A compact reference is the one exception: it is named with the whole reference.
- A labelled element that is not a control has a role: a drawn bar is an image, a set of cards a group.
- Every control shows keyboard focus as the same two-pixel accent ring, a form field included. The quick-search field, alone in its palette, shows its caret.
- Placeholder text takes the muted text colour: it often carries a field's only hint.
- A link that shares a line with plain text, as in an action's message, is underlined in every theme. Colour alone never marks a link.
- On a narrow screen a list row becomes a card, and every cell takes the card's whole width with its label beside it. Two cells never share a line: a wide one squeezes its neighbour to nothing. The one exception is the drill-in chevron, which stands at the trailing edge beside the card's first cell.
- A card's line is as tall as its text, not as a table row. Its labels take one width, so every value of the card starts at one edge, a number too. Row actions share one line in equal parts, or take a line each where their words do not fit side by side.

## Verification

- Check every registered screen and each changed detail disclosure.
- Exercise every built-in dashboard theme, each theme's accents, text sizes, table densities, timestamp formats, narrow screens, and keyboard navigation.
- Verify authorized mutations through their existing endpoints and confirmation flows.
- Keep browser and component tests aligned with the chosen navigation and disclosure structure.
- The smoke suite scans the states its fixtures stage with the WCAG 2.2 A and AA rules, in each theme, and a violation fails it. Each state names the screen it is on, and a screen with no state fails the suite; a new overlay joins the table. An exception names one rule and one element, with its reason.
- The smoke suite also reads every built-in theme with each of its accents from painted pixels, and fails where text falls under its floor on a surface that carries it. It reads a second time with the stylesheet's `oklab(from ...)` block taken out, which is what an older browser draws. A new ground for text joins that test.
- The scan finds what a machine can decide and does not establish conformance. Before a release, by hand: walk every menu, dialog, and popover by keyboard; see the focus ring on each control, and focus return to what opened an overlay; read the job investigation path with a screen reader; check each list and detail screen at 200% and 400% zoom and at phone width.
- Exercise controls, lineage, and catalog workflows against a real backend as well as the fixture-backed browser tests.
- Website screenshots of the dashboard come from the final build, with fixture text taken from what the server actually returns.
- Verify that loading, missing, empty, error, permission-limited, and partial-data states remain understandable.
