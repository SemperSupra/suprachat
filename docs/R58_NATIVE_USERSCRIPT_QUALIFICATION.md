# R58 native userscript qualification

## Corrected fixture failure

R57's native canary has two distinct observations: WebView2 reported the
`userScripts` namespace as unavailable, and a later navigation timed out before
the canary marker was sampled. Neither observation establishes the other's cause.

The original `LoopbackFixture` awaited a whole client before accepting its next
connection. It had no request deadline, and `ReadLineAsync` could allocate an
unbounded request line before the subsequent length check. A speculative idle
browser socket could therefore prevent a later navigation request from receiving
any response.

An actual TCP rep against the unchanged R57 class reproduced that mechanism: a
navigation behind an already accepted idle socket remained unanswered during the
300 ms observation window, then received its HTTP 200 response after the idle
socket was closed. This proves the fixture defect; historical run
`46170258688` did not record the socket evidence needed to attribute its timeout
to this mechanism.

The correction accepts clients independently, allows at most eight active client
handlers, and applies a two-second absolute header/read/write deadline to each.
The complete HTTP header is capped at 8 KiB and the request line at 4 KiB before
unbounded allocation is possible. It serves only the synthetic loopback routes,
rejects foreign hosts and request bodies, closes each connection, and awaits the
accept loop and every owned handler during shutdown. No raw requests are logged.

The native receipt adds categorical counters for accepted clients, capacity and
deadline refusals, bounded-header refusals, completed responses and synthetic
documents served, together with peak/current clients and observed shutdown.
Response counters describe the fixture server; successful browser navigation and
GM execution still need their existing independent observations.

Run the standalone cross-platform socket regression without starting a browser:

```sh
dotnet run --project SupraChat.WebViewIntegrationProbe/LoopbackChecks/LoopbackChecks.csproj -c Release
```

Its 18 checks exercise actual TCP sockets: a successful response while an earlier
idle connection remains open, absolute idle/partial-header deadlines, request and
header limits, host/method refusal, a full client budget, capacity recovery and
awaited/idempotent shutdown. The native public workflow runs these checks before
its unchanged upstream lifecycle assertions. The compile and socket results do
not qualify Windows native GM behavior.

## Supported full Edge comparison

Full Edge and embedded WebView2 are separate execution environments. A successful
full Edge canary would establish a comparison control, not an embedded-browser
permission grant or WebView2 acceptance.

The next credible full Edge rep must use a fresh, disposable browser profile and
the ordinary extension UI. Microsoft's documented path is **Manage extensions →
Developer mode → Load unpacked → Select the extension directory → Select Folder**.
Use the exact verified upstream package and the same loopback canary. The existing
product package-preparation code already checks its archive, manifest and file
immutability; do not modify the upstream manifest or extension source.

For Chromium versions 138 and newer, the Chrome API documentation requires the
per-extension **Allow User Scripts** control. It explicitly describes an undefined
`userScripts` namespace while the permission is disabled. Record the native UI
state, then use the normal control and observe the public `getScripts` operation
in a reloaded extension context. Edge's actual control availability and behavior
must be observed in its own native rep. Do not infer it from Chrome documentation.

The full comparison must then prove the same positive and negative lifecycle:
create/save through upstream editor, first GM storage readback, persistence across
documents, no execution on the unmatched route, disable/re-enable, deletion and
fresh-document absence, owned browser exit and deletion of the disposable profile.
A navigation failure is an unsampled marker, not proof of script absence. Preserve
the first failed rep rather than retrying the same candidate to obtain a pass.

Current Playwright documentation says Chrome and Edge removed the command-line
extension sideload flags. Therefore, a `--load-extension` Edge invocation is not
an adequate implementation of this comparison. A supported UI interaction or a
separately identified bundled-Chromium comparison is needed. Do not write browser
preferences, enterprise policies, internal permissions or extension storage to
simulate ordinary user approval. No such shortcut or unqualified full Edge
launcher is added by this correction.

The current environment provides Linux compilation/socket evidence, with no native
Edge UI observation. Full Edge execution remains a separate Windows public-runner
packet. The WebView2 canary remains an explicit failing qualification until actual
GM behavior satisfies its existing assertions.

## Official MCP is a separate candidate

The current official Violentmonkey MCP guide requires **Violentmonkey 2.50.1 or
later and Node.js 24 or later**. R57's immutable 2.50.0 canary is preserved for the
userscript comparison and is not current MCP evidence. A later MCP candidate must
independently pin the qualifying upstream release and server, use its documented
connect URL and approval UI, and grant only the synthetic fixture tab. An extension
dashboard, installed inventory entry, userscript canary or listening MCP port
cannot substitute for the actual approved connection and granted-tab round trip.

## Primary references checked 2026-11-28

- [Microsoft: sideload an extension for local testing](https://learn.microsoft.com/en-us/microsoft-edge/extensions/getting-started/extension-sideloading).
- [Chrome: userScripts API and ordinary permission controls](https://developer.chrome.com/docs/extensions/reference/api/userScripts).
- [Playwright: extension testing and branded-browser sideload restrictions](https://playwright.dev/docs/chrome-extensions).
- [Violentmonkey: official MCP setup, prerequisites and tab grants](https://violentmonkey.github.io/guide/ai-agent-access/).
- [Microsoft: WebView2 API overview](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/overview-features-apis).

The inspected WebView2 references do not establish a supported public host API for
the extension's Allow User Scripts control. That is a bounded discovery result,
not proof no such API can ever exist. Existing source, original failures, owner
permissions and production/native-accessibility gates remain unchanged.
