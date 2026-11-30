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
    Guid AttemptId, Guid ObserverIncarnation, long ControlEpoch);

public sealed record OperationObservation(OperationBinding Binding, long Sequence,
    OperationEventKind Kind, DateTimeOffset ObservedAtUtc, string? EvidenceSha256 = null);

public sealed record OperationLifecycleState(OperationBinding Binding, OperationPhase Phase,
    long Sequence, bool CancellationRequested, string? CheckpointSha256,
    string? ResultSha256, OperationAcceptance Acceptance, string? ValidationSha256,
    DateTimeOffset? LastHeartbeatUtc, OperationObservation? LastObservation);

public sealed record OperationTransition(bool Applied, bool Replay, string Status,
    OperationLifecycleState State);

public static class OperationLifecycle
{
    public const string Schema = "suprachat-operation-lifecycle/v1";

    public static OperationLifecycleState Initial(OperationBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.SessionId == Guid.Empty || binding.TaskId == Guid.Empty ||
            binding.OperationId == Guid.Empty || binding.AttemptId == Guid.Empty ||
            binding.ObserverIncarnation == Guid.Empty || binding.ControlEpoch < 0)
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
        // This binding must originate from the host's independent admission.
        if (admittedBinding != state.Binding || observation.Binding != state.Binding)
            return Refuse("ATTEMPT_OR_EPOCH_REFUSED");
        if (observation.Sequence <= 0 || observation.ObservedAtUtc.Offset != TimeSpan.Zero ||
            !Enum.IsDefined(observation.Kind))
            return Refuse("INVALID_OBSERVATION");
        bool requiresEvidence = observation.Kind is OperationEventKind.Checkpoint or
            OperationEventKind.Completed or OperationEventKind.ValidationPassed or
            OperationEventKind.ValidationFailed;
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
        if (Terminal(state.Phase))
        {
            if (state.Phase != OperationPhase.Completed ||
                state.Acceptance != OperationAcceptance.NotEvaluated ||
                observation.Kind is not (OperationEventKind.ValidationPassed or OperationEventKind.ValidationFailed))
                return Refuse("TERMINAL_OUTCOME_IMMUTABLE");
            next = next with {
                Acceptance = observation.Kind == OperationEventKind.ValidationPassed
                    ? OperationAcceptance.Accepted : OperationAcceptance.Rejected,
                ValidationSha256 = observation.EvidenceSha256 };
            return new(true, false, "VALIDATION_RECORDED", next);
        }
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

    // Freshness is a derived observation, not progress or proof of success.
    // A restarted observer must reconcile; old timestamps never authorize work.
    public static OperationLiveness Liveness(OperationLifecycleState state,
        Guid currentObserver, DateTimeOffset nowUtc, TimeSpan staleAfter)
    {
        if (Terminal(state.Phase)) return OperationLiveness.Terminal;
        if (currentObserver == Guid.Empty || currentObserver != state.Binding.ObserverIncarnation ||
            staleAfter <= TimeSpan.Zero || nowUtc.Offset != TimeSpan.Zero ||
            state.LastHeartbeatUtc is not { } heartbeat || nowUtc < heartbeat)
            return OperationLiveness.Unknown;
        return nowUtc - heartbeat <= staleAfter ? OperationLiveness.Fresh : OperationLiveness.Stale;
    }

    private static bool Terminal(OperationPhase phase) =>
        phase is OperationPhase.Completed or OperationPhase.Failed or OperationPhase.Cancelled;
    private static bool IsDigest(string? s) => s is { Length: 64 } &&
        s.All(c => char.IsAsciiHexDigit(c));
}
