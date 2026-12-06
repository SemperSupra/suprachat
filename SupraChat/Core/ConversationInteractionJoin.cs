using System.Text.Json;

namespace SupraChat.Core;

// Read-only join of two independently sourced and independently validated projections.
// A session/turn identity match does not authenticate any caller, browser or host.
public enum ConversationUiAgreement
{
    NoWaitingEvidence, UiReadyHostUnconfirmed, HostAwaitingUiNotReady,
    HostAwaitingUiReady
}

public sealed record ConversationInteractionReadout(
    Guid LocalSessionId, Guid LocalTurnId, Guid AttemptId,
    ConversationHostPhase HostPhase, ConversationUiPhase BrowserDeclaredPhase,
    ConversationDeclaredStage AssistantDeclaredStage,
    ConversationWaitEvidence AwaitingInputEvidence,
    bool UiComposerReadyObserved,
    ConversationUiAgreement Agreement,
    bool CaptureGap, bool ClockAmbiguous,
    int CorrelatedUiObservations, int UnreconciledExternalOperations)
{
    public string Schema => "suprachat-conversation-interaction-join/v1";
    public string Provenance => "EXTERNAL_SOURCE_ADMISSION_REQUIRED";
    public string Completeness => "UNKNOWN";
    public bool CanAuthorizeEffects => false;
    public bool NativeHostDeliveryVerified => false;
    public bool AuthenticatedUiObservationVerified => false;
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

/// <summary>One read-only view over existing per-turn and traffic/operation views.</summary>
public static class ConversationInteractionJoin
{
    public static ConversationInteractionReadout Project(
        ConversationTurnReadout turn, InteractionCorrelationPage correlation)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(correlation);
        if (turn.Binding is null || turn.Binding.SessionId == Guid.Empty ||
            turn.Binding.TurnId == Guid.Empty || turn.Binding.AttemptId == Guid.Empty ||
            correlation.SchemaVersion != InteractionCorrelation.SchemaVersion ||
            correlation.LocalSessionId != turn.Binding.SessionId ||
            correlation.UiMatches is null || correlation.Operations is null ||
            correlation.UiMatches.Any(e => e is null ||
                e.LocalTurnId != turn.Binding.TurnId) ||
            correlation.Operations.Any(e => e is null ||
                e.OperationId == Guid.Empty || e.AttemptId == Guid.Empty))
            throw new ArgumentException("UNTRUSTED_CONVERSATION_UI_CORRELATION");

        var uiReady = correlation.UiComposerReadyObserved;
        var hostWait = turn.AwaitingInputEvidence == ConversationWaitEvidence.HostAdmissionAsserted;
        var disposition = hostWait
            ? (uiReady ? ConversationUiAgreement.HostAwaitingUiReady :
                ConversationUiAgreement.HostAwaitingUiNotReady)
            : (uiReady ? ConversationUiAgreement.UiReadyHostUnconfirmed :
                ConversationUiAgreement.NoWaitingEvidence);

        return new ConversationInteractionReadout(
            turn.Binding.SessionId, turn.Binding.TurnId, turn.Binding.AttemptId,
            turn.HostPhase, turn.UiPhase, turn.AssistantDeclaredStage,
            turn.AwaitingInputEvidence, uiReady, disposition,
            turn.CaptureGap || correlation.TraceCaptureGap, turn.ClockAmbiguous,
            correlation.UiMatches.Count,
            correlation.Operations.Count(e => e.NeedsFurtherReconciliation));
    }
}
