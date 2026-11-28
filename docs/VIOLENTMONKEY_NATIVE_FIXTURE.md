# Official Violentmonkey native fixture

This is a qualification packet for a disposable Windows WebView2 profile. It is
not an installation procedure for a personal profile and does not authorize
authenticated provider operations. Loading an extension, opening its dashboard,
managing a script through MCP, executing that script, and exercising its GM APIs
are separate observations. An unexecuted or skipped observation is unqualified.

## Pinned upstream inputs

| Input | Exact value |
| --- | --- |
| Official extension | Violentmonkey 2.50.0, Manifest V3 |
| Release source | `f3f4e7f50e92f84e83076046171e042ecce6c4ff` |
| ZIP | `https://github.com/violentmonkey/violentmonkey/releases/download/v2.50.0/Violentmonkey-mv3-v2.50.0.zip` |
| Published ZIP SHA-256 | `72f1de5a2edc4bc3cd3b3ca06c2b3631cdde4f06f8ed9e8b2b565bf77258b36c` |
| Dashboard source path | `options/index.html`; settings route `options/index.html#settings` |
| Official MCP source used by preserved harness | `8e85ac81eefedbdf2ccc916873d428aff0d6e121` in `violentmonkey/mcp` |
| Preserved public harness source | `46b6bc2b2dc9379b5c9368fb62d3021cf39bb52a` in `SupraShellScripts/violentmonkey` |

Reverify the downloaded hash and packaged manifest before executing. Derive the
extension ID from actual WebView2 inventory; no fixed ID is assumed. Keep the
verified extraction immutable and alive until the profile is closed. Native
integration must use supported WebView2 COM/environment APIs. The older E2
probe's private-field reflection is not a production integration API.

The preserved public harness is in the closed, unmerged [PR 32](https://github.com/SupraShellScripts/violentmonkey/pull/32):

- `tools/ci/smoke-upstream-mcp-ui.cjs`
- `tools/qualify-upstream-mcp-reuse.mjs`
- `tools/ci/run-mcp-reuse-in-container.sh`
- `.github/workflows/upstream-mcp-reuse-bakeoff.yml`
- `docs/UPSTREAM_MCP_REUSE_BAKEOFF.md`

Its historical userscript intentionally matched no fixture page. Its management
checks do not prove content injection or GM execution. Reuse its official MCP
server and consent lifecycle, then add the live loopback checks below. Do not
create an alternative script-management protocol or a bespoke Workbench.

## Native canary through the official editor

The narrower native probe may install the canary through the existing official
dashboard UI without starting MCP. That qualifies only the UI/injection/GM
checks it actually executes; MCP remains separately unqualified. These controls
were verified against the pinned upstream source, and the packaged CodeMirror
library exposes the ordinary `wrapper.CodeMirror` instance:

| Operation | Pinned route/control | Required readback |
| --- | --- | --- |
| New script | `options/index.html#scripts/_new` | Exactly one `.edit .CodeMirror` editor |
| Enter canary | Existing editor's `CodeMirror.replaceRange(text, {line:0,ch:0}, {line:1e99,ch:0}, 'paste')` | Editor value equals the owned canary; Save becomes enabled |
| Save | Unique `.edit-header button` whose text equals `chrome.i18n.getMessage('buttonSave')` | Route becomes `#scripts/<positive ID>`, Save becomes disabled, no `.edit .fatal`, editor still matches |
| Find owned row | At `#scripts`, unique `.script` containing `a[href='#scripts/<ID>']` | `.script-name` equals the canary name |
| Disable / enable | Owned row's `a[data-hotkey='space']` | Row's `.disabled` class changes, followed by a fresh matching-page execution/absence check |
| Move to recycle bin | Owned row's `a[data-hotkey='x']` | Owned row appears in `#recycleBin` as `.removed` |
| Permanently delete | At `#recycleBin`, owned row containing `a[href='#recycleBin/<ID>']`, then its `a[data-hotkey='x']` | Row absent on fresh dashboard/recycle load and canary absent on a fresh matching page |

Use `replaceRange` rather than `setValue`: upstream deliberately treats
`setValue` as initial clean content. The paste operation and Save button run the
ordinary editor change and conflict-checking save path. Do not call its private
background commands or manipulate extension storage. Require each expected
control to be unique and observed before acting; an absent control is a failed
fixture step, not permission to guess a new selector. Only the owned synthetic
canary ID is eligible for disable or deletion.

Source paths under the pinned extension commit:

- `src/options/views/tab-installed.vue`: New route, hotkey/control mapping,
  toggle and two-stage removal.
- `src/options/views/edit/index.vue`: paste replacement and ordinary save.
- `src/options/views/script-item.vue`: row identity, enabled/removed classes,
  toggle/remove controls.
- `src/common/ui/code.vue`: dirty-event semantics.

## Isolated fixture lifecycle

1. Create an owned disposable user-data directory and serve a minimal inert page
   from an ephemeral `127.0.0.1` port. Use `/suprachat-vm-fixture/first` as a
   matching route and `/unmatched` as a negative route. Neither page should
   contain the canary marker initially. The fixture contains no account data.
2. Create the real Avalonia `NativeWebView` with an explicit extension-enabled
   environment. Install the verified official package with
   `CoreWebView2.Profile.AddBrowserExtensionAsync`. Read back its actual ID,
   enabled state, version, and dashboard page. Package/inventory/dashboard
   results must remain distinct from execution results.
3. Start the official MCP server using Node 24 or later and the official SDK
   `Client` with `StreamableHTTPClientTransport`. Bind only loopback, use an
   ephemeral token, and discard child stdout/stderr. Reuse the pinned harness's
   launch, connection, bounded wait, and cleanup logic rather than inventing a
   new server. Never log the token or connection URL.
4. First check the read-only lifecycle. Before explicit fixture consent the
   negotiated tool list exposes `vm_status` only. Navigate the isolated view to
   the official `mcp_connect.html` connection endpoint. Its extension settings
   section `section.vm-mcp` has a heading `h3[data-status]`; the preserved
   2.50.0 harness observes `idle`, then `pending`, then `open`. In the pending
   state the first of the two visible consent buttons approves this synthetic
   connection. These exact selectors are pinned-fixture details, not a product
   permission bypass. Verify read-only write denial and denied access to an
   ungranted fixture tab.
5. Make a separate explicit writable fixture connection. Use the negotiated
   official `scripts_write`/`scripts_get` tools to create and read back
   `tools/browser-fixtures/suprachat-vm-canary.user.js`. Retain the returned
   script ID and use that exact ID for all further mutations. The script uses
   only loopback matching, content injection, `GM.getValue`, and `GM.setValue`.
   It does not submit a prompt, fetch a URL, access a clipboard, or inspect
   account content.
6. Freshly navigate to the matching route and require the actual DOM attribute
   `data-suprachat-vm-canary` to decode as schema `suprachat-vm-canary/v1`,
   `contentScriptObserved=true`, `gmStorageReadback=true`, `counter=1`, and
   `syntheticOnly=true`. A second full matching navigation must return
   `counter=2`, demonstrating GM storage persistence across documents.
7. Navigate to the nonmatching route and require the marker to be absent.
   Disable the owned script through the negotiated official API, navigate to
   a new matching document, and require absence. Enable it, navigate again,
   and require the next counter. Delete that exact script, verify inventory
   absence, and require a fresh matching document to have no marker.
8. Disconnect MCP, close the native views, stop the owned server child, release
   profile/environment references, and remove the owned disposable files.
   Cleanup must be observed even after a failed intermediate check.

The 2.50.0 read-only harness expected `vm_status`, `scripts_list`, `scripts_get`,
`tabs_list`, `tab_scripts`, `script_logs`, and `scripts_test_match`. Current
upstream documentation can describe tools that require a newer extension;
always use the actual negotiated tool inventory for this pinned tuple. The
official bridge requires its ordinary explicit connection consent and per-tab
grants. No user connection is approved by this fixture.

## Evidence boundary

Record bounded structured outcomes for package, manifest, inventory, dashboard,
MCP consent, management, content injection, GM persistence, negative matching,
disable/delete, and cleanup. Record the tested Windows, Avalonia, WebView2,
extension, and MCP versions. Preserve failures. Emit no token, user-data path,
raw dependency output, profile material, or page text. Keep
`production_admitted=false` unless an independently authorized acceptance gate
explicitly changes it.

These results qualify only the disposable native tuple actually exercised.
They do not qualify authenticated ChatGPT behavior, every GM API, arbitrary
userscripts, automatic prompt submission, macOS WKWebView, Linux WebKitGTK, or
the user's browser profile. A successful portable DOM observer fixture also
does not establish native extension support.

Ad blocking needs separate request-blocking and cosmetic-filtering fixtures.
uBlock Origin Lite is a maintained MV3 candidate; full uBlock Origin has a
different MV2 support envelope, and AdGuard Browser Extension is another
maintained candidate. This canary does not install or qualify an ad blocker.
An ad-block qualification must cover the chosen rules engine, visible cosmetics,
navigation, sign-in, streaming, uploads, and downloads on the actual engine.

Primary upstream documentation:

- [Official Violentmonkey release](https://github.com/violentmonkey/violentmonkey/releases/tag/v2.50.0)
- [Violentmonkey agent access](https://violentmonkey.github.io/guide/ai-agent-access/)
- [Violentmonkey GM APIs](https://violentmonkey.github.io/api/gm/)
- [WebView2 extension API](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2profile.addbrowserextensionasync)
- [uBlock Origin Lite](https://github.com/gorhill/uBlock/tree/master/platform/mv3)
- [AdGuard Browser Extension](https://github.com/AdguardTeam/AdguardBrowserExtension)
