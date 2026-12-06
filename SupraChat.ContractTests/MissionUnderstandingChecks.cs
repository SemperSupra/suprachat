using SupraChat.Core;

internal static class MissionUnderstandingChecks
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
        throw new InvalidOperationException("Invalid checkback input accepted");
    }
    private static string Digest(char c) => new string(c, 64);

    public static void Run()
    {
        var binding = new OperationBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), 7, Guid.NewGuid());
        var terms = new MissionIntentTerms(Digest('a'), Digest('b'), Digest('c'), Digest('d'), 1);
        var intent = new MissionIntentSnapshot(binding, 1, terms);
        var corrected = intent with { Revision = 2, Terms = terms with { ScopeSha256 = Digest('e') } };
        var now = DateTimeOffset.UtcNow;
        MissionCheckbackEvent Event(long seq, MissionCheckbackKind kind, MissionIntentTerms? readback = null,
            long revision = 1, string? assumptions = null) =>
            new(Guid.NewGuid(), binding, revision, binding.ExecutorActorId, seq,
                now.AddMilliseconds(seq), kind, readback, assumptions);
        var receive = Event(1, MissionCheckbackKind.Received);
        var interpret = Event(2, MissionCheckbackKind.InterpretationReported, terms, assumptions: Digest('f'));
        var accept = Event(3, MissionCheckbackKind.ResponsibilityAccepted);
        var accepted = new[] { receive, interpret, accept };
        MissionUnderstandingReadout Read(params MissionCheckbackEvent[] e) =>
            MissionUnderstandingProjection.Project(intent, e);

        Check(Read().Understanding == MissionUnderstandingState.Unknown, "Unknown fabricated");
        Check(Read(receive).Understanding == MissionUnderstandingState.ReceiptOnly,
            "Receipt promoted into interpretation");
        var matching = Read(receive, interpret);
        Check(matching.Understanding == MissionUnderstandingState.MatchingReadback &&
            matching.AssumptionsSha256 == Digest('f') && !matching.CanProveMentalUnderstanding,
            "Matching structured readback misrepresented");
        var disputed = interpret with { Readback = terms with { Priority = 3 } };
        Check(Read(receive, disputed).Understanding == MissionUnderstandingState.DisputedReadback,
            "Material discrepancy suppressed");
        Reject(() => Read(receive, disputed, accept));
        Reject(() => Read(receive, accept));
        var acceptedView = Read(accepted);
        Check(acceptedView.Understanding == MissionUnderstandingState.ResponsibilityAccepted &&
            acceptedView.Effect == MissionEffectEvidence.Unknown &&
            !acceptedView.CanAuthorizeEffects && !acceptedView.DleReconciled, "Acceptance became execution");
        var replay = Read(receive, interpret, accept, receive);
        Check(replay.ExactReplays == 1 && replay.CurrentEvents == 3 &&
            replay.Understanding == MissionUnderstandingState.ResponsibilityAccepted, "Exact replay changed state");
        Reject(() => Read(receive, receive with { ObservedAtUtc = now.AddSeconds(1) }));
        Check(Read(receive, disputed, Event(3, MissionCheckbackKind.Declined)).Understanding ==
            MissionUnderstandingState.Declined, "Dispute/decline hidden");

        var old = MissionUnderstandingProjection.Project(corrected, accepted);
        Check(old.Understanding == MissionUnderstandingState.StaleOnly && old.StaleEvents == 3 &&
            old.CurrentEvents == 0 && old.AssumptionsSha256 is null, "Old intent acceptance survived correction");
        var newReceive = Event(1, MissionCheckbackKind.Received, revision: 2);
        var oldTerms = Event(2, MissionCheckbackKind.InterpretationReported, terms, revision: 2);
        var newTerms = Event(2, MissionCheckbackKind.InterpretationReported, corrected.Terms, revision: 2);
        var newAccept = Event(3, MissionCheckbackKind.ResponsibilityAccepted, revision: 2);
        Check(MissionUnderstandingProjection.Project(corrected,
            accepted.Append(newReceive).Append(oldTerms).ToArray()).Understanding ==
            MissionUnderstandingState.DisputedReadback, "Stale terms echoed under new revision");
        var current = MissionUnderstandingProjection.Project(corrected,
            accepted.Concat(new[] { newReceive, newTerms, newAccept }).ToArray());
        Check(current.Understanding == MissionUnderstandingState.ResponsibilityAccepted &&
            current.CurrentEvents == 3 && current.StaleEvents == 3, "Correction did not require a new checkback");

        var state = OperationLifecycle.Initial(binding);
        OperationLifecycleState Advance(OperationEventKind kind, string? evidence = null)
        {
            var next = OperationLifecycle.Apply(state,
                new OperationObservation(binding, state.Sequence + 1, kind, now.AddSeconds(10), evidence), binding);
            Check(next.Applied, "Operation fixture refused " + next.Status);
            return state = next.State;
        }
        var result = Digest('9');
        var link = new MissionEffectLink(binding, 1, terms, null);
        Advance(OperationEventKind.Started);
        Check(MissionUnderstandingProjection.Project(intent, accepted, state, link).Effect ==
            MissionEffectEvidence.OperationObserved, "Running operation became completed");
        Check(MissionUnderstandingProjection.Project(intent, new[] { receive }, state, link)
            .OperationWithoutCurrentAcceptance, "Unacknowledged execution discrepancy hidden");
        Advance(OperationEventKind.Completed, result);
        var completed = state;
        var completedLink = link with { ResultSha256 = result };
        Check(MissionUnderstandingProjection.Project(intent, accepted, completed, completedLink).Effect ==
            MissionEffectEvidence.ResultUnvalidated, "Result promoted without independent validator");
        var validator = Guid.NewGuid();
        var validation = OperationLifecycle.ValidateResult(completed,
            new OperationValidationObservation(binding, completed.Sequence + 1, now.AddSeconds(11),
                validator, result, Digest('8'), true),
            new OperationValidationAdmission(binding, binding.ExecutorActorId, validator, result, true));
        Check(validation.Applied, "Independent result fixture refused");
        var validated = validation.State;
        var view = MissionUnderstandingProjection.Project(intent, accepted, validated, completedLink);
        Check(view.Effect == MissionEffectEvidence.ValidatorAcceptedForSuppliedLink &&
            !view.CanAttestActualEffect && !view.CanAuthorizeEffects && !view.DleReconciled,
            "Structurally validated fixture fabricated authentic execution");
        Check(MissionUnderstandingProjection.Project(intent, accepted, validated).Effect ==
            MissionEffectEvidence.UnboundOrStale, "Missing intent-effect link accepted");
        Check(MissionUnderstandingProjection.Project(corrected, accepted, validated, completedLink).Effect ==
            MissionEffectEvidence.UnboundOrStale, "Old result promoted under corrected intent");
        Check(MissionUnderstandingProjection.Project(intent, accepted, validated,
            completedLink with { ResultSha256 = Digest('7') }).Effect == MissionEffectEvidence.UnboundOrStale,
            "Wrong result identity accepted");
        var rejected = OperationLifecycle.ValidateResult(completed,
            new OperationValidationObservation(binding, completed.Sequence + 1, now.AddSeconds(11),
                validator, result, Digest('8'), false),
            new OperationValidationAdmission(binding, binding.ExecutorActorId, validator, result, true));
        Check(rejected.Applied && MissionUnderstandingProjection.Project(intent, accepted,
            rejected.State, completedLink).Effect == MissionEffectEvidence.ValidatorRejectedForSuppliedLink,
            "Validator rejection concealed");

        Reject(() => Read(receive with { ProducerActorId = Guid.NewGuid() }));
        Reject(() => Read(receive with { Binding = binding with { AttemptId = Guid.NewGuid() } }));
        Reject(() => Read(receive with { Binding = binding with { ControlEpoch = 8 } }));
        Reject(() => Read(receive with { IntentRevision = 2 }));
        Reject(() => Read(receive, interpret with { Sequence = 4 }));
        Reject(() => Read(receive, interpret with { ObservedAtUtc = now.AddSeconds(-1) }));
        Reject(() => Read(receive, interpret with { AssumptionsSha256 = "raw fixture text" }));
        Reject(() => Read(receive with { Readback = terms }));
        Reject(() => MissionUnderstandingProjection.Project(intent with { Revision = 0 }, accepted));
        Reject(() => MissionUnderstandingProjection.Project(intent with {
            Terms = terms with { Priority = 5 } }, accepted));
        Reject(() => MissionUnderstandingProjection.Project(intent, Enumerable.Repeat(receive, 65).ToArray()));
        Reject(() => MissionUnderstandingProjection.Project(intent, accepted, null, completedLink));
        Reject(() => MissionUnderstandingProjection.Project(intent, accepted,
            OperationLifecycle.Initial(binding with { ExecutorActorId = Guid.NewGuid() }), link));
        var json = view.ToJson();
        Check(json.GetProperty("schema").GetString() == "suprachat-mission-understanding/v1" &&
            !json.GetProperty("can_prove_mental_understanding").GetBoolean() &&
            !json.GetProperty("can_attest_actual_effect").GetBoolean(), "Machine projection overstated evidence");
        Console.WriteLine($"SupraChat mission understanding checks PASS ({_checks} checks; synthetic only)");
    }
}
