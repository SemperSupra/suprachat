using System.Security.Cryptography;
using System.Text;
using SupraChat.Core;

// Reference composition ONLY: the existing ledger is the actual synthetic
// metadata effect owner. No new ledger, provider effect, or authenticated grant.
// The test maps an intent revision to an exact ledger version; production
// integration needs an owner-accepted, durable intent-to-version mapping.
internal static partial class MissionEffectFenceChecks
{
    private static int _checks;
    private static void Check(bool success, string reason)
    {
        _checks++;
        if (!success) throw new InvalidOperationException(reason);
    }
    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private sealed record Packet(MissionIntentSnapshot Intent, string FinalValue,
        MissionCheckbackEvent[] Checkback, string ActionKey);
    private static Packet Prepare(string session, long version, Guid actor, string finalValue)
    {
        var binding = new OperationBinding(Guid.ParseExact(session, "N"), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), version, actor);
        var terms = new MissionIntentTerms(Digest(finalValue), Digest("set-title"),
            Digest("exact final metadata"), Digest("synthetic only"), 1);
        var intent = new MissionIntentSnapshot(binding, version + 1, terms);
        var now = DateTimeOffset.UtcNow;
        MissionCheckbackEvent Event(int seq, MissionCheckbackKind kind, MissionIntentTerms? readback = null) =>
            new(Guid.NewGuid(), binding, intent.Revision, actor, seq, now.AddMilliseconds(seq), kind, readback);
        return new(intent, finalValue, new[] { Event(1, MissionCheckbackKind.Received),
            Event(2, MissionCheckbackKind.InterpretationReported, terms),
            Event(3, MissionCheckbackKind.ResponsibilityAccepted) }, "effect-" + Guid.NewGuid().ToString("N"));
    }

    // Intentionally do not perform an external side effect after a detached
    // "allowed" flag. The final effect is a single ledger CAS under its own
    // grant/revocation lock. A stale snapshot can never authorize a new write.
    private static SessionLedgerResult? Apply(SharedSessionLedger ledger, Packet packet,
        SessionLedgerAdmission nativeGrant, string effectiveValue)
    {
        var intent = packet.Intent;
        var binding = intent.Binding;
        if (!nativeGrant.Allowed || nativeGrant.ActorId != binding.ExecutorActorId.ToString("N") ||
            nativeGrant.SessionId != binding.SessionId.ToString("N") ||
            intent.Revision != binding.ControlEpoch + 1 ||
            intent.Terms.ObjectiveSha256 != Digest(effectiveValue) ||
            intent.Terms.ScopeSha256 != Digest("set-title") ||
            intent.Terms.CriteriaSha256 != Digest("exact final metadata") ||
            intent.Terms.ConstraintsSha256 != Digest("synthetic only"))
            return null;
        var readout = MissionUnderstandingProjection.Project(intent, packet.Checkback);
        if (readout.Understanding != MissionUnderstandingState.ResponsibilityAccepted)
            return null;
        return ledger.ExecuteAdmitted(new("set-title", nativeGrant.SessionId!, packet.ActionKey,
            binding.ControlEpoch, effectiveValue), () => nativeGrant);
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        SessionLedgerCheckpoint? checkpoint = null;
        var ledger = new SharedSessionLedger(persist: c => checkpoint = c);
        var opened = ledger.Open("fixture-open-one", "human", "initial");
        var id = opened.Session!.Id;
        var actorA = Guid.NewGuid(); var actorB = Guid.NewGuid();
        SessionLedgerAdmission Grant(Guid actor, string session) =>
            new(true, actor.ToString("N"), "agent", session, Guid.NewGuid().ToString("N"));
        var grantA = Grant(actorA, id); var grantB = Grant(actorB, id);
        var owner = new SessionLedgerAdmission(true, Guid.NewGuid().ToString("N"), "human",
            id, Guid.NewGuid().ToString("N"), HumanBootstrapVerified: true);
        var a = Prepare(id, 0, actorA, "obsolete effect");
        Check(Apply(ledger, a with { Checkback = a.Checkback.Take(1).ToArray() },
            grantA, a.FinalValue) is null && ledger.Inspect(id)!.Version == 0,
            "Receipt-only actor changed effect owner");
        Check(Apply(ledger, a, grantA, "different final bytes") is null &&
            ledger.Inspect(id)!.Title == "initial", "Changed final bytes reached effect owner");
        Check(Apply(ledger, a, grantB, a.FinalValue) is null, "Wrong actor accepted");

        // Explicit owner correction occurs after the actor's accepted check-back,
        // before its write. Existing actual ledger CAS must fence the late write.
        var corrected = ledger.ExecuteAdmitted(new("set-title", id, "owner-correction-1", 0,
            "corrected intent"), () => owner);
        Check(corrected.Status == "APPLIED" && corrected.Session!.Version == 1, "Owner correction failed");
        var stale = Apply(ledger, a, grantA, a.FinalValue);
        Check(stale?.Status == "VERSION_CONFLICT" && ledger.Inspect(id)!.Title == "corrected intent",
            "Stale actor modified actual ledger");
        var b = Prepare(id, 1, actorB, "accepted corrected result");
        var success = Apply(ledger, b, grantB, b.FinalValue);
        Check(success?.Status == "APPLIED" && ledger.Inspect(id)!.Title == b.FinalValue &&
            ledger.Inspect(id)!.Version == 2, "Corrected work failed");
        // Simulate lost ACK by discarding result and sending same immutable key.
        var retry = Apply(ledger, b, grantB, b.FinalValue);
        Check(retry?.IsReplay == true && ledger.Inspect(id)!.Version == 2,
            "Lost ACK caused duplicate write");
        var rebuilt = new SharedSessionLedger(checkpoint, c => checkpoint = c);
        var afterRestart = Apply(rebuilt, b, grantB, b.FinalValue);
        Check(afterRestart?.IsReplay == true && rebuilt.Inspect(id)!.Version == 2,
            "Checkpoint restart replay caused duplicate write");
        var changed = Prepare(id, 2, actorB, "new effect") with { ActionKey = b.ActionKey };
        Check(Apply(rebuilt, changed, grantB, changed.FinalValue)?.Status == "IDEMPOTENCY_KEY_PAYLOAD_CONFLICT",
            "Same key changed effect accepted");
        Check(rebuilt.Inspect(id)!.Title == b.FinalValue, "Conflict mutated state");

        // Two actors race on one expected version. Neither actor supplies
        // authority merely by claiming that its interpretation matches.
        var raceA = Prepare(id, 2, actorA, "race A");
        var raceB = Prepare(id, 2, actorB, "race B");
        var race = await Task.WhenAll(Task.Run(() => Apply(rebuilt, raceA, grantA, raceA.FinalValue)),
            Task.Run(() => Apply(rebuilt, raceB, grantB, raceB.FinalValue)));
        Check(race.Count(x => x?.Status == "APPLIED") == 1 &&
            race.Count(x => x?.Status == "VERSION_CONFLICT") == 1 &&
            rebuilt.Inspect(id)!.Version == 3, "Competing same-version writes both escaped");
        // Independently scoped sessions do not share an expected-version fence.
        var id2 = rebuilt.Open("fixture-open-two", "human", "second").Session!.Id;
        var grant2 = Grant(actorB, id2);
        var p1 = Prepare(id, 3, actorA, "independent first");
        var p2 = Prepare(id2, 0, actorB, "independent second");
        var independent = await Task.WhenAll(Task.Run(() => Apply(rebuilt, p1, grantA, p1.FinalValue)),
            Task.Run(() => Apply(rebuilt, p2, grant2, p2.FinalValue)));
        Check(independent.All(x => x?.Status == "APPLIED") &&
            rebuilt.Inspect(id)!.Version == 4 && rebuilt.Inspect(id2)!.Version == 1,
            "Disjoint work unnecessarily refused");
        var revoked = Prepare(id, 4, actorA, "revoked effect");
        rebuilt.RevokeOwnGrant(grantA.GrantId!, id, "agent");
        Check(Apply(rebuilt, revoked, grantA, revoked.FinalValue)?.Status == "GRANT_REVOKED" &&
            rebuilt.Inspect(id)!.Version == 4, "Revoked actor reached effect owner");

        // Reuse actual existing durable local cancellation effect. Preview and
        // confirmation have separate receipts, and a local signal never attests
        // that provider work or even asynchronous callbacks have stopped.
        using var controls = new LocalOwnedStreamControls(Guid.ParseExact(id, "N"));
        await using var oldStream = controls.Register(TraceSurface.Synthetic);
        await using var newStream = controls.Register(TraceSurface.Synthetic);
        var oldTarget = rebuilt.RegisterCancellationTarget(id, controls, oldStream);
        var newTarget = rebuilt.RegisterCancellationTarget(id, controls, newStream);
        CancellationAdmission Admit() => new(owner, true);
        var plan = rebuilt.PreviewCancellation(id, oldTarget, 4, 0, "cancel-old-plan", Admit);
        Check(plan.Status == "CONFIRMATION_REQUIRED" && !oldStream.Token.IsCancellationRequested,
            "Preview caused actual signal");
        Check(rebuilt.ExecuteAdmitted(new("set-title", id, "owner-correction-2", 4,
            "redirected"), () => owner).Status == "APPLIED", "Second owner correction failed");
        var refused = rebuilt.ConfirmCancellation(id, plan.Entry!.Plan.PlanId, oldTarget,
            4, 0, "cancel-old-plan", true, Admit);
        Check(refused.Status == "SESSION_VERSION_CONFLICT" && !oldStream.Token.IsCancellationRequested,
            "Stale cancel confirmation escaped");
        var fresh = rebuilt.PreviewCancellation(id, oldTarget, 5, 0, "cancel-fresh-plan", Admit);
        var receipt = rebuilt.ConfirmCancellation(id, fresh.Entry!.Plan.PlanId, oldTarget,
            5, 0, "cancel-fresh-plan", true, Admit);
        Check(receipt.Status == "VERIFIED_LOCAL_SIGNAL" && oldStream.Token.IsCancellationRequested &&
            !newStream.Token.IsCancellationRequested, "Wrong target or missing local signal");
        Check(!receipt.ProviderStopVerified && !receipt.CallbackCompletionVerified &&
            receipt.Entry!.Stages.Select(s => s.Stage).SequenceEqual(
                new[] { "REQUESTED", "APPLIED_LOCAL_SIGNAL", "VERIFIED_LOCAL_SIGNAL" }),
            "Local signal overclaimed remote stop");
        var replay = rebuilt.ConfirmCancellation(id, fresh.Entry.Plan.PlanId, oldTarget, 5, 0,
            "cancel-fresh-plan", true, Admit);
        Check(replay.IsReplay && oldStream.Revision == 1 && newStream.Revision == 0,
            "Cancel replay changed live target");
        Console.WriteLine($"SupraChat mission effect fence checks PASS ({_checks} checks; actual synthetic ledger/local signal; no provider effect)");
    }
}
