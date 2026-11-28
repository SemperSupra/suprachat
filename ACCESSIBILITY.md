# SupraChat accessibility contract

Contract review date: 2026-11-28. Native runtime acceptance is recorded separately.

Accessibility is a product invariant across the human, automation, and agent shells. It is not a separate edition or a Windows-only feature.

## Declaration and qualification

`suprachat-cli accessibility` and the agent method `accessibility/read` expose
the same `suprachat-accessibility/v1` contract. Existing `human` flags describe
product requirements and intended implementation. They are not measurements of
the running desktop, browser engine or assistive technology.

The additive `qualification` fields make that distinction explicit:

- `status: DECLARED_NOT_NATIVE_VERIFIED`;
- `native_assistive_technology_verified: false`;
- `scope`, `required_evidence`, and `limitations` describe what remains to be
  demonstrated for an exact build and target environment.

Build success, source markers, a populated automation tree, and terminal
`screenReaderMode` are useful evidence, but none alone demonstrates task
completion with a screen reader. Qualification must cover native controls and
embedded content together, including focus entry and exit, announcements,
dialogs, text scaling, contrast, and recovery from errors.

Use OS human interface guidance for native behavior and W3C's informative
[WCAG2ICT 2.2 guidance](https://www.w3.org/TR/wcag2ict-22/) to apply accessibility
criteria to non-web software. Assess embedded web content against applicable
WCAG requirements. This document does not assert WCAG conformance or a native
assistive-technology pass.

## Human UI contract

Every packaged desktop target must preserve:

- complete keyboard reachability for all consequential controls;
- stable `AutomationProperties.AutomationId` values for UI automation and assistive technology;
- explicit accessible names/help text where visible text alone is ambiguous;
- semantic headings for major sections;
- labeled input controls;
- polite/assertive live regions for changing status that would otherwise be visual-only;
- textual status/error/result output so state is never conveyed by color alone;
- system appearance and high-contrast interoperability verified on each target system;
- platform DPI/render scaling without fixed-pixel-only interaction assumptions;
- no required pointer-only gesture;
- no custom motion that is required to understand or operate the product;
- persistent native WebView/product state without disabling browser/web accessibility support;
- a clearly labeled **Open in browser** fallback when a platform/browser combination exposes a stronger assistive-technology experience outside the embedded WebView.

Keyboard baseline:

- macOS uses Command and Windows/Linux use Control for application commands;
- `Command/Control+1` through `5` select the corresponding work area or session-draft action;
- `Command/Control+Comma` opens Settings; `Command/Control+T` creates a workspace;
- `Command/Control` with `+`, `-`, or `0` adjusts or resets native text size;
- `F6` and `Shift+F6` move between major interface regions, with standard Tab navigation within each region;
- standard Tab / Shift+Tab, arrow-key, Enter/Space, text-selection and platform accessibility navigation remain primary.

Application shortcuts must not consume extra modifier combinations reserved for
VoiceOver, the operating system, international keyboard input, or the active
terminal/WebView. Discover commands through visible controls and menus as well
as shortcuts.

The optional Windows `Alt+Space` companion shortcut is disabled by default.
Enabling it in Settings opts into using that chord to show or hide SupraChat;
the chord normally opens the active window's system menu. Disabling the
companion shortcut releases its registration. It is never the only way to
summon the application. `Command/Control+L` is not a SupraChat application
shortcut, preserving the hosted browser's convention.

## Automation accessibility / DX contract

Automation clients must not need screen coordinates, OCR, color interpretation, or GUI text scraping.

- deterministic JSON output;
- stable schemas and exit codes;
- typed authorization/permission boundary states;
- `capabilities` and `accessibility` commands expose machine-readable parity metadata;
- all consequential human-visible state that machines need is also available through a structured command/RPC;
- stdout remains machine data; stderr remains diagnostics.

## Agent accessibility / protocol contract

Agents use line-delimited JSON-RPC 2.0 over stdio rather than desktop UI automation.

- `accessibility/read` returns the same accessibility contract used by the GUI/CLI;
- methods and errors are semantic, not screen-position dependent;
- server-initiated Codex approvals remain explicit and are never auto-approved for convenience;
- agents may assist a user who relies on accessibility features without taking over consent boundaries.

## Platform expectations

### Windows

- UI Automation semantics through Avalonia automation peers;
- system appearance and high-contrast behavior must be verified with Windows settings and assistive technology;
- keyboard-only install/run/use/uninstall path;
- Start Menu, protocol, Open With and companion shortcut remain additive access paths.

### macOS

- native accessibility tree through Avalonia/macOS automation support;
- system appearance, Increase Contrast, Full Keyboard Access and VoiceOver behavior must be verified on macOS;
- normal app bundle, URL/file opening, GUI and CLI entry points.

### Linux

- Avalonia accessibility semantics must remain present on supported desktop backends;
- keyboard-only operation;
- desktop entry, URL handler, GUI and CLI entry points;
- no assumption that one specific compositor/input stack is required for core operation.

Linux qualification records the backend explicitly. An X11/XWayland result does
not qualify native Wayland, and an AT-SPI tree does not by itself prove Orca can
read, navigate and operate the application. Framework accessibility behavior is
version-specific; current documentation must not be treated as evidence for a
different pinned package or backend.

### Native HIG alignment limits

The implementation shares an Avalonia Fluent theme across desktop targets and
adapts selected commands and dialog behavior to the operating system. This is
partial platform alignment, not a claim of complete native HIG compliance.

| Area | Current behavior | Remaining acceptance work |
| --- | --- | --- |
| macOS Settings | App-menu Settings and Command+Comma open a separate scrollable settings window; Settings is hidden from the main navigation. | Verify window sizing, focus, title and menu integration on macOS against [Apple's Settings guidance](https://developer.apple.com/design/human-interface-guidelines/settings). |
| macOS menus | Application source declares Workspace and View menus plus the app-menu Settings command. | Establish complete Edit, Window and Help command coverage and keyboard access, including any framework-provided items, against [Apple's menu-bar guidance](https://developer.apple.com/design/human-interface-guidelines/the-menu-bar). |
| Windows window commands | The companion shortcut is an explicit opt-in; default operation retains the standard Alt+Space window-menu chord. | Verify registration, release, focus and the native window menu on Windows. [Microsoft documents the standard chord](https://learn.microsoft.com/en-us/windows/desktop/menurc/about-menus). |
| Linux desktop conventions | The shared theme and a common non-Windows dialog button order are used. | Qualify GNOME and KDE separately; theme, system font, menu and dialog conventions must not be assumed identical. |
| Appearance and motion | Native text size and appearance are adjustable. The terminal also responds to browser-exposed forced colors and reduced motion. | Verify OS text-size/contrast integration and native theme animation behavior; a manual app preference does not establish automatic adoption of every OS setting. |
| Embedded ChatGPT | The host preserves Control/Command+L and provides Open in browser. The terminal has explicit host F6 integration. | Qualify keyboard exit, reading order, zoom and screen-reader traversal for the hosted ChatGPT page on each actual engine. |

Native verification should use the target desktop's own accessibility settings,
including [GNOME's accessibility checks](https://developer.gnome.org/hig/guidelines/accessibility.html)
and [KDE's accessibility guidance](https://develop.kde.org/hig/accessibility/).

## Qualification rule

A feature is not considered cross-audience complete until its parity ledger answers:

1. how a human discovers and operates it;
2. how a keyboard/screen-reader user discovers and operates it;
3. how automation inspects/invokes it;
4. how an agent inspects/invokes it;
5. what human authorization or permission boundary remains.

Accessibility regressions are qualification failures, not documentation debt.

### Paired workspace preview

- **Visual desktop:** The ChatGPT area shows each paired workspace. Use **Stack panes** to give both views the full window width, **Workspace settings** to configure the terminal, and **Start shell** to launch it.
- **Accessible desktop:** The divider is focusable and uses arrow keys along its current orientation. The native **Focus terminal** button provides a keyboard entry point; terminal and workspace status use polite live regions. The embedded terminal has screen-reader mode enabled. Native focus traversal and announcements across the WebView boundary still require live qualification.
- **Automation CLI:** `workspace-list` returns `suprachat-saved-workspaces/v1` with stable IDs and configuration flags. It reads saved local settings, including the last saved selection.
- **Agent JSON-RPC:** `workspace/list` exposes the same read-only payload over stdio. Project URLs, directory paths, environment values, terminal output and draft text are outside this inventory.

Existing session draft commands and methods use the ledger session ID. The workspace inventory does not expose a live GUI workspace-to-ledger binding or grant shell control.

Session draft editing is scoped to the selected target, with separate editor and
command drafts for each target. **Archive** preserves those drafts during this
application session; it does not promise persistence after restart. Discarded
drafts offer **Undo discard**. For an operation whose result is unknown, observing
its status, explicitly retrying it, and forgetting the local pending record are
separate actions.

The one-off command editor accepts Enter as a newline. Use **Run** or
Control+Enter (Command+Enter on macOS) to execute. Enter in an interactive PTY
continues to be shell input. Pattern-based sensitive-text checks are limited
detection aids; absence of a match does not establish that a draft contains no
secrets.


## User-adjustable preferences

SupraChat stores non-secret accessibility preferences per user in the normal application-state directory and exposes the same values through every audience shell.

Current preferences:

- native SupraChat interface/text scale from 80% through 200%, in 10% steps;
- reduced terminal motion: disables cursor blinking; terminal scrolling is already instantaneous. The terminal also respects the browser's OS reduced-motion setting.
- appearance choice: System, Light, or Dark.
- optional Windows companion shortcut, disabled by default.

Human GUI:

- **Smaller text**, **Reset text size**, and **Larger text** controls in the Accessibility section;
- **Reduce terminal motion** checkbox;
- keyboard scale shortcuts: Command/Ctrl + `+`, `-`, and `0`;
- a live semantic status line announces the effective scale and reduced-motion state.
- Settings also provides the appearance choice.
- Windows Settings provides the companion-shortcut opt-in.

Automation:

```text
suprachat-cli accessibility-preferences
suprachat-cli accessibility-set --scale 1.5 --reduced-motion true --appearance System
suprachat-cli accessibility-set --companion-shortcut false
```

Agent JSON-RPC:

```json
{"jsonrpc":"2.0","id":1,"method":"accessibility/preferences/read"}
{"jsonrpc":"2.0","id":2,"method":"accessibility/preferences/write","params":{"interface_scale":1.5,"reduced_motion":true,"appearance":"System"}}
{"jsonrpc":"2.0","id":3,"method":"accessibility/preferences/write","params":{"companion_shortcut":false}}
```

The native interface scale is independent of the embedded first-party ChatGPT web content. Users who need stronger browser/WebView zoom or assistive-technology behavior retain the clearly labeled system-browser fallback.

CLI and agent reads report saved preferences, not the state of a running GUI.
Writes return `application: saved_for_next_window_start` and
`gui_state_inspected: false`. They preserve omitted values and do not remotely
control an open window. Changes made in the window's Settings apply after a
successful local save. Input validation rejects non-finite/out-of-range scale
values, invalid booleans, unknown appearance names and unknown preference keys.
`companion_shortcut_supported` identifies whether the current platform is
Windows; saving `companion_shortcut` elsewhere does not register a shortcut or
claim a live GUI effect.

English is the current product UI language. German and Thai localization,
text expansion, font fallback, and composition/input behavior remain distinct
qualification work; a Unicode JSON-RPC round trip does not establish localized
human UI support.
