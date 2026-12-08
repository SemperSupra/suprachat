using System.Text.Json;

namespace SupraChat.Core;

// Source-only cross-plane projection: admission and clock calibration belong to the
// actual owner-side collectors. Neither an opaque identifier nor a timestamp proves causality.
public sealed record TurnTraceScope(Guid TraceEventId, ConversationTurnBinding Binding,
    double? ClockErrorMilliseconds);
public sealed record TurnObservationScope(ConversationTurnObservation Observation,
    double? ClockErrorMilliseconds, Guid? ExplicitTraceEventId = null);

public enum TurnTraceMatch
{
    NoScopedCandidate, ClockUncalibrated, TemporalCandidateUnverified,
    TemporalAmbiguous, TemporalBoundaryUncertain, ExplicitReferenceMissing,
    ExplicitReferenceUnscoped, ExplicitReferenceWrongAttempt,
    ExplicitReferenceClockUncalibrated, ExplicitReferenceTimeConflict,
    ExplicitReferenceTimeUncertain, ExplicitScopedReferenceUnattested
}

public sealed record TurnTraceReadout(
    ConversationTurnBinding Binding, Guid ObservationEventId,
    ConversationEvidenceOrigin Origin, ConversationSignal Signal,
    TurnTraceMatch Match, int PossibleCandidates, int DefiniteWindowCandidates,
    int UncalibratedCandidates, int UnscopedTraceEvents, bool CaptureGap,
    Guid? ExplicitTraceEventId)
{
    public string Schema => "suprachat-turn-trace-correlation/v1";
    public string Provenance => "EXTERNAL_SCOPE_AND_CLOCK_ASSERTIONS_NOT_AUTHENTICATED";
    public string Completeness => "UNKNOWN";
    public bool CanAssertCausality => false;
    public bool CanAttestHostDelivery => false;
    public bool CanAuthorizeEffects => false;
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

/// <summary>Refines the existing session-level UI/trace correlation using externally supplied
/// turn + attempt bindings and clock-error bounds. No new journal, capture or authority.</summary>
public static class TurnScopedTraceCorrelation
{
    public static TurnTraceReadout Project(TracePage trace, TurnObservationScope source,
        IReadOnlyList<TurnTraceScope> scopes, TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(scopes);
        var o = source.Observation;
        if (o is null || !ValidBinding(o.Binding) || o.EventId == Guid.Empty ||
            o.ProducerId == Guid.Empty || o.ProducerSequence <= 0 ||
            o.ObservedAtUtc.Offset != TimeSpan.Zero || !Enum.IsDefined(o.Origin) ||
            !Enum.IsDefined(o.Signal) || !ValidSignalOrigin(o.Origin, o.Signal) ||
            !ValidError(source.ClockErrorMilliseconds) ||
            source.ExplicitTraceEventId == Guid.Empty ||
            trace.SchemaVersion != "suprachat-trace/v1" || trace.SessionId != o.Binding.SessionId ||
            trace.Events is null || trace.Events.Count > 1000 || scopes.Count > 1000 ||
            tolerance <= TimeSpan.Zero || tolerance > TimeSpan.FromMinutes(2))
            throw new ArgumentException("UNTRUSTED_TURN_TRACE_SCOPE");

        if (!TracePageStructure.IsConsistent(trace))
            throw new ArgumentException("UNTRUSTED_TRACE_PAGE");

        var events = new Dictionary<Guid, TrafficTraceEvent>();
        foreach (var e in trace.Events)
            if (e is null || e.SchemaVersion != "suprachat-trace/v1" ||
                e.SessionId != trace.SessionId || e.EventId == Guid.Empty ||
                e.HostRunId == Guid.Empty || e.GlobalSequence <= 0 ||
                e.WallTimeUtc.Offset != TimeSpan.Zero ||
                !Enum.IsDefined(e.EventKind) || !Enum.IsDefined(e.Outcome) ||
                !events.TryAdd(e.EventId, e))
                throw new ArgumentException("UNTRUSTED_TRACE_PAGE");

        var bound = new Dictionary<Guid, TurnTraceScope>();
        foreach (var b in scopes)
            if (b is null || !ValidBinding(b.Binding) ||
                b.Binding.SessionId != trace.SessionId ||
                !events.ContainsKey(b.TraceEventId) || !ValidError(b.ClockErrorMilliseconds) ||
                !bound.TryAdd(b.TraceEventId, b))
                throw new ArgumentException("UNTRUSTED_TRACE_BINDING");

        int possible = 0, definite = 0, uncalibrated = 0;
        var unscoped = events.Count - bound.Count;
        var gap = trace.CaptureGap || trace.Events.Any(x => x.CaptureGap);
        foreach (var b in bound.Values.Where(x => x.Binding == o.Binding))
        {
            var c = Compare(o, events[b.TraceEventId], source.ClockErrorMilliseconds,
                b.ClockErrorMilliseconds, tolerance.TotalMilliseconds);
            if (c == Window.Uncalibrated) uncalibrated++;
            if (c is Window.Definite or Window.Possible) possible++;
            if (c == Window.Definite) definite++;
        }

        TurnTraceReadout Result(TurnTraceMatch match, Guid? id = null) =>
            new(o.Binding, o.EventId, o.Origin, o.Signal, match, possible, definite,
                uncalibrated, unscoped, gap, id);

        // A bad explicit reference never falls back to a timestamp-only match.
        if (source.ExplicitTraceEventId is { } linked)
        {
            if (!events.TryGetValue(linked, out var e))
                return Result(TurnTraceMatch.ExplicitReferenceMissing);
            if (!bound.TryGetValue(linked, out var b))
                return Result(TurnTraceMatch.ExplicitReferenceUnscoped);
            if (b.Binding != o.Binding)
                return Result(TurnTraceMatch.ExplicitReferenceWrongAttempt);
            return Compare(o, e, source.ClockErrorMilliseconds, b.ClockErrorMilliseconds,
                tolerance.TotalMilliseconds) switch
            {
                Window.Uncalibrated => Result(TurnTraceMatch.ExplicitReferenceClockUncalibrated),
                Window.Outside => Result(TurnTraceMatch.ExplicitReferenceTimeConflict),
                Window.Possible => Result(TurnTraceMatch.ExplicitReferenceTimeUncertain),
                _ => Result(TurnTraceMatch.ExplicitScopedReferenceUnattested, linked)
            };
        }

        // Clock proximity never populates an exact network event ID. Missing scope,
        // calibration or capture must survive, rather than selecting the nearest event.
        if (possible > 1) return Result(TurnTraceMatch.TemporalAmbiguous);
        if (uncalibrated > 0) return Result(TurnTraceMatch.ClockUncalibrated);
        if (possible == 1 && (definite == 0 || gap || unscoped > 0))
            return Result(TurnTraceMatch.TemporalBoundaryUncertain);
        return Result(possible == 1 ? TurnTraceMatch.TemporalCandidateUnverified :
            TurnTraceMatch.NoScopedCandidate);
    }

    private enum Window { Uncalibrated, Outside, Possible, Definite }
    private static Window Compare(ConversationTurnObservation o, TrafficTraceEvent e,
        double? sourceError, double? traceError, double tolerance)
    {
        if (sourceError is null || traceError is null) return Window.Uncalibrated;
        var delta = Math.Abs((o.ObservedAtUtc - e.WallTimeUtc).TotalMilliseconds);
        var error = sourceError.Value + traceError.Value;
        if (Math.Max(0, delta - error) > tolerance) return Window.Outside;
        return delta + error <= tolerance ? Window.Definite : Window.Possible;
    }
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
    private static bool ValidBinding(ConversationTurnBinding? b) => b is not null &&
        b.SessionId != Guid.Empty && b.TurnId != Guid.Empty && b.AttemptId != Guid.Empty;
    private static bool ValidError(double? e) => e is null ||
        (double.IsFinite(e.Value) && e.Value >= 0 && e.Value <= 120000);
}
