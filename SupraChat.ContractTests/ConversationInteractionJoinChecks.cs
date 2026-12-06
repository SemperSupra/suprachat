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
    }

    private static bool ExternalTaskStatusUnspecified(this ConversationInteractionReadout view) =>
        view.UnreconciledExternalOperations == 0 && !view.CanAuthorizeEffects;
}
