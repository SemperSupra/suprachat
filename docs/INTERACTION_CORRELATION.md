# SupraChat interaction correlation R0 — existing trace + operation lifecycle

Scope: read-only, synthetic/source-qualified first. Public product owners: [#51](https://github.com/SemperSupra/suprachat/issues/51) (shared metadata trace) and [#195](https://github.com/SemperSupra/suprachat/issues/195) (human-directed session control). Private DLE: [suprachat-private #2](https://github.com/SemperSupra/suprachat-private/issues/2#issuecomment-7452184501). The actor flight-recorder/DOM proposal is in [Governance #261](https://github.com/SemperSupra/engineering-governance-private/issues/261#issuecomment-7452144850), [BrowserParity #73](https://github.com/SemperSupra/BrowserParity-private/issues/73#issuecomment-7452140386), and [Tool Belt #170](https://github.com/SemperSupra/mcp-projection-dev/issues/170).

## What is implemented

`InteractionCorrelation.Project` produces one bounded read-only `suprachat-interaction-correlation/v1` projection for the human diagnostic view, deterministic automation and agent clients. It takes the existing `TracePage` from `TraceNormalizer`, an explicitly supplied list of allowlisted `InteractionUiSignal`s, and existing `OperationLifecycleState` records. It creates **no new session ledger, event bus, executor, authentication or data capture**. A caller must already be authorized to read each input; the pure projector cannot authenticate the caller or the UI source.

The UI signals contain only locally minted GUIDs, a local monotonic sequence, an enum kind, UTC observed timestamp and optional locally minted exact trace-event reference. No messages, prompts, DOM, hostnames, raw URLs, provider account/message IDs or credentials are accepted.

Correlation classes:
- `EXPLICIT_LOCAL_REFERENCE_UNATTESTED`: supplied trace event ID matches the selected local session and timestamp window. This is a linked **local metadata observation**, not independently attested network/provider causation.
- `TEMPORAL_CANDIDATE_UNVERIFIED`: a network/traffic observation lies within the bounded time window, but no shared ID exists. No specific event ID is promoted as the match.
- `EXPLICIT_REFERENCE_MISSING` / `EXPLICIT_REFERENCE_TIME_CONFLICT`: preserve missing or contradictory evidence without silently falling back to temporal guessing.
- `UI_ONLY`: no qualifying local trace evidence.

The report always marks host delivery, host awaiting-user, DLE reconciliation, completeness and UI-source provenance **unverified**. `UI_COMPOSER_READY` means a UI signal was supplied; not that ChatGPT delivered a message or the user is awaiting action. An accepted operation validator disposition is distinct from DLE closeout. Out-of-session references, malformed timestamps/enums, duplicate event IDs/sequences, too many events, wrong bound attempts and oversized windows fail before projection. Trace capture gaps remain visible.

This is an architectural consumer of the existing native trace + `OperationLifecycle`; it is not itself a working remote MCP or an always-on observer. Existing `DogfoodObservability` remains the native local diagnostic/event log. `TraceNormalizer` retains its existing metadata consent and bounded ring; adding this projection does not authorize real chatgpt.com WebView capture.

## Evidence and route to useful runtime

`SupraChat.ContractTests/InteractionCorrelationChecks.cs` uses real synthetic `TraceNormalizer` and `OperationLifecycle.Initial` objects to exercise exact/time-only/missing/conflicting joins, duplicates, wrong session, invalid enum/time, boundary limits, privacy and quiet-UI false completion. Existing public `qualify-suprachat.yml` runs the full contract executable on Windows/Linux/macOS free public runners. No private accounts or private source in GHA.

Next READY and separately gated:
1. Add an admitted selected-tab BrowserParity adapter, not a second DOM scraper, to supply only those enum observations, with drift/locale/iframe and Stop/revoke qualification. BrowserParity #73/#109 controls live browser HIL; source-only fixture is not authorization.
2. Connect existing host/provider/operation events through a qualified Tool Belt/MCP endpoint, keeping `trace_id`, local `session_id` and provider/actor `attempt_id` distinct. An ID in self-reported JSON does not authenticate provenance. No automatic universal ChatGPT backend metrics or hidden chain-of-thought.
3. Add a read-only accessible timeline / CLI / agent query projection over the same core, with private DLE/evidence references only after admission. The human-visible chat waiting state must come from host after delivery, not inferred from a quiet DOM.
4. Qualify matched real recovery/instrumented vs uninstrumented browser reps; measure false matches, first-visible latency, observer overhead, checkpoint recovery and human relay saved. Only after independent proof consider production capture, app distribution and DLE/CPE writeback.

**Status:** source candidate/fixtures and public CI subject to exact-head readback; native signed-in capture, host delivered events, authenticated external actor ingestion, and production deployment **NOT_RUN**.
