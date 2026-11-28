# R58: page observation and transfer corrections

R58 continues issue #211 on the exact R57 tree
`57a8bf4dbbdcec43aa2dc03269a993b5f0005e1a`. The terminal/browser source remains
a draft candidate; a source correction does not install or release the product.

## Inspector behavior

The inspector keeps the actual workspace's page and workbench as its targets.
Transfers from a modeless inspector now require that workspace to be active. If
the main window has switched elsewhere, the inspector stays open and explains
which workspace to select; it does not quietly create an invisible review or
redirect text into the newly selected workspace.

A response review now returns the identifier of the review it actually created.
An older asynchronous request cannot report a newer session's review as its own
success. Navigation, closing, changing the text-capture permission or changing
the active workspace fences completion. Text already placed in the review editor
is retained for explicit recovery, without accepting the stale review.

The inspector serializes refresh, review and stage operations. Following can be
off while a completed stage attempt requests one fresh observation; that read
does not repeat the mutation. Transfer results remain visible separately from
the periodically refreshed observation status. Periodic polling no longer
announces a live-region message every second.

At small window sizes and large text settings, the command area has a bounded
scrolling region and wrapped labels, leaving a usable page reader. The owned
Avalonia experience checks exercise this surface with script/source doubles.
Those checks are not native WebView, screen-reader or provider acceptance.

## What a staging receipt establishes

A successful receipt establishes immediate text readback from the observed page.
SupraChat does not request Send. The normal input events can invoke page or
extension handlers, so the receipt does not certify the absence of every
external side effect. A timeout or unverifiable readback remains an unknown
effect and is never automatically retried.

## Userscript qualification remains separate

The pinned upstream package is still Violentmonkey 2.50.0. R57 observed extension
registration, dashboard and editor behavior, but its WebView2 runtime did not
expose the required `chrome.userScripts` API. Current official MCP integration
requires a newer upstream package and remains unqualified. Native settings and
the shared machine-readable browser configuration now state those limits.

The R58 native fixture correction bounds request size, absolute client lifetime
and concurrent sockets. An idle speculative browser connection can no longer
serialize all later requests behind an unbounded read. The socket tests prove
that fixture behavior independently. They do not establish that this defect
caused R57's original navigation timeout, or make WebView2 support an unavailable
extension API.

## Remaining product boundaries

The DOM is an untrusted observation, and semantic DOM attributes are not the
platform accessibility tree. The native inspector and separate Playwright
browser retain different contexts. This increment does not connect the default
provider actuator ports, establish authenticated human priority, add continuous
conversation synchronization or authorize automatic adapter repair.

Current native accessibility, provider, session-control and release gates remain
in #152, #195, #206 and #51. Exact run results and retained failures belong in the
candidate PR and the existing private DLE.
