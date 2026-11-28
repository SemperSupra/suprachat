# Terminal and browser capabilities — 2026-11-28

**Historical R56 snapshot.** The follow-on implementation and current boundaries are recorded in [R57 runtime and WebUI integration](R57_RUNTIME_AND_WEBUI_INTEGRATION.md). In particular, R57 adds POSIX PTYs, arbitrary-program launch, explicit OS elevation, an embedded DOM inspector, and an upstream Violentmonkey host path on Windows. Statements below describe the earlier candidate unless that guide says otherwise.

This review starts from the exact product tree in draft [PR #210](https://github.com/SemperSupra/suprachat/pull/210), head `7bf5864e592b31d2ca60355070be1c5ac34e4d0c`. It distinguishes implemented product behavior, disconnected contract ports, synthetic qualification, and work that still needs native acceptance. The source in this candidate is reviewable implementation, not an installed release.

Owning follow-on mission: [#211](https://github.com/SemperSupra/suprachat/issues/211). This candidate adds the terminal profile adapter and corrects browser capability reports while retaining the existing native acceptance gates.

## Interactive terminals and ordinary shell behavior

There are two distinct terminal modes:

| Mode | Process lifetime and input | History and completion | Current platforms |
| --- | --- | --- | --- |
| **Interactive shell** | Persistent real shell connected to a ConPTY pseudoconsole and bundled xterm renderer; input is sent as terminal input | The selected shell supplies history, line editing, Tab completion, aliases, functions and startup scripts | Windows 10 build 17763 or later; WSL and Git Bash are Windows-hosted choices when installed |
| **One-off commands** | A new process per submitted command, with redirected output | No interactive line editor, persistent shell variables, interactive completion or shared working-directory changes | Windows PowerShell on Windows; Bash on Linux/macOS |

Choose **Interactive shell** for normal terminal use. Shell state and output remain with the workspace while switching between open workspaces. Closing a shell ends its process. Terminal output scrollback is memory-bound; restarting SupraChat does not restore a running process or its full transcript. Persistent command history is the shell's own feature: for example PSReadLine's configured history file, or Bash's configured history behavior. Different shells, versions, user accounts, WSL distributions and shell hosts can have different history stores.

PowerShell defaults use `-NoLogo` and retain normal profile loading. The adapter does not force `-NoProfile`, `-NonInteractive` or an execution-policy bypass for interactive use. Command Prompt is not forced to suppress its ordinary AutoRun configuration. Git Bash starts with `--login -i`. Explicit arguments from an imported Windows Terminal profile remain explicit: a profile that deliberately contains `-NoProfile` will retain that behavior.

### Environment and permissions

The child shell runs as the user and elevation of the SupraChat process. This is an ordinary local process, with the filesystem and other permissions of that process. Starting it inside SupraChat does not create an extra sandbox or grant administrator rights. An elevated SupraChat process can therefore start elevated child processes; normal startup should use the intended user/elevation. WSL selects a Linux distribution and its configured user, with the distribution's own filesystem and permissions.

Environment precedence is:

1. The environment inherited by the running SupraChat process.
2. Supported imported profile environment values; a null profile value removes an inherited variable.
3. Explicit workspace environment overrides.
4. Changes made by the shell's startup files and commands.

Changes to Windows environment settings made after SupraChat started are not automatically refreshed into that process. Restart SupraChat when a newly installed command or updated PATH is missing. Variables, aliases, functions, directories and unsaved history set inside another already-running terminal are not automatically copied into a new shell. Windows Terminal's `reloadEnvironmentVariables=true` cannot be represented by this inheritance model and is explicitly unsupported in this candidate.

An explicit workspace startup directory overrides an imported profile's directory. Without that override, the imported `startingDirectory` applies; absent imported configuration, the host working directory is used. Windows Terminal's omitted-directory default and explicit null are distinguished. A missing directory produces a launch failure, not silent directory substitution. The one-off runner's header is identified as its startup directory and is hidden in interactive mode; it does not pretend to track the interactive shell's current directory.

### Selecting and reusing Windows Terminal profiles

The terminal dropdown now reads installed shells plus one Windows Terminal settings file. Automatic discovery uses the first existing file in this order: Stable, unpackaged, Preview, Canary. Use **Terminal actions → Choose Windows Terminal settings…** for another edition or portable file. **Use default Windows Terminal settings** restores automatic discovery. **Reload terminal profiles** rereads saved changes. These operations do not execute commands or rewrite the source configuration. The workspace remembers its chosen source and profile; settings apply to the next shell, with the running shell left intact.

**Terminal profile details…** explains compatibility and shows an explicitly selected file to the local user. Unsupported or unavailable profiles remain visibly unavailable. A removed saved profile, hidden configured default, or ambiguous default is not silently replaced with another shell. Standard profile identities also prevent hidden/elevated imported profiles from reappearing as an equivalent builtin alias.

| Windows Terminal configuration | Adapter behavior |
| --- | --- |
| JSON comments/trailing commas; current defaults/list and older profile array | Read |
| Profile names/order, GUID or name default, hidden entries | Honored; ambiguous or unavailable defaults require a choice |
| Executable and arguments | Preserved with explicit executable resolution; ambiguous unquoted executable paths are refused |
| `startingDirectory` and environment-variable expansion | Supported; explicit workspace directory takes precedence |
| Per-profile environment strings and null deletion | Supported; workspace overrides apply last |
| Installed PowerShell, Command Prompt, WSL and Git Bash | Discovered without launching them |
| Source-only WSL profile | Resolved only by the exact installed distribution identity/GUID, never a renamed display label |
| Other unresolved generated profiles, specialized connection adapters | Unavailable; add an explicit supported command line or use Windows Terminal |
| `elevate=true`, fresh Windows environment reload | Unavailable here; use Windows Terminal for that profile |
| Direct `.cmd`/`.bat` executable | Requires an explicit `cmd.exe /k` or `/c` command line |
| Themes, fonts, colors, shortcuts/actions, panes/window layouts, settings fragments | Not imported; this is launch-profile reuse, not complete Windows Terminal configuration parity |

The adapter bounds reads/parsing and rejects malformed or duplicate configuration instead of partially applying it. Executable probing does not traverse UNC shares during discovery. Starting directories remain inert until explicit shell launch, and launch/directory resolution runs away from the UI thread. Command lines, directory values and profile environment values are excluded from machine discovery output.

Automation and agent discovery share the same catalog:

```text
suprachat-cli terminal-profiles
suprachat-cli terminal-profiles --settings "C:\absolute\path\settings.json"
```

```json
{"jsonrpc":"2.0","id":"profiles","method":"terminal/profiles/list","params":{}}
```

For an explicit file, supply `params.settings_path` as an absolute path. The response reports saved/discovered launch configuration and availability; it neither starts a terminal nor claims to inspect a running shell.

Owning sources: [`TerminalProfileCatalog.cs`](../SupraChat/Core/TerminalProfileCatalog.cs), [`WindowsInteractiveTerminal.cs`](../SupraChat/Core/WindowsInteractiveTerminal.cs), [`InteractiveTerminalView.Profiles.cs`](../SupraChat/InteractiveTerminalView.Profiles.cs). The pure profile tests and actual Windows ConPTY fixture are in [`TerminalProfileChecks.cs`](../SupraChat.WorkbenchContractTests/TerminalProfileChecks.cs) and [`InteractiveTerminalChecks.cs`](../SupraChat.WorkbenchContractTests/InteractiveTerminalChecks.cs). The latter owns a disposable PowerShell process with profile loading disabled solely for isolation and history saving disabled; it tests actual Up-arrow recall, Tab file completion, state/directory persistence and environment behavior. It does not qualify the owner's custom profiles, WSL distribution or assistive technology.

## Browser surfaces and their current behavior

SupraChat has two browser surfaces. They do not share a control connection or a browser profile.

| Surface | Implementation | Current operations | State and limits |
| --- | --- | --- | --- |
| Embedded ChatGPT pane in Workspace | Avalonia `NativeWebView` | Human browsing, back, forward, reload, home, and Open in browser | Application-owned persistent profile; no production DOM tracker or managed userscript injection wired into this pane |
| Browser under Developer tools | `BrowserSession`, backed by bundled Playwright Chromium | Open a URL, return a semantic ARIA snapshot, and stop; CLI/agent methods also click by role/name and fill by label | Separate browser; visible human launch uses a persistent application-owned profile; CLI/agent defaults use an ephemeral context |
| Typed browser sensor/actuator catalog | `BrowserCapabilityRegistry` | Discover intended ports and inspect their availability | The default registry has no live provider adapter; its entries cannot observe or modify the embedded ChatGPT page |
| Windows native metadata experiment | `WindowsWebViewTraceAdapter` and native review window | Consented bounded network metadata observation | Hidden behind an explicit experiment launch flag and review; separate from DOM tracking and from the typed default catalog; not general browser control |
| Userscript manager | `ManagedUserscriptManager` | Inspect an inert manifest and verification refusals | `SYNTHETIC_CONTRACT_ONLY`; no authorized userscript is installed or enabled |
| WebView extension probes | Separate `SupraChat.WebViewExtensionProbe` and `SupraChat.WebViewAvaloniaExtensionProbe` executables | Exercise a synthetic unpacked extension in disposable native profiles | Probe receipt explicitly reports `production_admitted=false` and `product_webview_changed=false` |

### Embedded engines and profiles

The Windows app configures the Edge WebView2 engine with profile name `SupraChat`, persistent storage, and an application data folder under `SemperSupra/SupraChat/webview/windows`. This is a SupraChat profile, not the user's ordinary Edge profile.

The macOS configuration uses WKWebView, a persistent data-store identifier, and `SupraChat` as the application user-agent suffix. The Linux code configures WebKitGTK with separate application data and cache directories. Avalonia's current documentation also describes automatic WPE WebKit selection when installed; the exact backend and behavior of the pinned `Avalonia.Controls.WebView` 12.1.0 package require native runtime observation. A current upstream capability table does not prove a specific installed adapter or its qualification.

All workspace WebViews receive the same platform profile configuration. Separate workspace tabs do not imply separate browser accounts or cookie stores. There is no code that imports the system browser's cookies, installed extensions, or configuration. **Open in browser** uses the system browser, whose sign-in can therefore differ.

Owning source: [`BrowserConfiguration.cs`](../SupraChat/Core/BrowserConfiguration.cs) owns native environment configuration and its read-only descriptor; [`MainWindow.axaml.cs`](../SupraChat/MainWindow.axaml.cs) wires workspace creation and navigation. [`HostIdentity.cs`](../SupraChat/Core/HostIdentity.cs) defines the application-data root.

## Is the WebUI DOM tracked?

The embedded ChatGPT pane is not currently connected to a persistent DOM inventory, mutation stream, selector-health monitor, or managed userscript runner. Its navigation callback updates an explicitly unverified local plan indicator. It does not inspect the provider's DOM. The script/message bridge used by [`InteractiveTerminalView.axaml.cs`](../SupraChat/InteractiveTerminalView.axaml.cs) belongs to SupraChat's own local terminal document; that bridge is not provider-page automation.

The separate Playwright browser really can read the current page's semantic accessibility tree. `BrowserSession.SnapshotAsync` returns URL, title, an AI-mode ARIA snapshot at depth 10, and a timestamp. This is an on-demand page snapshot, not continuous DOM tracking and not a sanitized provider-telemetry feed. A snapshot may contain the page's text, labels, and other data. The headless default does not automatically inherit an authenticated embedded ChatGPT session.

The Windows metadata experiment subscribes to native network events with current view/consent binding. It retains bounded allowlisted metadata and can save an aggregate summary. It does not provide DOM mutation observation, request rewriting, provider replay, arbitrary CDP commands, or page actuation. See [`NATIVE_METADATA_CONSENT_INTEGRATION.md`](NATIVE_METADATA_CONSENT_INTEGRATION.md) for its prepared entry point and qualification boundary.

### Corrected capability reporting

The source audit found a real reporting defect in the default browser catalog: placeholder sensors claimed a ready page, active session, a fixed ARIA role count, or a CDP attachment. Placeholder actuators returned completed and verified effects without executing any browser operation. Tests incorrectly required those success receipts.

This candidate corrects that defect at the owning layer:

- Default sensors are inactive and return `NOT_CONNECTED`; page/session/ARIA values that have not been observed remain unknown.
- Default actuators are disabled and return `REFUSED_ADAPTER_NOT_CONNECTED` when supplied a nonempty lease string. No fabricated navigation or DOM effect is reported. Missing leases retain a distinct refusal.
- Calling the actuator implementation directly also cannot manufacture a successful effect.
- Synthetic network fixture use requires an explicitly supplied `SyntheticTraceShapeOracle`. Its counters are named `synthetic_*`, its evidence is `SYNTHETIC_ONLY`, and it never claims an attached CDP connection or a live observation.
- The real Playwright lifecycle and page operations remain separate and unchanged.

Owning source: [`BrowserCapabilityContract.cs`](../SupraChat/Core/BrowserCapabilityContract.cs). Regression evidence: [`BrowserCapabilityContractTests.cs`](../SupraChat.ContractTests/BrowserCapabilityContractTests.cs) and [`BrowserTraceShapeOracleTests.cs`](../SupraChat.ContractTests/BrowserTraceShapeOracleTests.cs). The existing full contract executable passed locally with build telemetry disabled and no package restore.

## Userscripts, extensions, and plugins

No extra userscript or browser extension is required for the currently implemented terminal, embedded browsing, or separate Playwright browser operations.

The manifest named `chatgpt-lock-chat-mode` is a disabled version `0.0.0` **Synthetic Chat Mode Placeholder (Not Installed)**. Its source is inert. It is not a deployed mode-lock script. Registration and enablement remain refused without independently qualified source and the native execution/admission evidence. `userscript-status` reports this boundary; `userscript-verify` cannot make a caller-supplied script trusted merely because its hash matches.

Installing a userscript manager into the user's ordinary Edge or Chrome browser would not install it into SupraChat's separate WebView2 profile. SupraChat has no production extension installation/preferences UI. The native extension probes demonstrate one bounded mechanism; they do not qualify Tampermonkey, Violentmonkey, a store extension, or arbitrary Chromium extension APIs in the product.

WebView2 itself supports host-enabled unpacked extensions. Microsoft documents that extensions are disabled by default, must be enabled in the environment, and can be added to a profile from a local unpacked extension directory. The product `MainWindow` does not enable that option or call the extension-installation API. Those calls exist only in the separate probes.

The **Plugins**, **Permission profiles**, and **Apps/connectors** controls under Developer tools query the Codex runtime. They are not browser extension controls. Use them when managing the corresponding agent runtime capabilities; they are not prerequisites for terminal completion or page rendering.

Owning source: [`ManagedUserscriptLifecycle.cs`](../SupraChat/Core/ManagedUserscriptLifecycle.cs), [`SupraChat.WebViewAvaloniaExtensionProbe/Program.cs`](../SupraChat.WebViewAvaloniaExtensionProbe/Program.cs), [`SupraChat.Automation/Program.cs`](../SupraChat.Automation/Program.cs).

## How to configure and operate the browser now

The application's **Settings** area currently controls native appearance, text scale, reduced terminal motion, and the optional Windows companion shortcut. These preferences do not configure the embedded website's own appearance or scale. Use ChatGPT's own settings within its web page for provider-side preferences.

Settings now explains the browser-session and terminal-profile boundaries. `suprachat-cli browser-configuration` and agent `browser/configuration/read` return the same owning configuration model. They explicitly report `running_gui_inspected=false`; configuration is not a runtime observation. The native browser environment now consumes that same owning configuration source, preserving its previous profile/storage behavior.

For normal embedded browsing, use **Workspace** and the chat pane's navigation controls. Use **Open in browser** when the system browser is the desired environment.

For the separate automation browser, open **Developer tools → Clean-room browser substrate**, enter a URL, and choose **Start / inspect browser**. This opens a visible Chromium browser with the app-owned `browser-profile` directory. **Stop browser** stops that instance. **Browser runtime status** reports the packaged runtime location and availability metadata without navigating.

Developer tools are currently disabled on the embedded WebViews (`EnableDevTools=false`). There is no general browser-settings page for engine selection, custom user agent, proxy, extension installation, per-workspace browser profile, download policy, browser zoom, or a remote debugging endpoint. These are implementation gaps, not hidden controls the user has overlooked. The corresponding native APIs exist in varying forms, but each setting needs an actual product surface and runtime-specific qualification.

## Existing automation and agent interfaces

The installed command shim is `suprachat-cli`. One-shot commands create their own headless browser session and dispose it after the operation. They do not attach to the desktop window.

| Purpose | CLI | Agent JSON-RPC | What it operates on |
| --- | --- | --- | --- |
| Runtime discovery | `browser-status` | `browser/status` | Packaged Playwright runtime metadata |
| Configured browser surfaces | `browser-configuration` | `browser/configuration/read` | Configured embedded/separate-browser behavior; no live GUI inspection |
| Read a page | `browser-snapshot --url <url>` | `browser/snapshot` | A new isolated context |
| Click by role/name | `browser-click --confirm --url <url> --role <role> --name <name>` | `browser/click` after `browser/start` | CLI: new isolated context; agent: its current context |
| Fill by label | `browser-fill --confirm --url <url> --label <label> --value <text>` | `browser/fill` after `browser/start` | CLI: new isolated context; agent: its current context |
| Multi-step lifecycle | Use persistent agent session | `browser/start`, `browser/navigate`, `browser/read`, `browser/stop` | One headless context kept for that agent process |
| Inspect future provider sensor ports | `browser-sensors`, `browser-sensor-observe --id <id>` | `browser/sensors/list`, `browser/sensor/observe` | Disconnected default catalog |
| Inspect future provider action ports | `browser-actuators`, `browser-actuator-execute ...` | `browser/actuators/list`, `browser/actuator/execute` | Disabled default catalog; no provider effect |
| Inspect managed script state | `userscript-status` | `userscript/list`, `userscript/status` | Inert synthetic registry |

`browser/click` and `browser/fill` require the method's explicit confirmation parameter. A native click can trigger whatever action that page assigns to the control; confirmation is not a replacement for task authorization. The current browser/start agent operation is headless and ephemeral, with no API to select the visible human browser's persistent profile.

Source entry points are [`BrowserSession.cs`](../SupraChat/Core/BrowserSession.cs) and [`SupraChat.Automation/Program.cs`](../SupraChat.Automation/Program.cs). The protocol console's broader Codex RPC forwarding belongs to the agent runtime, not to the embedded provider WebView.

## Programming capacity and next integration work

The host is technically capable of substantially more. Avalonia exposes JavaScript execution and bidirectional page/host messaging. WebView2 exposes document-start scripts, native developer-protocol access, and extension APIs. Playwright exposes richer locators, page events, screenshots, navigation, and JavaScript. These are library capabilities; they are not all wired into SupraChat's supported interfaces.

A useful next provider integration should connect a typed, origin-scoped DOM/ARIA observer to an explicitly identified workspace and navigation generation. It should report actual engine/version, observation timestamp, unavailable/ambiguous states, and selector drift. Managed user-approved scripts should have visible installed/enabled state, exact source/version, origin/run timing, disable/uninstall, and reload/rollback behavior. Their effects should be re-observed. SPA navigation, multiple workspaces, locale changes, and native accessibility need actual qualification. The default contract ports must stay disconnected until those connections exist.

The product should expose browser settings and capability readback consistently to humans, CLI automation, and agents while retaining one source of capability truth. Native human/assistive-technology acceptance remains separate from a contract test or a synthetic extension probe.

## Primary documentation

These sources establish underlying technology capabilities, not SupraChat deployment or acceptance:

- [Avalonia NativeWebView](https://docs.avaloniaui.net/controls/web/nativewebview): platform-native browser wrapper, navigation, script execution, and messages.
- [Avalonia WebView environment](https://docs.avaloniaui.net/controls/web/webview-environment): initialization-time settings and platform-specific profile/backend options.
- [Microsoft: calling web-side JavaScript](https://learn.microsoft.com/en-us/microsoft-edge/webview2/howto/js): immediate and document-created script hooks.
- [Microsoft: AreBrowserExtensionsEnabled](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2environmentoptions.arebrowserextensionsenabled?view=webview2-dotnet-1.0.3856.49): default disabled and explicit environment enablement.
- [Microsoft: CoreWebView2Profile](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2profile?view=webview2-winrt-1.0.3650.58): unpacked extension installation and profile persistence.
- [Playwright .NET WebView2 guide](https://playwright.dev/dotnet/docs/webview2): connecting through an explicitly enabled CDP endpoint. SupraChat does not currently use this as a production attachment path.
- [Playwright .NET Page API](https://playwright.dev/dotnet/docs/api/class-page): available page methods and event hooks; the app exposes a smaller supported set.
