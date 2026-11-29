# SupraChat prototype

Windows-first, cross-platform ChatGPT parity client and actor-interview surface.

## Architecture

1. ChatGPT parity surface: an Avalonia NativeWebView pointed at the official https://chatgpt.com/ top-level experience. Sign in to the official website in SupraChat's own persistent browser profile. It does not import the system browser's cookies, extensions or session.
2. Agent Lab: OpenAI's documented Sign in with ChatGPT / ChatGPT-plan usage flow, direct streamed Responses API calls, and an optional Codex app-server binding.
3. Workspace Agent: a native Codex app-server view beside Terminal in the existing workbench pane, using Codex's normal sign-in, execution policy and thread history.

The separation is intentional: the SIWC preview route does not expose every ChatGPT product capability. The official ChatGPT surface remains the parity path; Agent Lab is the empirical actor qualification path.

## Desktop navigation and accessibility

**Workspace** contains paired chat/terminal workspaces and their **Session
drafts** action. **Agent Lab**, **Developer tools**, **Connections**, and
**Settings** provide the other application areas. Session drafts belong to the
selected workspace rather than a separate top-level destination.
On macOS, Settings opens in a separate window from the application menu or
Command+Comma; Windows and Linux use the Settings navigation area.

Use Command on macOS and Control on Windows/Linux for these application
shortcuts:

| Shortcut | Action |
| --- | --- |
| `Command/Control+1` | Workspace |
| `Command/Control+2` | Agent Lab |
| `Command/Control+3` | Developer tools |
| `Command/Control+4` | Connections |
| `Command/Control+5` | Session drafts in Workspace |
| `Command/Control+Comma` | Settings |
| `Command/Control+T` | New workspace |
| `Command/Control` with `+`, `-`, or `0` | Increase, decrease, or reset native text size |

`F6` and `Shift+F6` move between interface regions; Tab and Shift+Tab move within
a region. The embedded terminal forwards F6 to the host. Keyboard traversal of
the hosted ChatGPT page still depends on its native browser integration.

Settings contains native text size, reduced terminal motion, and System/Light/Dark
appearance. The Windows companion shortcut is an explicit Settings opt-in and
is disabled by default, retaining Alt+Space for the native window menu.
Embedded websites manage their own appearance and text size; an
**Open in browser** action remains available. These implementation features do
not establish native screen-reader or high-contrast acceptance. See
[ACCESSIBILITY.md](ACCESSIBILITY.md) for the required runtime evidence and
[AUDIENCES.md](AUDIENCES.md) for CLI/agent behavior and verification commands.
Platform adaptation is partial; the accessibility contract records remaining
native menu, settings-window, theme and assistive-technology qualification.

For the installed CLI shim, command discovery is available without invoking an
operation:

```text
suprachat-cli help accessibility-set
suprachat-cli accessibility
suprachat-cli accessibility-preferences
```

## Native Agent and runtime drift

In **Session drafts**, switch the terminal pane to **Agent**. **Connect Codex**
starts the maintained app-server in the selected workspace; it does not send a
model turn. **Send turn**, **Steer active turn**, **Interrupt turn**, and typed
approval/input controls operate on the current native thread. Terminal/Agent
switching preserves drafts and the current thread. Changing the selected
workspace invalidates the old binding and closes its owned transport.

After connecting, enable **Check model availability every two minutes**.
Pause it without interrupting the native turn, or use
**Refresh availability** for one observation. The page inspector's existing
**Follow** loop observes browser/runtime and DOM metadata.
Both can prepare a bounded drift request for review. Missing or stale evidence
remains unknown; metadata agreement grants no permission or model acceptance.
Generated changes still require independent tests and the existing deployment
authority. See [Runtime drift and Agent workbench](docs/RUNTIME_DRIFT_AND_AGENT_WORKBENCH.md)
for sensors, machine interfaces, qualification limits and parallel/sequential work.

**Drift Watch** in the same workbench pane controls public upstream checks on this
computer. **Start**, **Pause**, **Check now**, and a saved cadence operate on one
local settings/receipt store. It starts paused. An enabled watch runs while
SupraChat or the foreground CLI is running; it does not create a hosted task or
an OS background service. Checks compare supported source pins with fixed public
package/release endpoints, with no account, model call or automatic installation.
A newer upstream version is a review candidate, not proof of a runtime regression.

```text
suprachat-cli drift-watch-contract
suprachat-cli drift-watch-status
suprachat-cli drift-watch-check
suprachat-cli drift-watch-configure --enabled true --cadence-minutes 60
suprachat-cli drift-watch-run
```

Use `drift-watch-configure --enabled false` from another terminal to pause a
foreground watcher. `Ctrl+C` stops the foreground process. Matching
`drift/watch/*` JSON-RPC methods provide contract, status, configuration and a
single check without depending on the GUI.

## Terminal profiles and browser control

The workspace's **Interactive shell** hosts a persistent local shell through
Windows ConPTY or a native POSIX PTY on Linux/macOS. History, completion, aliases
and startup files belong to that shell. Choose a discovered shell or a supported Windows Terminal profile in the
terminal dropdown; **Terminal actions** can reload profiles, read another
`settings.json`, or show compatibility details. Selection is saved per workspace.
**Run a program…** launches an installed CLI executable with exact arguments.
Explicit elevation uses normal OS authorization: a separate UAC window on Windows,
or sudo in the POSIX PTY. **One-off commands** remains a separate noninteractive runner.

The profile adapter reads Windows Terminal launch settings, including command,
directory and environment, without changing the original file. It does not import
Windows Terminal's appearance, key bindings, pane layouts or every dynamic source.
An unavailable configured profile remains unavailable rather than silently
starting a different shell. Workspace overrides apply to the next shell.

The embedded ChatGPT pane and the Playwright browser in **Developer tools** have
separate profiles and control paths. Playwright can navigate, read an ARIA snapshot,
click, fill and observe bounded DOM drift in its own session. **Inspect page**
observes the actual embedded workspace page, follows changes, and transfers text
through Session drafts. Staging a reviewed prompt verifies local readback without
submitting it. Default global provider sensor/action ports remain disconnected.

Settings can enable embedded developer tools after restart. On Windows it can
also enable extensions, verify/install the pinned official Violentmonkey MV3 ZIP,
and open the upstream dashboard. Use that dashboard and official MCP for script
management; native script/API execution and authenticated provider acceptance are
separate qualification results. macOS/Linux retain the portable DOM inspector.

```text
suprachat-cli terminal-profiles
suprachat-cli terminal-runtime
suprachat-cli help terminal-plan
suprachat-cli browser-configuration
suprachat-cli help browser-snapshot
```

Agent methods include `terminal/profiles/list`, `terminal/launch/plan`,
`browser/configuration/read`, `browser/dom/read` and `browser/dom/stage`.
See [the runtime and WebUI integration guide](docs/R57_RUNTIME_AND_WEBUI_INTEGRATION.md)
for configuration, scope, compatibility and acceptance evidence. This candidate
is not an installed release or proof of native screen-reader acceptance.

## Security boundaries

- no browser-cookie scraping;
- no undocumented ChatGPT backend endpoints;
- OAuth uses the system browser, PKCE S256, state, nonce, dynamic client registration, and OIDC ID-token validation;
- the required chatgpt.tokens.use.direct grant is checked before inference;
- Responses calls force store=false and stream=true;
- tokens are never passed on a command line or logged;
- the Lab's token-backed Codex adapter receives its token only through ACCESS_TOKEN; Workspace Agent uses Codex's separate native account and does not receive a browser/Lab token;
- local credential state remains outside Git.

## Current parity posture

The embedded official ChatGPT surface is intended to carry normal chat/history/model selection, files/images, memory/projects/search/images and web voice according to the user's account and the official web product. Mobile-only Advanced Voice video/screen-share behavior remains a tracked parity gap until an official desktop/web surface or a native adapter is qualified.

## Build

```text
dotnet build SupraChat/SupraChat.csproj -c Release
dotnet run --project SupraChat.ContractTests/SupraChat.ContractTests.csproj -c Release
```

Windows 11 includes the Edge WebView2 runtime. Windows 10 may require the WebView2 runtime as an installer prerequisite.


## Packaged desktop runtime

SupraChat packages the open-source Codex runtime with the desktop application instead of requiring a separate global install.

Current qualification pin:

- Codex `0.159.3`
- upstream release tag `rust-v0.159.3`
- source repository `openai/codex`
- Apache-2.0
- per-platform release assets are SHA-256 verified before they enter the application artifact.

Runtime lookup order is:

1. `runtime/codex/codex[.exe]` beside the packaged application;
2. legacy packaged fallback locations;
3. `codex` from PATH for development only.

Public CI now produces self-contained artifacts for:

- Windows x64 — primary MVP and GUI launch-smoke target;
- Linux x64;
- macOS Apple Silicon.

This mirrors a key property observed in OpenAI's current unified macOS/Linux desktop clients: the local Codex/runtime capability is part of the desktop application rather than an unrelated prerequisite.

The ChatGPT product WebView, SIWC/Responses binding, and bundled Codex runtime remain separate capability planes. The application does not substitute recovered first-party private endpoints for supported integration surfaces.


## Core API and portable SIWC credentials

SupraChat is converging on one semantic Core API shared by the desktop UI, automation CLI, and agent JSON-RPC surfaces. The current tranche keeps the desktop implementation intact while moving authorization status, token refresh, model discovery, and portable credential operations behind the common core.

Portable SIWC credential bundles are encrypted and versioned. Secret-bearing bundle contents are written only to the requested file; command receipts and JSON-RPC results remain redacted.

Automation examples:

```powershell
$env:SUPRACHAT_BUNDLE_PASSPHRASE = "<strong secret>"

SupraChat.Automation.exe auth-status

SupraChat.Automation.exe auth-export --confirm `
  --output .\suprachat-siwc.json `
  --passphrase-env SUPRACHAT_BUNDLE_PASSPHRASE

SupraChat.Automation.exe auth-bundle-inspect `
  --input .\suprachat-siwc.json

SupraChat.Automation.exe auth-import --confirm `
  --input .\suprachat-siwc.json `
  --passphrase-env SUPRACHAT_BUNDLE_PASSPHRASE
```

Equivalent agent methods are:

- `auth/status`
- `auth/bundle/inspect`
- `auth/export`
- `auth/import`

Export/import are consequential operations and require explicit confirmation. Passphrases are supplied from environment variables for automation/agent sessions rather than command-line values.

The first qualified bundle mode is an explicit encrypted **copy**. Multiple copies hold renewable authority and can race the same rotating refresh lineage if independently refreshed. Safe simultaneous ephemeral consumption through a persistent credential broker is intentionally deferred to a later qualification tranche.
