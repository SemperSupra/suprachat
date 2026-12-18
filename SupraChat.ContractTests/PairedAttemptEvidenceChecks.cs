using SupraChat.Core;
using SupraChat.WebViewProbe;

internal static class PairedAttemptEvidenceChecks
{
    internal static void Run()
    {
        using var trace = new TraceNormalizer();
        var session = trace.CreateSession();
        trace.SetCapture(session, TraceCaptureMode.Metadata);
        var browserId = Guid.NewGuid().ToString("N");
        var terminalId = Guid.NewGuid().ToString("N");
        foreach (var kind in new[] { TraceEventKind.Request, TraceEventKind.Response, TraceEventKind.Completed })
            Check(trace.TryObserve(session, new TraceObservation(TraceSurface.Synthetic, TraceAdapter.WebView2,
                kind == TraceEventKind.Request ? TraceDirection.Egress : TraceDirection.Ingress, kind,
                "http://127.0.0.1/", StreamId: browserId, Status: kind == TraceEventKind.Response ? 200 : null)),
                "browser-fixture-observation");
        var terminal = new OwnedTransportTrace(trace, session);
        terminal.Record(TraceSurface.SessionTerminal, TraceAdapter.LocalProcess, TraceDirection.Local,
            TraceEventKind.Request, terminalId, outcome: TraceOutcome.Requested);
        terminal.Record(TraceSurface.SessionTerminal, TraceAdapter.LocalProcess, TraceDirection.Local,
            TraceEventKind.Response, terminalId);
        terminal.Record(TraceSurface.SessionTerminal, TraceAdapter.LocalProcess, TraceDirection.Local,
            TraceEventKind.Completed, terminalId);

        var page = trace.Read(session);
        var response = page.Events[1];
        var binding = new ConversationTurnBinding(session.SessionId, Guid.NewGuid(), Guid.NewGuid());
        var reference = new PairedAttemptReference(binding, binding, response.HostRunId,
            response.EventId, trace.StreamAlias(session, terminalId));
        Check(PairedAttemptEvidence.Assess(page, binding, reference) ==
            PairedAttemptResult.FixtureSequenceObserved, "observed-fixture-sequence");
        var invertedWallClock = page with
        {
            Events = page.Events.Select(e => e with
            {
                WallTimeUtc = response.WallTimeUtc.AddMilliseconds(-e.GlobalSequence)
            }).ToArray()
        };
        Check(PairedAttemptEvidence.Assess(invertedWallClock, binding, reference) ==
            PairedAttemptResult.FixtureSequenceObserved, "same-run-monotonic-order");
        Check(PairedAttemptEvidence.Assess(page, binding, reference with
        {
            TerminalBinding = binding with { AttemptId = Guid.NewGuid() }
        }) == PairedAttemptResult.AttemptMismatch, "wrong-attempt");
        Check(PairedAttemptEvidence.Assess(page, binding, reference with { RecorderRunId = Guid.NewGuid() }) ==
            PairedAttemptResult.RecorderMismatch, "foreign-recorder-run");
        Check(PairedAttemptEvidence.Assess(page, binding, reference with { BrowserResponseEventId = Guid.NewGuid() }) ==
            PairedAttemptResult.Incomplete, "missing-browser-response");
        Check(PairedAttemptEvidence.Assess(page with { CaptureGap = true }, binding, reference) ==
            PairedAttemptResult.Incomplete, "capture-gap");
        var incomplete = page.Events.Take(page.Events.Count - 1).ToArray();
        Check(PairedAttemptEvidence.Assess(page with
        {
            Events = incomplete,
            NextCursor = incomplete[^1].GlobalSequence
        }, binding, reference) == PairedAttemptResult.Incomplete, "missing-terminal-completion");
        var duplicate = page.Events[^1] with
        {
            EventId = Guid.NewGuid(),
            GlobalSequence = page.NextCursor + 1,
            MonotonicOffsetMilliseconds = page.Events[^1].MonotonicOffsetMilliseconds + 1
        };
        Check(PairedAttemptEvidence.Assess(page with
        {
            Events = page.Events.Append(duplicate).ToArray(),
            NextCursor = duplicate.GlobalSequence
        }, binding, reference) == PairedAttemptResult.ShapeMismatch, "duplicate-terminal-completion");
        var reversed = page.Events.Skip(3).Concat(page.Events.Take(3)).Select((e, i) => e with
        {
            GlobalSequence = i + 1,
            MonotonicOffsetMilliseconds = i
        }).ToArray();
        Check(PairedAttemptEvidence.Assess(page with { Events = reversed }, binding, reference) ==
            PairedAttemptResult.OrderMismatch, "terminal-preceded-browser");

        // These are prescribed replay clock bounds. The device clocks are outside this fixture.
        var observation = new ConversationTurnObservation(Guid.NewGuid(), binding, Guid.NewGuid(), 1,
            ConversationEvidenceOrigin.Browser, ConversationSignal.UiInputSubmitted, response.WallTimeUtc);
        var scopes = new[] { new TurnTraceScope(response.EventId, binding, 2) };
        var missingClock = TurnScopedTraceCorrelation.Project(page, new(observation, null, response.EventId),
            scopes, TimeSpan.FromMilliseconds(20));
        var uncertain = TurnScopedTraceCorrelation.Project(page, new(observation, 25, response.EventId),
            scopes, TimeSpan.FromMilliseconds(20));
        Check(missingClock.Match == TurnTraceMatch.ExplicitReferenceClockUncalibrated &&
            uncertain.Match == TurnTraceMatch.ExplicitReferenceTimeUncertain &&
            !uncertain.CanAuthorizeEffects && !uncertain.CanAssertCausality, "uncertain-clocks-remain-unresolved");
        VerifyTerminalStopEvidence(page, binding, reference);
        Console.WriteLine("PAIRED_ATTEMPT_REPLAY_PASS same_run_order=true missing_wrong_attempt_gap_retained=true uncertain_clock_unresolved=true");
    }

    private static void VerifyTerminalStopEvidence(TracePage page, ConversationTurnBinding binding,
        PairedAttemptReference reference)
    {
        var requested = (TraceEventKind.Cancelled, TraceOutcome.Requested);
        var timeout = (TraceEventKind.Cancelled, TraceOutcome.Unknown);
        var completed = (TraceEventKind.Completed, TraceOutcome.Observed);
        TracePage StopPage(params (TraceEventKind Kind, TraceOutcome Outcome)[] tail)
        {
            var terminalCompletion = page.Events[^1];
            var events = page.Events.SkipLast(1).Concat(tail.Select((frame, index) => terminalCompletion with
            {
                EventId = Guid.NewGuid(), GlobalSequence = terminalCompletion.GlobalSequence + index,
                MonotonicOffsetMilliseconds = terminalCompletion.MonotonicOffsetMilliseconds + index,
                EventKind = frame.Kind, Outcome = frame.Outcome
            })).ToArray();
            return page with { Events = events, NextCursor = events[^1].GlobalSequence };
        }

        var promptStop = StopPage(requested, completed);
        var lateStop = StopPage(requested, timeout, completed);
        Check(PairedAttemptEvidence.AssessStop(promptStop, binding, reference) ==
            PairedAttemptResult.FixtureSequenceObserved, "prompt-stop-evidence");
        Check(PairedAttemptEvidence.AssessStop(lateStop, binding, reference) ==
            PairedAttemptResult.FixtureSequenceObserved, "late-independent-completion-settles-stop");
        Check(PairedAttemptEvidence.AssessStop(StopPage(requested, timeout), binding, reference) ==
            PairedAttemptResult.ShapeMismatch, "timeout-alone-cannot-settle-stop");
        Check(PairedAttemptEvidence.AssessStop(StopPage(timeout, requested, completed), binding, reference) ==
            PairedAttemptResult.ShapeMismatch, "timeout-before-request-refused");
        Check(PairedAttemptEvidence.AssessStop(StopPage(requested, timeout, timeout, completed), binding, reference) ==
            PairedAttemptResult.ShapeMismatch, "duplicate-timeout-refused");
        Check(PairedAttemptEvidence.AssessStop(lateStop with { CaptureGap = true }, binding, reference) ==
            PairedAttemptResult.Incomplete, "late-stop-capture-gap-refused");
        var foreignTerminal = lateStop.Events.ToArray();
        foreignTerminal[^2] = foreignTerminal[^2] with { StreamId = new string('f', 64) };
        Check(PairedAttemptEvidence.AssessStop(lateStop with { Events = foreignTerminal }, binding, reference) ==
            PairedAttemptResult.ShapeMismatch, "foreign-timeout-not-joined");
        Check(PairedAttemptEvidence.Assess(lateStop, binding, reference) ==
            PairedAttemptResult.ShapeMismatch, "late-stop-not-natural-completion");
        Console.WriteLine("PAIRED_TERMINAL_STOP_EVIDENCE_PASS prompt_and_late_completion=true timeout_and_foreign_refused=true");
    }

    private static void Check(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException(check);
    }
}
