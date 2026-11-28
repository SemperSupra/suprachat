# R57: runtime terminals and WebUI integration

This candidate continues [#211](https://github.com/SemperSupra/suprachat/issues/211) on the R56 source from [#212](https://github.com/SemperSupra/suprachat/pull/212). It implements the next bounded part of runtime discovery, native terminals, userscript hosting and actual embedded-page observation. The PR qualification receipt records the exact tested tree. Source availability, fixture success, native runtime success and authenticated provider acceptance are distinct states.

## Terminal behavior and ODPAV

SupraChat's interactive terminal owns a long-lived operating-system pseudoterminal. It uses Windows ConPTY on Windows and pinned MiniPty 1.7.1 native PTY support on Linux/macOS. The terminal renderer is the existing xterm.js surface. The shell supplies editing, history, completion, aliases, functions, startup files, job control and command execution.

The one-shot command runner remains a separate mode. A new shell for each command cannot preserve `cd`, shell variables, running jobs or in-memory history in the way the interactive terminal does.

| ODPAV step | Implemented behavior |
| --- | --- |
| Observe/discover | Inspect OS/architecture, actual PTY backend, executable availability and installed shell/profile sources. Discovery does not execute shell startup files, a Windows Terminal profile or a WSL distribution. |
| Plan | Resolve the selected profile or executable, argument array, directory, environment and elevation delivery. Report unsupported profiles and missing runtime dependencies explicitly. |
| Act/apply | Start the actual shell/program through the matching native PTY, or request a separate elevated Windows process through native UAC. |
| Verify | Observe process startup, output, input, resize and exit. Elevation handoff reports only what the OS launch API establishes; it does not claim that a command in the new window succeeded. |

POSIX shell discovery reads `/etc/shells`, the configured login-shell environment and recognized shells found on `PATH`. It checks executable permissions and deduplicates equivalent executable entries while retaining entrypoint semantics such as `sh` versus `bash`. A custom program need not be in the shell list: **Terminal actions → Run a program…** accepts an executable path/name, an argument array and an optional absolute startup directory.

Linux shells normally start interactively; macOS shells normally start as interactive login shells. The selected shell reads its own startup configuration. R57 does not substitute its own history/completion implementation. Basic history and filename completion have real PTY tests; optional tools such as fzf, Bash programmable completion, Zsh plugins or PowerShell prediction remain the user's shell configuration.

### Same machine, environment and permissions

The child process runs where SupraChat runs, under its OS user and privilege context. It inherits the application's environment, followed by imported profile settings and explicit workspace overrides; the shell's startup files may then change it. This does not copy the transient environment of another already-open terminal. `PATH` changes made after starting SupraChat may require an application restart. A remote/WSL/container shell has that target's environment and permissions.

There is no fixed command allowlist in the interactive PTY or arbitrary-program launcher. Installed command-line tools and terminal applications can run if the runtime, architecture, shell and OS permissions permit them. This is not a claim of perfect rendering support for every terminal protocol or GUI application. Stop owns the terminal process; independently detached children may survive.

The GUI argument editor uses one literal argument per line, so spaces and metacharacters within a line are not shell syntax. Its empty editor means zero arguments and cannot express a sole empty argument. An ordinary shell command or the structured CLI plan's JSON array can represent empty arguments. Shell redirection/pipelines belong in an actual selected shell, not in the direct executable field.

### Windows Terminal integration and elevation

R56's read-only JSONC adapter remains the source of Windows Terminal launch settings. It reuses resolvable profiles, default selection, executable/arguments, startup directory and environment. Installed PowerShell, Command Prompt and resolvable WSL profile sources are discovered on the Windows host. A user can reload discovery or choose another settings file. The original settings file is not changed.

This is launch-profile compatibility, not an embedded copy of the Windows Terminal application. Renderer appearance, fonts, actions/keybindings, window layout, fragments, shell-integration implementation and unsupported connection adapters are not imported. Unresolved dynamic profiles stay visibly unavailable. A profile requesting fresh Windows environment reconstruction is also refused rather than approximated silently.

**Open elevated terminal** on Windows uses normal UAC and opens a separate native window. It does not embed an administrator shell in the ordinary SupraChat PTY. An embedded elevated PTY would require a separately qualified broker. On POSIX, an explicitly elevated launch uses discovered `sudo` in the PTY, with normal policy and interactive authorization. No password collection or elevation bypass is implemented. Source tests do not perform UAC/sudo authentication.

### Human and machine entry points

| Operation | Native UI | CLI / agent |
| --- | --- | --- |
| Discover runtime | Interactive terminal availability | `terminal-runtime` / `terminal/runtime/read` |
| Verify the packaged PTY | Actual shell startup/output/exit | `terminal-runtime-verify --confirm` / `terminal/runtime/verify` with `confirm:true` |
| Discover profiles | Profile picker; reload | `terminal-profiles` / `terminal/profiles/list` |
| Plan arbitrary executable | Run a program → Check launch | `terminal-plan --params <JSON>` / `terminal/launch/plan` |
| Start actual PTY | Start shell / Run program | Existing command/session execution remains separate; the new launch-plan API is read-only |
| Windows elevated window | Terminal actions → elevated terminal | `terminal-open-elevated --confirm --params <JSON>` / `terminal/elevation/open` with `confirm:true` |

Launch metadata omits raw executable arguments and environment values. The local UI can display the selected executable so distinct installed copies are identifiable.

## Embedded userscripts: reuse upstream Violentmonkey

The integration uses unmodified upstream Violentmonkey. It does not resurrect the retired custom Workbench, duplicate script CRUD, replace GM APIs or build another MCP server. Script management and agent consent belong to the official extension and official MCP implementation.

The Windows implementation uses the pinned public WebView2 SDK's environment-loader export and public COM interfaces. It enables extensions before creating the browser environment, retains that native environment for the views' lifetime, verifies an official archive, installs it through `AddBrowserExtensionAsync`, checks enabled inventory, and opens the extension's own dashboard in a separate native view using the same SupraChat browser profile. No private reflection bridge from the earlier experimental E2 probe is adopted.

Pinned package:

- Version: **2.50.0**, MV3.
- [Official ZIP](https://github.com/violentmonkey/violentmonkey/releases/download/v2.50.0/Violentmonkey-mv3-v2.50.0.zip).
- SHA-256: `72f1de5a2edc4bc3cd3b3ca06c2b3631cdde4f06f8ed9e8b2b565bf77258b36c`.
- Immutable application-owned extraction directory; original package and every extracted file are verified.
- Extension identity is read from actual registration. This release has no fixed manifest key, so the owned directory must remain stable.

In **Settings → Browser sessions**, enable Windows extensions and restart SupraChat. Select **Install upstream Violentmonkey…** and the exact official ZIP, then **Open Violentmonkey dashboard**. Manage scripts and approve any official MCP connection there. Developer tools are a separate startup preference. SupraChat workspaces share the application's persistent browser profile; they do not inherit the system Edge/Chrome profile or its installed extensions.

Extension registration is not proof that content scripts, GM storage, interception, popup entry points or MCP work in a particular embedded runtime. The qualification fixture uses an owned loopback page and a matching userscript to test GM write/read persistence and a DOM marker. It must not substitute the older nonmatching CRUD canary for actual userscript execution. Tokens and synthetic browser profiles are disposable and excluded from public evidence.

The [first native R57 qualification run](https://github.com/SemperSupra/suprachat/actions/runs/46168697119) verified registration, the upstream dashboard and ordinary canary creation, but did not observe the canary execute. The integration remains an opt-in candidate, not a qualified userscript runtime. The PR receipt records subsequent diagnostics and the exact tested version; a successful install message alone must not be presented as script-execution readiness.

The portable macOS WKWebView and Linux native WebView do not become Chromium extension hosts through this implementation. They retain the portable DOM inspector. Uniform extension behavior across all OSes would require either engine-specific implementations or a separately evaluated common Chromium host. That remains an architectural decision with packaging, resource, update and accessibility costs.

Official MCP capabilities are negotiated with the connected version. In particular, newer upstream documentation describes `GM_mcp` / `GM.mcp` handlers introduced in 2.50.1; the 2.50.0 pin must not claim those newer capabilities.

## Actual DOM observation, drift and transfers

**Inspect page** opens a native inspector bound to the selected workspace's actual `NativeWebView`. It injects a bounded observer, executes snapshots in that view and accepts them only with matching document identity, origin and monotonic revision. Navigation, workspace close and browser destruction invalidate the observation. **Follow changes** polls while the inspector is open. A stalled native operation pauses following; prompt staging is never automatically retried.

The observer records semantic DOM regions, roles, message roles, composer matches, mutation/route versions, accessible frame documents and open shadow roots. Structural changes and content changes are compared separately. Streaming state is a DOM hint, not server completion. Node keys are snapshot traversal positions; they are not permanent React component IDs.

Page text is off by default. Enabling it retains bounded text in the inspector's memory. **Save structure snapshot…** deliberately excludes page text and input values. Password/hidden input values are never part of a snapshot. The detailed bounds and tests are in [the portable observer contract](PORTABLE_DOM_OBSERVER.md).

This observer does not dump browser-process memory, cookies, closed shadow internals, cross-origin frames, all unloaded conversation history, canvas content, framework state or the platform accessibility tree. A 1,024-node snapshot with explicit truncation is not a full DOM archive.

Two real transfer operations are included:

1. **Review response for terminal** sends selected observed text, or an untruncated observed assistant region, into the existing session draft review. Text remains data until the established execution path is separately invoked.
2. **Stage reviewed chat draft in page** uses the selected session's existing reviewed local draft. It requires a current, unique, connected composer and an empty page draft; it checks document/route/revision before mutation and verifies the immediate readback. It never clicks Send. A readback mismatch after an input attempt is an unknown effect, not proof that nothing changed.

The existing session ledger and draft owner remain authoritative. R57 does not add a second conversation database or infer provider message IDs from a traversal index. Reliable continuous synchronization still needs versioned adapters, conversation/message provenance, stream reconciliation, deduplication, conflict handling and authenticated provider evidence under the existing gates.

### Automation scope

`browser-dom-snapshot --params '{"url":"…","include_text":false}'` captures a bounded observation in a separate isolated Playwright context. A retained agent browser uses `browser/start`, `browser/navigate`, `browser/dom/read` and `browser/dom/stage`. Staging requires explicit confirmation, the observed document token and revision. It only stages text and returns local readback evidence.

These machine operations label their scope as `separate-playwright-context`; they do not attach to a running GUI's signed-in ChatGPT view. The default global provider sensor/actuator registry remains disconnected. A native inspector's successful readback does not activate those unrelated ports. An attached agent bridge for the embedded profile must use the existing session/control authority and prove its identity, lifetime and effects.

The new native DOM observer accepts only default-port HTTPS `chatgpt.com` and `chat.openai.com`. The machine DOM operations additionally accept HTTP loopback pages for local work. Generic browser navigation/ARIA operations have a wider HTTP(S) scope; that does not widen the DOM observer's supported origins.

## Deeper diagnostics and automatic adaptation

The intended diagnostic bundle has complementary views: DOM structure, semantic/accessibility information, rendered geometry/screenshots, event/navigation lifecycle, resource/network metadata where supported, and application-adapter evidence. BrowserParity's existing research and fixtures should supply reusable knowledge; SupraChat owns only its adapter and host integration.

On Windows/Chromium a deeper future capture can use supported DevTools Protocol DOMSnapshot, DOM, Accessibility and runtime observation. Native engine adapters must report their omissions. Raw content capture requires an explicit scope and bounded retention; structure-only samples are better defaults for long-lived drift history.

Automatic changes follow ODPAV too: observe an unexpected structure, compare with a versioned baseline, propose an adapter/userscript change, replay it against captured/owned fixtures, verify navigation/composer/stream/attachment behavior, apply a bounded version and retain rollback. A changed class name must not cause the system to guess and click the nearest button. Failure to identify a unique target stops that action and produces new evidence for repair. Detection can be continuous before every transformation is safe to repair automatically.

## Advertising and content filtering

OpenAI's [current ads documentation](https://help.openai.com/en/articles/20001047-ads-in-chatgpt) describes ads for eligible Free/Go accounts and ad-free Plus/Pro/Business/Enterprise/Edu accounts. Turning off personalization does not remove ads. Product behavior must be re-observed as it changes.

The proposed filtering design has two layers: maintained upstream request rules/filter lists through capabilities actually supported by each browser runtime, and scoped cosmetic rules for identified ad placements. First-party ads sharing endpoints with chat data may require page-level handling. The observer should retain an original structural view and annotate which transformations it applied, so an ad removal is not misclassified as provider drift or ingested as an assistant response.

A filter must have site-level controls, matched-rule diagnostics, an immediate disable/rollback path, and fixtures proving that normal prompts, streaming, sign-in and attachments still work. Installing a userscript manager is not installing an ad blocker, and no live ChatGPT ad-filter rule or guaranteed future ad suppression is claimed by R57.

## Qualification and remaining admission

Local evidence includes the app/automation build, contract checks, 64 profile cases, 30 runtime planning cases and 12 actual Linux Bash/PTy cases covering history, completion, persistent state, environment, Unicode, resize, exact argv, exit and owned stop. The local real-browser fixture cannot be claimed successful when its Chromium download is unavailable; public CI requires that browser and cannot skip it. Native Windows/macOS and extension receipts belong in the PR qualification record. Published binaries run the fixed PTY marker verifier, and the signed macOS app repeats it after bundle staging. The macOS MiniPty shim and executable helper remain adjacent sidecars rather than disappearing into the single-file bundle.

The existing authenticated provider, native human and assistive-technology admission gates remain open where their required observations are missing. A successful synthetic loopback fixture is valuable evidence of that exact runtime path, not acceptance of every ChatGPT account, locale, browser update or UI experiment. This branch is a reviewable source candidate and does not install or deploy itself to a user's computer.
