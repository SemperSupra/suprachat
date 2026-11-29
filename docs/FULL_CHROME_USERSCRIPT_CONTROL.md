# Disposable full-Chrome userscript positive control

This is one finite public-Windows-CI experiment supporting the unresolved native
userscript gate described in [R58](R58_NATIVE_USERSCRIPT_QUALIFICATION.md). It uses
the same verified Violentmonkey MV3 **2.50.0** archive and unchanged loopback GM
canary as the embedded probe. It neither modifies nor relaxes that probe.

## Candidate and reusable components

`SupraChat.FullChromeControl` source-links the existing
`WindowsBrowserExtensions.PreparePinnedAsync`, bounded `LoopbackFixture`, and
canary resource. It reuses the upstream editor and owned-script lifecycle
assertions through a finite Chrome adapter. The maintained native client is
**Selenium.WebDriver 4.54.0**, pinned from the official release and NuGet package;
the net8 client asset has no package dependencies. The existing WebView2 SDK pin
is needed only to compile the shared package-preparation source; this fixture
does not instantiate WebView2 or qualify it.

The browser and ChromeDriver come from the public hosted image. Their actual
versions are recorded, their first three version components must match, and this
first control accepts Chrome **158** only, matching the inspected UI source.
The image is not a browser-version pin. A different browser major produces a
bounded failure rather than silently expanding the qualified envelope.

## Ordinary controls and observation sequence

The fixture requires `GITHUB_ACTIONS=true` and
`RUNNER_ENVIRONMENT=github-hosted`. It creates a new owned profile directory and
observes the actual profile and command line through `chrome://version`.

It then operates the ordinary visible controls:

1. `chrome://extensions` → Developer mode → Load unpacked.
2. An owned native directory dialog → uniquely named Folder field → Select Folder.
3. The uniquely matching Violentmonkey name/version and actual extension ID.
4. Its details → visible Allow User Scripts switch; read back the state through a
   new management document, then use the extension's ordinary Reload control.
   Observe that its success toast was absent beforehand and becomes visibly
   `Reloaded` on the same owned details page before opening the dashboard.
5. A fresh upstream dashboard and the public `userScripts.getScripts` operation.
6. Create/save the unchanged canary through the upstream editor, then require
   first GM readback, persistence, unmatched-route absence, disable/absence,
   re-enable, deletion, and fresh-document absence.

The native picker is restricted to a unique visible `#32770` window belonging to
the started driver's observed process descendants, with bounded UIA traversal.
The first candidate expects the standard English Folder/Select Folder controls.
It has no coordinate fallback or arbitrary desktop typing. Missing, inaccessible,
ambiguous, disabled, or refused controls are evidence of an unqualified path.

The reload completion observation follows the inspected Chrome 158 UI source:
its reload handler shows the localized success toast only after the delegated
reload promise succeeds. With the existing `--lang=en-US`, the exact source label
is `Reloaded`. The fixture reads `cr-toast-manager` inside the extension manager,
then its ordinary open, displayed `#toast` with role `alert` and exact `#content`
text. It requires an absent success baseline immediately before the existing
single reload click and a visible success transition within the existing
12-second bound. It does not dismiss a toast, call a private browser API, or
retry a reload or navigation. No busy-phase observation is required, because
that phase may finish between samples. Previous dashboard failures did not
record this transition, so their exact cause remains unknown.

Each existing click first uses normal viewport centering, then the existing
12-second bounded wait to observe a stable in-view click point. A read-only
sensor uses the first nonzero client rectangle clipped to the viewport, follows
open shadow roots at that point, and requires the target or a composed descendant
to own it in two consecutive samples. Only then does the fixture issue one
ordinary WebDriver element click. The Load unpacked picker starts after this
preparation, preserving its own deadline. A blocked or unstable target produces
a fixed refusal code; a subsequent intercepted click still fails. The fixture
does not retry clicks, synthesize JavaScript clicks, remove overlays, or change
styles, permissions, wait limits or acceptance gates to make a click succeed.

The client uses ChromeDriver's documented `enableExtensionTargets` target-filter
capability so the owned extension page remains discoverable. It does not use
Selenium's separate unsafe web-extension convenience option. ChromeDriver uses
an ordinary pipe to the browser and a local WebDriver service. The actual browser
arguments must confirm the owned profile and pipe and contain none of the
declared sandbox, certificate, web-security, sideload, permission, or remote-port
overrides. Driver defaults that disable popup blocking/phishing detection or use
a mock/basic key store are excluded, as is `test-type`.

No extension manifest/source, browser preference/Local State file, enterprise
policy, or permission database is edited. Installation and the user-script grant
come from the browser's normal controls. No owner profile, credentials, account
sign-in, provider page, model, or MCP connection is used.

## Failure, cleanup, and evidence

Categorical checkpoints preserve the first failed phase; vendor output and raw
UI, profile paths, IDs, scripts and debugging addresses are not exported. A
failed Load unpacked click is distinguished from waiting for the native picker.
Known Selenium exception subtypes produce fixed categories, including click
interception, an unavailable interaction, stale element, unexpected alert, or
missing window, element or shadow root. Unknown driver errors retain a generic
category; no exception message is used to infer a cause. A
diagnostic failure cannot replace the first canary/control failure. Final success
requires the complete lifecycle, the actual permission API result, immutable
package re-verification, observed normal owned process exit, removed owned files,
and stopped/drained loopback clients. A forced process cleanup cannot pass. PID
reuse is fenced with observed process start times. The pinned client's public
`StartAsync` starts the explicit-path driver before its readiness await, allowing
the fixture to observe that PID before readiness or the browser's new-session
request. A separate host receipt records an outer deadline or forced termination;
host exit is never used as proof of browser cleanup.

The independent Python validator rejects missing lifecycle facts, scope
escalation, incomplete API observations, wrong runtime pairs and cleanup gaps.
Its negative checks are validator evidence, not native browser evidence.

Receipt version 2 adds a separate `after_reload_document` observation so the
earlier `dashboard_observed` flag cannot be mistaken for a working post-reload
dashboard. It records only whether a sample completed, a categorical document
ready state, expected-URL and owned-runtime identity matches, i18n availability,
the dashboard marker, and a fixed secondary diagnostic code. No URL, runtime ID,
document text or raw exception is exported. The original navigation/UI failure
is retained even if this diagnostic fails. Historical version 1 receipts remain
unchanged and must be read with their corresponding source contract.

If that sample positively identifies the owned extension document, the existing
public `userScripts.getScripts` observation may run even after a dashboard UI
timeout. It rechecks URL and runtime identity within the same script before the
API call; a changed context is refused. This is diagnostic information only: a
failed dashboard gate still prevents the completion flag and canary sequence.
These diagnostics do not substitute for the separately observed reload-success
transition, dashboard gate, full canary lifecycle, or cleanup. A passing receipt
also requires the clean post-reload ownership, i18n, and dashboard-marker facts.
There is no hidden browser API, navigation or click retry, or longer
readiness/API deadline.

```powershell
dotnet build SupraChat.FullChromeControl/SupraChat.FullChromeControl.csproj -c Release
python tools/full-chrome-control/verify-receipt.py --self-test
# On the disposable hosted Windows runner, after verifying the pinned archive:
./tools/full-chrome-control/Test-FullChromeControl.ps1 `
  -Archive "$env:RUNNER_TEMP/Violentmonkey-mv3-v2.50.0.zip" `
  -ReceiptPath "$env:RUNNER_TEMP/full-chrome-control.json"
python tools/full-chrome-control/verify-receipt.py "$env:RUNNER_TEMP/full-chrome-control.json" --require-pass
```

The path-filtered [workflow](../.github/workflows/qualify-full-chrome-control.yml)
retains only the bounded child/host receipt and phase marker for seven days. A
failed native control remains a failed workflow; no retry-to-green rule exists.

A positive result qualifies this exact disposable **full-Chrome** control. The
embedded baseline is WebView2 157.0.4341.60, whereas the inspected hosted full
Chrome was 158.0.8127.89. A full-browser pass therefore does not isolate the host
as the sole causal variable, establish an embedded permission mechanism, grant
production admission, or qualify MCP or authenticated provider behavior.

## Primary sources inspected

- [Selenium 4.54.0 release](https://github.com/SeleniumHQ/selenium/releases/tag/selenium-4.54.0)
- [Selenium.WebDriver 4.54.0 package](https://www.nuget.org/packages/Selenium.WebDriver/4.54.0)
- [Selenium 4.54.0 public driver-service startup](https://github.com/SeleniumHQ/selenium/blob/selenium-4.54.0/dotnet/src/webdriver/DriverService.cs)
- [Selenium 4.54.0 protocol-error classification](https://github.com/SeleniumHQ/selenium/blob/selenium-4.54.0/dotnet/src/webdriver/WebDriver.cs)
- [Chrome ordinary unpacked installation](https://developer.chrome.com/docs/extensions/get-started/tutorial/hello-world#load-unpacked)
- [Chrome userScripts permission and context reload](https://developer.chrome.com/docs/extensions/reference/api/userScripts)
- [ChromeDriver capabilities](https://developer.chrome.com/docs/chromedriver/capabilities)
- [WebDriver in-view center and click interception](https://www.w3.org/TR/webdriver2/#element-click)
- [ChromeDriver 158 click geometry and hit-testing](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/test/chromedriver/element_util.cc)
- [Chrome 158 toolbar controls](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/browser/resources/extensions/toolbar.html.ts)
- [Chrome 158 extension details](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/browser/resources/extensions/detail_view.html.ts)
- [Chrome 158 ordinary reload and success-toast sequence](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/browser/resources/extensions/item_mixin.ts)
- [Chrome 158 English reload labels](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/app/extensions_strings.grdp)
- [Chrome 158 toast presentation](https://github.com/chromium/chromium/blob/158.0.8127.89/ui/webui/resources/cr_elements/cr_toast/cr_toast.ts)
- [Chrome 158 visible permission-row control](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/browser/resources/extensions/toggle_row.html.ts)
- [Chrome 158 toggle semantics](https://github.com/chromium/chromium/blob/158.0.8127.89/ui/webui/resources/cr_elements/cr_toggle/cr_toggle.ts)
- [ChromeDriver 158 defaults](https://github.com/chromium/chromium/blob/158.0.8127.89/chrome/test/chromedriver/chrome_launcher.cc)
- [Inspected hosted Windows image](https://github.com/actions/runner-images/blob/win25-vs2026/20261123.321/images/windows/Windows2025-VS2026-Readme.md)
