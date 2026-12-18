namespace SupraChat.Core;

// A read-only, synthetic-first conversation observation reducer. The host
// session ledger remains authoritative; this class never authenticates input,
// records private content, dispatches tools or makes provider state changes.
public enum ConversationEvidenceOrigin { Browser, Host, Assistant }
public enum ConversationHostPhase
{
    Unknown, InputAccepted, Processing, GenerationCompleted,
    Delivered, AwaitingInput, Interrupted, Failed
}
public enum ConversationUiPhase
{
    Unknown, InputSubmitted, UserMessageVisible, ActivityVisible,
    AssistantOutputVisible, OutputQuiet, ComposerReady, ErrorVisible
}
public enum ConversationDeclaredStage { Unspecified, ObserveDiscover, Plan, Apply, Verify }
public enum ConversationWaitEvidence { Unknown, BrowserUiOnly, HostAdmissionAsserted }
public enum ConversationSignal
{
    UiInputSubmitted, UiUserMessageVisible, UiActivityVisible,
    UiAssistantFirstVisible, UiAssistantUpdated, UiOutputQuiet,
    UiComposerReady, UiErrorVisible,
    HostInputAccepted, HostProcessingStarted, HostGenerationCompleted,
    HostReplyDelivered, HostAwaitingInput, HostInterrupted, HostFailed,
    AssistantObserveDiscover, AssistantPlan, AssistantApply,
    AssistantVerify, AssistantReplyPrepared
}
public sealed record ConversationTurnBinding(Guid SessionId, Guid TurnId, Guid AttemptId);
public sealed record ConversationTurnObservation(
    Guid EventId, ConversationTurnBinding Binding, Guid ProducerId, long ProducerSequence,
    ConversationEvidenceOrigin Origin, ConversationSignal Signal,
    DateTimeOffset ObservedAtUtc);

// This is supplied by the actual trusted host integration, not deserialized
// from an actor/tool/browser payload. Matching fields alone are NOT identity.
public sealed record ConversationSourceAdmission(
    ConversationTurnBinding Binding, Guid ProducerId,
    ConversationEvidenceOrigin Origin, bool Allowed);

public sealed record ConversationTurnState(
    ConversationTurnBinding Binding,
    ConversationHostPhase HostPhase,
    ConversationUiPhase UiPhase,
    ConversationDeclaredStage AssistantDeclaredStage,
    bool ReplyPrepared,
    bool BrowserFirstOutputSeen,
    bool CaptureGap,
    bool ClockAmbiguous,
    IReadOnlyList<ConversationTurnObservation> History);

public sealed record ConversationTurnTransition(
    bool Applied, bool Replay, string Status, ConversationTurnState State);

public sealed record ConversationTurnReadout(
    ConversationTurnBinding Binding,
    ConversationHostPhase HostPhase,
    ConversationUiPhase UiPhase,
    ConversationDeclaredStage AssistantDeclaredStage,
    ConversationWaitEvidence AwaitingInputEvidence,
    bool ReplyPrepared,
    bool BrowserFirstOutputSeen,
    bool CaptureGap,
    bool ClockAmbiguous,
    int Observations)
{
    public string Schema => "suprachat-conversation-observation/v1";
    public string Completeness => "UNKNOWN";
    public string Provenance => "EXTERNAL_SOURCE_ADMISSION_REQUIRED";
    public string ExternalTaskState => "NOT_OBSERVED_BY_CONVERSATION_REDUCER";
    public bool CanAuthorizeEffects => false;
    public bool CanAttestNativeHostHooks => false;
    public bool CanInferHiddenReasoning => false;
}

public static class ConversationLifecycleProjection
{
    public const int MaximumHistory = 128;

    public static ConversationTurnState Initial(ConversationTurnBinding binding)
    {
        if (!ValidBinding(binding)) throw new ArgumentException("INVALID_TURN_BINDING", nameof(binding));
        return new(binding, ConversationHostPhase.Unknown, ConversationUiPhase.Unknown,
            ConversationDeclaredStage.Unspecified, false, false, false, false,
            Array.AsReadOnly(Array.Empty<ConversationTurnObservation>()));
    }

    public static ConversationTurnTransition Apply(
        ConversationTurnState state,
        ConversationTurnObservation observation,
        ConversationSourceAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(admission);
        ConversationTurnTransition Refuse(string reason) => new(false, false, reason, state);
        if (!ValidBinding(state.Binding) || state.History is null ||
            state.History.Count > MaximumHistory ||
            state.History.Any(x => x.Binding != state.Binding))
            return Refuse("INVALID_RESTORED_TURN_STATE");
        if (!admission.Allowed || admission.Binding != state.Binding ||
            observation.Binding != state.Binding ||
            admission.ProducerId == Guid.Empty || admission.ProducerId != observation.ProducerId ||
            admission.Origin != observation.Origin)
            return Refuse("SOURCE_OR_TURN_ADMISSION_MISMATCH");
        if (observation.EventId == Guid.Empty || observation.ProducerSequence <= 0 ||
            observation.ObservedAtUtc.Offset != TimeSpan.Zero ||
            !Enum.IsDefined(observation.Origin) ||
            !Enum.IsDefined(observation.Signal) ||
            !ValidSignalOrigin(observation.Origin, observation.Signal))
            return Refuse("INVALID_OBSERVATION");
        var priorId = state.History.FirstOrDefault(x => x.EventId == observation.EventId);
        if (priorId is not null)
            return priorId == observation
                ? new(false, true, "EXACT_OBSERVATION_REPLAY", state)
                : Refuse("EVENT_ID_COLLISION");
        var prior = state.History
            .Where(x => x.Origin == observation.Origin && x.ProducerId == observation.ProducerId)
            .OrderBy(x => x.ProducerSequence).LastOrDefault();
        if (prior is not null && observation.ProducerSequence <= prior.ProducerSequence)
            return Refuse("SOURCE_SEQUENCE_STALE");
        if (state.History.Count >= MaximumHistory)
            return Refuse("OBSERVATION_HISTORY_FULL");
        var next = state;
        switch (observation.Signal)
        {
            case ConversationSignal.HostInputAccepted:
                if (state.HostPhase != ConversationHostPhase.Unknown) return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.InputAccepted };
                break;
            case ConversationSignal.HostProcessingStarted:
                if (state.HostPhase != ConversationHostPhase.InputAccepted) return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.Processing };
                break;
            case ConversationSignal.HostGenerationCompleted:
                if (state.HostPhase != ConversationHostPhase.Processing) return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.GenerationCompleted };
                break;
            case ConversationSignal.HostReplyDelivered:
                if (state.HostPhase is not (ConversationHostPhase.Processing or ConversationHostPhase.GenerationCompleted))
                    return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.Delivered };
                break;
            case ConversationSignal.HostAwaitingInput:
                if (state.HostPhase != ConversationHostPhase.Delivered) return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.AwaitingInput };
                break;
            case ConversationSignal.HostInterrupted:
                if (state.HostPhase is not (ConversationHostPhase.InputAccepted or ConversationHostPhase.Processing or
                    ConversationHostPhase.GenerationCompleted))
                    return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.Interrupted };
                break;
            case ConversationSignal.HostFailed:
                if (state.HostPhase is not (ConversationHostPhase.InputAccepted or ConversationHostPhase.Processing or
                    ConversationHostPhase.GenerationCompleted))
                    return Refuse("INVALID_HOST_TRANSITION");
                next = next with { HostPhase = ConversationHostPhase.Failed };
                break;
            case ConversationSignal.UiInputSubmitted:
                next = next with { UiPhase = ConversationUiPhase.InputSubmitted }; break;
            case ConversationSignal.UiUserMessageVisible:
                next = next with { UiPhase = ConversationUiPhase.UserMessageVisible }; break;
            case ConversationSignal.UiActivityVisible:
                next = next with { UiPhase = ConversationUiPhase.ActivityVisible }; break;
            case ConversationSignal.UiAssistantFirstVisible:
                next = next with { UiPhase = ConversationUiPhase.AssistantOutputVisible, BrowserFirstOutputSeen = true };
                break;
            case ConversationSignal.UiAssistantUpdated:
                next = next with { UiPhase = ConversationUiPhase.AssistantOutputVisible }; break;
            case ConversationSignal.UiOutputQuiet:
                next = next with { UiPhase = ConversationUiPhase.OutputQuiet }; break;
            case ConversationSignal.UiComposerReady:
                next = next with { UiPhase = ConversationUiPhase.ComposerReady }; break;
            case ConversationSignal.UiErrorVisible:
                next = next with { UiPhase = ConversationUiPhase.ErrorVisible }; break;
            case ConversationSignal.AssistantObserveDiscover:
                if (state.AssistantDeclaredStage is not (ConversationDeclaredStage.Unspecified or
                    ConversationDeclaredStage.Verify))
                    return Refuse("INVALID_DECLARED_STAGE_TRANSITION");
                next = next with { AssistantDeclaredStage = ConversationDeclaredStage.ObserveDiscover }; break;
            case ConversationSignal.AssistantPlan:
                if (state.AssistantDeclaredStage is not (ConversationDeclaredStage.ObserveDiscover or
                    ConversationDeclaredStage.Verify))
                    return Refuse("INVALID_DECLARED_STAGE_TRANSITION");
                next = next with { AssistantDeclaredStage = ConversationDeclaredStage.Plan }; break;
            case ConversationSignal.AssistantApply:
                if (state.AssistantDeclaredStage != ConversationDeclaredStage.Plan)
                    return Refuse("INVALID_DECLARED_STAGE_TRANSITION");
                next = next with { AssistantDeclaredStage = ConversationDeclaredStage.Apply }; break;
            case ConversationSignal.AssistantVerify:
                if (state.AssistantDeclaredStage != ConversationDeclaredStage.Apply)
                    return Refuse("INVALID_DECLARED_STAGE_TRANSITION");
                next = next with { AssistantDeclaredStage = ConversationDeclaredStage.Verify }; break;
            case ConversationSignal.AssistantReplyPrepared:
                if (state.ReplyPrepared) return Refuse("REPLY_ALREADY_PREPARED");
                next = next with { ReplyPrepared = true }; break;
            default:
                return Refuse("INVALID_OBSERVATION");
        }

        bool missing = prior is null
            ? observation.ProducerSequence > 1
            : observation.ProducerSequence > prior.ProducerSequence + 1;
        bool clockRegressed = prior is not null && observation.ObservedAtUtc < prior.ObservedAtUtc;
        var history = state.History.Append(observation).ToArray();
        next = next with {
            CaptureGap = state.CaptureGap || missing,
            ClockAmbiguous = state.ClockAmbiguous || clockRegressed,
            History = Array.AsReadOnly(history)
        };
        return new(true, false, "OBSERVATION_RECORDED", next);
    }

    public static ConversationTurnReadout Read(ConversationTurnState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var awaiting = state.HostPhase switch
        {
            ConversationHostPhase.AwaitingInput => ConversationWaitEvidence.HostAdmissionAsserted,
            ConversationHostPhase.Failed or ConversationHostPhase.Interrupted => ConversationWaitEvidence.Unknown,
            _ when state.UiPhase == ConversationUiPhase.ComposerReady => ConversationWaitEvidence.BrowserUiOnly,
            _ => ConversationWaitEvidence.Unknown
        };
        return new(state.Binding, state.HostPhase, state.UiPhase, state.AssistantDeclaredStage,
            awaiting, state.ReplyPrepared, state.BrowserFirstOutputSeen,
            state.CaptureGap, state.ClockAmbiguous, state.History.Count);
    }

    private static bool ValidBinding(ConversationTurnBinding? b) =>
        b is not null && b.SessionId != Guid.Empty && b.TurnId != Guid.Empty && b.AttemptId != Guid.Empty;

    private static bool ValidSignalOrigin(ConversationEvidenceOrigin origin, ConversationSignal signal) =>
        origin switch
        {
            ConversationEvidenceOrigin.Browser => signal is >= ConversationSignal.UiInputSubmitted
                and <= ConversationSignal.UiErrorVisible,
            ConversationEvidenceOrigin.Host => signal is >= ConversationSignal.HostInputAccepted
                and <= ConversationSignal.HostFailed,
            ConversationEvidenceOrigin.Assistant => signal is >= ConversationSignal.AssistantObserveDiscover
                and <= ConversationSignal.AssistantReplyPrepared,
            _ => false
        };
}
