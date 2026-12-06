# R48 — Parallel execution way of working (human, automation, agent)

**Status:** durable engineering policy proposal. Public product, source, and qualification live in `SemperSupra/suprachat`. Private [DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2) records current authority, exact revisions, and any admitted manifest. The optional `worksets/active-parallel-workset.json` pointer identifies the manifest when available on its referenced revision. The concurrent-session mission remains `SemperSupra/suprachat#195`. Public #7, #19, #38, #39, and #51 preserve prior work. Agent Dispatch provides authorized execution.

**Pointer continuity note (2026-11-29):** The private `worksets/active-parallel-workset.json` pointer may be absent from `main` while a proposal is still under review. Absence holds **only tasks dependent on that unverified manifest**, not independently authorized bounded READY tasks already present in the latest private issue #2. Reconcile exact authority and acceptance for each task. Do not fabricate a default pointer or globally pause safe independent work.

## Default scheduling behavior

At **every iteration**, fetch live GitHub issue/PR/CI status, both `AGENTS.md` contracts, and the private DLE workset. Construct a *dependency DAG* of bounded work packages. Select a **maximal safe antichain** of at least two independently READY packages if possible, rather than just the highest READY package. Give priority to independent critical-path work, failure-domain isolation and throughput per iteration; do not conflate "two GHA matrix jobs" with two independent engineering packages.

An independent package has:
- one repo, issue/owner, a unique branch or isolated worktree, and disjoint mutable file-tree ownership;
- exact task class, version/commit/input fixtures, changed-path allowlist and 1–3 concrete acceptance oracles;
- explicit actor and capability envelope, tools and cost/authority limits;
- negative tests, evidence and rollback/retirement policy; no ambient credentials;
- its own receipt, branch/head, PR and CI run URL, plus a DLE continuation baton.

Use two to four independently owned lanes per iteration; `max-parallel: 2` for any single public hosted-GHA workflow. If local actor capacity or free-tier quota is exhausted, continue source review, bounded offline fixtures and other public-safe lanes. Do **not** claim that starting a matrix or opening a PR is execution/qualification. Do not relaunch failed/stale work without reconciling its exact branch/head first. No private GHA minutes; no paid API; no recursion until authorized.

The controller/actor must maintain three explicit sets: **READY**, **ACTIVE**, and **HELD/BLOCKED**. READY tasks may run as a batch only when they have no outstanding dependencies, overlapping write ownership, common non-shareable physical resource, or unapproved privilege boundary. Recompute the antichain at each reconciliation. Tasks behind a gate remain HELD while unrelated lanes continue. If only one task is runnable, record the proof of why the width is one and what unblocks the next parallel lane; do not simulate concurrency.

## Sequential critical path, explicit gates

1. Read current DLE and validate authority, ownership and exact immutable baselines; human session owner may preempt at any time.
2. Where parallelizable: separate code contracts, adversarial tests, docs/source review, OS/platform adapters, independent protocol qualification, accessibility and UX.
3. **Gate** shared semantics/contract compatibility before integration; no races in common files.
4. **Gate** externally authenticated session-owner admission and durable W9 control epoch before a real tool action; source-policy CI does not qualify actual human preemption.
5. **Gate** single-writer integration and exact-head CI/independent review before applying shared state; never concurrently mutate the same ledger or guarded durable event.
6. **Gate** real authorized HIL, W8/W9 identity/revocation, ownership-safe cancellation, cross-device session continuity and three-audience same-task parity before release.
7. **Gate** merge/release/deletion/credential/paid resource operations on explicit owner authority as specified in the current private workset. Avoid deleting branches/failed receipts solely to make a clean board.
8. Reconcile GitHub issues, PR reviews, CI, DLE statuses, evidence links, exact owner decisions and next batons *for the whole batch* before new work.

At any human instruction to pause/change intent, admit a separately authenticated human-owner control action via the actual trusted session owner; fence affected work, preserve unrelated safe lanes, and reconcile. Never interpret a prompt, HID event or UI click as authentication. Distinguish intervention **requested**, worker **quiesced**, and external effect **verified stopped**.

## Small-model actor assignment contract

The local actor must not infer new architecture or implement a sprawling plan. It should receive each tiny job as a schema-bounded record:
`{task_id, authoritative_issue, repo, exact_base_sha, allowed_paths, objective, allowed_tools, oracle_command, negative_test, max_cost, expected_receipt, blocked_by}`.
Include one negative test and one deterministic PASS oracle. Scope at most one subsystem per task. An actor may propose the next dependency, but may not silently expand its own authority. A failed run returns typed `BLOCKED`, `FAIL`, or `EVIDENCE_INCOMPLETE`, with minimal proof and next action, never a fabricated success. Humans should not shuttle batons between agents; link GitHub DLE.

## Three audiences and cross-device invariant

Every implementation preserves human UX (including keyboard/screen-reader and available HID modalities), machine automation JSON/CLI, and typed agent JSON-RPC or qualified protocol. All attach to the **same server-owned session, context and history**, with different device-aware presentations. The designated authenticated human session owner commands guidance/pause/stop/resume; automation and agents cannot self-approve. A per-session control epoch fences stale effects; actual stop requires independent evidence. Avoid maintained forks, new independent session registries, and model-dependent hidden state.

## Verification and local startup

The public R48 Python critic `tools/qualification/validate_parallel_workset.py` checks a private DLE workset's schema, capability bounds, dependencies, audience parity, and unsafe authority requests **as a candidate pool**. READY entries are not automatically admitted to run. The R49 **read-only** Go selector `tools/parallel-wave-selector` then chooses a maximal disjoint READY subset within actual available local and free public slots. A separate owner/workset admission and execution controller remains necessary; neither script launches workers, spends money, or grants authority.

The PS5.1-compatible `tools/local/Enter-SupraChatCowork.ps1 -Mode Apply` fetches the public and private repositories without resetting dirty worktrees. It emits a small local actor baton that references this guide and live private issue #2. The human's cold start may be simply **"Resume SupraChat from the DLE; run independent READY batches under AGENTS.md."**

### Verified private workset pointer

Run the following from the reconciled public checkout when processing a manifest-dependent package. Set `$privateCheckout` to the clean worktree for the exact private revision referenced by issue #2. The pointer may reside on a proposal revision. Use the linked revision and preserve existing worktrees.

```powershell
$privateRoot = (Resolve-Path -LiteralPath $privateCheckout).Path
$pointerPath = Join-Path $privateRoot 'worksets/active-parallel-workset.json'
if (-not (Test-Path -LiteralPath $pointerPath -PathType Leaf)) {
    throw 'ACTIVE_WORKSET_POINTER_UNAVAILABLE_RECONCILE_PRIVATE_DLE'
}
$pointer = Get-Content -LiteralPath $pointerPath -Raw | ConvertFrom-Json
if ($pointer.schema -ne 'suprachat-active-parallel-workset/v1' -or
    $pointer.owner_issue -ne 'SemperSupra/suprachat-private#2' -or
    $pointer.workset_repository -ne 'SemperSupra/suprachat-private' -or
    $pointer.workset_path -notmatch '^worksets/parallel-batches-r[0-9]+[.]json$') {
    throw 'UNTRUSTED_DLE_WORKSET_POINTER'
}
$workset = Join-Path $privateRoot $pointer.workset_path
if (-not (Test-Path -LiteralPath $workset -PathType Leaf)) {
    throw 'ACTIVE_WORKSET_MISSING_RECONCILE_PRIVATE_DLE'
}
python ./tools/qualification/validate_parallel_workset.py $workset
if ($LASTEXITCODE -ne 0) { throw 'WORKSET_CRITIC_FAILED' }
Push-Location ./tools/parallel-wave-selector
try {
    go run . -manifest $workset -public-slots 2 -local-slots 0
    if ($LASTEXITCODE -ne 0) { throw 'READY_WAVE_SELECTION_FAILED' }
}
finally { Pop-Location }
```

The Go output is a **selection proposal**, not an execution receipt: each selected card identifies a pinned revision, branch, write-path allowance, oracle, negative case and human intervention boundary. Confirm the source revision, worktree ownership, local slot count and current authority in private issue #2 before dispatching. On an exhausted local actor, `-local-slots 0` still permits independently qualified public/free packets. Use the actual admitted local capacity rather than hardcoding a slot from the mere presence of a model or shell. Never upload private manifests, worktree paths, credentials, or owner browser state to public CI.

### Fail-closed pointer without global deadlock

When the optional `active-parallel-workset.json` is absent, stale, or malformed, **manifest-dependent cards remain HELD**. This must not globally stop separately admitted READY packages already authorized by current private issue #2 and their exact workset/PR/CI evidence. Those packages may proceed through their own bounds; do not manufacture or bypass a missing permission. Reconcile at start, after source/runner changes, and before closeout; publish exact receipts and the next small baton to private DLE #2. Preserve all dirty local worktrees, failed CI, and owner-controlled merge/release gates.
