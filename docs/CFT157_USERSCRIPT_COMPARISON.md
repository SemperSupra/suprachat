# Chrome 157 disposable userscript comparison (R62)

Status: independent source/CI experiment; **not** a SupraChat product release, embedded WebView2 permission bypass, or owner-browser qualification.

## Why

The embedded WebView2 native probe reports browser `157.0.4341.60` and observes the extension's `chrome.userScripts` namespace as unavailable with no initial GM marker. The full-Chrome 158 control [R61 #219](https://github.com/SemperSupra/suprachat/pull/219) qualified the unmodified Violentmonkey 2.50.0 GM lifecycle through ordinary browser permissions and reload.

R62 holds the Chrome **major version** at 157 using the supported standalone Chrome for Testing **157.0.8103.78** browser/driver pair. These are **different Chromium builds** from WebView2 157.0.4341.60 and different hosts. A pass proves the unchanged archive/canary works on one more browser runtime; it neither proves nor disproves that WebView2's host integration uniquely causes failure.

## Owned evidence and pins

- Official Chrome for Testing [catalog commit](https://github.com/GoogleChromeLabs/chrome-for-testing/commit/be44d7fd2e34526ba0e3046663b7f9986b7946d5): version 157.0.8103.78, Windows win64 browser and ChromeDriver.
- [Non-executing asset-discovery run](https://github.com/SemperSupra/suprachat/actions/runs/46240684899) measured official archive size/SHA256:
  - `chrome-win64.zip`: 209,854,321 bytes, SHA256 `5f6ec40206407112702e163bf694d07f9fdc8ccbd346c70ce61fa62f716493f9`.
  - `chromedriver-win64.zip`: 11,537,069 bytes, SHA256 `1aef985d02c9118d0034c23bb627e380b05a46950f9e17bb060a4b171056f8f0`.
  - The scout did not extract or execute either unpinned binary.
- The **unchanged** upstream Violentmonkey MV3 2.50.0 package remains SHA256 `72f1de5a2edc4bc3cd3b3ca06c2b3631cdde4f06f8ed9e8b2b565bf77258b36c`. The existing embedded/reused loopback canary is not altered.
- The test downloads only these three fixed HTTPS artifacts in a disposable public Windows CI workcell; verifies byte lengths, hashes, ZIP location/expansion and unchanged extension package before browser execution.

## Explicit experiment isolation

`SUPRACHAT_CFT157_EXPERIMENT` is a test-project **compile-time** symbol set only by the [isolated workflow](../.github/workflows/qualify-cft157-control.yml). It switches two test-only identity assertions: browser version must begin `157.`, and receipt evidence/baseline are `DISPOSABLE_CFT157_EXPERIMENT_AND_LOOPBACK_ONLY` and `CHROME_157_EXPERIMENTAL_PUBLIC_CONTROLS`. Without the symbol, the original accepted Chrome 158 checks and receipt identity compile exactly as before. The original 158 strict validator is unchanged and separately self-tested by the experiment.

The [157 validator](../tools/cft157-control/verify-receipt.py) enforces the exact experimental identity, a fresh initially disabled public permission, an observed *undefined* prepermission API, a working public `getScripts` plus registration after the user-facing Allow User Scripts switch and observed reload, all unchanged GM lifecycle predicates, bounded loopback and normal owned process cleanup, plus a separately completed host process/receipt with no forced termination. Unrecognized source, version, field, status or scope is rejected; no receipt grants product/WebView2/owner permission.

The two native fixtures operate only public browser controls. No injected preference store, Chrome Local State edit, enterprise policy, commandline privilege override, custom extension fork, account sign-in, ChatGPT prompt, paid API, owner credential, or model inference is involved. The native Chrome 157 experiment has its own strict validation and result artifact. Both `SupraChat.FullChromeControl` (original Chrome 158) and `tools/cft157-control` experimental validation run under the same PR's ordinary public CI.

## What observations mean

- **Positive 157 GM lifecycle**: the original archive/canary and ordinary permission path are functional in full Chrome on both tested major 157 and 158. This narrows, but does not resolve, the embedded difference.
- **A visible extension control or a version string alone** is not proof of API functionality. A missing toggle, absent reload completion, undefined namespace, unsuccessful method or missing first marker is an experimental failure, with first-failure and cleanup evidence preserved.
- **Exact WebView2 capability** remains unqualified until its own host/profile supports and visibly exposes an authorized equivalent public permission path and passes actual GM behavior on that host. If no supported path exists, record a capability limit and consider a separate explicitly scoped native document-injection architecture; do not call that Violentmonkey compatibility.
- **Owner browser, native assistive tech/IME, authenticated provider, model behavior and release gates** remain independent.

## Supported reproduction

Use a **public GitHub-hosted Windows** PR-triggered workflow from an exact reviewed source commit. The immutable SHA pins and their source are in `tools/cft157-control/Get-Cft157Pair.ps1`. A fresh build, real native browser/driver process with a fresh owned profile, the original unmodified extension/canary, normal public UI controls, and cleanup are mandatory. A raw shell run on an owner workstation is not an admitted target.

Review the three files `cft157-control.json`, `cft157-control.json.host.json` and `cft157-control.phase.txt` in the CI artifact. Download and verify the exact ZIP digest and read both JSON documents before accepting the strict completed-host/native-result conjunction. The comparison is evidence for browser capability analysis, not license to modify the embedded WebView2 user profile or relax the original required userscript gate.

Authority: canonical WoW v0.0.4 and [private SupraChat DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2).