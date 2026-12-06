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
    public string UiScope => "TURN_ONLY_ATTEMPT_UNVERIFIED";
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

// R2b: join the actual R1 turn history to the R2 per-event correlation.
// Session-scoped jobs remain separate; this is a read-only observation view.
public enum CurrentBrowserReadiness { NotObserved, LatestReadyObserved, ReadyNotEstablished, Indeterminate }
public sealed record AttemptScopedConversationReadout(
    ConversationTurnReadout Turn, CurrentBrowserReadiness BrowserReadiness,
    Guid? LatestBrowserObservationId, IReadOnlyList<TurnTraceReadout> Correlations,
    IReadOnlyList<InteractionOperationView> SessionOperations, bool TraceCaptureGap)
{
    public string Schema => "suprachat-conversation-interaction-join/v2";
    public string Provenance => "EXTERNAL_SOURCE_AND_SCOPE_ADMISSION_REQUIRED";
    public string OperationScope => "SESSION_ONLY_NOT_TURN_CAUSAL";
    public string ReadinessScope => "LATEST_SUPPLIED_OBSERVATION_NOT_LIVE_ATTESTATION";
    public string Completeness => "UNKNOWN";
    public bool CanAuthorizeEffects => false;
    public bool NativeHostDeliveryVerified => false;
    public bool AuthenticatedUiObservationVerified => false;
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

public static class AttemptScopedConversationJoin
{
    public static AttemptScopedConversationReadout Project(ConversationTurnState state,
        TracePage trace, IReadOnlyList<TurnObservationScope> observationScopes,
        IReadOnlyList<TurnTraceScope> traceScopes,
        IReadOnlyList<OperationLifecycleState> operations, TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(observationScopes);
        ArgumentNullException.ThrowIfNull(traceScopes);
        ArgumentNullException.ThrowIfNull(operations);
        if (state.Binding is null || state.Binding.SessionId != trace.SessionId ||
            state.History is null || state.History.Count > ConversationLifecycleProjection.MaximumHistory ||
            observationScopes.Count > ConversationLifecycleProjection.MaximumHistory ||
            traceScopes.Count > 1000)
            throw new ArgumentException("UNTRUSTED_ATTEMPT_HISTORY");

        // Replay the supplied already-admitted history for structural integrity.
        // This is NOT authentication of its producer or fresh admission.
        var replay = ConversationLifecycleProjection.Initial(state.Binding);
        var known = new Dictionary<Guid, ConversationTurnObservation>();
        foreach (var o in state.History)
        {
            if (o is null || !known.TryAdd(o.EventId, o))
                throw new ArgumentException("UNTRUSTED_ATTEMPT_HISTORY");
            var next = ConversationLifecycleProjection.Apply(replay, o,
                new ConversationSourceAdmission(state.Binding, o.ProducerId, o.Origin, true));
            if (!next.Applied) throw new ArgumentException("UNTRUSTED_ATTEMPT_HISTORY");
            replay = next.State;
        }
        var turn = ConversationLifecycleProjection.Read(state);
        if (turn != ConversationLifecycleProjection.Read(replay))
            throw new ArgumentException("ATTEMPT_REPLAY_DISAGREES");

        var supplied = new Dictionary<Guid, TurnObservationScope>();
        foreach (var scope in observationScopes)
        {
            if (scope is null || scope.Observation is null ||
                !known.TryGetValue(scope.Observation.EventId, out var actual) ||
                actual != scope.Observation || !supplied.TryAdd(actual.EventId, scope))
                throw new ArgumentException("UNTRUSTED_OBSERVATION_SCOPE");
        }
        // Every history event is projected once, including missing clock
        // calibration. A missing scope must not be manufactured into a match.
        var correlations = state.History.Select(o => TurnScopedTraceCorrelation.Project(trace,
            supplied.GetValueOrDefault(o.EventId) ?? new TurnObservationScope(o, null),
            traceScopes, tolerance)).ToArray();
        // Reuse existing validation even with empty history; reject invalid
        // trace-scope references instead of silently ignoring them.
        if (state.History.Count == 0)
        {
            var probe = new ConversationTurnObservation(Guid.NewGuid(), state.Binding,
                Guid.NewGuid(), 1, ConversationEvidenceOrigin.Browser, ConversationSignal.UiInputSubmitted,
                DateTimeOffset.UnixEpoch);
            _ = TurnScopedTraceCorrelation.Project(trace, new TurnObservationScope(probe, null), traceScopes, tolerance);
        }
        var session = InteractionCorrelation.Project(trace, Array.Empty<InteractionUiSignal>(), operations, tolerance);
        var browser = state.History.Where(o => o.Origin == ConversationEvidenceOrigin.Browser).ToArray();
        var last = browser.LastOrDefault();
        var readiness = last is null ? CurrentBrowserReadiness.NotObserved :
            turn.CaptureGap || turn.ClockAmbiguous || browser.Select(o => o.ProducerId).Distinct().Count() != 1
                ? CurrentBrowserReadiness.Indeterminate :
            last.Signal == ConversationSignal.UiComposerReady
                ? CurrentBrowserReadiness.LatestReadyObserved : CurrentBrowserReadiness.ReadyNotEstablished;
        return new(turn, readiness, last?.EventId, correlations, session.Operations, session.TraceCaptureGap ||
            trace.Events.Any(e => e.CaptureGap));
    }
}
