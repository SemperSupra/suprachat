# Conversation lifecycle P0 — host, browser and assistant-stage correlation

**Owner priority:** [SupraChat private DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2#issuecomment-7452410998). This P0 is independent of lower-priority plugin/skill source drafts [#319](https://github.com/SemperSupra/suprachat/pull/319) and [#320](https://github.com/SemperSupra/suprachat/pull/320). [BrowserParity #73](https://github.com/SemperSupra/BrowserParity-private/issues/73) retains passive ChatGPT browser-observation authority and its separately held user/account HIL gate. [Governance #152](https://github.com/SemperSupra/engineering-governance-private/issues/152) owns general event/liveness semantics; Tool Belt #170 owns future authenticated MCP exposure.

## P0: composite, not one “thinking / idle” flag

A conversation turn has **three independent observation tracks**:

1. **Host-reported turn**: `UNKNOWN -> INPUT_ACCEPTED -> PROCESSING -> GENERATION_COMPLETED -> DELIVERED -> AWAITING_INPUT`, with `INTERRUPTED` and `FAILED` alternatives. The producer MUST be the admitted host, not model prose, a DOM selector or an untrusted tool result.
2. **Browser-rendered UI**: `INPUT_SUBMITTED`, `USER_MESSAGE_VISIBLE`, `ACTIVITY_VISIBLE`, `ASSISTANT_OUTPUT_VISIBLE`, `OUTPUT_QUIET`, `COMPOSER_READY`, `ERROR_VISIBLE`. Each transition reports what the instrumented client observed. The browser may show first output before host generation ends; disappearance of a spinner, DOM silence or an enabled composer does not prove a host transition.
3. **Assistant-declared ODPAV work phase**: `OBSERVE/DISCOVER -> PLAN -> APPLY -> VERIFY` with reobserve/replan loops. These are voluntary bounded declarations, not access to hidden chain-of-thought, token counters, model internal phases or a guarantee of tool/procedure activity.

**The lifecycle of external tool/subagent jobs is orthogonal.** An awaiting-user conversation turn does not prove they stopped, completed or reconciled. Use existing `OperationLifecycle` and native provider state for those claims. Never let a UI status authorize an external operation.

## Waiting semantics

`ConversationLifecycleProjection.Read` returns `HostAdmissionAsserted` only after a host-origin delivered event followed by host-origin awaiting event, and even then pure reducer **does not authenticate** the host origin. A trusted receiver must verify identity and source-binding at ingress. An enabled UI composer alone returns `BrowserUiOnly`; no event or UI quiet returns `Unknown`. Host failure/interruption remains `Unknown` even if the composer appears ready. `AssistantReplyPrepared` cannot confirm delivery; only actual host/client hooks can emit delivery/awaiting after completing the reply. Host delivery may precede browser visible output, so `BrowserFirstOutputSeen` is separate.

## Contract and safety

`ConversationTurnBinding` holds opaque session/turn/attempt IDs. `ConversationTurnObservation` has unique event ID, source/producer/sequence, UTC observed time and typed event kind. The external `ConversationSourceAdmission` must be supplied by a trusted host; matching GUIDs/Allowed=true in synthetic tests do NOT authenticate them. Per-producer monotonic sequence and exact duplicate replay are enforced, ID conflicts denied; skipped source events flag `CaptureGap`, regressed source clock flags `ClockAmbiguous`. Observations from distinct origins can arrive in either order; no synthesized global causal ordering. Maximum 128 retained observations; overflow denied rather than silently dropping a source event. The reducer is read-only/in-memory and does NOT create a second durable session ledger, background collector, MCP server or browser instrumentation.

No prompts, response text, DOM dumps, browser URLs, cookies, account identifiers, tool payloads, confidential model reasoning, exact backend context usage or credentials are recorded. The result is a **candidate source-side projection**, `UNKNOWN` completeness, `EXTERNAL_SOURCE_ADMISSION_REQUIRED` provenance and no effect/host-attestation authority. It does not claim that chatgpt.com currently exposes host phase transitions to this app.

## Synthetic qualification and next test

`SupraChat.ContractTests/ConversationLifecycleChecks.cs`, invoked from the existing `.NET 10` tri-OS product contract executable, proves correct/negative states: browser composer/UI quiet false-READY, host delivered != host awaiting, browser first output independent of host start/completion, assistant ODPAV declarations separate, exact duplicate replay vs ID conflict, per-source out-of-order/skip and clock regression, wrong turn/attempt/source/admission, host fail/interrupt terminality, and independent external task status. Public free-tier GitHub Actions qualify source without private data.

**Next distinct integration increments:** 
- (A) BrowserParity-owned synthetic semantic DOM fixture with known transition timestamps, deliberately drifting role selectors/iframe boundaries, and a read-only browser adapter; keep #73/#109 consent and HIL gates.
- (B) Host/client event hook or explicit MCP event receiver *only if supported*: emit `turn.accepted/processing/delivered/awaiting` with authenticated provenance. Where no host hooks exist, emit only assistant `reply.prepared` and browser `ui.composer.ready`; leave host status UNKNOWN.
- (C) Join host, browser, assistant-declared and existing `OperationLifecycle` event IDs under trusted session binding; derive a single read-only human/automation/agent timeline; compare with real visible UI and independently read back DLE.
- (D) DOE: compare baseline browser UI vs observer UI on same synthetic/approved selected-tab interaction; score false-awaiting, false-completed, missing transitions, UI latency, event overhead and recovery of interruption. Real logged-in ChatGPT tab remains held until separately admitted, no new account/permission changes.

**No full runtime acceptance, new background monitor or live browser connection is implied by source-only qualification.**
