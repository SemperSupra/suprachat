# Runtime drift and the native Agent workbench

Issue #215 owns this bounded candidate, building on #211 and the R58 browser
observer. This document describes implementation and qualification boundaries;
it is not a release or owner-device acceptance receipt.

## Outcome

SupraChat can observe a changing browser or native agent session, compare bounded
metadata with a versioned reference, and prepare an adaptation request. An agent
can use that request to prepare a source change in its selected workspace. The
existing repository review, independent checks and deployment authority decide
whether the change becomes active. A model cannot approve its own replacement
requirements, validator, baseline or permission envelope.

The native Agent shares the workbench pane with Terminal. It uses the maintained
Codex app-server, its normal account/configuration and Codex-owned thread history.
The terminal remains a normal interactive PTY. Neither interface depends on
scraping the other's presentation.

## Evidence planes

| Plane | Sensor | Useful claim | Limit |
| --- | --- | --- | --- |
| Embedded browser | Actual per-view adapter/native handle and bounded DOM observation | Backend identity, available runtime version, document/route identity, composer and structural changes | Presence is not qualification; inaccessible frames, closed roots and unexposed versions remain explicit gaps |
| Native harness | App-server initialize response, account/model discovery, typed bidirectional events and protocol health | Bound process/thread/turn, observed inventory, request/response compatibility and lifecycle faults | Available model IDs are not behavioral evidence; request acceptance is not completion |
| Model behavior | Versioned fixed-cohort validator summary | Comparable task-specific regression evidence when identity, coverage and provenance are adequate | A model's self-score or a single successful answer cannot qualify its own behavior |
| Repository/CI | Exact source revision, fixed fixtures, native process tests and platform receipts | A candidate passed the named tests on the named substrate | Synthetic fixtures and hosted runners do not prove an authenticated owner's WebUI, local model, IME or assistive technology |

Ordinary message text, scrolling and turn activity must not trigger a structural
repair. Changes to a composer contract, missing capabilities, a protocol shape,
model identity or a validated behavior cohort are different observations with
different follow-up requirements.

## Adaptation loop

1. Read current requirements and the existing DLE/repository assignment. Preserve
   exact revisions and the current authority boundary.
2. Observe the bound surface. Record provenance, observation time, completeness,
   scope and any gaps; keep text capture separately opted in.
3. Compare with a reference for the same subject and scope. An absent, stale or
   incomparable reference produces UNKNOWN, not an invented success.
4. Construct a metadata-only adaptation request with the reasons and evidence
   needed to reproduce the discrepancy. Page/model content is untrusted data.
5. Prepare the smallest source/configuration change in an isolated candidate.
   The generator cannot rewrite the fixed validator or requirements as a way to
   pass, and cannot widen its own execution rights.
6. Run independent contract, negative and real process/browser fixtures. Bind
   every receipt to the candidate's exact source and platform.
7. Activate only through the existing authorized deployment/review path. If an
   observation or receipt becomes stale, reobserve instead of reusing approval.

The current in-memory monitor may capture an initial *candidate comparison
reference*. This is not an accepted baseline. MATCH means only that comparable
metadata matches that reference. It never grants actuation, release, model
qualification or policy authority.

## Human, automation and agent interfaces

The browser inspector exposes runtime/drift metadata in Changes and stages a
metadata adaptation request through the existing reviewed draft path. Follow is
bounded to the active inspector/workspace/document; closing or navigating fences
old observations. It does not silently submit to ChatGPT.

The native Agent connects only after an explicit Connect action. Starting the
application or changing the selection does not start a model turn. Connect uses
native Codex sign-in, observes available model IDs and creates a thread in the
selected working directory. Send starts a turn. Steer and Interrupt bind to the
current thread/turn; interruption acknowledgement is not proof that an in-flight
effect stopped. Typed requests permit only the explicitly supported one-request
decisions. Unsupported, incomplete or stale requests are refused.

Connect performs one bounded native `model/list` observation. **Check model
availability every two minutes** is a separate, initially paused local control: enable it for
two-minute checks while connected, pause it without interrupting the native
turn, or choose **Refresh availability** for a single check while paused. The
metadata gate is separate from turn control, so a held inventory response does
not block steering or interruption. Pause cancels and fences the automatic
observation; its acknowledgment does not claim the upstream request was undone.
Failed, malformed or paginated inventories remain gaps, and an ordinary UI
repaint cannot refresh their actual response timestamp. The combined drift
receipt expires after three minutes. This is an availability/protocol observation
and makes no model inference request.

The shared automation executable exposes:

| CLI | JSON-RPC | Effect |
| --- | --- | --- |
| `runtime-drift-contract` | `runtime/drift/contract` | Describe the bounded metadata/evidence contract |
| `runtime-drift-assess --stdin` or `--params <JSON>` | `runtime/drift/assess` | Compare caller-supplied requirements, optional baseline and observation; return assessment and adaptation request |

The assessment envelope explicitly says it did not inspect a running GUI or
invoke a harness/model. It rejects unknown/repeated fields and oversized input.
The assessment clock is host UTC; callers cannot supply a convenient clock to
make stale evidence appear fresh. No command, patch, prompt or embedded script
from an input packet is executed.

## Local Drift Watch

The **Drift Watch** option shares the workbench pane with Terminal and Agent.
One application-owned service supplies every workspace view. **Start**, **Pause**,
**Check now**, and the cadence control share the same local settings and latest
receipt with the CLI and agent interface. A new state directory starts paused,
with a 60-minute cadence; supported cadences are 15 through 1,440 minutes.

An enabled setting is saved intent. It does not prove that a process is alive.
The watch runs while SupraChat or `drift-watch-run` is open. Closing the app or
foreground process cancels its owned checks and releases ownership. Reopening
honors the saved setting. The application never creates an OpenAI/ChatGPT task,
OS scheduled task, daemon, model turn or source-editing agent as a consequence of
enabling the watch. If an existing local service manager is used to keep the
foreground command running, that manager owns its process lifetime.

The watch compares the build's existing supported package/runtime pins against
fixed public NuGet and OpenAI Codex release endpoints. Package pins are derived
from the owning build source and the existing Codex catalog, rather than a
separate hand-maintained version list. The machine contract reports exact
sources, pin evidence and bounds. Requests are unauthenticated HTTPS GETs, with
bounded responses and timeouts and no arbitrary URL or redirect support. Only
normalized version metadata, timestamps, reasons and evidence hashes are retained;
release prose is never interpreted as a command or a model instruction.

A different upstream version is **availability evidence**, not a reproduced
runtime defect, a recommended upgrade, model behavior qualification or permission
to modify source. Browser and Agent runtime observations remain their own evidence
planes. Comparing a fixed private model-behavior cohort still requires the
existing admitted model route, independent validator, comparable baseline and
budget. A local capable actor may consume these receipts, reconcile the current
DLE, and prepare the smallest authorized adaptation using the existing source
and qualification path.

Settings and the latest receipt are bounded atomic local files under SupraChat's
application-data directory. Independent processes serialize settings updates and
hold an OS-owned check lease; the persisted due time prevents duplicate scheduled
checks. Pause changes an epoch so a quickly resumed watch cannot adopt a late
result from before the pause. Check now works while paused and never enables the
schedule. Failed sources retain the last successfully observed version and its
original timestamp as explicitly incomplete evidence. A receipt fingerprint
ignores normal timestamp churn so repeated identical findings can be deduplicated.
These files are control and evidence projections, not a second project work ledger.
They are unsigned local observations: their hashes bind the recorded inputs for
comparison, but do not authenticate a validator or provide cryptographic
attestation. Corrupt or inconsistent state is refused instead of becoming a new
enabled default or an invented success.

| CLI | JSON-RPC | Effect |
| --- | --- | --- |
| `drift-watch-contract` | `drift/watch/contract` | Read fixed sources, source pins, bounds and side effects without network access |
| `drift-watch-status` | `drift/watch/status` | Read saved settings, receipt freshness and observed runner/check state |
| `drift-watch-configure` | `drift/watch/configure` | Partially update enabled state and/or cadence; omitted fields retain their current values |
| `drift-watch-check` | `drift/watch/check` | Perform one bounded local public metadata check, including while paused |
| `drift-watch-run` | Foreground CLI lifetime | Run the local scheduler until Ctrl+C or termination, under the saved settings |

```text
suprachat-cli drift-watch-configure --enabled true --cadence-minutes 60
suprachat-cli drift-watch-run
```

From another local terminal, `suprachat-cli drift-watch-configure --enabled false`
pauses checks. `Ctrl+C` stops the foreground process without changing the saved
setting. For disposable qualification or an explicitly separate local instance,
CLI commands accept `--state-dir <absolute-directory>`; the equivalent JSON-RPC
field is `state_directory`. Configure additionally accepts `enabled` and
`cadence_minutes`. Unknown, repeated, malformed or mutation-shaped fields are
rejected. Help never invokes an operation. CLI stdout and JSON-RPC responses are
structured data, with no need to scrape a GUI or terminal presentation.

A single-check response includes `check_disposition` and `committed_check_id`.
`COMPLETED` or `UNKNOWN` identifies a newly committed receipt; the latter retains
explicit source gaps. Contention, cancellation, a pause, invalid state or storage
failure has its own disposition and no committed ID. Reading a retained receipt
after a cancelled or skipped request is not proof that the requested check ran.

Qualification includes real CLI and stdio processes, cross-process partial
settings updates, cancellation/freshness/lease adversarial fixtures, and owned
UI semantics and compact layout. Public runners also preserve actual public HTTP
observations, including explicit UNKNOWN failures. The separate observed-Codex
comparison workflow reuses the existing credential-free schema/initialize/EOF
probe against an exact hash-pinned version without changing the packaged runtime.

## What may run in parallel

Browser runtime/DOM work, the native Agent view/transport work, and the pure drift
contract/behavior fixtures have disjoint source ownership and can proceed in
parallel after they agree on their narrow shared records. Independent read-only
upstream research and platform qualification jobs can also run concurrently.

Shared CLI and view integration follows those API agreements. Freeze one source
candidate before comparing independent results. Source publication, expected-head
updates, receipt reconciliation and baseline/deployment decisions are sequential.
On one owner profile, navigation, approval, turn submission and shutdown are also
sequential; concurrent actors must not mutate the same session/profile.

## Local-only qualification frontier

The reasoning controller owns source implementation, fixtures, builds, public/free
CI and receipt reconciliation. A capable local actor receives only work requiring
an installed native backend, the owner's normal authenticated ChatGPT/Codex
session, installed local model service, native assistive technology or IME.

The cold start should identify one immutable candidate and the authoritative DLE
baton. The actor first verifies source and installed runtime identity, then uses
an isolated disposable workspace. It observes ordinary ChatGPT login without
extracting cookies or replacing it with SIWC. It qualifies English, German and
Thai text/IME where available, user-priority interruption, stale binding rejection,
typed approvals, close/reconnect, actual model identity and bounded validator
cohorts. Private transcripts and effectiveness results stay in the private
authority. Only sanitized fixture/runtime metadata belongs in public receipts.

Missing local access is UNKNOWN with a concrete next action. It is never a reason
to fabricate owner acceptance, retry an uncertain side effect, merge a candidate,
change the owner's profile or relax the existing #195, #152, #51 and #211 gates.
