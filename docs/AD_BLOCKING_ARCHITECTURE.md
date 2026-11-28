# Embedded-browser ad blocking plan

This is a proposed implementation, not a claim that SupraChat currently blocks
ads. The portable DOM observer and the Violentmonkey host do not install an ad
blocker or filtering lists. Report request blocking, cosmetic filtering, and
provider-specific compatibility separately. No blocker can promise that it
removes every advertisement.

## Reuse by native engine

| Engine | Concrete implementation path | Evidence still required in SupraChat |
| --- | --- | --- |
| Windows WebView2 | First evaluate unmodified maintained MV3 blockers such as [uBlock Origin Lite](https://github.com/gorhill/uBlock/tree/master/platform/mv3) or [AdGuard Browser Extension](https://github.com/AdguardTeam/AdguardBrowserExtension) through the existing explicit extension environment. | Real declarative request blocking, allow/exception behavior, cosmetics, settings, and lifecycle on the exact WebView2 runtime. Extension installation alone proves none of these. |
| Windows host filtering fallback | Use WebView2 `WebResourceRequested` with a maintained filtering engine and published list format, only if the extension route fails a concrete required capability. | Correct request context, frame/worker scope, latency, exception handling, cancellation, and profile ownership. Do not implement a new adblock language or a broad hostname substring deny list. |
| macOS WKWebView | Compile WebKit JSON with `WKContentRuleListStore`, then attach the result to the view's `WKUserContentController`. | Supported public native-handle integration in Avalonia, actual blocked/allowed requests and basic cosmetic rules, installation/removal, and engine-version compatibility. |
| Linux WebKitGTK | Compile/store WebKit JSON with `WebKitUserContentFilterStore` and add its filter to the view's `WebKitUserContentManager`. | Actual runtime availability and native integration, rule-subset compatibility, blocked/allowed requests, cosmetics, and lifecycle. Chromium extension evidence does not apply here. |

Microsoft documents host interception and response overrides as supported
WebView2 operations. The current three-argument
[`AddWebResourceRequestedFilter`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.addwebresourcerequestedfilter?view=webview2-dotnet-1.0.4314.35)
accepts request-source kinds; the older two-argument overload is deprecated and
has documented iframe limitations. Document sources include iframes and
dedicated workers. Shared/service-worker interception needs one owner per
profile to avoid duplicate handling. Install filters before navigation. Handler
work can delay requests, so matching must be bounded and avoid synchronous
network or disk work. See Microsoft's
[network-request guide](https://learn.microsoft.com/en-us/microsoft-edge/webview2/how-to/webresourcerequested).

The official
[`AddBrowserExtensionAsync`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2profile.addbrowserextensionasync)
contract establishes unpacked extension loading and profile persistence. It
does not establish that WebView2 implements every Chrome/Edge extension API.
No affirmative primary WebView2 compatibility matrix for the required DNR
operations was found in this review. Edge's general Manifest V3 documentation
is insufficient evidence for WebView2. Keep DNR status unqualified until a
native fixture proves the exact operations the selected blocker uses.

Apple's [rule-list store](https://developer.apple.com/documentation/webkit/wkcontentruleliststore)
compiles and persists rules but does not attach them automatically. Its
[compiled rule lists](https://developer.apple.com/documentation/webkit/wkcontentrulelist)
use Safari content-blocker JSON. WebKitGTK's
[filter store](https://webkitgtk.org/reference/webkit2gtk/stable/class.UserContentFilterStore.html)
and [`add_filter`](https://webkitgtk.org/reference/webkit2gtk/stable/method.UserContentManager.add_filter.html)
are available since WebKitGTK 2.24. API availability is separate from SupraChat
having a qualified native integration.

## Maintained rules and cosmetic behavior

For the WebKit path, evaluate
[AdGuard SafariConverterLib](https://github.com/AdguardTeam/SafariConverterLib)
instead of writing a new rules converter. It translates an explicit supported
subset of AdGuard rules to WebKit JSON. Basic CSS hiding is native; advanced
CSS and scriptlets require additional execution support. Preserve conversion
warnings and unsupported-rule counts. Verify the chosen converter version,
upstream list versions, license notices, output hash, and the actual WebKit
syntax accepted by each target runtime before shipping.

Use the blocker's upstream default lists initially, with explicit per-site
exceptions and a simple off switch. A list update should be verified and
applied as a complete generation, with the previous working generation retained
for rollback. Keep profile-level settings distinct from a workspace's local
page layout rules. Do not apply both a blocker extension and a second native
network engine to the same request without an explicit reason and tests.

Network rules prevent selected resource loads. Cosmetic rules hide verified
page elements; they cannot undo a request that already occurred. First-party
sponsored material can share a response with ordinary application content, so
network blocking may be too broad. Provider-specific cosmetic rules must use
observed, narrowly scoped UI semantics and refuse an ambiguous match. The DOM
observer can reveal drift, but a structural resemblance or the word “ad” in
conversation text is not enough evidence to hide content.

## Acceptance sequence

Start with a disposable local native fixture: one blocked resource, one allowed
resource, an explicit exception, a cosmetic target, an ordinary control that
must remain visible, and dynamic insertion. Verify server request counts and
rendered visibility independently. Cover top document, relevant frame and
worker paths, reload, disable, and removal. Run the exact selected blocker or
compiled rules rather than a substitute mock. Missing runtime support is a
failed or unqualified capability, never a skipped pass.

Then exercise authorized provider acceptance with navigation, authentication,
streaming, upload, download, userscript manager, and keyboard/accessibility
behavior. This requires separate authorization for account operations; it is
not part of the public synthetic probe. Keep page content, request URLs, tokens,
and profile data out of public artifacts. Bounded counts, versions, rule hashes,
and individual result states are sufficient to report the synthetic evidence.
