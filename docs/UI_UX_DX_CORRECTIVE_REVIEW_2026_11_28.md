# UI, UX and DX corrective review — 28 November 2026

## Decision and scope

This corrective pass implements issue [#206](https://github.com/SemperSupra/suprachat/issues/206) against the combined workspace candidate in [#210](https://github.com/SemperSupra/suprachat/pull/210). The source baseline was `51cf7c853d208141c9440d1b0cc08ff4241d0449`; every materialized source blob was checked against its Git tree before editing. The existing Avalonia application, ledger authorities, CLI and JSON-RPC process remain the product architecture.

The review treats three interfaces as first-class products: the human desktop interface, including assistive technology; the automation CLI and its receipts; and the agent protocol. It also considers the developer and operator tasks of discovering capabilities, understanding scope, diagnosing failures, and recovering without accidentally repeating an effect.

**Source declarations and successful automated checks do not establish native accessibility acceptance.** The application and machine accessibility descriptor now state that distinction. This candidate is not a release authorization and does not close the native acceptance gates in #152, #195 or #206.

## Findings and implemented corrections

| Priority | Observed problem | Correction and resulting behavior |
| --- | --- | --- |
| P1 | Unreviewed editor text, command drafts and snippets could follow a change of ledger target. | Editor and command text are stored per target. Selection is pending until the corresponding authority result is accepted. Target, selection and editor generations fence asynchronous work, including A→B→A changes. |
| P1 | A delayed review, stage, discard, rename or terminal selection could clear or overwrite newer user input. | Every consequential continuation checks its captured target and generations. Text guards use Avalonia's synchronous `TextChanging` event. Terminal selection captures context before asking the renderer and matches a unique request ID. |
| P1 | “Reconcile closes” could actually execute a previously uncommitted close while presenting itself as observation. | Read-only observation is separate from an explicit, selected retry. The recovery view identifies the target and operation. Intentional retries reuse the original key. Forgetting a request explains that it does not reverse a possible remote effect. |
| P1 | Archive and final workspace close had unclear draft-retention consequences. | Archive preserves per-target drafts for restoration during the current application lifetime. Final close invalidates continuations and disposes local buffers only after owned terminal shutdown is confirmed. A failed or timed-out stop leaves the workspace and drafts available. |
| P1 | Window-level shortcuts did not reach input owned by the embedded terminal. | xterm consumes only unmodified F6 or Shift+F6 and sends a document-token-fenced region-navigation message. Ordinary typing, Tab, AltGraph, IME composition and modified shortcuts remain terminal input. |
| P1 | Fixed pane minima ignored terminal chrome, wrapping and enlarged text. | Both split orientations require usable width and height. Workbench and terminal report measured chrome plus readable output rows. Conservative minima prevent split/compact oscillation. Unmeasured and non-finite bounds select a compact pane. |
| P1 | A queued focus action could act on a workspace that was no longer active. | Region movement, draft review and modal focus restoration verify the exact workspace and focus generation. Terminal focus survives compact presentation, and the paired control/process is retained. |
| P1 | Closing the application synchronously waited on asynchronous cleanup on the UI thread. | Application shutdown uses a responsive, bounded close operation. Destructive loss of transient work is explicit, pending service startup cannot be adopted after shutdown admission, and drafts remain until shutdown succeeds. |
| P1 | JSON-RPC envelopes were insufficiently validated, valid notifications received replies, and protocol errors collapsed into one application code. | Validate version, request shape, method, ID and named parameters before dispatch. Notifications receive no response. Parse, request, method and parameter errors use their standard classes while preserving typed application error data. |
| P1 | Unexpected-error redaction could leave the bearer token after a “redacted” prefix. | Machine error output uses the existing secret-redaction boundary instead of replacing only the prefix. Tests and receipts use synthetic data. |
| P2 | Sessions competed with Workspace in global navigation, and repeated command rows consumed the viewport. | Session drafts are a workspace-local view. A single workspace tab strip carries tab operations. Workspace options and layout adjustments move to labeled menus; Chat, Terminal and Session drafts remain directly available. |
| P2 | Accessibility settings were buried among developer diagnostics, and a green check suggested verified subscription state. | Settings is conventional and separate. Personal/work mode is explicitly unverified and uses a neutral information symbol. Diagnostic readiness language distinguishes packaging from observed operation. |
| P2 | Text scaling affected inherited body text but missed explicit headings, badges and dialogs; reduced motion was only stored. | Native text resources scale together. Dialogs use owner text size and scrollable bodies. The existing terminal applies text size, appearance, reduced motion and system forced colors without restarting its process. |
| P2 | Split resizing required discovering a narrow drag target without useful range semantics. | The splitter exposes native range-value information, arrow-key resizing, and a layout menu with a slider and larger action buttons. Values describe the actual feasible split. |
| P2 | Settings validation and save failures could close the dialog, leave feedback offscreen, or update visible state without durable persistence. | Validation keeps the dialog open and focuses the invalid field; its wrapping explanation remains visible above the fixed action row at enlarged text sizes. A native folder picker is available. Settings are persisted for the captured workspace before its runtime/visible metadata changes; write failure retains edits. |
| P2 | Dynamic status regions had fixed accessible names that could mask the changed message. | The accessible name of those text regions contains the actual status or validation error, with polite live announcements. |
| P2 | Actual forced-colors browser captures showed xterm's normally transparent accessibility text painted over the visible terminal output. | The existing nonvisual accessibility/message layers retain their transparency under forced colors while remaining in the accessibility tree. The visible terminal keeps system colors. A browser check requires both transparent overlay text and accessible output; screenshots remain part of review. |
| P2 | Shell command construction manually quoted a combined argument string. | `ProcessStartInfo.ArgumentList` preserves literal quotes, backslashes, Unicode and multiline boundaries. The one-off command editor uses Enter for newlines and an explicit Run or platform-primary Enter chord for execution. |
| P2 | Help was broad, and help detection could mistake a literal `--help` value for a control flag. | `help <command>` and `<command> --help` are safe discovery operations. A later `--help` value remains data. Invalid command names return a usage error. |
| P2 | Preference writes could imply that a live GUI had already changed. | CLI/RPC receipts distinguish saved configuration from inspected runtime state and report `saved_for_next_window_start`. Omitted values are preserved and invalid values are rejected. |
| P2 | A fresh profile could resolve an empty application-data location and write relative to the launch directory. | Application state resolution uses the OS path without requiring the directory to exist and rejects non-absolute locations. |

## Human interaction design

### Navigation and progressive disclosure

Workspace is the primary activity. Its named tabs own the paired chat and terminal configuration. Session drafts remain inside that workspace, with a clear return action and a visible workspace identity. Reviewing a draft does not create a second competing workspace or terminate a terminal. The terminal is attached to its external dock once and retains its identity while its visibility changes.

Agent Lab, Developer tools and Connections remain distinct work areas. Technical capture, cancellation and protocol inspection stay in Developer tools. Appearance and accessibility preferences move to Settings. The navigation rail collapses its labels when usable space is limited, while retaining accessible names and tooltips. User-entered long workspace names scroll within the tab strip instead of displacing the actions.

Icons are used for familiar navigation/tab operations with explicit accessible names. Ambiguous and consequential actions keep visible words. Layout controls share one menu. Window and native menu commands use exact modifier matching; unrelated Shift/Alt/AltGraph combinations no longer accidentally change work areas.

### Assistive technology and keyboard behavior

The owned UI provides named controls and headings, meaningful status text, stable identifiers, ordinary Tab/Shift+Tab behavior and F6 region traversal. The embedded terminal has an explicit renderer-to-native escape route; provider-owned ChatGPT input does not automatically acquire that route. The visible Open in browser action remains available for the provider surface, with its separate sign-in scope explained.

The terminal's screen-reader mode is supplemented by a persistent native Read output action. Its selectable snapshot comes from parsed terminal cells, not raw escape sequences. It is bounded to 16 KiB of UTF-8, preserves complete code points, is request/document fenced, and refreshes only when requested so it does not continuously displace the reading position. The terminal contrast adjustment is set to 4.5. These measures require real reader verification; they are not a whole-application WCAG conformance claim.

Modal forms provide initial focus, specific action verbs, Escape/cancel behavior, validation feedback, retained edits on error and target-safe return. Destructive operations do not become an accidental default Enter action. Button order follows the Windows versus macOS/Linux convention used by the application.

### Target-system conventions

| Target | Implemented provision | Acceptance still required |
| --- | --- | --- |
| Windows | Control shortcuts, F6 region traversal, native UIA roles/values, system-window behavior, native folder picker. The legacy Alt+Space companion override is off by default and explicitly opt-in because Alt+Space normally opens the active window's system menu. | Narrator/NVDA journeys, high contrast, real display scaling and embedded WebView transitions. Existing public UIA smoke is a bounded subset. |
| macOS | Command shortcuts, app-menu Settings with Command-Comma, a separate Settings window with scrollable content, platform button order and native menu integration. | VoiceOver, Full Keyboard Access, native menus/responder behavior, contrast and actual WebView focus transfers. |
| Linux | Standard Control shortcuts, resizable/adaptive views, semantic controls, system-theme option and no dependency on pointer dragging. | Orca/AT-SPI on the actual display backend, distribution/font/theme behavior, high contrast and input methods. X11/XWayland and native Wayland cannot be treated as equivalent evidence. |

Avalonia core, Desktop and Fluent packages move from 12.1.0 to **12.1.5** because that patch includes relevant X11 AT-SPI registration, macOS live-region and masked-text automation fixes. The three native probe projects that reference production use the same Desktop version. The separately versioned WebView package remains 12.1.0. A patch release note is a reason to qualify the dependency, not proof that every target interaction works.

## Automation and agent DX

The CLI continues to provide machine-readable output, explicit exit behavior and semantic commands. Focused help does not invoke authentication or a mutating command. Preference validation covers finite/ranged text scale, booleans, supported appearance names and the optional companion shortcut. The CLI and agent surfaces preserve omitted preference values.

The stdio interface remains a single-object-per-line JSON-RPC profile. Its discovery response documents framing, named parameters, notifications and limits. Request IDs are preserved. Valid notifications are silent even when a method is unknown, input is invalid or admission is busy. An explicit `id: null` remains a request. The existing method names and typed `error.data.type` remain stable; callers depending on malformed envelopes or notification responses must correct those assumptions.

This pass does not create a new operational authority. Workspace configuration IDs, in-memory ledger identities, terminal process identities and remote provider identities remain different scopes. Local draft/recovery state is not advertised as crash-safe or restart-durable. Copying a resume prompt is explicitly preparation for the intended actor, not delivery, execution, or acceptance.

## Evidence and reproducible checks

The candidate extends the existing public qualification workflow. It does not introduce private paid CI or release automation. Evidence is split by what it can demonstrate:

| Check | What it demonstrates | What it does not demonstrate |
| --- | --- | --- |
| Application and CLI builds | Source/API/XAML compatibility for the pinned dependencies. | Runtime focus, reader speech or native rendering. |
| Ledger draft tests | Per-target state, delayed inspection/review, ABA, explicit recovery, disposal and retention invariants. | The live OS accessibility provider. |
| Workbench contract checks | Existing session/transfer contracts remain valid. | External provider behavior. |
| Optional synthetic shell checks | Literal argument boundaries and observed cancellation/exit of a fixed local probe. | Arbitrary user commands or remote jobs. |
| CLI/stdio process tests | Actual wire framing, help, errors, notification silence and preference persistence. | A currently open GUI adopting a cross-process change. |
| Owned UI experience tests | Actual Avalonia control layout and simulated input at five window sizes and four native text sizes; focus, modal validation, range semantics and late editor behavior. | OS display scaling, native WebViews, system fonts or real assistive technology. |
| Terminal bridge tests | F6 filtering, ordinary/IME/AltGraph preservation, request identities, bounded Unicode snapshots and preference updates. | Native WebView/reader integration. |
| Bundled-xterm browser test | Actual renderer behavior, parsed text, keyboard input, accessible DOM, forced colors and 200% terminal text without reset. | Windows UIA, macOS AX or Linux AT-SPI end-to-end behavior. |

The owned UI matrix uses 900×480, 1024×768, 1280×720, 1440×900 and 1920×1080 logical window sizes with 100%, 120%, 150% and 200% native text. The 120% setting reflects the existing 10% text-step preference. These are **not** 125% or 175% OS-DPI results. Captures use a bundled font fixture and clearly omit provider content. Secondary areas and validation dialogs are also captured at the smallest window and largest text size.

Reproduce the bounded checks from the repository root:

```sh
dotnet run --project SupraChat.ContractTests
dotnet run --project SupraChat.LedgerDraftTests
dotnet run --project SupraChat.WorkbenchContractTests
dotnet run --project SupraChat.WorkbenchContractTests -- --terminal-arguments
dotnet build SupraChat.Automation
python tools/audience-dx/verify.py -- dotnet <absolute-path-to-SupraChat.Automation.dll>
dotnet run --project SupraChat.ExperienceTests -- artifacts/experience
node --test tools/terminal-accessibility.test.mjs
```

The terminal renderer test explicitly skips a missing local browser. Public CI sets `SUPRACHAT_REQUIRE_TERMINAL_BROWSER=yes` and uses its already provisioned pinned Playwright/Chromium runtime, so missing infrastructure fails that required check. Receipts and screenshots are uploaded as qualification artifacts. Current run outcomes and exact source SHAs belong in the PR execution receipt, rather than being inferred from this design review.

## Remaining acceptance boundaries

Complete native keyboard and reader journeys must cover create/select, chat/terminal transitions, text editing, review/stage/discard/undo, archive/restore/recovery, settings validation, native output reading, close cancellation and shutdown failure. They must verify actual announced names, roles, values and state changes, not only source properties or UIA node presence.

The platform matrix still needs real 100/125/150/175/200% display scaling, high contrast, system text/motion settings, OSK/switch/voice interaction as appropriate, and supported display backends. English/German/Thai expansion and input-method behavior require native qualification. Unicode fixtures and preserving composition keystrokes do not constitute a translated interface or an IME acceptance pass.

The published accessibility descriptor deliberately remains `DECLARED_NOT_NATIVE_VERIFIED` until those results exist. Release and human-priority gates remain separate. An archive intent retained in memory does not survive an application restart; this pass makes that limit explicit rather than inventing persistence or shared authority.

## Primary guidance used

- [Microsoft: keyboard accessibility and explicit F6 regions](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/keyboard-accessibility)
- [Microsoft: accessibility checklist](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/accessibility-checklist)
- [Microsoft: command bars and overflow](https://learn.microsoft.com/en-us/windows/apps/design/controls/command-bar)
- [Apple: Settings](https://developer.apple.com/design/human-interface-guidelines/settings)
- [Apple: alerts](https://developer.apple.com/design/human-interface-guidelines/alerts)
- [Apple: VoiceOver](https://developer.apple.com/design/human-interface-guidelines/voiceover)
- [GNOME: accessibility](https://developer.gnome.org/hig/guidelines/accessibility.html) and [adaptive layouts](https://developer.gnome.org/hig/guidelines/adaptive.html)
- [KDE: accessibility](https://develop.kde.org/hig/accessibility/)
- [W3C: WCAG2ICT 2.2](https://www.w3.org/TR/wcag2ict-22/), informative guidance for applying WCAG to non-web software
- [W3C: modal dialog](https://www.w3.org/WAI/ARIA/apg/patterns/dialog-modal/) and [window splitter](https://www.w3.org/WAI/ARIA/apg/patterns/windowsplitter/) interaction patterns, adapted to native automation peers
- [xterm: terminal options](https://xtermjs.org/docs/api/terminal/interfaces/iterminaloptions/) and [terminal API](https://xtermjs.org/docs/api/terminal/classes/terminal/)
- [JSON-RPC 2.0 specification](https://www.jsonrpc.org/specification)
- [Avalonia 12.1.5 release notes](https://github.com/AvaloniaUI/Avalonia/discussions/22678)
- [Avalonia: headless testing](https://docs.avaloniaui.net/docs/testing/setting-up-the-headless-platform)
- [Nielsen: usability heuristics](https://www.nngroup.com/articles/ten-usability-heuristics/), used to assess status, consistency, control, prevention, recovery and unnecessary complexity
