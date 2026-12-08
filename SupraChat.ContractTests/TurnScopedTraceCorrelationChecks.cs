using SupraChat.Core;

internal static class TurnScopedTraceCorrelationChecks
{
    private static int _checks;
    private static void Check(bool success, string reason)
    {
        _checks++;
        if (!success) throw new InvalidOperationException(reason);
    }
    private static void Reject(Action action)
    {
        _checks++;
        try { action(); } catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid scope/calibration accepted");
    }

    public static void Run()
    {
        var binding = new ConversationTurnBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var wrongAttempt = binding with { AttemptId = Guid.NewGuid() };
        var wrongTurn = binding with { TurnId = Guid.NewGuid() };
        using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 1);
        var capability = normalizer.CreateSession(binding.SessionId);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        foreach (var kind in new[] { TraceEventKind.Request, TraceEventKind.Chunk, TraceEventKind.Completed })
            Check(normalizer.TryObserve(capability, new TraceObservation(TraceSurface.Synthetic,
                TraceAdapter.Fixture, TraceDirection.Local, kind)), "Trace fixture rejected");
        var raw = normalizer.Read(capability);
        var t = DateTimeOffset.UtcNow;
        // Controlled synthetic clock offsets, not measured provider timestamps.
        var events = raw.Events.Select((e, i) => e with { WallTimeUtc = t.AddMilliseconds(i * 100) }).ToArray();
        var trace = raw with { Events = events };
        var observation = new ConversationTurnObservation(Guid.NewGuid(), binding, Guid.NewGuid(), 1,
            ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantReplyPrepared,
            t.AddMilliseconds(10));
        var s = new TurnObservationScope(observation, 1);
        TurnTraceScope Bind(int i, ConversationTurnBinding? b = null, double? error = 1) =>
            new(events[i].EventId, b ?? binding, error);
        TurnTraceReadout Project(TurnObservationScope? source = null, TurnTraceScope[]? scopes = null,
            TracePage? page = null, int tolerance = 20) =>
            TurnScopedTraceCorrelation.Project(page ?? trace, source ?? s,
                scopes ?? new[] { Bind(0), Bind(1, wrongAttempt), Bind(2, wrongTurn) },
                TimeSpan.FromMilliseconds(tolerance));

        var single = Project();
        Check(single.Match == TurnTraceMatch.TemporalCandidateUnverified &&
            single.PossibleCandidates == 1 && single.DefiniteWindowCandidates == 1 &&
            single.ExplicitTraceEventId is null && !single.CanAssertCausality,
            "Same-turn temporal candidate was promoted or cross-attempt noise included");
        var exact = Project(s with { ExplicitTraceEventId = events[0].EventId });
        Check(exact.Match == TurnTraceMatch.ExplicitScopedReferenceUnattested &&
            exact.ExplicitTraceEventId == events[0].EventId && !exact.CanAttestHostDelivery &&
            !exact.CanAuthorizeEffects && exact.Completeness == "UNKNOWN", "Exact source scope became authority");
        Check(Project(s with { ExplicitTraceEventId = events[1].EventId }).Match ==
            TurnTraceMatch.ExplicitReferenceWrongAttempt, "Wrong attempt accepted");
        Check(Project(s with { ExplicitTraceEventId = events[2].EventId }).Match ==
            TurnTraceMatch.ExplicitReferenceWrongAttempt, "Wrong turn accepted");
        Check(Project(s with { ExplicitTraceEventId = Guid.NewGuid() }).Match ==
            TurnTraceMatch.ExplicitReferenceMissing, "Missing explicit link silently time-matched");
        Check(Project(s with { ExplicitTraceEventId = events[0].EventId }, new[] { Bind(1, wrongAttempt) }).Match ==
            TurnTraceMatch.ExplicitReferenceUnscoped, "Unbound explicit link accepted");
        var uncertain = Project(s with { ClockErrorMilliseconds = 15 });
        Check(uncertain.Match == TurnTraceMatch.TemporalBoundaryUncertain &&
            uncertain.DefiniteWindowCandidates == 0, "Clock interval uncertainty ignored");
        Check(Project(s with { ClockErrorMilliseconds = 15, ExplicitTraceEventId = events[0].EventId }).Match ==
            TurnTraceMatch.ExplicitReferenceTimeUncertain, "Uncertain explicit clock promoted");
        Check(Project(s with { ClockErrorMilliseconds = null }).Match ==
            TurnTraceMatch.ClockUncalibrated, "Missing source clock calibration was assumed");
        Check(Project(s with { ExplicitTraceEventId = events[0].EventId },
            new[] { Bind(0, error: null), Bind(1, wrongAttempt), Bind(2, wrongTurn) }).Match ==
            TurnTraceMatch.ExplicitReferenceClockUncalibrated, "Missing trace clock calibration assumed");
        Check(Project(s with { ExplicitTraceEventId = events[0].EventId,
            Observation = observation with { ObservedAtUtc = t.AddSeconds(1) } }).Match ==
            TurnTraceMatch.ExplicitReferenceTimeConflict, "Explicit time contradiction accepted");
        var ambiguous = Project(scopes: new[] { Bind(0), Bind(1), Bind(2, wrongTurn) }, tolerance: 110);
        Check(ambiguous.Match == TurnTraceMatch.TemporalAmbiguous &&
            ambiguous.PossibleCandidates == 2 && ambiguous.ExplicitTraceEventId is null,
            "Competing same-turn network events silently resolved");
        var gap = Project(page: trace with { CaptureGap = true });
        Check(gap.CaptureGap && gap.Match == TurnTraceMatch.TemporalBoundaryUncertain,
            "Trace loss concealed");
        var unscoped = Project(scopes: new[] { Bind(0), Bind(1, wrongAttempt) });
        Check(unscoped.UnscopedTraceEvents == 1 && unscoped.Match == TurnTraceMatch.TemporalBoundaryUncertain,
            "Unscoped network event ignored");
        var none = Project(s with { Observation = observation with { ObservedAtUtc = t.AddSeconds(2) } });
        Check(none.Match == TurnTraceMatch.NoScopedCandidate && none.PossibleCandidates == 0,
            "No observed candidate invented");
        // UI and assistant-declared MCP milestones share a shape, but preserve producer provenance.
        var ui = Project(s with { Observation = observation with { Origin = ConversationEvidenceOrigin.Browser,
            Signal = ConversationSignal.UiComposerReady } });
        Check(ui.Origin == ConversationEvidenceOrigin.Browser &&
            ui.Signal == ConversationSignal.UiComposerReady && !ui.CanAttestHostDelivery,
            "Browser signal became host delivery");
        var json = exact.ToJson();
        Check(json.GetProperty("schema").GetString() == "suprachat-turn-trace-correlation/v1" &&
            !json.GetProperty("can_assert_causality").GetBoolean(), "Machine projection misrepresented evidence");
        Reject(() => Project(s with { ClockErrorMilliseconds = double.NaN }));
        Reject(() => Project(s with { ClockErrorMilliseconds = -1 }));
        Reject(() => Project(scopes: new[] { Bind(0), Bind(0) }));
        Reject(() => Project(scopes: new[] { Bind(0, binding with { SessionId = Guid.NewGuid() }) }));
        Reject(() => Project(scopes: new[] { new TurnTraceScope(Guid.NewGuid(), binding, 1) }));
        Reject(() => Project(page: trace with { Events = new[] { events[0], events[0] } }));
        Reject(() => Project(s with { Observation = observation with {
            Origin = ConversationEvidenceOrigin.Browser, Signal = ConversationSignal.HostAwaitingInput } }));
        Reject(() => Project(tolerance: 0));
        Reject(() => Project(s with { Observation = observation with {
            Binding = binding with { SessionId = Guid.NewGuid() } } }));
        // One normalizer page cannot mix host-run cursors, duplicate host order
        // or hide a gap. Do not confuse adapter sequence with host sequence.
        Reject(() => Project(page: trace with { Events = new[] {
            events[0], events[1] with { HostRunId = Guid.NewGuid() }, events[2] } }));
        Reject(() => Project(page: trace with { Events = new[] {
            events[0], events[1] with { GlobalSequence = events[0].GlobalSequence }, events[2] } }));
        Reject(() => Project(page: trace with { Events = new[] { events[1], events[0], events[2] } }));
        Reject(() => Project(page: trace with { NextCursor = trace.NextCursor + 1 }));
        Reject(() => Project(page: trace with { EvictedThroughSequence = events[0].GlobalSequence, TotalEvictedEvents = 1 }));
        Reject(() => Project(page: trace with { TotalEvictedEvents = 1 }));
        Reject(() => Project(page: trace with { Events = new[] {
            events[0], events[1] with { MonotonicOffsetMilliseconds = double.NaN }, events[2] } }));
        Reject(() => Project(page: trace with { Events = new[] {
            events[0], events[1] with { MonotonicOffsetMilliseconds = -1 }, events[2] } }));
        Reject(() => Project(page: trace with { CaptureGap = false, Events = new[] {
            events[0] with { CaptureGap = true }, events[1], events[2] } }));
        Reject(() => Project(page: trace with { Mode = TraceCaptureMode.PrivilegedPayload }));
        var interleaved = events.Select((e, i) => e with {
            GlobalSequence = 1 + i * 2, SourceSequence = 7, WallTimeUtc = t.AddMilliseconds(-i * 100)
        }).ToArray();
        Check(Project(page: trace with { Events = interleaved, NextCursor = 5 }).Match ==
            TurnTraceMatch.TemporalCandidateUnverified, "Legitimate host sequence gaps, source duplicates or wall-clock regression refused");
        Console.WriteLine($"SupraChat scoped turn/trace correlation PASS ({_checks} checks; synthetic only)");
    }
}
