using SupraChat.Core;

// Positive and adversarial synthetic conversation/DOM/host timelines.
// No ChatGPT page, native host callback, provider request or identity grant.
internal static class ConversationLifecycleChecks
{
    private static int _checks;
    private static void Check(bool ok, string description)
    {
        _checks++;
        if (!ok) throw new InvalidOperationException(description);
    }
    private static void Refused(ConversationTurnTransition t, string code)
    {
        _checks++;
        if (t.Applied || t.Replay || t.Status != code)
            throw new InvalidOperationException("Expected " + code + " got " + t.Status);
    }

    public static void Run()
    {
        var binding = new ConversationTurnBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var browser = Guid.NewGuid();
        var host = Guid.NewGuid();
        var assistant = Guid.NewGuid();
        var utc = DateTimeOffset.UtcNow;
        var state = ConversationLifecycleProjection.Initial(binding);
        ConversationTurnObservation Event(
            ConversationEvidenceOrigin origin, ConversationSignal signal, Guid producer, long sequence,
            DateTimeOffset? at = null) =>
            new(Guid.NewGuid(), binding, producer, sequence, origin, signal, at ?? utc);
        ConversationTurnTransition Try(ConversationTurnState target, ConversationTurnObservation e,
            ConversationEvidenceOrigin? admittedOrigin = null, Guid? admittedProducer = null, bool allowed = true) =>
            ConversationLifecycleProjection.Apply(target, e, new ConversationSourceAdmission(
                binding, admittedProducer ?? e.ProducerId, admittedOrigin ?? e.Origin, allowed));
        void Accept(ConversationTurnObservation e)
        {
            var t = Try(state, e);
            Check(t.Applied && t.Status == "OBSERVATION_RECORDED" && !t.Replay, "Expected applied " + e.Signal);
            state = t.State;
        }

        Check(state.HostPhase == ConversationHostPhase.Unknown &&
            state.UiPhase == ConversationUiPhase.Unknown, "Initial states must be UNKNOWN");

        var uiSubmit = Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiInputSubmitted, browser, 1);
        Accept(uiSubmit);
        Refused(Try(state, Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostAwaitingInput, host, 1)),
            "INVALID_HOST_TRANSITION");
        var uiReady = Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiComposerReady, browser, 2);
        Accept(uiReady);
        Check(ConversationLifecycleProjection.Read(state).AwaitingInputEvidence ==
            ConversationWaitEvidence.BrowserUiOnly, "Composer ready was promoted to host waiting");
        Accept(Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiOutputQuiet, browser, 3));
        Check(ConversationLifecycleProjection.Read(state).AwaitingInputEvidence ==
            ConversationWaitEvidence.Unknown, "DOM quiet fabricated turn completion");
        Accept(Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiAssistantFirstVisible, browser, 4));
        Check(state.HostPhase == ConversationHostPhase.Unknown &&
              state.BrowserFirstOutputSeen, "Browser first-visible fabricated backend start");

        var badHost = Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostInputAccepted, host, 1);
        Refused(Try(state, badHost, ConversationEvidenceOrigin.Browser), "SOURCE_OR_TURN_ADMISSION_MISMATCH");
        Refused(Try(state, badHost, null, browser), "SOURCE_OR_TURN_ADMISSION_MISMATCH");
        Refused(Try(state, badHost, null, null, false), "SOURCE_OR_TURN_ADMISSION_MISMATCH");
        Refused(Try(state, badHost with { Binding = binding with { AttemptId = Guid.NewGuid() } }),
            "SOURCE_OR_TURN_ADMISSION_MISMATCH");
        Refused(Try(state, badHost with { EventId = Guid.Empty }), "INVALID_OBSERVATION");
        Refused(Try(state, badHost with { ProducerSequence = 0 }), "INVALID_OBSERVATION");
        Refused(Try(state, badHost with { Signal = (ConversationSignal)999 }), "INVALID_OBSERVATION");
        Refused(Try(state, badHost with { ObservedAtUtc = utc.ToOffset(TimeSpan.FromHours(1)) }),
            "INVALID_OBSERVATION");
        Refused(Try(state, Event(ConversationEvidenceOrigin.Assistant,
            ConversationSignal.HostInputAccepted, assistant, 1)), "INVALID_OBSERVATION");

        Accept(badHost);
        Accept(Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostProcessingStarted, host, 2));
        Check(state.HostPhase == ConversationHostPhase.Processing &&
              state.UiPhase == ConversationUiPhase.AssistantOutputVisible,
              "Host and UI tracks were conflated");

        Accept(Event(ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantObserveDiscover,
            assistant, 1));
        Refused(Try(state, Event(ConversationEvidenceOrigin.Assistant,
            ConversationSignal.AssistantApply, assistant, 2)), "INVALID_DECLARED_STAGE_TRANSITION");
        Accept(Event(ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantPlan, assistant, 2));
        Accept(Event(ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantApply, assistant, 3));
        Accept(Event(ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantVerify, assistant, 4));
        Check(state.AssistantDeclaredStage == ConversationDeclaredStage.Verify,
            "ODPAV declared stage lost");
        Accept(Event(ConversationEvidenceOrigin.Assistant, ConversationSignal.AssistantReplyPrepared,
            assistant, 5));
        Check(state.ReplyPrepared && state.HostPhase == ConversationHostPhase.Processing,
            "Prepared response claimed delivery");

        Accept(Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostGenerationCompleted, host, 3));
        Accept(Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostReplyDelivered, host, 4));
        Check(ConversationLifecycleProjection.Read(state).AwaitingInputEvidence ==
            ConversationWaitEvidence.Unknown, "Host delivery alone claimed awaiting user");
        Accept(Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostAwaitingInput, host, 5));
        Check(ConversationLifecycleProjection.Read(state).AwaitingInputEvidence ==
            ConversationWaitEvidence.HostAdmissionAsserted, "Host waiting event ignored");
        Check(ConversationLifecycleProjection.Read(state).ExternalTaskState ==
            "NOT_OBSERVED_BY_CONVERSATION_REDUCER", "Chat turn completion closed external workers");
        Check(!ConversationLifecycleProjection.Read(state).CanAttestNativeHostHooks &&
              !ConversationLifecycleProjection.Read(state).CanAuthorizeEffects &&
              !ConversationLifecycleProjection.Read(state).CanInferHiddenReasoning,
            "Pure reducer falsely attested host/authority/reasoning");
        var replay = Try(state, badHost);
        Check(replay.Replay && !replay.Applied && replay.Status == "EXACT_OBSERVATION_REPLAY",
            "Previously recorded event not idempotent");
        Refused(Try(state, badHost with { Signal = ConversationSignal.HostFailed }), "EVENT_ID_COLLISION");
        Refused(Try(state, Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostFailed, host, 6)),
            "INVALID_HOST_TRANSITION");
        Refused(Try(state, Event(ConversationEvidenceOrigin.Host, ConversationSignal.HostReplyDelivered, host, 5)),
            "SOURCE_SEQUENCE_STALE");
        var laterUi = Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiActivityVisible, browser, 6);
        Accept(laterUi);
        Check(state.CaptureGap && state.HostPhase == ConversationHostPhase.AwaitingInput,
            "Skipped browser sequence was dropped or host track overwritten");
        Accept(Event(ConversationEvidenceOrigin.Browser, ConversationSignal.UiErrorVisible,
            browser, 7, utc.AddSeconds(-1)));
        Check(state.ClockAmbiguous && state.UiPhase == ConversationUiPhase.ErrorVisible &&
              state.HostPhase == ConversationHostPhase.AwaitingInput,
            "Clock regression or UI/host independence lost");
        Refused(Try(state, Event(ConversationEvidenceOrigin.Browser,
            ConversationSignal.UiComposerReady, browser, 6)), "SOURCE_SEQUENCE_STALE");

        // A separate attempt: UI readiness cannot conceal a host failure.
        var otherBinding = binding with { TurnId = Guid.NewGuid(), AttemptId = Guid.NewGuid() };
        var other = ConversationLifecycleProjection.Initial(otherBinding);
        ConversationTurnObservation Other(ConversationEvidenceOrigin origin, ConversationSignal signal,
            Guid producer, long seq) =>
            new(Guid.NewGuid(), otherBinding, producer, seq, origin, signal, utc);
        ConversationTurnTransition OtherApply(ConversationTurnObservation evt) =>
            ConversationLifecycleProjection.Apply(other, evt,
                new ConversationSourceAdmission(otherBinding, evt.ProducerId, evt.Origin, true));
        void Take(ConversationTurnObservation evt)
        {
            var t = OtherApply(evt);
            Check(t.Applied, "Secondary turn refused " + evt.Signal);
            other = t.State;
        }
        Take(Other(ConversationEvidenceOrigin.Browser, ConversationSignal.UiComposerReady, browser, 1));
        Take(Other(ConversationEvidenceOrigin.Host, ConversationSignal.HostInputAccepted, host, 1));
        Take(Other(ConversationEvidenceOrigin.Host, ConversationSignal.HostProcessingStarted, host, 2));
        Take(Other(ConversationEvidenceOrigin.Host, ConversationSignal.HostFailed, host, 3));
        Check(ConversationLifecycleProjection.Read(other).AwaitingInputEvidence ==
            ConversationWaitEvidence.Unknown, "Failure misclassified as awaiting input");
        Refused(OtherApply(Other(ConversationEvidenceOrigin.Host,
            ConversationSignal.HostReplyDelivered, host, 4)), "INVALID_HOST_TRANSITION");
        Refused(Try(state, Other(ConversationEvidenceOrigin.Host,
            ConversationSignal.HostFailed, host, 6)), "SOURCE_OR_TURN_ADMISSION_MISMATCH");

        var third = ConversationLifecycleProjection.Initial(binding with { TurnId = Guid.NewGuid() });
        Check(third.HostPhase == ConversationHostPhase.Unknown, "Fresh turn inherited prior host state");
        Check(ConversationLifecycleProjection.Read(state).Schema == "suprachat-conversation-observation/v1" &&
              ConversationLifecycleProjection.Read(state).Completeness == "UNKNOWN" &&
              ConversationLifecycleProjection.Read(state).Provenance == "EXTERNAL_SOURCE_ADMISSION_REQUIRED",
            "Synthetic source was treated as authenticated host observation");
        Console.WriteLine($"SupraChat conversation lifecycle checks PASS ({_checks} checks; synthetic only)");
    }
}
