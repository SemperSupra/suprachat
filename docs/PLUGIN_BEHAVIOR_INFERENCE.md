# Plugin behavioral recovery — CRE-like black-box RDT&E, R1

Owner [SupraChat private DLE](https://github.com/SemperSupra/suprachat-private/issues/2#issuecomment-7452356601). Stacked on [draft #319](https://github.com/SemperSupra/suprachat/pull/319), whose `UsageCorrelationProjection` already preserves distinct plugin/skill lifecycle stages and trace evidence boundaries.

## Goal and observation boundary

Recover a **predictive, falsifiable input/output abstraction** for plugin and skill operations through approved vantage points. Discover tool schema, client errors, native retries, timing, authentication outcomes, session and version dependence, resource boundaries and actual side effects *only when available to a trusted observer*. Do not claim to know source-level internals, hidden model/router states or the unique real implementation from a finite trace.

`BlackBoxBehaviorInference.Infer` is a *pure offline consumer* of typed probe summaries; it **does not invoke plugins** or have plugin-server access. It returns partitioned observed classes with repeat counts, source-probe IDs, observed outcome classes, known fingerprint consistency, and next safe discrimination class. Output `INTERNAL_IMPLEMENTATION_UNKNOWN` and `CALLER_SUPPLIED_NOT_ATTESTED` are binding caveats. A SHA is an evidence fingerprint (for GitHub source blobs it can be SHA-1), not authenticated provenance or a complete provider-response digest.

## R1 real vantage-point findings from ChatGPT tools

Nine approved read-only probes, sanitized receipt in [owning DLE](https://github.com/SemperSupra/suprachat-private/issues/2#issuecomment-7452356601):
- `GitHub.fetch_file` twice at exact public commit/path yielded equal file SHA `d9a29f5a8a227622762afd49d8dc97283c09f40f` and equal content length (3405); distinct main file yielded another SHA `2c56a181c5b75bdb5c162655b1b96b0cf4056254`. Two matched results do **not** establish cache or direct retrieval.
- Missing pinned public file returned `404 NOT_FOUND`. This does not distinguish connector input resolution vs upstream GitHub path refusal without another vantage.
- `GitHub.get_pr_info` returned #319 head/draft/open state. Live PR state is not a read-only immutable snapshot.
- Two `skills.list` responses matched exactly (45 listed); two explicit `skills.read` responses matched exactly. An explicit skill read proves no hidden auto-selection or successful method application.

Real data was *not embedded in the public test fixture* beyond harmless synthetic constants/known public-source blob examples. No raw private tool inputs, responses, prompts, arbitrary paths/URLs, credential data or skill bodies are retained.

## Research methods

Construct a partial Mealy-like input/output model; use input-class partitions, paired reads, cross-session comparison, frozen source version, known principal/authority scope, observable error classes and native effect readback. Active automata learning (e.g. LearnLib) uses reset, output queries and conformance/counterexample queries; full reset or active probes must not be assumed available or safe. ioco input-output conformance and metamorphic testing fit negative/positive controls. Discriminating queries should target cases where competing hypotheses predict different *observable* outputs. H1 stateless direct fetch vs H2 per-client cache vs H3 provider-side cache remain indistinguishable after equal repeated results. Plugin server source/internal OTel instrumentation, native provider request IDs and known cache headers/counters would add independent vantage points when authorized.

Per-group output is `OneObservation`, `RepeatedOutcomeClass`, `RepeatedExactFingerprint`, `ConflictingObservedOutputs` or `InsufficientInputClassification`. These describe **sample evidence**, not truth about hidden implementation or complete nondeterministic state. A conflict under the same declared condition requires controlling missing context (principal, stale source, session, time, middleware and concurrency) before concluding software randomness.

## Experiment plan and acceptance

1. **Passive observation:** capture the useful tool calls already made, with allowlisted input class, execution environment, schema version, session/attempt ID, native status and sanitized digest. Avoid probing arbitrary personal records or performing consequential actions to build a model.
2. **DOE:** variation across pinned/unpinned versions, independently authorized sessions and observed permission states. One factor per matched read-only comparison; explicit rejected/error control. No auth bypass or quota/rate-limit stress.
3. **Hypothesis discrimination:** preregister predicted results, independent held-out observation, contradictions and alternate explanations. The model may abstain when no controlled experiment is possible. Measure out-of-sample prediction accuracy, incorrect confidence, intervention and resource overhead.
4. **Second vantage:** for *owned* plugins add server instrumentation/OTel and match to client events; for third-party plugins rely on documented public source and allowed interface only. BrowserParity correlates authorized DOM observations. DLE holds accepted interpretation, CPE receives research correspondence, Tool Belt owns future callable plugin observability.
5. **Generalize only after evidence:** qualify multiple materially different plugin operations without building a second scheduler, database, credential broker or trace authority.

Synthetic test executable: `SupraChat.ContractTests/BlackBoxBehaviorInferenceChecks.cs`, integrated into the existing .NET 10 contract runner. The tests cover repeated exact retrieval, class-only repetition, single negative, two kinds of counterexample, cross-session false certainty, unknown inputs, malformed/fraudulent metadata, duplicate IDs and bounds. Public free-tier product CI can qualify compilation; no private data is used. **Not a live plugin-internal execution trace, not deployed MCP and not backend reverse-engineering proof.**
