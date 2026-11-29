# Public runtime drift contract fixtures

These inputs exercise comparison mechanics with **synthetic evidence only**. They do not qualify
a browser engine, authenticated account, agent harness, or model. The scenario and result digests
are public synthetic markers, not private behavioral oracles or references to real model results.
`binding_verified: true` describes the synthetic fixture binding and is not native attestation.

Each JSON file uses the input envelope `{ "requirements": ..., "baseline": ..., "observation": ... }`,
snake_case properties, JSON string enums, and conventional TimeSpan strings. Baselines are candidate
comparison references. Constructing a requirements or baseline record cannot establish owner
acceptance. Requirement and oracle changes remain with their existing authority.

## Fixed-time expectations

The contract test clock is `2026-11-29T00:00:00Z`.

| Fixture | Status at the fixed test clock | Relevant change | Evidence grade |
| --- | --- | --- | --- |
| `synthetic-browser-version-drift.json` | `Drift` | `RUNTIME_VERSION_CHANGED` | `SYNTHETIC_ONLY` |
| `synthetic-model-regression.json` | `Drift` | `VALIDATOR_REPORTED_BEHAVIOR_REGRESSION` | `SYNTHETIC_ONLY` |

Every authority, activation, release, requirement-change, and oracle-change flag remains false in
both cases. A first observation with `baseline: null` instead returns `Unknown` / `BASELINE_MISSING`.

The browser requirements digest is
`8cc000f9dc7b00180ebd627bc2141e22fa394e6ca255d0ae39673dc172c6b6f1`.
The model requirements digest is
`7cf98d2240fdb60711b260b55f4570bb7eacf1bd33ddb7fa993d8acba497a363`.
They were computed independently from the canonical versioned requirement object using SHA-256.

## Host clock behavior

The CLI uses the actual host UTC clock; it does not accept a caller-supplied evaluation time. The
committed fixture timestamps intentionally age. Once they are outside the five-minute observation
horizon, running an unchanged fixture through the CLI correctly returns `Unknown` with stale
provenance. This is not a failing fixture or permission to bypass freshness.

To exercise the current-time CLI comparison path, make a temporary copy and refresh **only** the
baseline and observation provenance timestamps, keeping the baseline at or before the observation.
For the model fixture, also refresh the corresponding validator completion timestamps. Leave the
requirements, validator/cohort IDs, sample/failure counts, synthetic evidence kind, and expected
comparison outcome unchanged. Record the actual refreshed input with its resulting receipt.
Refreshing timestamps does not turn synthetic data into native or model evidence.

## Behavioral interpretation

The model fixture has 20 observations in a fixed scenario/cohort and validator version. The
independent synthetic validator reports two repeatedly confirmed, paired regressions and a
regression-evidence digest. This is a caller-reported assertion; the evaluator does not authenticate
the validator or retrieve the evidence named by the digest. A model self-score, one stochastic failure, a missing result receipt,
a different cohort or validator version, an incomplete sample, or merely higher latency cannot
produce a qualified regression. Above-tolerance aggregate failures without corroborating paired
evidence produce `Unknown` and request independent requalification.

`Match` means agreement within this comparison's stated scope and thresholds. It is never native
acceptance, proof of model equivalence, or permission to execute an adaptation. Adaptation requests
contain digests and fixed reason/action codes only. They can point the existing workset toward
re-observation, rebinding, adapter review, or requalification, but cannot execute a tool, install a
patch, change requirements or an oracle, grant permissions, activate a release, or create a new
scheduler or authority.

## Test entry

`SupraChat.ContractTests.RuntimeDriftTests.Run()` exercises the core without IO or model calls.
The repository's contract-test runner invokes it. The tests cover canonical ordering/UTC and a
golden digest; missing, stale, replayed, incomplete and mismatched provenance; bounded/null inputs;
untrusted metadata and privacy; capability and scope changes; fixed-cohort validator conditions;
noisy performance; immutable receipts; and idempotent adaptation identities.
