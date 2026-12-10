# R35 BrowserParity census → cross-plane observability bridge

**Status:** public synthetic RDT&E candidate; no authenticated browser, protected runtime, external provider, or deployed sensor/actuator qualified. The authority remains [SupraChat private DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2) and BrowserParity [#76](https://github.com/SemperSupra/BrowserParity-private/issues/76) / [#208](https://github.com/SemperSupra/BrowserParity-private/issues/208). This is a **read-only consumer**, not a new browser-control framework, a second session authority or an admission issuer.

## Why it exists

BrowserParity's already-public `browserparity.runtime-capabilities/v1` census (public [`capabilities.js`](https://github.com/SemperSupra/sempersupra.github.io/blob/main/experiments/runtime-census/capabilities.js)) has a 100-feature capability vocabulary, functional-vs-surface-vs-policy status codes and ten advisory workload profiles. It intentionally runs in-page, on an operator click, with `IN_PAGE_ONLY_NO_EXPORT` handling. BrowserParity also records public synthetic Chromium/Firefox/WebKit results, but *none* establishes managed Menlo/NIPR/SIPR browser access, host identity or capability to act.

The missing cross-plane seam is a source-limited **evidence classification**, not another active probe. This package only consumes a report **explicitly supplied** by its caller and a separate **caller-asserted, not authenticated** scope. It will never fetch a website, inspect a browser/profile, read private session state, request a permission, export the raw census, issue a tool call, or drive UI.

## Evidence and semantics

`Project([]byte, Scope, now, maxAge)` returns `suprachat-browser-census-observation/v1` with:

- caller-supplied opaque session/producer/host-run IDs, source revision and engine/profile *labels*, plus 1–5 minute freshness/gap evidence;
- normalized allowlisted capability statuses and evidence classes, **without** label/group/API/reason or source URL/UA/raw payload;
- feature IDs from the pinned public donor catalog. Unlisted IDs with otherwise valid evidence contribute only to `unknown_feature_count`, which is omitted when zero. Their names and evidence rows stay out of the projection. Invalid evidence returns fixed diagnostics;
- candidate sensor/actuator *surfaces* such as DOM observation, Fetch completion, SSE/WS API, WebGL, WASM and disposable storage. Every candidate has `authority: NONE`. Presence is never functional proof; functional checks qualify only bounded **synthetic primitives**; opt-in temporary storage never proves persistence;
- fixed `CALLER_SUPPLIED_NOT_ATTESTED`, `UNKNOWN` completeness and false authority/managed-runtime/persistence flags. An exact alias match is neither host attestation nor causality.

A malicious caller can forge an entire internally consistent report *and* its scope. The bridge checks grammar, bounds, duplicate fields, run counts, stage/evidence correspondence, claimed freshness and loss, but **cannot authenticate its producer**. That is a later admitted host-side task with independent provenance and session lifecycle evidence. Do not equate public GHA with the managed work browser. A `NOT_RUN`, `POLICY_GATED`, `BLOCKED`, stale or capture-gap observation must never be treated as evidence that an external event did not occur.

## Use by three audiences

Human: read the local JSON classification and its explicit evidence grade. Automation/agents: consume the deterministic `Readout` JSON or call the pure Go package; never interpret the `ACTUATOR_CANDIDATE` label as permission to act. The CLI requires both local `-report` and `-scope` files and returns only categorized metadata. It fails closed if either is missing. **Do not place work-browser, private account or protected runtime reports in public runners, GitHub logs, this CLI's public tests, or chats.** Managed-runtime qualification requires separately operated in-session controls and approved result handling.

Run source-only tests on Go 1.23+ without network packages:

```sh
cd tools/qualification/browser-census-bridge
GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local go test -count=1 ./...
GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local go vet ./...
```

The public CI workflow runs Linux, Windows and macOS native synthetic tests, including malformed JSON, forged scope, stale and gapped observations, 100-row normalization, temporary storage nonpromotion and a separate actual local CLI subprocess. This is not a real browser test. No GH Action may checkout private BrowserParity source; the public schema is the only dependency.

## Progression after independent review

1. Compare exact canonical public census test vectors against this consumer, including BrowserParity engine/version outcomes; independently replay the public synthetic artifacts. This RDT&E candidate is not yet a production adapter.
2. In an *admitted*, cooperating local browser host, add monotonic host-run identity, versioned capture provenance and a bounded receipt; join it with the existing SupraChat `TracePageStructure`/operation scopes only after independent host authentication and source binding.
3. Run paired baseline/restricted synthetic browser profiles across Chromium/Firefox/WebKit, then qualify actual managed behavior **only via authorized in-session execution**. Compare instrumented vs minimal-observer perturbations and visual/accessibility/graphics/storage capability. No automatic transfer of managed reports or bypassing protections.
4. Actuators remain disabled until existing BrowserParity #3 policy, SupraChat #195 authenticated owner/epoch and independent effect-readback gates pass. Public source tests cannot authorize network requests or provider mutations.
