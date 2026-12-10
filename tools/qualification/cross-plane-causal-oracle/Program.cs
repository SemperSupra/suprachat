using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SupraChat.Core;

// Test-only oracle. Never promotes a donor reply to authenticated effect evidence.
if (args.Length != 1) throw new ArgumentException("Expected pinned synthetic R10 receipt");
var info = new FileInfo(args[0]);
if (info.Length is <= 0 or > 16384) throw new InvalidDataException("Receipt size");
using var document = JsonDocument.Parse(File.ReadAllBytes(info.FullName));
var root = document.RootElement;
int checks = 0;
void Check(bool ok, string why)
{
    checks++;
    if (!ok) throw new InvalidOperationException(why);
}
void Refuse(Action action, string why)
{
    checks++;
    try { action(); } catch (ArgumentException) { return; }
    throw new InvalidOperationException(why);
}
string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
string Digest(char c) => new string(c, 64);
Check(root.GetProperty("schema").GetString() == "suprachat-toolbelt-consumer-fixture/v1" &&
    root.GetProperty("donor_commit").GetString() == "318af12346ae891135a11339145fda7baa722ade" &&
    !root.GetProperty("production_admitted").GetBoolean() &&
    !root.GetProperty("raw_credentials_exported").GetBoolean(), "Receipt scope");
var bareA = root.GetProperty("terminal_a");
var bareB = root.GetProperty("terminal_b");
Check(root.GetProperty("owner_records_distinct").GetBoolean() && JsonElement.DeepEquals(bareA, bareB) &&
    bareA.GetProperty("status").GetString() == "reconciled_terminal" &&
    bareA.GetProperty("outcome").GetString() == "committed", "Native indistinguishable replies");
string[] durable = { "op_id", "epoch", "checkpoint_id", "workset_id", "actor_id",
    "generation", "result_sha256", "owner_evidence_sha256" };
Check(durable.All(k => !bareA.TryGetProperty(k, out _)), "Donor schema changed; reconcile owner");
Check(root.GetProperty("cancel").GetProperty("status").GetString() == "uncertain_inflight" &&
    !root.GetProperty("release_blocked").GetProperty("releasable").GetBoolean(),
    "Donor cancellation boundary");
// Verify native donor negative receipts independently of their summarizer's
// Boolean checks. The already-pinned donor may admit a FUTURE epoch without
// a host-owned epoch advance: record the counterexample, never promote it.
Check(!root.GetProperty("wrong_checkpoint").GetProperty("ok").GetBoolean() &&
    root.GetProperty("wrong_checkpoint").GetProperty("code").GetString() == "CHECKPOINT_BINDING_MISMATCH" &&
    !root.GetProperty("wrong_owner").GetProperty("ok").GetBoolean() &&
    root.GetProperty("wrong_owner").GetProperty("code").GetString() == "OWNER_ATTESTATION_INVALID" &&
    !root.GetProperty("old_generation").GetProperty("ok").GetBoolean() &&
    root.GetProperty("old_generation").GetProperty("code").GetString() == "CHECKPOINT_BINDING_MISMATCH" &&
    !root.GetProperty("stale_epoch").GetProperty("ok").GetBoolean() &&
    root.GetProperty("stale_epoch").GetProperty("code").GetString() == "EPOCH_STALE",
    "Donor source negative-control envelope changed");
Check(root.GetProperty("future_epoch_admitted_without_advance").GetBoolean() &&
    root.GetProperty("release_a").GetProperty("releasable").GetBoolean(),
    "Unqualified donor epoch advance or release boundary changed");

// Same session, different conversation-attempt and operation-attempt namespaces.
// Distinct operation identities must not be joined by UI quiet, timestamps or a bare reply.
var s = Guid.NewGuid();
var turn = new ConversationTurnBinding(s, Guid.NewGuid(), Guid.NewGuid());
var opA = new OperationBinding(s, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
    Guid.NewGuid(), 1, Guid.NewGuid());
var opB = opA with { OperationId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), ControlEpoch = 2 };
using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 1);
var cap = normalizer.CreateSession(s);
normalizer.SetCapture(cap, TraceCaptureMode.Metadata);
Check(normalizer.TryObserve(cap, new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
    TraceDirection.Local, TraceEventKind.Completed)), "Trace observe");
var trace = normalizer.Read(cap);
var evt = trace.Events.Single();
var now = evt.WallTimeUtc;
var browser = Guid.NewGuid();
var host = Guid.NewGuid();
var initial = ConversationLifecycleProjection.Initial(turn);
ConversationTurnObservation Obs(Guid producer, ConversationEvidenceOrigin origin, long seq,
    ConversationSignal signal, DateTimeOffset when) =>
    new(Guid.NewGuid(), turn, producer, seq, origin, signal, when);
ConversationTurnState Apply(ConversationTurnState state, ConversationTurnObservation o)
{
    var t = ConversationLifecycleProjection.Apply(state, o,
        new ConversationSourceAdmission(turn, o.ProducerId, o.Origin, true));
    Check(t.Applied, "Expected observation refused");
    return t.State;
}
var first = Obs(browser, ConversationEvidenceOrigin.Browser, 1, ConversationSignal.UiComposerReady, now);
var ui = Apply(initial, first);
var replay = ConversationLifecycleProjection.Apply(ui, first,
    new ConversationSourceAdmission(turn, browser, ConversationEvidenceOrigin.Browser, true));
Check(!replay.Applied && replay.Replay && replay.State == ui, "Replay changed history");
var forged = ConversationLifecycleProjection.Apply(ui,
    first with { Signal = ConversationSignal.HostAwaitingInput },
    new ConversationSourceAdmission(turn, browser, ConversationEvidenceOrigin.Browser, true));
Check(!forged.Applied, "Browser forged host state");
OperationLifecycleState Start(OperationBinding b)
{
    var started = OperationLifecycle.Apply(OperationLifecycle.Initial(b),
        new(b, 1, OperationEventKind.Started, now), b);
    Check(started.Applied, "Operation start");
    return started.State;
}
var runningA = Start(opA);
var runningB = Start(opB);
var cancel = OperationLifecycle.Apply(runningA, new(opA, 2, OperationEventKind.CancelRequested, now), opA);
Check(cancel.Applied && cancel.State.Phase == OperationPhase.Running && cancel.State.CancellationRequested,
    "Cancel became terminal");
var exact = new TurnObservationScope(first, 0, evt.EventId);
var scope = new TurnTraceScope(evt.EventId, turn, 0);
AttemptScopedConversationReadout Join(ConversationTurnState state, TurnObservationScope[] observations,
    TurnTraceScope[] scopes, OperationLifecycleState[] operations, TracePage? page = null) =>
    AttemptScopedConversationJoin.Project(state, page ?? trace, observations, scopes, operations,
        TimeSpan.FromMilliseconds(100));
var joined = Join(ui, new[] { exact }, new[] { scope }, new[] { cancel.State, runningB });
Check(joined.BrowserReadiness == CurrentBrowserReadiness.LatestReadyObserved &&
    joined.Turn.AwaitingInputEvidence == ConversationWaitEvidence.BrowserUiOnly &&
    joined.OperationScope == "SESSION_ONLY_NOT_TURN_CAUSAL" && !joined.CanAuthorizeEffects &&
    !joined.NativeHostDeliveryVerified && joined.SessionOperations.Count == 2 &&
    joined.SessionOperations.All(o => o.NeedsFurtherReconciliation && o.Phase == OperationPhase.Running),
    "UI or donor terminal promoted external operation");
Check(joined.Correlations.Single().Match == TurnTraceMatch.ExplicitScopedReferenceUnattested &&
    !joined.Correlations.Single().CanAssertCausality, "Exact correlation promoted to causal proof");
var wrong = Join(ui, new[] { exact }, new[] { scope with { Binding = turn with { AttemptId = Guid.NewGuid() } } },
    new[] { cancel.State, runningB });
Check(wrong.Correlations.Single().Match == TurnTraceMatch.ExplicitReferenceWrongAttempt &&
    wrong.Correlations.Single().ExplicitTraceEventId is null, "Wrong attempt silently matched");
var uncal = Join(ui, new[] { exact with { ClockErrorMilliseconds = null } }, new[] { scope },
    new[] { cancel.State, runningB });
Check(uncal.Correlations.Single().Match == TurnTraceMatch.ExplicitReferenceClockUncalibrated,
    "Missing calibration accepted");
var uncertain = Join(ui, new[] { exact with { ClockErrorMilliseconds = 101 } }, new[] { scope },
    new[] { cancel.State, runningB });
Check(uncertain.Correlations.Single().Match == TurnTraceMatch.ExplicitReferenceTimeUncertain,
    "Uncertainty collapsed");
Refuse(() => Join(ui, new[] { exact with { Observation = first with { EventId = Guid.NewGuid() } } },
    new[] { scope }, new[] { cancel.State }), "Unknown event scope accepted");
var gap = Apply(ui, Obs(browser, ConversationEvidenceOrigin.Browser, 3,
    ConversationSignal.UiComposerReady, now.AddMilliseconds(-1)));
var gapped = Join(gap, new[] { exact }, new[] { scope }, new[] { cancel.State });
Check(gapped.Turn.CaptureGap && gapped.Turn.ClockAmbiguous &&
    gapped.BrowserReadiness == CurrentBrowserReadiness.Indeterminate, "Gap or regressed clock fabricated readiness");
var traceGap = Join(ui, new[] { new TurnObservationScope(first, 0) }, new[] { scope },
    new[] { cancel.State }, trace with { CaptureGap = true });
Check(traceGap.TraceCaptureGap &&
    traceGap.Correlations.Single().Match == TurnTraceMatch.TemporalBoundaryUncertain, "Trace gap erased");

// Host can report awaiting while UI says error. Neither changes external operation disposition.
var hs = Apply(ui, Obs(host, ConversationEvidenceOrigin.Host, 1, ConversationSignal.HostInputAccepted, now));
hs = Apply(hs, Obs(host, ConversationEvidenceOrigin.Host, 2, ConversationSignal.HostProcessingStarted, now));
hs = Apply(hs, Obs(host, ConversationEvidenceOrigin.Host, 3, ConversationSignal.HostGenerationCompleted, now));
hs = Apply(hs, Obs(host, ConversationEvidenceOrigin.Host, 4, ConversationSignal.HostReplyDelivered, now));
hs = Apply(hs, Obs(host, ConversationEvidenceOrigin.Host, 5, ConversationSignal.HostAwaitingInput, now));
hs = Apply(hs, Obs(browser, ConversationEvidenceOrigin.Browser, 2, ConversationSignal.UiErrorVisible, now));
var discord = Join(hs, Array.Empty<TurnObservationScope>(), new[] { scope }, new[] { cancel.State, runningB });
Check(discord.Turn.AwaitingInputEvidence == ConversationWaitEvidence.HostAdmissionAsserted &&
    discord.BrowserReadiness == CurrentBrowserReadiness.ReadyNotEstablished &&
    discord.SessionOperations.All(o => o.Phase == OperationPhase.Running), "Contradictory planes flattened");

// A separate OWNED synthetic result, not a reconstruction of the unbound donor response.
// Readback of disposable bytes supplies a result digest; a distinct fixture validator
// checks exact bytes. This is a deterministic contract test, not independent actor attestation.
var expected = Encoding.UTF8.GetBytes("owned-synthetic-effect-v1");
var result = Hash(expected);
var validator = Guid.NewGuid();
var tmp = Path.Combine(Path.GetTempPath(), "suprachat-r17-" + Guid.NewGuid().ToString("N"));
try
{
    // Actual fixture effect precedes its synthetic completion observation.
    File.WriteAllBytes(tmp, expected);
    var completed = OperationLifecycle.Apply(cancel.State, new(opA, 3, OperationEventKind.Completed, now, result), opA);
    Check(completed.Applied && completed.State.Acceptance == OperationAcceptance.NotEvaluated, "Completion collapsed into acceptance");
    var observed = File.ReadAllBytes(tmp);
    Check(observed.AsSpan().SequenceEqual(expected) && Hash(observed) == result, "Owned result readback");
    var validation = new OperationValidationObservation(opA, 4, now, validator, result, Hash(observed), true);
    var grant = new OperationValidationAdmission(opA, opA.ExecutorActorId, validator, result, true);
    Check(!OperationLifecycle.ValidateResult(completed.State, validation with { Binding = opB }, grant).Applied,
        "Wrong operation or epoch accepted");
    Check(!OperationLifecycle.ValidateResult(completed.State, validation with { ResultSha256 = Digest('c') }, grant).Applied,
        "Wrong result accepted");
    Check(!OperationLifecycle.ValidateResult(completed.State, validation, grant with { Allowed = false }).Applied,
        "Unadmitted validation accepted");
    Check(!OperationLifecycle.ValidateResult(completed.State,
        validation with { ValidatorActorId = opA.ExecutorActorId }, grant with { ValidatorActorId = opA.ExecutorActorId }).Applied,
        "Self-validation accepted");
    var accepted = OperationLifecycle.ValidateResult(completed.State, validation, grant);
    Check(accepted.Applied && accepted.State.Acceptance == OperationAcceptance.Accepted, "Exact synthetic result not accepted");
    var terms = new MissionIntentTerms(Digest('a'), Digest('b'), Digest('c'), Digest('d'), 1);
    var mission = new MissionIntentSnapshot(opA, 2, terms);
    var link = new MissionEffectLink(opA, 2, terms, result);
    // A native donor admission at a future epoch is NOT an authenticated host
    // grant. Even a caller-supplied result link cannot validate an otherwise
    // uncompleted and unbound attempt or close its DLE.
    var futureEpochAttempt = opA with {
        OperationId = Guid.NewGuid(), AttemptId = Guid.NewGuid(),
        ControlEpoch = opA.ControlEpoch + 1
    };
    var unboundFuture = MissionUnderstandingProjection.Project(
        new MissionIntentSnapshot(futureEpochAttempt, 2, terms),
        Array.Empty<MissionCheckbackEvent>(),
        OperationLifecycle.Initial(futureEpochAttempt),
        new MissionEffectLink(futureEpochAttempt, 2, terms, result));
    Check(unboundFuture.Effect == MissionEffectEvidence.UnboundOrStale &&
        !unboundFuture.CanAttestActualEffect && !unboundFuture.CanAuthorizeEffects &&
        !unboundFuture.DleReconciled,
        "Future-epoch donor admission became validated external effect");
    var current = MissionUnderstandingProjection.Project(mission, Array.Empty<MissionCheckbackEvent>(), accepted.State, link);
    var missing = MissionUnderstandingProjection.Project(mission, Array.Empty<MissionCheckbackEvent>(), accepted.State);
    var stale = MissionUnderstandingProjection.Project(mission, Array.Empty<MissionCheckbackEvent>(), accepted.State,
        link with { IntentRevision = 1 });
    Check(current.Effect == MissionEffectEvidence.ValidatorAcceptedForSuppliedLink &&
        !current.CanAttestActualEffect && !current.DleReconciled &&
        missing.Effect == MissionEffectEvidence.UnboundOrStale && stale.Effect == MissionEffectEvidence.UnboundOrStale,
        "Effect link or stale intent fabricated external attestation");
    var final = Join(hs, Array.Empty<TurnObservationScope>(), new[] { scope }, new[] { accepted.State, runningB });
    Check(final.OperationScope == "SESSION_ONLY_NOT_TURN_CAUSAL" &&
        final.SessionOperations.Single(o => o.OperationId == opA.OperationId).ValidatorDisposition == OperationAcceptance.Accepted &&
        final.SessionOperations.Single(o => o.OperationId == opB.OperationId).Phase == OperationPhase.Running &&
        final.SessionOperations.All(o => o.NeedsFurtherReconciliation),
        "Synthetic result projected to other attempt or DLE closeout");
}
finally { File.Delete(tmp); }
Console.WriteLine($"R17_CROSS_PLANE_BOUNDARY {checks} checks PASS; native donor unbound; owned positive synthetic; no production causal attestation");
