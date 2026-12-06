using SupraChat.Core;

// End-to-end synthetic cross-projection oracle joining R2b, R7, and R9 types
// on one shared session/operation without inventing a parallel ledger.
internal static class ConvergenceCrossProjectionChecks
{
    private static int _checks;

    private static void Check(bool success, string reason)
    {
        _checks++;
        if (!success) throw new InvalidOperationException(reason);
    }

    private static void Reject(Action action, string reason)
    {
        _checks++;
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(reason);
    }

    private static string Digest(char c) => new string(c, 64);

    public static void Run()
    {
        var now = DateTimeOffset.UtcNow;
        var sessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var executorId = Guid.NewGuid();
        var validatorId = Guid.NewGuid();
        var turnId = Guid.NewGuid();

        var opBinding = new OperationBinding(sessionId, taskId, Guid.NewGuid(),
            attemptId, Guid.NewGuid(), 1, executorId);
        var turnBinding = new ConversationTurnBinding(sessionId, turnId, Guid.NewGuid());

        // 1. Build an independently accepted synthetic operation via OperationLifecycle.
        var op = OperationLifecycle.Initial(opBinding);
        var start = OperationLifecycle.Apply(op, new(opBinding, 1, OperationEventKind.Started, now), opBinding);
        Check(start.Applied, "Cross-projection operation did not start");
        op = start.State;

        var resultSha = Digest('f');
        var completed = OperationLifecycle.Apply(op,
            new(opBinding, 2, OperationEventKind.Completed, now.AddMilliseconds(5), resultSha), opBinding);
        Check(completed.Applied, "Cross-projection result was not recorded");
        op = completed.State;

        var evidenceSha = Digest('e');
        var validated = OperationLifecycle.ValidateResult(op,
            new OperationValidationObservation(opBinding, 3, now.AddMilliseconds(10),
                validatorId, resultSha, evidenceSha, true),
            new OperationValidationAdmission(opBinding, executorId, validatorId, resultSha, true));
        Check(validated.Applied && validated.State.Acceptance == OperationAcceptance.Accepted,
            "Cross-projection result was not accepted");
        op = validated.State;

        // 2. Join R2b (AttemptScopedConversationJoin), R7 (MissionUnderstandingProjection),
        //    and R9 (RuntimeCapacityProjection) on the same OperationBinding.
        var turnState = ConversationLifecycleProjection.Initial(turnBinding);
        var browserId = Guid.NewGuid();
        var browserObs = new ConversationTurnObservation(Guid.NewGuid(), turnBinding,
            browserId, 1, ConversationEvidenceOrigin.Browser, ConversationSignal.UiComposerReady, now);
        var turnApplied = ConversationLifecycleProjection.Apply(turnState, browserObs,
            new ConversationSourceAdmission(turnBinding, browserId, ConversationEvidenceOrigin.Browser, true));
        Check(turnApplied.Applied, "Cross-projection turn observation rejected");
        turnState = turnApplied.State;

        using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 1);
        var capability = normalizer.CreateSession(sessionId);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        Check(normalizer.TryObserve(capability,
            new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
                TraceDirection.Local, TraceEventKind.Request)),
            "Synthetic trace observation failed");
        var trace = normalizer.Read(capability);

        var r2b = AttemptScopedConversationJoin.Project(turnState, trace,
            Array.Empty<TurnObservationScope>(), Array.Empty<TurnTraceScope>(),
            new[] { op }, TimeSpan.FromSeconds(10));
        Check(r2b.OperationScope == "SESSION_ONLY_NOT_TURN_CAUSAL" && !r2b.CanAuthorizeEffects,
            "R2b readout widened beyond session-only scope");

        var terms = new MissionIntentTerms(Digest('a'), Digest('b'), Digest('c'), Digest('d'), 1);
        var intent = new MissionIntentSnapshot(opBinding, 2, terms);
        var checkback = new[]
        {
            new MissionCheckbackEvent(Guid.NewGuid(), opBinding, 2, executorId, 1, now,
                MissionCheckbackKind.Received, null, null),
            new MissionCheckbackEvent(Guid.NewGuid(), opBinding, 2, executorId, 2, now.AddMilliseconds(1),
                MissionCheckbackKind.InterpretationReported, terms, Digest('f')),
            new MissionCheckbackEvent(Guid.NewGuid(), opBinding, 2, executorId, 3, now.AddMilliseconds(2),
                MissionCheckbackKind.ResponsibilityAccepted, null, null)
        };
        var effectLink = new MissionEffectLink(opBinding, 2, terms, resultSha);
        var r7 = MissionUnderstandingProjection.Project(intent, checkback, op, effectLink);
        Check(r7.Understanding == MissionUnderstandingState.ResponsibilityAccepted &&
              r7.Effect == MissionEffectEvidence.ValidatorAcceptedForSuppliedLink &&
              !r7.CanAuthorizeEffects && !r7.CanAttestActualEffect,
            "R7 cross-projection failed to bind accepted operation");

        var runtimeScope = new RuntimeObservationScope(opBinding, Guid.NewGuid(), Guid.NewGuid(), 1,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        RuntimeObservationStamp Stamp(Guid src, bool gap = false, DateTimeOffset? ts = null) =>
            new(runtimeScope, src, 1, ts ?? now, gap);
        var harness = new HarnessTokenSample(Stamp(runtimeScope.HarnessSource), Digest('c'), 4096, 1024, 512, 256);
        var transportClosed = new RuntimeTransportSample(Stamp(runtimeScope.TransportSource), RuntimeTransportStatus.Closed);
        var backendBusy = new RuntimeBackendSample(Stamp(runtimeScope.BackendSource), 0, 4, RuntimeBackendStatus.Busy);
        var r9 = RuntimeCapacityProjection.Project(runtimeScope, op, now.AddSeconds(1),
            TimeSpan.FromSeconds(10), harness, transportClosed, backendBusy);
        Check(r9.ContextPressure == RuntimePressure.HeadroomObserved &&
              !r9.CanReleaseBackendCredit && !r9.CanAuthorizeReincarnation && !r9.CanAuthorizeEffects,
            "R9 inferred credit release or effect authorization from client-closed/backend-busy");

        // 3. Negative controls across all three projections:
        // (a) Same-session wrong attempt rejected.
        var wrongAttemptBinding = opBinding with { AttemptId = Guid.NewGuid() };
        var wrongScope = runtimeScope with { Binding = wrongAttemptBinding };
        Reject(() => RuntimeCapacityProjection.Project(wrongScope, op, now.AddSeconds(1),
            TimeSpan.FromSeconds(10), harness), "Same-session wrong attempt accepted by R9");
        Reject(() => MissionUnderstandingProjection.Project(intent with { Binding = wrongAttemptBinding },
            checkback, op, effectLink), "Same-session wrong attempt accepted by R7");

        // (b) Stale intent revision rejected / not promoted.
        var staleLink = effectLink with { IntentRevision = 1 };
        var staleR7 = MissionUnderstandingProjection.Project(intent, checkback, op, staleLink);
        Check(staleR7.Effect != MissionEffectEvidence.ValidatorAcceptedForSuppliedLink,
            "Stale intent revision promoted to ValidatorAcceptedForSuppliedLink");

        // (c) Stale actor incarnation / engine epoch rejected.
        var staleIncarnationStamp = new RuntimeObservationStamp(
            runtimeScope with { ActorIncarnation = Guid.NewGuid() }, runtimeScope.HarnessSource, 1, now, false);
        Reject(() => RuntimeCapacityProjection.Project(runtimeScope, op, now.AddSeconds(1),
            TimeSpan.FromSeconds(10), harness with { Stamp = staleIncarnationStamp }),
            "Stale actor incarnation accepted by R9");
        Reject(() => RuntimeCapacityProjection.Project(runtimeScope with { BackendEpoch = 0 }, op,
            now.AddSeconds(1), TimeSpan.FromSeconds(10), harness),
            "Non-positive backend epoch accepted by R9");

        // (d) Missing clock / gapped producer never fabricates headroom.
        var gappedHarness = harness with { Stamp = Stamp(runtimeScope.HarnessSource, gap: true) };
        var gappedR9 = RuntimeCapacityProjection.Project(runtimeScope, op, now.AddSeconds(1),
            TimeSpan.FromSeconds(10), gappedHarness, transportClosed, backendBusy);
        Check(gappedR9.ContextPressure == RuntimePressure.Unknown,
            "Gapped producer sample fabricated headroom");
        Reject(() => RuntimeCapacityProjection.Project(runtimeScope, op, now.AddSeconds(1),
            TimeSpan.FromSeconds(10), harness with { Stamp = Stamp(runtimeScope.HarnessSource, ts: now.AddSeconds(5)) }),
            "Future-clock sample accepted by R9");

        // (e) Wrong verifier (executor self-validation) refused.
        var selfValidate = OperationLifecycle.ValidateResult(completed.State,
            new OperationValidationObservation(opBinding, 3, now.AddMilliseconds(10),
                executorId, resultSha, evidenceSha, true),
            new OperationValidationAdmission(opBinding, executorId, executorId, resultSha, true));
        Check(!selfValidate.Applied && selfValidate.State.Acceptance == OperationAcceptance.NotEvaluated,
            "Executor self-validation accepted");

        Console.WriteLine($"SupraChat R2b/R7/R9 cross-projection oracle PASS ({_checks} checks; synthetic only)");
    }
}
