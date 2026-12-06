using System.Text.Json;

namespace SupraChat.Core;

// Read-only common-ground projection. Terms reference durable records, never raw
// conversation text. Admission and intent revision authority belong to the owning
// system. A matching readback is not proof of an actor's mental state.
public sealed record MissionIntentTerms(string ObjectiveSha256, string ScopeSha256,
    string CriteriaSha256, string ConstraintsSha256, int Priority);
public sealed record MissionIntentSnapshot(OperationBinding Binding, long Revision,
    MissionIntentTerms Terms);
public enum MissionCheckbackKind { Received, InterpretationReported, ResponsibilityAccepted, Declined }
public sealed record MissionCheckbackEvent(Guid EventId, OperationBinding Binding,
    long IntentRevision, Guid ProducerActorId, long Sequence, DateTimeOffset ObservedAtUtc,
    MissionCheckbackKind Kind, MissionIntentTerms? Readback = null, string? AssumptionsSha256 = null);
public enum MissionUnderstandingState { Unknown, StaleOnly, ReceiptOnly, MatchingReadback,
    DisputedReadback, ResponsibilityAccepted, Declined }
public enum MissionEffectEvidence { Unknown, UnboundOrStale, OperationObserved,
    ResultUnvalidated, ValidatorRejectedForSuppliedLink, ValidatorAcceptedForSuppliedLink }
// Supplied separately by the authoritative owner; matching records do not authenticate it.
public sealed record MissionEffectLink(OperationBinding Binding, long IntentRevision,
    MissionIntentTerms Terms, string? ResultSha256);
public sealed record MissionUnderstandingReadout(OperationBinding Binding, long IntentRevision,
    MissionUnderstandingState Understanding, MissionEffectEvidence Effect,
    OperationPhase? ObservedOperationPhase, OperationAcceptance? ObservedOperationAcceptance,
    string? AssumptionsSha256, int CurrentEvents, int StaleEvents, int ExactReplays,
    bool OperationWithoutCurrentAcceptance)
{
    public string Schema => "suprachat-mission-understanding/v1";
    public string Provenance => "EXTERNAL_SOURCE_AND_INTENT_BINDING_NOT_AUTHENTICATED";
    public bool CanAuthorizeEffects => false;
    public bool CanProveMentalUnderstanding => false;
    public bool CanAttestActualEffect => false;
    public bool DleReconciled => false;
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

public static class MissionUnderstandingProjection
{
    private sealed record RevisionState(long Sequence, DateTimeOffset LastUtc,
        MissionUnderstandingState State, string? Assumptions);
    public const int MaximumEvents = 64;
    public static MissionUnderstandingReadout Project(MissionIntentSnapshot intent,
        IReadOnlyList<MissionCheckbackEvent> events, OperationLifecycleState? operation = null,
        MissionEffectLink? link = null)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(events);
        // Reuse existing session/task/attempt/actor/epoch binding validator.
        _ = OperationLifecycle.Initial(intent.Binding);
        if (intent.Revision <= 0 || !ValidTerms(intent.Terms) || events.Count > MaximumEvents)
            throw new ArgumentException("UNTRUSTED_MISSION_SCOPE");
        var seen = new Dictionary<Guid, MissionCheckbackEvent>();
        var revisions = new Dictionary<long, RevisionState>();
        int stale = 0, current = 0, replays = 0;
        foreach (var e in events)
        {
            if (e is null || e.Binding != intent.Binding || e.EventId == Guid.Empty ||
                e.ProducerActorId != intent.Binding.ExecutorActorId || e.IntentRevision <= 0 ||
                e.IntentRevision > intent.Revision || e.Sequence <= 0 ||
                e.ObservedAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(e.Kind) ||
                (e.Kind == MissionCheckbackKind.InterpretationReported ?
                    !ValidTerms(e.Readback) || (e.AssumptionsSha256 is not null && !Digest(e.AssumptionsSha256)) :
                    e.Readback is not null || e.AssumptionsSha256 is not null))
                throw new ArgumentException("UNTRUSTED_CHECKBACK_EVENT");
            if (seen.TryGetValue(e.EventId, out var duplicate))
            {
                if (duplicate != e) throw new ArgumentException("CHECKBACK_ID_COLLISION");
                replays++;
                continue;
            }
            var prev = revisions.GetValueOrDefault(e.IntentRevision);
            if (e.Sequence != (prev?.Sequence ?? 0) + 1 ||
                (prev is not null && e.ObservedAtUtc < prev.LastUtc))
                throw new ArgumentException("CHECKBACK_SEQUENCE_OR_TIME_GAP");
            var state = prev?.State ?? MissionUnderstandingState.Unknown;
            var assumptions = prev?.Assumptions;
            var isCurrent = e.IntentRevision == intent.Revision;
            state = e.Kind switch
            {
                MissionCheckbackKind.Received when state == MissionUnderstandingState.Unknown =>
                    MissionUnderstandingState.ReceiptOnly,
                MissionCheckbackKind.InterpretationReported when state == MissionUnderstandingState.ReceiptOnly =>
                    // Historical terms are not available: validate only historical event shape
                    // and order, never classify it as current understanding.
                    !isCurrent || e.Readback == intent.Terms ? MissionUnderstandingState.MatchingReadback :
                        MissionUnderstandingState.DisputedReadback,
                MissionCheckbackKind.ResponsibilityAccepted when state == MissionUnderstandingState.MatchingReadback =>
                    MissionUnderstandingState.ResponsibilityAccepted,
                MissionCheckbackKind.Declined when state is MissionUnderstandingState.ReceiptOnly or
                    MissionUnderstandingState.MatchingReadback or MissionUnderstandingState.DisputedReadback =>
                    MissionUnderstandingState.Declined,
                _ => throw new ArgumentException("INVALID_CHECKBACK_TRANSITION")
            };
            if (e.Kind == MissionCheckbackKind.InterpretationReported) assumptions = e.AssumptionsSha256;
            seen.Add(e.EventId, e);
            revisions[e.IntentRevision] = new(e.Sequence, e.ObservedAtUtc, state, assumptions);
            if (isCurrent) current++; else stale++;
        }

        var currentRevision = revisions.GetValueOrDefault(intent.Revision);
        var understanding = currentRevision?.State ?? (stale > 0 ?
            MissionUnderstandingState.StaleOnly : MissionUnderstandingState.Unknown);

        // A valid operation lifecycle is still independent of current intent.
        // A separate effect owner must bind the actual operation/result to the exact intent revision.
        MissionEffectEvidence effect = MissionEffectEvidence.Unknown;
        OperationPhase? phase = null;
        OperationAcceptance? acceptance = null;
        if (operation is not null)
        {
            if (!OperationLifecycle.IsValidState(operation) || operation.Binding != intent.Binding)
                throw new ArgumentException("UNTRUSTED_OPERATION_STATE");
            phase = operation.Phase;
            acceptance = operation.Acceptance;
            if (link is null || link.Binding != intent.Binding ||
                link.IntentRevision != intent.Revision || link.Terms != intent.Terms ||
                link.ResultSha256 != operation.ResultSha256)
                effect = MissionEffectEvidence.UnboundOrStale;
            else if (operation.Phase != OperationPhase.Completed)
                effect = MissionEffectEvidence.OperationObserved;
            else
                effect = operation.Acceptance switch
                {
                    OperationAcceptance.Accepted => MissionEffectEvidence.ValidatorAcceptedForSuppliedLink,
                    OperationAcceptance.Rejected => MissionEffectEvidence.ValidatorRejectedForSuppliedLink,
                    _ => MissionEffectEvidence.ResultUnvalidated
                };
        }
        else if (link is not null)
            throw new ArgumentException("LINK_WITHOUT_OPERATION");
        return new(intent.Binding, intent.Revision, understanding, effect, phase, acceptance,
            currentRevision?.Assumptions, current, stale, replays,
            operation is not null && operation.Phase != OperationPhase.Admitted &&
            understanding != MissionUnderstandingState.ResponsibilityAccepted);
    }

    private static bool ValidTerms(MissionIntentTerms? terms) => terms is not null &&
        Digest(terms.ObjectiveSha256) && Digest(terms.ScopeSha256) && Digest(terms.CriteriaSha256) &&
        Digest(terms.ConstraintsSha256) && terms.Priority is >= 0 and <= 4;
    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
