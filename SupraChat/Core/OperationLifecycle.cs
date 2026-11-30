namespace SupraChat.Core;

// A pure event reducer for the existing session authority; no executor, store,
// credential issuer, scheduler or transport. Only an admitted host may supply
// observations and command decisions. Do not deserialize a client event as
// trusted admission. Persistence/composition belongs to SharedSessionLedger/W9.
public enum OperationPhase { Admitted, Running, Waiting, Completed, Failed, Cancelled }
public enum OperationEventKind { Started, Heartbeat, Waiting, Running, Checkpoint,
    CancelRequested, Completed, Failed, Cancelled, ValidationPassed, ValidationFailed }
public enum OperationAcceptance { NotEvaluated, Accepted, Rejected }
public enum OperationLiveness { Unknown, Fresh, Stale, Terminal }

public sealed record OperationBinding(Guid SessionId, Guid TaskId, Guid OperationId,
    Guid AttemptId, Guid ObserverIncarnation, long ControlEpoch, Guid ExecutorActorId);

public sealed record OperationObservation(OperationBinding Binding, long Sequence,
    OperationEventKind Kind, DateTimeOffset ObservedAtUtc, string? EvidenceSha256 = null);

public sealed record OperationLifecycleState(OperationBinding Binding, OperationPhase Phase,
    long Sequence, bool CancellationRequested, string? CheckpointSha256,
    string? ResultSha256, OperationAcceptance Acceptance, string? ValidationSha256,
    DateTimeOffset? LastHeartbeatUtc, OperationObservation? LastObservation, OperationValidationObservation? LastValidation = null);

// Trusted host supplies the independently verified producer and validator
// identities. Matching values are not themselves identity proof.
public sealed record OperationValidationAdmission(OperationBinding Binding,
    Guid ExecutorActorId, Guid ValidatorActorId, string ResultSha256, bool Allowed);
public sealed record OperationValidationObservation(OperationBinding Binding, long Sequence,
    DateTimeOffset ObservedAtUtc, Guid ValidatorActorId, string ResultSha256,
    string EvidenceSha256, bool Passed);

public sealed record OperationTransition(bool Applied, bool Replay, string Status,
    OperationLifecycleState State);

public static class OperationLifecycle
{
    public const string Schema = "suprachat-operation-lifecycle/v2";

    public static OperationLifecycleState Initial(OperationBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!ValidBinding(binding))
            throw new ArgumentException("INVALID_OPERATION_BINDING");
        return new(binding, OperationPhase.Admitted, 0, false, null, null,
            OperationAcceptance.NotEvaluated, null, null, null);
    }

    public static OperationTransition Apply(OperationLifecycleState state,
        OperationObservation observation, OperationBinding admittedBinding)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(observation);
        OperationTransition Refuse(string reason) => new(false, false, reason, state);
        if (!IsValidState(state)) return Refuse("INVALID_RESTORED_OPERATION_STATE");
        // This binding (including the producer) must originate from the host's
        // independent admission, not a field supplied by an executor client.
        if (admittedBinding != state.Binding || observation.Binding != state.Binding)
            return Refuse("ATTEMPT_OR_EPOCH_REFUSED");
        if (observation.Sequence <= 0 || observation.ObservedAtUtc.Offset != TimeSpan.Zero ||
            !Enum.IsDefined(observation.Kind))
            return Refuse("INVALID_OBSERVATION");
        if (observation.Kind is OperationEventKind.ValidationPassed or OperationEventKind.ValidationFailed)
            return Refuse("SEPARATE_VALIDATOR_ADMISSION_REQUIRED");
        bool requiresEvidence = observation.Kind is OperationEventKind.Checkpoint or OperationEventKind.Completed;
        if (requiresEvidence ? !IsDigest(observation.EvidenceSha256) : observation.EvidenceSha256 is not null)
            return Refuse("INVALID_EVIDENCE_REFERENCE");
        if (observation.Sequence == state.Sequence)
            return observation == state.LastObservation
                ? new(false, true, "EXACT_LAST_OBSERVATION_REPLAY", state)
                : Refuse("SEQUENCE_CONFLICT");
        if (state.Sequence == long.MaxValue || observation.Sequence != state.Sequence + 1)
            return Refuse("SEQUENCE_GAP_OR_STALE");
        if (state.LastObservation is { } prior && observation.ObservedAtUtc < prior.ObservedAtUtc)
            return Refuse("OBSERVER_TIME_REGRESSION");
        var next = state with { Sequence = observation.Sequence, LastObservation = observation };
        if (Terminal(state.Phase)) return Refuse("TERMINAL_OUTCOME_IMMUTABLE");
        switch (observation.Kind)
        {
            case OperationEventKind.Started when state.Phase == OperationPhase.Admitted:
                next = next with { Phase = OperationPhase.Running, LastHeartbeatUtc = observation.ObservedAtUtc };
                break;
            case OperationEventKind.Heartbeat when state.Phase is OperationPhase.Running or OperationPhase.Waiting:
                next = next with { LastHeartbeatUtc = observation.ObservedAtUtc };
                break;
            case OperationEventKind.Waiting when state.Phase == OperationPhase.Running:
                next = next with { Phase = OperationPhase.Waiting };
                break;
            case OperationEventKind.Running when state.Phase == OperationPhase.Waiting:
                next = next with { Phase = OperationPhase.Running };
                break;
            case OperationEventKind.Checkpoint when state.Phase is OperationPhase.Running or OperationPhase.Waiting:
                next = next with { CheckpointSha256 = observation.EvidenceSha256 };
                break;
            case OperationEventKind.CancelRequested when !state.CancellationRequested:
                next = next with { CancellationRequested = true };
                break;
            case OperationEventKind.Completed when state.Phase is OperationPhase.Running or OperationPhase.Waiting:
                next = next with { Phase = OperationPhase.Completed, ResultSha256 = observation.EvidenceSha256 };
                break;
            case OperationEventKind.Failed:
                next = next with { Phase = OperationPhase.Failed };
                break;
            // Actual executor observation, not merely dispatching a stop request.
            case OperationEventKind.Cancelled:
                next = next with { Phase = OperationPhase.Cancelled };
                break;
            default:
                return Refuse("INVALID_PHASE_TRANSITION");
        }
        return new(true, false, "OBSERVATION_RECORDED", next);
    }

    // Acceptance is bound to the exact completed result, an independent
    // validator admitted by the host, and the current attempt/epoch.
    public static OperationTransition ValidateResult(OperationLifecycleState state,
        OperationValidationObservation observation, OperationValidationAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(admission);
        OperationTransition Refuse(string reason) => new(false, false, reason, state);
        if (!IsValidState(state)) return Refuse("INVALID_RESTORED_OPERATION_STATE");
        if (!admission.Allowed || admission.Binding != state.Binding ||
            observation.Binding != state.Binding || admission.ExecutorActorId == Guid.Empty ||
            admission.ValidatorActorId == Guid.Empty || admission.ExecutorActorId == admission.ValidatorActorId ||
            observation.ValidatorActorId != admission.ValidatorActorId)
            return Refuse("INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
        if (admission.ExecutorActorId != state.Binding.ExecutorActorId)
            return Refuse("RECORDED_PRODUCER_MISMATCH");
        if (state.Phase != OperationPhase.Completed || state.ResultSha256 is null ||
            !IsDigest(observation.ResultSha256) || !IsDigest(observation.EvidenceSha256) ||
            state.ResultSha256 != observation.ResultSha256 || admission.ResultSha256 != observation.ResultSha256)
            return Refuse("VALIDATOR_TARGET_MISMATCH");
        if (observation.ObservedAtUtc.Offset != TimeSpan.Zero ||
            observation.ObservedAtUtc < state.LastObservation!.ObservedAtUtc)
            return Refuse("INVALID_VALIDATION_TIME");
        if (state.LastValidation == observation && observation.Sequence == state.Sequence)
            return new(false, true, "EXACT_VALIDATION_REPLAY", state);
        if (state.Acceptance != OperationAcceptance.NotEvaluated)
            return Refuse("VALIDATOR_DISPOSITION_IMMUTABLE");
        if (state.Sequence == long.MaxValue || observation.Sequence != state.Sequence + 1)
            return Refuse("SEQUENCE_GAP_OR_STALE");
        return new(true, false, "VALIDATION_RECORDED", state with {
            Sequence = observation.Sequence,
            Acceptance = observation.Passed ? OperationAcceptance.Accepted : OperationAcceptance.Rejected,
            ValidationSha256 = observation.EvidenceSha256, LastValidation = observation });
    }

    // Freshness is a derived observation, not progress or proof of success.
    // A restarted observer must reconcile; old timestamps never authorize work.
    public static OperationLiveness Liveness(OperationLifecycleState state,
        Guid currentObserver, DateTimeOffset nowUtc, TimeSpan staleAfter)
    {
        if (!IsValidState(state)) return OperationLiveness.Unknown;
        if (Terminal(state.Phase)) return OperationLiveness.Terminal;
        if (currentObserver == Guid.Empty || currentObserver != state.Binding.ObserverIncarnation ||
            staleAfter <= TimeSpan.Zero || nowUtc.Offset != TimeSpan.Zero ||
            state.LastHeartbeatUtc is not { } heartbeat || nowUtc < heartbeat)
            return OperationLiveness.Unknown;
        return nowUtc - heartbeat <= staleAfter ? OperationLiveness.Fresh : OperationLiveness.Stale;
    }

    // Structural validation before accepting recovered data. This cannot
    // establish provenance: the owning W9 checkpoint must additionally bind
    // this record to the trusted host, exact session/epoch and stored digest.
    public static bool IsValidState(OperationLifecycleState? state)
    {
        if (state is null || !ValidBinding(state.Binding) || state.Sequence < 0 ||
            !Enum.IsDefined(state.Phase) || !Enum.IsDefined(state.Acceptance) ||
            !OptionalDigest(state.CheckpointSha256) || !OptionalDigest(state.ResultSha256) ||
            !OptionalDigest(state.ValidationSha256))
            return false;
        bool completed = state.Phase == OperationPhase.Completed;
        if (completed != (state.ResultSha256 is not null)) return false;
        bool evaluated = state.Acceptance != OperationAcceptance.NotEvaluated;
        if (evaluated != (state.LastValidation is not null) ||
            evaluated != (state.ValidationSha256 is not null) || (evaluated && !completed))
            return false;
        if (state.Sequence == 0)
            return state.Phase == OperationPhase.Admitted && !state.CancellationRequested &&
                state.CheckpointSha256 is null && state.LastHeartbeatUtc is null &&
                state.LastObservation is null && !evaluated;
        if (state.LastObservation is not { } last || last.Binding != state.Binding ||
            last.Sequence <= 0 || last.Sequence != state.Sequence - (evaluated ? 1 : 0) ||
            last.ObservedAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(last.Kind) ||
            last.Kind is OperationEventKind.ValidationPassed or OperationEventKind.ValidationFailed)
            return false;
        bool evidenceRequired = last.Kind is OperationEventKind.Checkpoint or OperationEventKind.Completed;
        if (evidenceRequired ? !IsDigest(last.EvidenceSha256) : last.EvidenceSha256 is not null)
            return false;
        if (state.LastHeartbeatUtc is { } heartbeat &&
            (heartbeat.Offset != TimeSpan.Zero || heartbeat > last.ObservedAtUtc)) return false;
        if ((state.Phase is OperationPhase.Running or OperationPhase.Waiting or OperationPhase.Completed) &&
            state.LastHeartbeatUtc is null) return false;
        if (state.CheckpointSha256 is not null && state.LastHeartbeatUtc is null) return false;
        if (last.Kind == OperationEventKind.Checkpoint &&
            last.EvidenceSha256 != state.CheckpointSha256) return false;
        if (last.Kind is OperationEventKind.Started or OperationEventKind.Heartbeat &&
            state.LastHeartbeatUtc != last.ObservedAtUtc) return false;
        if (last.Kind == OperationEventKind.CancelRequested && !state.CancellationRequested) return false;
        if (state.Phase switch {
            OperationPhase.Admitted => last.Kind != OperationEventKind.CancelRequested ||
                state.LastHeartbeatUtc is not null || state.CheckpointSha256 is not null,
            OperationPhase.Running => last.Kind is not (OperationEventKind.Started or OperationEventKind.Running or
                OperationEventKind.Heartbeat or OperationEventKind.Checkpoint or OperationEventKind.CancelRequested),
            OperationPhase.Waiting => last.Kind is not (OperationEventKind.Waiting or OperationEventKind.Heartbeat or
                OperationEventKind.Checkpoint or OperationEventKind.CancelRequested),
            OperationPhase.Completed => last.Kind != OperationEventKind.Completed ||
                last.EvidenceSha256 != state.ResultSha256,
            OperationPhase.Failed => last.Kind != OperationEventKind.Failed,
            OperationPhase.Cancelled => last.Kind != OperationEventKind.Cancelled,
            _ => true }) return false;
        if (state.LastValidation is { } validation &&
            (validation.Binding != state.Binding || validation.Sequence != state.Sequence ||
             validation.ValidatorActorId == Guid.Empty ||
             validation.ValidatorActorId == state.Binding.ExecutorActorId ||
             validation.ResultSha256 != state.ResultSha256 ||
             validation.EvidenceSha256 != state.ValidationSha256 ||
             validation.ObservedAtUtc.Offset != TimeSpan.Zero || validation.ObservedAtUtc < last.ObservedAtUtc ||
             validation.Passed != (state.Acceptance == OperationAcceptance.Accepted)))
            return false;
        return true;
    }

    private static bool ValidBinding(OperationBinding? binding) =>
        binding is not null && binding.SessionId != Guid.Empty && binding.TaskId != Guid.Empty &&
        binding.OperationId != Guid.Empty && binding.AttemptId != Guid.Empty &&
        binding.ObserverIncarnation != Guid.Empty && binding.ExecutorActorId != Guid.Empty &&
        binding.ControlEpoch >= 0;
    private static bool OptionalDigest(string? s) => s is null || IsDigest(s);
    private static bool Terminal(OperationPhase phase) =>
        phase is OperationPhase.Completed or OperationPhase.Failed or OperationPhase.Cancelled;
    private static bool IsDigest(string? s) => s is { Length: 64 } &&
        s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'); // canonical lowercase SHA-256
}
