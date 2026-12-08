using System.Text.Json;

namespace SupraChat.Core;

// A read-only correlation projection over existing trace/lifecycle objects.
// It is NOT a DOM probe, execution monitor, authenticated observer, DLE writer, or new session ledger.
public enum InteractionUiKind
{
    UserMessageVisible, AssistantFirstVisible, AssistantOutputUpdated,
    ToolActivityVisible, AssistantVisuallyQuiet, ComposerReady,
    TabVisible, TabHidden, BrowserErrorVisible
}
public enum InteractionMatchKind
{
    UiOnly, TemporalCandidateUnverified, ExplicitLocalReferenceUnattested,
    ExplicitReferenceMissing, ExplicitReferenceTimeConflict
}

/// <summary>Allowlisted browser-side metadata only. IDs are locally minted opaque IDs; no URL, text, DOM or account identifier.</summary>
public sealed record InteractionUiSignal(
    Guid LocalSessionId, Guid SignalId, Guid LocalTurnId,
    long LocalSequence, InteractionUiKind Kind, DateTimeOffset ObservedAtUtc,
    Guid? LinkedTraceEventId = null);

public sealed record InteractionMatch(
    Guid SignalId, Guid LocalTurnId, InteractionUiKind UiKind,
    InteractionMatchKind Match, Guid? TraceEventId, long? TraceSequence);

public sealed record InteractionOperationView(
    Guid OperationId, Guid AttemptId, OperationPhase Phase,
    OperationAcceptance ValidatorDisposition, bool CancellationRequested,
    bool NeedsFurtherReconciliation);

public sealed record InteractionCorrelationPage(
    string SchemaVersion, Guid LocalSessionId, long TraceNextCursor,
    bool TraceCaptureGap, string Completeness, string Provenance,
    bool HostDeliveryConfirmed, bool HostAwaitingUserConfirmed, bool DleReconciled,
    bool UiComposerReadyObserved, IReadOnlyList<InteractionMatch> UiMatches,
    IReadOnlyList<InteractionOperationView> Operations)
{
    // One typed shape for the human panel, deterministic automation and agent consumers.
    // Serialization is not authentication; receivers must enforce their own session/grant boundary.
    public JsonElement ToJson() =>
        JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

/// <summary>
/// Joins explicitly supplied UI signals against the existing trace/operation projections.
/// It must not be used to admit UI control or to assert native ChatGPT/provider events.
/// </summary>
public static class InteractionCorrelation
{
    public const string SchemaVersion = "suprachat-interaction-correlation/v1";
    public const int MaximumUiSignals = 128;
    public const int MaximumOperations = 32;

    public static InteractionCorrelationPage Project(
        TracePage trace, IReadOnlyList<InteractionUiSignal> uiSignals,
        IReadOnlyList<OperationLifecycleState> operations, TimeSpan maxTimeDelta)
    {
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(uiSignals);
        ArgumentNullException.ThrowIfNull(operations);

        if (trace.SchemaVersion != "suprachat-trace/v1" || trace.SessionId == Guid.Empty ||
            trace.Events is null || trace.Events.Count > 1000 ||
            uiSignals.Count > MaximumUiSignals || operations.Count > MaximumOperations ||
            maxTimeDelta <= TimeSpan.Zero || maxTimeDelta > TimeSpan.FromMinutes(2))
            throw new ArgumentException("UNSUPPORTED_CORRELATION_SCOPE");

        if (!TracePageStructure.IsConsistent(trace))
            throw new ArgumentException("UNTRUSTED_TRACE_PAGE");

        var traffic = new Dictionary<Guid, TrafficTraceEvent>();
        foreach (var e in trace.Events)
        {
            if (e is null || e.SchemaVersion != "suprachat-trace/v1" ||
                e.SessionId != trace.SessionId || e.EventId == Guid.Empty ||
                e.GlobalSequence <= 0 || e.WallTimeUtc.Offset != TimeSpan.Zero ||
                !Enum.IsDefined(e.EventKind) || !Enum.IsDefined(e.Outcome) ||
                !traffic.TryAdd(e.EventId, e))
                throw new ArgumentException("UNTRUSTED_TRACE_PAGE");
        }

        var uiIds = new HashSet<Guid>();
        var uiSequences = new HashSet<long>();
        var ordered = new List<InteractionUiSignal>(uiSignals.Count);
        foreach (var s in uiSignals)
        {
            if (s is null || s.LocalSessionId != trace.SessionId ||
                s.SignalId == Guid.Empty || s.LocalTurnId == Guid.Empty ||
                s.LocalSequence <= 0 || s.ObservedAtUtc.Offset != TimeSpan.Zero ||
                !Enum.IsDefined(s.Kind) || s.LinkedTraceEventId == Guid.Empty ||
                !uiIds.Add(s.SignalId) || !uiSequences.Add(s.LocalSequence))
                throw new ArgumentException("UNTRUSTED_UI_OBSERVATION");
            ordered.Add(s);
        }
        ordered.Sort((a, b) => a.LocalSequence.CompareTo(b.LocalSequence));

        var operationKeys = new HashSet<(Guid OperationId, Guid AttemptId)>();
        var operationViews = new List<InteractionOperationView>(operations.Count);
        foreach (var state in operations)
        {
            if (!OperationLifecycle.IsValidState(state) ||
                state.Binding.SessionId != trace.SessionId ||
                !operationKeys.Add((state.Binding.OperationId, state.Binding.AttemptId)))
                throw new ArgumentException("UNTRUSTED_OPERATION_STATE");
            operationViews.Add(new InteractionOperationView(
                state.Binding.OperationId, state.Binding.AttemptId, state.Phase,
                state.Acceptance, state.CancellationRequested,
                // Provider completion and even validator acceptance do not establish DLE closeout.
                true));
        }

        var matched = new List<InteractionMatch>(ordered.Count);
        foreach (var s in ordered)
        {
            var classification = InteractionMatchKind.UiOnly;
            TrafficTraceEvent? exact = null;
            if (s.LinkedTraceEventId is { } linked)
            {
                if (!traffic.TryGetValue(linked, out exact))
                    classification = InteractionMatchKind.ExplicitReferenceMissing;
                else if ((s.ObservedAtUtc - exact.WallTimeUtc).Duration() > maxTimeDelta)
                    classification = InteractionMatchKind.ExplicitReferenceTimeConflict;
                else
                    classification = InteractionMatchKind.ExplicitLocalReferenceUnattested;
            }
            else if (trace.Events.Any(e =>
                         (s.ObservedAtUtc - e.WallTimeUtc).Duration() <= maxTimeDelta))
                classification = InteractionMatchKind.TemporalCandidateUnverified;

            // Do not fill an exact trace ID for temporal-only associations or contradictory links.
            var usable = classification == InteractionMatchKind.ExplicitLocalReferenceUnattested;
            matched.Add(new InteractionMatch(
                s.SignalId, s.LocalTurnId, s.Kind, classification,
                usable ? exact!.EventId : null, usable ? exact!.GlobalSequence : null));
        }

        return new InteractionCorrelationPage(
            SchemaVersion, trace.SessionId, trace.NextCursor, trace.CaptureGap,
            "UNKNOWN", "SUPPLIED_METADATA_NOT_AUTHENTICATED",
            HostDeliveryConfirmed: false, HostAwaitingUserConfirmed: false,
            DleReconciled: false,
            UiComposerReadyObserved: ordered.Any(x => x.Kind == InteractionUiKind.ComposerReady),
            matched.ToArray(), operationViews.ToArray());
    }
}
