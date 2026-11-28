# Portable embedded-page observation and draft staging

The portable observer reads the DOM of the actual page supplied by its host.
Native WebView and separate Playwright hosts report distinct evidence kinds;
neither is browser-extension or upstream Violentmonkey MCP evidence. Preparing
an observer object or a script does not establish a connection. A matching page
readback is required.

## Host integration

`BrowserDomObservation` belongs to one workspace. The native host executes
`BeginDocument(uri)` on that workspace's `NativeWebView`, then executes
`SnapshotScript(includeText)` and passes its result plus the current URI to
`TryAccept`. The host invalidates the object at navigation start or adapter
destruction and compares `Generation` around every asynchronous call. The
document token changes even if a reload returns to the same URL. SPA URL changes
also advance an internal route generation; query strings and route identifiers
are not exported in snapshots.

The default constructor labels matching readbacks `NATIVE_PAGE_DOM_READBACK`.
`ForAutomation(workspaceId)` uses `PLAYWRIGHT_PAGE_DOM_READBACK` for a separate
automation browser, including when it observes a loopback HTTP page. A loopback
URL alone does not establish synthetic fixture ownership. Explicit fixture
factories accept only loopback HTTP origins and label evidence
`SYNTHETIC_BROWSER_FIXTURE`. They cannot relabel a real provider origin as
synthetic. These labels identify the intended host; the host must actually
execute and return the script from that page.

Native DOM observation accepts only default-port HTTPS `chatgpt.com` and
`chat.openai.com`. The normal automation host additionally accepts HTTP loopback
origins. Other sites are outside these DOM read/stage operations even when the
separate browser's generic navigation or ARIA operations can reach them.

`StopScript()` contains its original document token. A delayed close operation
cannot stop an observer installed for a later document. The host clears memory
with `Detach()` on close/destruction. Neither the token nor a page response is a
grant of remote execution, filesystem, provider, or extension authority.

Normal operation is structural. Names, node text, message text, and composer
values are omitted until the host explicitly requests text. Password, hidden,
and file-input values are never read. The script does not read cookies or browser
storage and has no network, clipboard, or persistence path. Full-text readbacks
are private page content: keep them in the local inspector's memory and exclude
them from logs, CI artifacts and structural exports. Text transfer into another
workspace surface is a separate explicit user action.

Text opt-out calls `RevokeTextCapture()` immediately: retained snapshots and
drift are cleared, host generation advances, and late full-text replies are
refused. The inspector coalesces a text-scope change during a busy browser call
into one follow-up refresh, even with Follow changes off. Document identity is
retained so the structural read can use the existing observer.

## Observation model

Snapshots contain document/route/revision identity, bounded element records,
derived DOM roles, observed message regions, composer matches, mutation version,
and explicit bounds/limitations. Optional additive v1 fields now carry element
geometry, document ready/visibility/focus/viewport state, and explicit accessible
frame and open-shadow-root records. Older v1 payloads remain readable; absent
fields mean unknown, not false or zero. Role and name derivation is a DOM heuristic,
not the browser's computed accessibility tree. The observer follows accessible
same-origin frame documents and open shadow roots. It does not access
cross-origin frames, discover closed shadow roots, render canvas pixels,
extract CSS pseudo-elements, or recover virtualized/unloaded messages.

Each element receives an opaque `n` plus integer object identity from an
observer-local `WeakMap`. Frame document identities distinguish navigation
within an unchanged iframe element. These are identities of actual DOM objects
for that observer lifetime, not provider message IDs, persistent components,
authenticated session identities, or cross-page synchronization keys. Frame
records distinguish `SAME_ORIGIN_OBSERVED` from `INACCESSIBLE`; inaccessible
documents supply no document identity or ready state. Closed roots are still
unobservable and are never reported as inspected. Detached observed roots are
disconnected when the next bounded capture reconciles the live root set.

Geometry comes from standard
[`getBoundingClientRect()`](https://developer.mozilla.org/en-US/docs/Web/API/Element/getBoundingClientRect)
in the element's **owning viewport**, including local frame coordinates. It is
rounded to integer CSS pixels, bounded to 16,777,216 in magnitude, and marks
clamping explicitly. Positive dimensions round outward. Viewport intersection
does not establish unobscured visibility, hit-test success, screen coordinates,
or native display scaling. Document state samples
[`readyState`](https://developer.mozilla.org/en-US/docs/Web/API/Document/readyState),
[`visibilityState`](https://developer.mozilla.org/en-US/docs/Web/API/Document/visibilityState),
focus and viewport dimensions; it is a current sample, not a lifecycle event log.
The active-element identity is the top document's own active-element property,
not a claim about the deepest focused shadow descendant.

These additions remain safe for structural export: they contain only bounded
numbers, booleans, allowlisted categories and opaque object identities. They do
not include DOM IDs, frame names, URLs, query strings, titles or attribute values.
The host validator rejects malformed extended data, duplicate object identities,
claimed closed-root access, and unknown fields.

The mutation version tracks the observer's notifications and input events. It
is not a total count of browser changes. Each capture also checks the current
route and discovers new accessible roots. Streaming values are labeled
`STREAMING_HINT_OBSERVED`, `IDLE_HINT_OBSERVED`, or `UNKNOWN`. They describe page
attributes/controls, never server-side completion or successful submission.

Message text preserves line breaks, indentation, tabs, and literal spacing,
with paragraph/block and `br` boundaries represented as line breaks. Semantic
labels and short node summaries may normalize whitespace. Message extraction
remains bounded DOM text, not an exact reconstruction of every rendered style;
the code/message transfer source must not use a normalized semantic label.

Drift compares the previous and current bounded snapshots. Structural, geometry,
document-state, frame-document and shadow-root changes are separate; missing
evidence stays unknown. Text comparison is unknown unless both samples included
text. A route change starts a new comparison boundary. Extended snapshots use
opaque object identities to match nodes: inserting a sibling no longer changes
the identity of the existing element at the old traversal path, while replacing
an element at the same path is an actual removal/addition. `MovedNodes` reports
path or parent changes; an ancestor move may therefore count descendant paths
as moved. Older snapshots fall back to labeled `TRAVERSAL_PATH` correspondence.
Neither correspondence method establishes application-level message provenance.

| Bound | Maximum |
| --- | ---: |
| Element records | 1,024 |
| Examined elements | 5,000 |
| Traversal depth | 48 |
| Observed document/shadow roots | 64 |
| Frame documents attempted | 16 |
| Explicit frame / open-shadow-root records | 16 / 64 |
| Message regions | 64 |
| Text budget per capture | 32,768 UTF-16 code units |
| Text per message | 4,096 UTF-16 code units |
| Node text / derived name | 128 / 160 UTF-16 code units |
| Serialized snapshot | 256 KiB UTF-8 |
| Staged prompt / expected draft | 32 KiB UTF-8 each |

Bounds are reported individually. The result is always a bounded observation,
even when none of its limits was reached. A host must not describe the last
captured message as the complete/latest conversation response when traversal,
message, depth, text, or payload limits were reached.

## Local draft staging

`StagePromptScript(text, expectedRevision, expectedValue = "")` can populate
only a unique, rendered, connected, enabled `prompt-textarea` composer observed
in the top document or its accessible open shadow roots. Frame contents are
diagnostic only. Read-only textareas, native disabled controls (including a
disabled fieldset), and inert ancestry through open shadow hosts refuse edits.
Rendering checks require a positive client rectangle and reject hidden,
`aria-hidden`, display/visibility/content-visibility hiding, or zero-opacity
ancestors across open shadow hosts and accessible frame boundaries. ARIA
semantics are inherited even when the descendant still has a client rectangle;
see [`aria-hidden`](https://developer.mozilla.org/en-US/docs/Web/Accessibility/ARIA/Reference/Attributes/aria-hidden).
Names and message text under those hidden ancestors are omitted too. This is
conservative: an ancestor with hidden visibility still excludes a child that
overrides that property. Offscreen and occluded content remains a separate
diagnostic boundary; viewport intersection is not permission to act.
The operation checks the document token, SPA route, capture
revision, pending mutation records, and exact current draft value. It rescans
the bounded actionable scope to detect a newly attached open shadow composer.
Incomplete scan/depth/root coverage refuses staging. A nonempty existing draft
is preserved unless the caller supplies its exact expected value.

The operation emits cancellable `beforeinput`, rechecks scope/draft/revision,
writes literal text, emits `input`, and verifies immediate DOM readback. It never
clicks Send, dispatches a submit event, or calls form submission. Its success
state is `STAGED_LOCAL_DRAFT` with `IMMEDIATE_DOM_READBACK_ONLY`, not provider
acceptance. Readback requires the same route and a still-connected unique
composer after input handlers run. `READBACK_MISMATCH` means an edit was
attempted but its current effect was not verified; it does not mean no edit
occurred and must not trigger an automatic retry. The native UI must let the
user review the visible result. Frontend state can change after this immediate
check; a later snapshot can observe that.

## Qualification boundary

`BrowserDomObservationTests` exercises host-side scope, monotonic revisions,
data validation, structural/text drift, JSON boundaries and stale receipts with
synthetic inputs. `tools/browser-dom-observer.test.mjs` exercises the actual
observer script in an isolated loopback Chromium fixture, including open/closed
shadow roots, accessible/inaccessible frames, navigation, ambiguous composers,
human drafts, literal staging, no submission and resource bounds.
R58 adds actual-browser regressions for ancestor-hidden light/shadow composers
and text, stable object correspondence across insertion/replacement, viewport
geometry and lifecycle samples, iframe document replacement and detached-root
cleanup. The ancestor-hidden test failed against the original R57 observer
(`composerCount` 1 instead of 0) before the owning visibility correction.

Run the browser suite with `SUPRACHAT_REQUIRE_DOM_BROWSER=yes` in CI. An absent
browser is a missing qualification environment, not a pass. This fixture does
not establish authenticated ChatGPT behavior, native WebView2/WKWebView/WebKit
behavior, extension/GM APIs, or screen-reader acceptance. Those require separate
runtime observations against their exact candidates.

`tools/browser-dom-machine.test.mjs` additionally spawns the actual Automation
DLL through `SUPRACHAT_MACHINE_DLL` and exercises its JSON-RPC stdio browser
host against an owned loopback form. It checks the separate-browser evidence
label, text opt-in, confirmation and token/revision refusal, actual literal
draft readback, human input preservation, full/SPA navigation invalidation,
zero Send/submit/POST counters, and process shutdown. It requires the same real
Playwright browser environment; a startup failure remains unqualified. Use
`SUPRACHAT_REQUIRE_DOM_BROWSER=yes` so a missing machine DLL also fails CI.

## Related maintained capabilities

Use official [Violentmonkey](https://violentmonkey.github.io/get-it/) and its
[official MCP server](https://github.com/violentmonkey/mcp) for userscript
management. Negotiate the connected extension's actual tools and version;
upstream script management is not a generic DOM/navigation controller. The
portable observer neither installs Violentmonkey nor emulates its GM APIs.

Windows WebView2 can load unpacked extensions when the environment enables
them. Its [extension profile API](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2profile.addbrowserextensionasync)
requires an intact local unpacked directory, persists installation per profile,
and does not supply a full browser toolbar/popup UI. Successful installation of
a manifest alone does not prove Violentmonkey injection, GM APIs, MCP, or
adblock filtering in WebView2.

For a Chromium MV3 content-blocking candidate,
[uBlock Origin Lite](https://github.com/gorhill/uBlock/tree/master/platform/mv3)
is maintained and uses declarative rules; the full
[uBlock Origin](https://github.com/gorhill/uBlock) remains an MV2 design with a
different capability envelope. [AdGuard Browser Extension](https://github.com/AdguardTeam/AdguardBrowserExtension)
is another maintained extension candidate. A native request filter and a
cosmetic DOM filter are separate mechanisms. Test required authentication,
streaming, uploads, downloads and script-manager behavior before applying a
ruleset; package loading alone proves none of those outcomes. This observer
does not include a blocking ruleset or infer advertisements from arbitrary
conversation text.
