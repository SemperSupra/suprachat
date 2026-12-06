using SupraChat.Core;

// Integration contract for two existing source-owned pure projections.
// No authenticated ChatGPT, browser or MCP observation was captured here.
internal static class ConversationInteractionJoinChecks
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
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Cross-turn/session correlation accepted");
    }

    public static void Run()
    {
        var session = Guid.NewGuid();
        var binding = new ConversationTurnBinding(session, Guid.NewGuid(), Guid.NewGuid());
        var host = Guid.NewGuid();
        var browser = Guid.NewGuid();
        var state = ConversationLifecycleProjection.Initial(binding);
        var now = DateTimeOffset.UtcNow;
        long hostSequence = 0, browserSequence = 0;
        void Observe(ConversationEvidenceOrigin origin, ConversationSignal signal)
        {
            var id = origin == ConversationEvidenceOrigin.Host ? host : browser;
            var seq = origin == ConversationEvidenceOrigin.Host ? ++hostSequence : ++browserSequence;
            var observation = new ConversationTurnObservation(Guid.NewGuid(), binding,
                id, seq, origin, signal, now);
            var result = ConversationLifecycleProjection.Apply(state, observation,
                new ConversationSourceAdmission(binding, id, origin, true));
            Check(result.Applied, "Synthetic turn event rejected " + result.Status);
            state = result.State;
        }

        using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 1);
        var capability = normalizer.CreateSession(session);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        Check(normalizer.TryObserve(capability,
            new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
                TraceDirection.Local, TraceEventKind.Request)),
            "No synthetic trace source");
        var trace = normalizer.Read(capability);
        var visible = new InteractionUiSignal(session, Guid.NewGuid(), binding.TurnId,
            1, InteractionUiKind.ComposerReady, trace.Events[0].WallTimeUtc);
        var ui = InteractionCorrelation.Project(trace,
            new[] { visible }, Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(10));
        Observe(ConversationEvidenceOrigin.Browser, ConversationSignal.UiComposerReady);
        var initial = ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state), ui);
        Check(initial.Agreement == ConversationUiAgreement.UiReadyHostUnconfirmed,
            "UI ready fabricated host waiting");
        Check(initial.AwaitingInputEvidence == ConversationWaitEvidence.BrowserUiOnly,
            "Host awaiting incorrectly established");
        Check(!initial.NativeHostDeliveryVerified && !initial.AuthenticatedUiObservationVerified &&
            !initial.CanAuthorizeEffects && initial.Provenance == "EXTERNAL_SOURCE_ADMISSION_REQUIRED",
            "Source-only join claimed host or caller attestation");
        Check(initial.CorrelatedUiObservations == 1 && initial.UnreconciledExternalOperations == 0,
            "Unrelated operation fabricated or signal lost");

        Observe(ConversationEvidenceOrigin.Host, ConversationSignal.HostInputAccepted);
        Observe(ConversationEvidenceOrigin.Host, ConversationSignal.HostProcessingStarted);
        Observe(ConversationEvidenceOrigin.Host, ConversationSignal.HostGenerationCompleted);
        Observe(ConversationEvidenceOrigin.Host, ConversationSignal.HostReplyDelivered);
        var delivered = ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state), ui);
        Check(delivered.Agreement == ConversationUiAgreement.UiReadyHostUnconfirmed,
            "Host delivered without awaiting became ready");
        Observe(ConversationEvidenceOrigin.Host, ConversationSignal.HostAwaitingInput);
        var awaiting = ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state), ui);
        Check(awaiting.Agreement == ConversationUiAgreement.HostAwaitingUiReady &&
            awaiting.HostPhase == ConversationHostPhase.AwaitingInput,
            "Host waiting event ignored");
        Check(awaiting.ToJson().GetProperty("schema").GetString() ==
              "suprachat-conversation-interaction-join/v1",
              "Readout missing machine audience contract");

        var emptyUi = InteractionCorrelation.Project(trace,
            Array.Empty<InteractionUiSignal>(), Array.Empty<OperationLifecycleState>(),
            TimeSpan.FromSeconds(10));
        var hostOnly = ConversationInteractionJoin.Project(
            ConversationLifecycleProjection.Read(state), emptyUi);
        Check(hostOnly.Agreement == ConversationUiAgreement.HostAwaitingUiNotReady,
            "Missing browser readiness hidden");
        Reject(() => ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state),
            ui with { LocalSessionId = Guid.NewGuid() }));
        Reject(() => ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state),
            ui with { UiMatches = ui.UiMatches.Select(x =>
                x with { LocalTurnId = Guid.NewGuid() }).ToArray() }));

        normalizer.SetCapture(capability, TraceCaptureMode.Off);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        var missing = InteractionCorrelation.Project(normalizer.Read(capability),
            new[] { visible }, Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(10));
        var gap = ConversationInteractionJoin.Project(ConversationLifecycleProjection.Read(state), missing);
        Check(gap.CaptureGap && gap.Completeness == "UNKNOWN", "Capture gap not preserved");
        Check(gap.ExternalTaskStatusUnspecified(), "Task lifecycle was falsely completed");
        Console.WriteLine($"SupraChat conversation/UI integrated checks PASS ({_checks} checks; synthetic only)");
        RunAttemptScoped();
    }

    private static bool ExternalTaskStatusUnspecified(this ConversationInteractionReadout view) =>
        view.UnreconciledExternalOperations == 0 && !view.CanAuthorizeEffects;
    private static void RunAttemptScoped()
    {
        var before = _checks;
        var binding = new ConversationTurnBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var otherAttempt = binding with { AttemptId = Guid.NewGuid() };
        var browser = Guid.NewGuid(); var host = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 1);
        var capability = normalizer.CreateSession(binding.SessionId);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        foreach (var kind in new[] { TraceEventKind.Request, TraceEventKind.Completed })
            Check(normalizer.TryObserve(capability, new TraceObservation(TraceSurface.Synthetic,
                TraceAdapter.Fixture, TraceDirection.Local, kind)), "Trace fixture rejected");
        var raw = normalizer.Read(capability);
        var trace = raw with { Events = raw.Events.Select((e, i) => e with { WallTimeUtc = t.AddMilliseconds(i) }).ToArray() };
        var scopes = new[] { new TurnTraceScope(trace.Events[0].EventId, binding, 1),
            new TurnTraceScope(trace.Events[1].EventId, otherAttempt, 1) };
        var state = ConversationLifecycleProjection.Initial(binding);
        ConversationTurnObservation Observe(ConversationEvidenceOrigin origin, Guid producer, long sequence,
            ConversationSignal signal, DateTimeOffset? time = null)
        {
            var o = new ConversationTurnObservation(Guid.NewGuid(), binding, producer, sequence, origin, signal, time ?? t);
            var next = ConversationLifecycleProjection.Apply(state, o, new(binding, producer, origin, true));
            Check(next.Applied, "Fixture turn history rejected");
            state = next.State;
            return o;
        }
        AttemptScopedConversationReadout Project(TurnObservationScope[]? inputs = null, TracePage? page = null,
            ConversationTurnState? suppliedState = null) =>
            AttemptScopedConversationJoin.Project(suppliedState ?? state, page ?? trace,
                inputs ?? Array.Empty<TurnObservationScope>(), scopes, Array.Empty<OperationLifecycleState>(),
                TimeSpan.FromMilliseconds(20));
        Check(Project().BrowserReadiness == CurrentBrowserReadiness.NotObserved, "Missing browser state invented");
        var ready = Observe(ConversationEvidenceOrigin.Browser, browser, 1, ConversationSignal.UiComposerReady);
        var matching = new TurnObservationScope(ready, 1, trace.Events[0].EventId);
        var result = Project(new[] { matching });
        Check(result.BrowserReadiness == CurrentBrowserReadiness.LatestReadyObserved &&
            result.LatestBrowserObservationId == ready.EventId &&
            result.Turn.AwaitingInputEvidence == ConversationWaitEvidence.BrowserUiOnly &&
            result.Correlations.Single().Match == TurnTraceMatch.ExplicitScopedReferenceUnattested &&
            !result.NativeHostDeliveryVerified, "Same-attempt UI observation overclaimed");
        Check(Project(new[] { matching with { ExplicitTraceEventId = trace.Events[1].EventId } })
            .Correlations.Single().Match == TurnTraceMatch.ExplicitReferenceWrongAttempt,
            "Same-turn different-attempt trace accepted");
        Reject(() => Project(new[] { matching with { Observation = ready with { Binding = otherAttempt } } }));
        Reject(() => Project(new[] { matching, matching }));
        Check(Project().Correlations.Single().Match == TurnTraceMatch.ClockUncalibrated,
            "Missing per-event calibration assumed");
        var active = Observe(ConversationEvidenceOrigin.Browser, browser, 2, ConversationSignal.UiActivityVisible);
        result = Project(new[] { matching });
        Check(result.BrowserReadiness == CurrentBrowserReadiness.ReadyNotEstablished &&
            result.LatestBrowserObservationId == active.EventId && result.Correlations.Count == 2,
            "Historical composer-ready event overrode later activity");
        Reject(() => Project(suppliedState: state with { UiPhase = ConversationUiPhase.ComposerReady }));
        // Host generation, delivery and awaiting are still independent of UI.
        Observe(ConversationEvidenceOrigin.Host, host, 1, ConversationSignal.HostInputAccepted);
        Observe(ConversationEvidenceOrigin.Host, host, 2, ConversationSignal.HostProcessingStarted);
        Observe(ConversationEvidenceOrigin.Host, host, 3, ConversationSignal.HostGenerationCompleted);
        Observe(ConversationEvidenceOrigin.Host, host, 4, ConversationSignal.HostReplyDelivered);
        Observe(ConversationEvidenceOrigin.Host, host, 5, ConversationSignal.HostAwaitingInput);
        result = Project();
        Check(result.Turn.AwaitingInputEvidence == ConversationWaitEvidence.HostAdmissionAsserted &&
            result.BrowserReadiness == CurrentBrowserReadiness.ReadyNotEstablished,
            "Host waiting fabricated browser readiness");
        Check(Project(page: trace with { CaptureGap = true }).TraceCaptureGap,
            "Transport gap concealed");
        var beforeGap = state;
        Observe(ConversationEvidenceOrigin.Browser, browser, 4, ConversationSignal.UiComposerReady);
        Check(Project().BrowserReadiness == CurrentBrowserReadiness.Indeterminate,
            "Missing producer sequence gave definite ready");
        state = beforeGap;
        Observe(ConversationEvidenceOrigin.Browser, Guid.NewGuid(), 1, ConversationSignal.UiComposerReady);
        Check(Project().BrowserReadiness == CurrentBrowserReadiness.Indeterminate,
            "Competing browser producers collapsed into one current phase");
        state = beforeGap;
        Observe(ConversationEvidenceOrigin.Browser, browser, 3, ConversationSignal.UiComposerReady, t.AddSeconds(-1));
        Check(Project().BrowserReadiness == CurrentBrowserReadiness.Indeterminate,
            "Clock regression gave definite ready");
        Check(!Project().CanAuthorizeEffects && Project().OperationScope == "SESSION_ONLY_NOT_TURN_CAUSAL" &&
            Project().ToJson().GetProperty("schema").GetString() == "suprachat-conversation-interaction-join/v2",
            "Machine-facing projection lost boundary");
        Console.WriteLine($"SupraChat R2b attempt-scoped conversation join PASS ({_checks-before} checks; synthetic only)");
    }

}
