namespace SupraChat.Core;

internal enum SyntheticOwnerOperationKind { Start, Pause, Stop, ObserveDrain, Resume, ObserveWebUiRecovery }

internal sealed record SyntheticOwnerSeat(string ActorId, Guid GrantId);
internal sealed record SyntheticOwnerBinding(string SessionId, SyntheticOwnerSeat Owner,
    SyntheticOwnerSeat Worker, SyntheticOwnerSeat Witness, Guid? TargetIncarnation = null,
    bool RequireWebUiRecovery = false);
internal sealed record SyntheticStopEvidence(Guid EvidenceId, string SessionId, Guid AttemptId,
    long ControlEpoch, bool WorkerExited, bool OutputDrained);
internal sealed record SyntheticWebUiRecoveryEvidence(Guid EvidenceId, string SessionId, Guid AttemptId,
    long ControlEpoch, Guid TargetIncarnation, bool ReadbackObserved, bool CanaryPassed);
internal sealed record SyntheticOwnerOperation(Guid OperationId, string SessionId, long ExpectedEpoch,
    SyntheticOwnerOperationKind Kind, Guid AttemptId, SyntheticStopEvidence? Evidence = null,
    SyntheticWebUiRecoveryEvidence? WebUiRecovery = null);
internal sealed record SyntheticOwnerControlView(HumanControlState Policy, Guid AttemptId,
    bool SyntheticDrainVerified = false, bool SyntheticWebUiRecoveryVerified = false);
internal sealed record SyntheticOwnerReceipt(SyntheticOwnerOperationKind Kind, string Status, long Epoch,
    HumanControlPhase Phase, Guid AttemptId, bool Applied = false, bool IsReplay = false);
internal sealed record SyntheticOwnerJournalEntry(SyntheticOwnerOperation Request, SyntheticOwnerReceipt Outcome);
internal sealed record SyntheticOwnerControlCheckpoint(SyntheticOwnerBinding Binding,
    SyntheticOwnerJournalEntry[] Journal, SyntheticSessionRevision? SessionRevision = null);
internal sealed record SyntheticSessionRevision(long Version, bool LifecycleKnown);

public sealed partial class SharedSessionLedger
{
    internal const string SyntheticOwnerCheckpointSchema = "suprachat-shared-session-ledger-synthetic-owner/v3";
    private const int MaxSyntheticOwnerOperations = 64;
    private const int EmergencyStopJournalEntries = 2;
    private readonly bool _syntheticOwnerFixture;
    private bool _syntheticOwnerCommitUncertain;
    private SyntheticOwnerControlCheckpoint? _syntheticOwnerControl;
    private SyntheticOwnerControlView? _syntheticOwnerView;

    // Disposable proof surface only. No UI, CLI, RPC, native identity, executor,
    // or provider wiring exists. The fixture host supplies verified admission
    // through nonblocking callbacks that do not reenter the ledger.
    internal static SharedSessionLedger OpenSyntheticOwnerControlFixture(SessionLedgerCheckpoint? checkpoint,
        Action<SessionLedgerCheckpoint> persist)
    {
        ArgumentNullException.ThrowIfNull(persist);
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY") != "yes")
            throw new InvalidOperationException("DISPOSABLE_RECOVERY_ONLY");
        return new(checkpoint, persist, controlClock: null, syntheticOwnerFixture: true);
    }

    internal void EnrollSyntheticOwnerControl(SyntheticOwnerBinding binding, Func<SessionLedgerAdmission> admitOwner,
        Func<Guid?>? observeTarget = null)
    {
        lock (_gate)
        {
            RequireSyntheticOwnerFixture();
            if (_syntheticOwnerControl is not null) throw new InvalidOperationException("SYNTHETIC_OWNER_ALREADY_ENROLLED");
            var view = InitialSyntheticOwnerControl(binding);
            if (!AdmittedSyntheticActor(binding.SessionId, binding.Owner, "human", admitOwner()) ||
                !IsActiveSyntheticSession(binding.SessionId) || !MatchesSyntheticTarget(binding, observeTarget))
                throw new InvalidOperationException("SYNTHETIC_OWNER_ENROLLMENT_REFUSED");
            CommitSyntheticOwnerControl(new(binding, [], SessionRevisionFor(binding.SessionId)), view);
        }
    }

    internal SyntheticOwnerControlView ReadSyntheticOwnerControl()
    {
        lock (_gate)
        {
            RequireSyntheticOwnerFixture();
            return _syntheticOwnerView ?? throw new InvalidOperationException("SYNTHETIC_OWNER_NOT_ENROLLED");
        }
    }

    internal SyntheticOwnerReceipt ExecuteSyntheticOwnerControl(SyntheticOwnerOperation request,
        Func<SessionLedgerAdmission> admit, Func<SyntheticStopEvidence, bool>? verifyDrain = null,
        Func<Guid?>? observeTarget = null, Func<SyntheticWebUiRecoveryEvidence, bool>? verifyWebUiRecovery = null)
    {
        lock (_gate)
        {
            RequireSyntheticOwnerFixture();
            var checkpoint = _syntheticOwnerControl ?? throw new InvalidOperationException("SYNTHETIC_OWNER_NOT_ENROLLED");
            var current = _syntheticOwnerView!;
            var outcome = Receipt(request, current, "SYNTHETIC_ADMISSION_REFUSED");
            var (seat, audience) = SeatFor(checkpoint.Binding, request.Kind);
            if (!ValidOperation(request) || request.SessionId != checkpoint.Binding.SessionId ||
                seat is null || !AdmittedSyntheticActor(request.SessionId, seat, audience, admit()))
                return outcome;
            if (!IsActiveSyntheticSession(request.SessionId))
                return outcome with { Status = "SYNTHETIC_SESSION_INACTIVE" };
            if (checkpoint.SessionRevision != SessionRevisionFor(request.SessionId))
                return outcome with { Status = "SYNTHETIC_SESSION_GENERATION_CHANGED" };
            if (!MatchesSyntheticTarget(checkpoint.Binding, observeTarget))
                return outcome with { Status = "SYNTHETIC_TARGET_GENERATION_CHANGED" };

            var prior = checkpoint.Journal.FirstOrDefault(e => e.Request.OperationId == request.OperationId);
            if (prior is not null) return prior.Request == request
                ? prior.Outcome with { IsReplay = true }
                : outcome with { Status = "IDEMPOTENCY_CONFLICT" };
            bool useStopReserve = checkpoint.Journal.Length >= MaxSyntheticOwnerOperations;
            if (useStopReserve &&
                (checkpoint.Journal.Length >= MaxSyntheticOwnerOperations + EmergencyStopJournalEntries ||
                 !CanUseStopReserve(current, request.Kind)))
                return outcome with { Status = "SYNTHETIC_OWNER_CAPACITY_REACHED" };

            (outcome, var next) = ReduceSyntheticOwnerControl(checkpoint, current, request, verifyDrain, verifyWebUiRecovery);
            // Fixture verification runs inside the existing ledger gate and must
            // neither perform external I/O nor change the operation being observed.
            if (!AdmittedSyntheticActor(request.SessionId, seat, audience, admit()) ||
                !MatchesSyntheticTarget(checkpoint.Binding, observeTarget) ||
                !ReferenceEquals(checkpoint, _syntheticOwnerControl) ||
                !IsActiveSyntheticSession(request.SessionId) ||
                checkpoint.SessionRevision != SessionRevisionFor(request.SessionId))
                return Receipt(request, _syntheticOwnerView!, "SYNTHETIC_ADMISSION_CHANGED");
            // Only applied Stop and drain transitions may consume the two reserved entries.
            if (useStopReserve && !outcome.Applied)
                return outcome;
            CommitSyntheticOwnerControl(checkpoint with { Journal = [.. checkpoint.Journal, new(request, outcome)] }, next);
            return outcome;
        }
    }

    private static (SyntheticOwnerReceipt, SyntheticOwnerControlView) ReduceSyntheticOwnerControl(
        SyntheticOwnerControlCheckpoint checkpoint, SyntheticOwnerControlView current, SyntheticOwnerOperation request,
        Func<SyntheticStopEvidence, bool>? verifyDrain, Func<SyntheticWebUiRecoveryEvidence, bool>? verifyWebUiRecovery)
    {
        (SyntheticOwnerReceipt, SyntheticOwnerControlView) Refuse(string status) => (Receipt(request, current, status), current);
        (SyntheticOwnerReceipt, SyntheticOwnerControlView) Apply(SyntheticOwnerControlView next, string status) =>
            (Receipt(request, next, status) with { Applied = true }, next);

        if (request.ExpectedEpoch != current.Policy.Epoch) return Refuse("STALE_EPOCH_FENCED");
        if (request.Kind == SyntheticOwnerOperationKind.Start)
        {
            var worker = FixtureActor(request.SessionId, checkpoint.Binding.Worker, "agent");
            if (!HumanInterventionPolicy.CheckProposal(current.Policy, request.ExpectedEpoch, worker).ProposalMayContinue)
                return Refuse("HUMAN_INTERVENTION_FENCED");
            if (current.AttemptId != Guid.Empty || checkpoint.Journal.Any(e => e.Outcome.Applied &&
                e.Request.Kind == SyntheticOwnerOperationKind.Start && e.Request.AttemptId == request.AttemptId))
                return Refuse("SYNTHETIC_ATTEMPT_ALREADY_BOUND");
            return Apply(current with { AttemptId = request.AttemptId }, "SYNTHETIC_ATTEMPT_RECORDED");
        }
        if (request.AttemptId != current.AttemptId) return Refuse("SYNTHETIC_ATTEMPT_MISMATCH");
        if (request.Kind == SyntheticOwnerOperationKind.ObserveWebUiRecovery)
        {
            if (!checkpoint.Binding.RequireWebUiRecovery || !current.SyntheticDrainVerified ||
                current.Policy.Phase != HumanControlPhase.Quiescent)
                return Refuse("SYNTHETIC_WEBUI_RECOVERY_NOT_PENDING");
            if (request.WebUiRecovery is not { ReadbackObserved: true, CanaryPassed: true } recovery ||
                recovery.EvidenceId == Guid.Empty || recovery.SessionId != request.SessionId ||
                recovery.AttemptId != request.AttemptId || recovery.ControlEpoch != request.ExpectedEpoch ||
                recovery.TargetIncarnation != checkpoint.Binding.TargetIncarnation ||
                checkpoint.Journal.Any(e => e.Outcome.Applied && e.Request.WebUiRecovery?.EvidenceId == recovery.EvidenceId) ||
                verifyWebUiRecovery?.Invoke(recovery) != true)
                return Refuse("SYNTHETIC_WEBUI_RECOVERY_UNVERIFIED");
            return Apply(current with { SyntheticWebUiRecoveryVerified = true }, "SYNTHETIC_WEBUI_RECOVERY_OBSERVED");
        }
        if (request.Kind == SyntheticOwnerOperationKind.ObserveDrain)
        {
            if (current.Policy.Phase is not (HumanControlPhase.PauseRequested or HumanControlPhase.StopRequested))
                return Refuse("SYNTHETIC_INTERVENTION_NOT_PENDING");
            if (request.Evidence is not { WorkerExited: true, OutputDrained: true } proof ||
                proof.EvidenceId == Guid.Empty || proof.SessionId != request.SessionId ||
                proof.AttemptId != request.AttemptId || proof.ControlEpoch != request.ExpectedEpoch ||
                checkpoint.Journal.Any(e => e.Outcome.Applied && e.Request.Evidence?.EvidenceId == proof.EvidenceId) ||
                verifyDrain?.Invoke(proof) != true)
                return Refuse("SYNTHETIC_DRAIN_UNVERIFIED");
            bool stopped = current.Policy.Phase == HumanControlPhase.StopRequested;
            return Apply(current with
            {
                Policy = current.Policy with { Phase = stopped ? HumanControlPhase.Stopped : HumanControlPhase.Quiescent },
                SyntheticDrainVerified = true
            }, stopped ? "SYNTHETIC_STOP_OBSERVED" : "SYNTHETIC_QUIESCENCE_OBSERVED");
        }

        var intent = request.Kind switch
        {
            SyntheticOwnerOperationKind.Pause => "pause",
            SyntheticOwnerOperationKind.Stop => "stop",
            _ => "resume"
        };
        var owner = FixtureActor(request.SessionId, checkpoint.Binding.Owner, "human");
        var result = HumanInterventionPolicy.Apply(current.Policy,
            new(request.SessionId, request.ExpectedEpoch, request.OperationId.ToString("N"), intent), owner);
        if (result.State.Epoch == current.Policy.Epoch) return Refuse(result.Status);
        if (request.Kind == SyntheticOwnerOperationKind.Resume && checkpoint.Binding.RequireWebUiRecovery)
        {
            if (!current.SyntheticWebUiRecoveryVerified)
                return Refuse("SYNTHETIC_WEBUI_RECOVERY_REQUIRED");
            var recovery = checkpoint.Journal.LastOrDefault(entry => entry.Outcome.Applied &&
                entry.Request.WebUiRecovery is { } evidence && evidence.AttemptId == request.AttemptId &&
                evidence.ControlEpoch == request.ExpectedEpoch)?.Request.WebUiRecovery;
            // The durable receipt preserves what the witness observed earlier.
            // Recheck the latest proof against the host's current witness before rearm.
            if (recovery is null || verifyWebUiRecovery?.Invoke(recovery) != true)
                return Refuse("SYNTHETIC_WEBUI_RECOVERY_NO_LONGER_VERIFIED");
        }
        var updated = request.Kind == SyntheticOwnerOperationKind.Resume
            ? new SyntheticOwnerControlView(result.State, Guid.Empty)
            : current with { Policy = result.State, SyntheticDrainVerified = false, SyntheticWebUiRecoveryVerified = false };
        return Apply(updated, result.Status);
    }

    private void RestoreSyntheticOwnerControl(SyntheticOwnerControlCheckpoint checkpoint)
    {
        var current = InitialSyntheticOwnerControl(checkpoint.Binding);
        if (checkpoint.SessionRevision is { } revision &&
            (revision.Version < 0 || revision.Version > _sessions[checkpoint.Binding.SessionId].Version))
            throw new InvalidDataException("INVALID_SYNTHETIC_SESSION_REVISION");
        if (checkpoint.Journal is null || checkpoint.Journal.Length > MaxSyntheticOwnerOperations + EmergencyStopJournalEntries)
            throw new InvalidDataException("INVALID_SYNTHETIC_OWNER_JOURNAL");
        var replay = checkpoint with { Journal = [] };
        foreach (var entry in checkpoint.Journal)
        {
            if (entry?.Request is not { } request || !ValidOperation(request) ||
                request.SessionId != checkpoint.Binding.SessionId ||
                replay.Journal.Any(previous => previous.Request.OperationId == request.OperationId))
                throw new InvalidDataException("INVALID_SYNTHETIC_OWNER_OPERATION");
            // The archive records whether the independent synthetic witness
            // qualified at commit. Recovery never invokes a witness or executor.
            bool witnessApplied = entry.Outcome?.Applied == true;
            var (outcome, next) = ReduceSyntheticOwnerControl(replay, current, request,
                _ => witnessApplied, _ => witnessApplied);
            if (outcome != entry.Outcome) throw new InvalidDataException("INVALID_SYNTHETIC_OWNER_OUTCOME");
            if (replay.Journal.Length >= MaxSyntheticOwnerOperations &&
                (!outcome.Applied || !CanUseStopReserve(current, request.Kind)))
                throw new InvalidDataException("INVALID_SYNTHETIC_STOP_RESERVE");
            current = next;
            replay = replay with { Journal = [.. replay.Journal, entry] };
        }
        _syntheticOwnerControl = replay;
        _syntheticOwnerView = current;
    }

    private SyntheticOwnerControlView InitialSyntheticOwnerControl(SyntheticOwnerBinding binding)
    {
        if (binding?.SessionId is not { Length: > 0 } sessionId || !_sessions.ContainsKey(sessionId) ||
            binding.Owner is null || binding.Worker is null || binding.Witness is null ||
            binding.TargetIncarnation == Guid.Empty ||
            binding.RequireWebUiRecovery && binding.TargetIncarnation is null)
            throw new InvalidDataException("INVALID_SYNTHETIC_OWNER_ENROLLMENT");
        SyntheticOwnerSeat[] seats = [binding.Owner, binding.Worker, binding.Witness];
        if (seats.Any(s => string.IsNullOrEmpty(s.ActorId) || s.ActorId.Length > 80 ||
                s.ActorId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') || s.GrantId == Guid.Empty) ||
            seats.Select(s => s.ActorId).Distinct(StringComparer.Ordinal).Count() != 3 ||
            seats.Select(s => s.GrantId).Distinct().Count() != 3)
            throw new InvalidDataException("INVALID_SYNTHETIC_OWNER_ENROLLMENT");
        return new(HumanInterventionPolicy.Initial(sessionId, binding.Owner.ActorId), Guid.Empty);
    }

    private void CommitSyntheticOwnerControl(SyntheticOwnerControlCheckpoint checkpoint, SyntheticOwnerControlView view)
    {
        try { _persist!(CaptureCheckpoint(checkpoint)); }
        catch
        {
            _syntheticOwnerCommitUncertain = true;
            throw;
        }
        _syntheticOwnerControl = checkpoint;
        _syntheticOwnerView = view;
    }

    private void RequireSyntheticOwnerFixture()
    {
        if (!_syntheticOwnerFixture) throw new InvalidOperationException("SYNTHETIC_OWNER_FIXTURE_REQUIRED");
        if (_syntheticOwnerCommitUncertain) throw new InvalidOperationException("SYNTHETIC_OWNER_COMMIT_UNCERTAIN");
    }

    private bool AdmittedSyntheticActor(string sessionId, SyntheticOwnerSeat seat, string audience, SessionLedgerAdmission actor) =>
        actor == FixtureActor(sessionId, seat, audience) && !_revokedGrants.Contains(actor.GrantId!);

    private bool IsActiveSyntheticSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) && !session.IsArchived;

    private SyntheticSessionRevision SessionRevisionFor(string sessionId)
    {
        var session = _sessions[sessionId];
        return new(session.LifecycleVersion ?? session.Version, session.LifecycleVersion.HasValue);
    }

    private static bool MatchesSyntheticTarget(SyntheticOwnerBinding binding, Func<Guid?>? observeTarget) =>
        binding.TargetIncarnation is not { } target || observeTarget?.Invoke() == target;

    private static bool CanUseStopReserve(SyntheticOwnerControlView current, SyntheticOwnerOperationKind kind) =>
        kind switch
        {
            SyntheticOwnerOperationKind.Stop => current.Policy.Phase is not (HumanControlPhase.StopRequested or HumanControlPhase.Stopped),
            SyntheticOwnerOperationKind.ObserveDrain => current.Policy.Phase == HumanControlPhase.StopRequested,
            _ => false
        };

    private static SessionLedgerAdmission FixtureActor(string sessionId, SyntheticOwnerSeat seat, string audience) =>
        new(true, seat.ActorId, audience, sessionId, seat.GrantId.ToString("N"), HumanBootstrapVerified: audience == "human");

    private static (SyntheticOwnerSeat?, string) SeatFor(SyntheticOwnerBinding binding, SyntheticOwnerOperationKind kind) =>
        kind switch
        {
            SyntheticOwnerOperationKind.Start => (binding.Worker, "agent"),
            SyntheticOwnerOperationKind.ObserveDrain or SyntheticOwnerOperationKind.ObserveWebUiRecovery =>
                (binding.Witness, "automation"),
            _ => (binding.Owner, "human")
        };

    private static bool ValidOperation(SyntheticOwnerOperation request) =>
        Enum.IsDefined(request.Kind) && request.OperationId != Guid.Empty && request.AttemptId != Guid.Empty &&
        request.ExpectedEpoch >= 0 && (request.Kind == SyntheticOwnerOperationKind.ObserveDrain || request.Evidence is null) &&
        (request.Kind == SyntheticOwnerOperationKind.ObserveWebUiRecovery || request.WebUiRecovery is null);

    private static SyntheticOwnerReceipt Receipt(SyntheticOwnerOperation request, SyntheticOwnerControlView view, string status) =>
        new(request.Kind, status, view.Policy.Epoch, view.Policy.Phase, view.AttemptId);
}
