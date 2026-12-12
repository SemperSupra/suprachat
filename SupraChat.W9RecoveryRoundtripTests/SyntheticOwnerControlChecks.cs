using System.Security.Cryptography;
using System.Text.Json;
using SupraChat.Automation;
using SupraChat.Core;

internal static class SyntheticOwnerControlChecks
{
    private static readonly Guid CrashPauseId = Guid.Parse("47a4043f-7daf-432c-865e-85cc7ce0787c");

    internal static void Verify(string root, Func<string, string, string, int> spawn,
        Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        VerifyHostAdmission(Path.Combine(root, "verified-synthetic-owner.sqlite"), readRow);
        VerifyStopReserve(Path.Combine(root, "synthetic-owner-stop-reserve.sqlite"), readRow);
        VerifyTargetLifecycle(Path.Combine(root, "synthetic-owner-target.sqlite"), readRow);
        VerifyWebUiRecovery(Path.Combine(root, "synthetic-webui-recovery.sqlite"), readRow);
        var path = Path.Combine(root, "synthetic-owner.sqlite");
        var (binding, start) = Seed(path, readRow);
        var owner = Actor(binding, binding.Owner, "human");
        var worker = Actor(binding, binding.Worker, "agent");
        var witness = Actor(binding, binding.Witness, "automation");
        var attempt = start.AttemptId;
        var differentSession = Guid.NewGuid().ToString("N");
        var pause = Request(binding, 0, SyntheticOwnerOperationKind.Pause, attempt);
        var earlyResume = Request(binding, 1, SyntheticOwnerOperationKind.Resume, attempt);
        var source = new SyntheticWorkerSource(binding.SessionId, attempt);
        SyntheticOwnerReceipt paused;
        SyntheticOwnerReceipt denied;

        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            Check(Execute(ledger, start with { SessionId = differentSession },
                worker with { SessionId = differentSession }).Status == "SYNTHETIC_ADMISSION_REFUSED", "wrong session refused");
            Check(Execute(ledger, start with { OperationId = Guid.NewGuid() }, worker).Status ==
                "SYNTHETIC_ATTEMPT_ALREADY_BOUND", "one live attempt");
            Check(Execute(ledger, pause, owner with { HumanBootstrapVerified = false }).Status ==
                "SYNTHETIC_ADMISSION_REFUSED", "owner admission is required in fixture");
            paused = Execute(ledger, pause, owner);
            Check(paused is { Applied: true, Epoch: 1, Phase: HumanControlPhase.PauseRequested }, "pause requested, unverified");
            Check(Execute(ledger, pause with { Kind = SyntheticOwnerOperationKind.Stop }, owner).Status ==
                "IDEMPOTENCY_CONFLICT", "same ID changed intent");
            Check(Execute(ledger, start with { OperationId = Guid.NewGuid() }, worker).Status ==
                "STALE_EPOCH_FENCED", "pre-pause work fenced");
            Check(Execute(ledger, start with { OperationId = Guid.NewGuid(), ExpectedEpoch = 1 }, worker).Status ==
                "HUMAN_INTERVENTION_FENCED", "current epoch cannot advance during pause");
            denied = Execute(ledger, earlyResume, owner);
            Check(denied.Status == "OWNER_QUIESCENCE_NOT_VERIFIED", "unverified pause cannot resume");
        }

        var proposedEvidence = new SyntheticStopEvidence(Guid.NewGuid(), binding.SessionId, attempt, 1,
            WorkerExited: true, OutputDrained: true);
        var observe = Request(binding, 1, SyntheticOwnerOperationKind.ObserveDrain, attempt, proposedEvidence);
        SyntheticOwnerReceipt observed;
        using (var store = new W9DurableSessionStore(path))
        {
            var persisted = store.Load()!;
            Check(persisted.Schema == SharedSessionLedger.SyntheticOwnerCheckpointSchema, "versioned synthetic row");
            Refuse(() => new SharedSessionLedger(persisted, store.Save), "INVALID_LEDGER_CHECKPOINT");
            var journal = persisted.SyntheticOwnerControl!;
            var changed = journal.Journal.ToArray();
            changed[0] = changed[0] with { Outcome = changed[0].Outcome with { Epoch = 7 } };
            Refuse(() => SharedSessionLedger.OpenSyntheticOwnerControlFixture(persisted with
                { SyntheticOwnerControl = journal with { Journal = changed } }, store.Save), "INVALID_SYNTHETIC_OWNER_OUTCOME");
            var ledger = SharedSessionLedger.OpenSyntheticOwnerControlFixture(persisted, store.Save);
            Check(ledger.ReadSyntheticOwnerControl().Policy is { Epoch: 1, Phase: HumanControlPhase.PauseRequested }, "requested epoch recovered");
            Check(Execute(ledger, pause, owner) == paused with { IsReplay = true }, "historical accepted outcome");
            Check(Execute(ledger, observe, worker, _ => true).Status == "SYNTHETIC_ADMISSION_REFUSED",
                "worker cannot self-attest");
            Check(Execute(ledger, observe, witness with { GrantId = Guid.NewGuid().ToString("N") },
                _ => true).Status == "SYNTHETIC_ADMISSION_REFUSED", "wrong witness grant cannot attest");
            Check(Execute(ledger, observe with { OperationId = Guid.NewGuid(),
                Evidence = proposedEvidence with { ControlEpoch = 0 } }, witness, _ => true).Status ==
                "SYNTHETIC_DRAIN_UNVERIFIED", "late prior-epoch proof refused");
            Check(Execute(ledger, observe with { OperationId = Guid.NewGuid(),
                Evidence = proposedEvidence with { AttemptId = Guid.NewGuid() } }, witness, _ => true).Status ==
                "SYNTHETIC_DRAIN_UNVERIFIED", "wrong attempt evidence refused");
            source.RecordExit();
            var unverified = Execute(ledger, observe, witness, source.Verify);
            Check(unverified.Status == "SYNTHETIC_DRAIN_UNVERIFIED" && !ledger.ReadSyntheticOwnerControl().SyntheticDrainVerified,
                "exit with pending output does not settle");
            source.RecordDrain(proposedEvidence.EvidenceId, 1);
            Check(Execute(ledger, observe, witness, source.Verify) == unverified with { IsReplay = true },
                "later evidence cannot rewrite first outcome");
            observe = observe with { OperationId = Guid.NewGuid() };
            observed = Execute(ledger, observe, witness, source.Verify);
            Check(observed is { Applied: true, Phase: HumanControlPhase.Quiescent, Epoch: 1 }, "separately witnessed quiescence");
        }

        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            Check(ledger.ReadSyntheticOwnerControl().SyntheticDrainVerified, "observed drain recovered");
            Check(Execute(ledger, observe, witness,
                _ => throw new InvalidOperationException("Replayed receipt tried to reobserve")) == observed with { IsReplay = true },
                "verified receipt survives reopen without redispatch");
            Check(Execute(ledger, earlyResume, owner) == denied with { IsReplay = true },
                "historical refusal survives progress and reopen");
            var resume = Execute(ledger, earlyResume with { OperationId = Guid.NewGuid() }, owner);
            Check(resume is { Applied: true, Phase: HumanControlPhase.Running, Epoch: 2 }, "fresh resume rotates epoch");
            Check(Execute(ledger, start with { OperationId = Guid.NewGuid(), ExpectedEpoch = 2 }, worker).Status ==
                "SYNTHETIC_ATTEMPT_ALREADY_BOUND", "retired attempt cannot be recycled");
            var newAttempt = Guid.NewGuid();
            Check(Execute(ledger, Request(binding, 2, SyntheticOwnerOperationKind.Start, newAttempt), worker).Applied,
                "new current attempt");
            var stop = Execute(ledger, Request(binding, 2, SyntheticOwnerOperationKind.Stop, newAttempt), owner);
            Check(stop is { Applied: true, Phase: HumanControlPhase.StopRequested, Epoch: 3 }, "stop requested");
            Check(Execute(ledger, Request(binding, 3, SyntheticOwnerOperationKind.ObserveDrain, newAttempt,
                proposedEvidence), witness, _ => true).Status == "SYNTHETIC_DRAIN_UNVERIFIED", "earlier attempt proof cannot settle stop");
            var secondSource = new SyntheticWorkerSource(binding.SessionId, newAttempt);
            var secondEvidence = new SyntheticStopEvidence(Guid.NewGuid(), binding.SessionId, newAttempt, 3, true, true);
            secondSource.RecordExit();
            secondSource.RecordDrain(secondEvidence.EvidenceId, 3);
            Check(Execute(ledger, Request(binding, 3, SyntheticOwnerOperationKind.ObserveDrain, newAttempt,
                secondEvidence), witness, secondSource.Verify).Phase == HumanControlPhase.Stopped, "terminal stop separately witnessed");
            Check(Execute(ledger, Request(binding, 3, SyntheticOwnerOperationKind.Resume, newAttempt), owner).Status ==
                "OWNER_QUIESCENCE_NOT_VERIFIED", "emergency stop remains terminal");
            Check(ledger.RevokeOwnGrant(binding.Worker.GrantId.ToString("N"), binding.SessionId, "agent"), "persisted fixture grant revocation");
        }

        using (var store = new W9DurableSessionStore(path))
            Check(Execute(Open(store), start, worker).Status == "SYNTHETIC_ADMISSION_REFUSED",
                "revoked grant cannot replay after reopen");

        foreach (var fault in new[] { "BEFORE_COMMIT", "AFTER_COMMIT_BEFORE_ACK" })
        {
            var crashPath = Path.Combine(root, "synthetic-owner-" + fault + ".sqlite");
            var (seed, started) = Seed(crashPath, readRow);
            var operation = new SyntheticOwnerOperation(CrashPauseId, seed.SessionId, 0, SyntheticOwnerOperationKind.Pause, started.AttemptId);
            bool committed = fault == "AFTER_COMMIT_BEFORE_ACK";
            var before = readRow(crashPath).Revision;
            Check(spawn("synthetic-owner-pause", crashPath, fault) == (committed ? 89 : 88), "W9 crash hook");
            Check(readRow(crashPath).Revision == before + (committed ? 1 : 0), "crash preserves the exact transaction boundary");
            using var store = new W9DurableSessionStore(crashPath);
            var ledger = Open(store);
            var phase = committed ? HumanControlPhase.PauseRequested : HumanControlPhase.Running;
            Check(ledger.ReadSyntheticOwnerControl().Policy.Phase == phase, "restore committed phase only");
            var retried = Execute(ledger, operation, Actor(seed, seed.Owner, "human"));
            Check(retried is { Applied: true, Epoch: 1 } && retried.IsReplay == committed,
                "no acknowledgment on rollback; lost acknowledgment replays first outcome");
            Check(readRow(crashPath).Revision == before + 1, "same operation wrote exactly one SQLite revision");
        }
        Console.WriteLine("SYNTHETIC_DURABLE_OWNER_CONTROL_PASS scope=W9_fixture real_owner=false external_stop=false");
    }

    private static void VerifyTargetLifecycle(string path, Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        SyntheticOwnerBinding binding;
        SyntheticOwnerOperation started;
        var target = Guid.NewGuid();
        Guid? observedTarget = target;
        Guid? Observe() => observedTarget;
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            var session = ledger.Open("target-fixture", "human", "Disposable target").Session!;
            binding = new(session.Id, new("fixture-owner", Guid.NewGuid()), new("fixture-worker", Guid.NewGuid()),
                new("fixture-witness", Guid.NewGuid()), TargetIncarnation: target);
            SessionLedgerAdmission Owner() => Actor(binding, binding.Owner, "human");
            RefuseEnrollment(() => ledger.EnrollSyntheticOwnerControl(binding, Owner));
            ledger.EnrollSyntheticOwnerControl(binding, Owner, Observe);
            started = Request(binding, 0, SyntheticOwnerOperationKind.Start, Guid.NewGuid());
            SessionLedgerAdmission Worker() => Actor(binding, binding.Worker, "agent");
            Check(ledger.ExecuteSyntheticOwnerControl(started, Worker, observeTarget: Observe).Applied,
                "observed fixture target admitted");
            var pause = Request(binding, 0, SyntheticOwnerOperationKind.Pause, started.AttemptId);
            var before = readRow(path).Revision;
            observedTarget = Guid.NewGuid();
            Check(ledger.ExecuteSyntheticOwnerControl(pause, Owner, observeTarget: Observe).Status ==
                "SYNTHETIC_TARGET_GENERATION_CHANGED" && readRow(path).Revision == before,
                "substituted target cannot commit");
            observedTarget = target;
            int observations = 0;
            Guid? ChangedBeforeCommit() => ++observations == 1 ? target : Guid.NewGuid();
            Check(ledger.ExecuteSyntheticOwnerControl(pause, Owner, observeTarget: ChangedBeforeCommit).Status ==
                "SYNTHETIC_ADMISSION_CHANGED" && readRow(path).Revision == before, "target changes during admission fence writes");

            var archived = ledger.Change("target-fixture-archive", "human", session.Id, session.Version, "archive", null);
            Check(archived.Applied, "archive persisted");
            Check(ledger.Change("target-fixture-restore", "human", session.Id, archived.Session!.Version, "restore", null).Applied,
                "restore persisted without an intervening operation");
        }
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            var before = readRow(path).Revision;
            SessionLedgerAdmission Worker() => Actor(binding, binding.Worker, "agent");
            Check(ledger.ExecuteSyntheticOwnerControl(started, Worker, observeTarget: Observe).Status ==
                "SYNTHETIC_SESSION_GENERATION_CHANGED", "reopen cannot replay across archive and restore");
            Check(ledger.ExecuteSyntheticOwnerControl(started with { OperationId = Guid.NewGuid() }, Worker,
                observeTarget: Observe).Status == "SYNTHETIC_SESSION_GENERATION_CHANGED", "reopen cannot apply a new stale operation");
            Check(readRow(path).Revision == before, "generation refusals do not write");
        }
        Console.WriteLine("SYNTHETIC_W9_TARGET_LIFECYCLE_FENCE_PASS real_effect=false");
    }

    private static void VerifyWebUiRecovery(string path, Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        var target = Guid.NewGuid();
        Guid? liveTarget = target;
        Guid? Observe() => liveTarget;
        var attempt = Guid.NewGuid();
        SyntheticOwnerBinding binding;
        SyntheticOwnerOperation witnessed;
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            var session = ledger.Open("webui-recovery-fixture", "human", "Disposable WebUI").Session!;
            var enlisted = new SyntheticOwnerBinding(session.Id, new("fixture-owner", Guid.NewGuid()),
                new("fixture-worker", Guid.NewGuid()), new("fixture-witness", Guid.NewGuid()),
                TargetIncarnation: target, RequireWebUiRecovery: true);
            binding = enlisted;
            SessionLedgerAdmission Owner() => Actor(enlisted, enlisted.Owner, "human");
            SessionLedgerAdmission Worker() => Actor(enlisted, enlisted.Worker, "agent");
            SessionLedgerAdmission Witness() => Actor(enlisted, enlisted.Witness, "automation");
            ledger.EnrollSyntheticOwnerControl(enlisted, Owner, Observe);
            Check(ledger.ExecuteSyntheticOwnerControl(Request(enlisted, 0, SyntheticOwnerOperationKind.Start, attempt),
                Worker, observeTarget: Observe).Applied, "WebUI fixture attempt starts");
            Check(ledger.ExecuteSyntheticOwnerControl(Request(enlisted, 0, SyntheticOwnerOperationKind.Pause, attempt),
                Owner, observeTarget: Observe).Applied, "owner pauses the WebUI attempt");

            var proof = new SyntheticWebUiRecoveryEvidence(Guid.NewGuid(), session.Id, attempt, 1, target,
                ReadbackObserved: true, CanaryPassed: true);
            witnessed = Request(enlisted, 1, SyntheticOwnerOperationKind.ObserveWebUiRecovery, attempt) with { WebUiRecovery = proof };
            SyntheticOwnerReceipt Submit(SyntheticOwnerOperation request, bool verified = true) =>
                ledger.ExecuteSyntheticOwnerControl(request, Witness, observeTarget: Observe, verifyWebUiRecovery: _ => verified);
            Check(Submit(witnessed with { OperationId = Guid.NewGuid() }).Status ==
                "SYNTHETIC_WEBUI_RECOVERY_NOT_PENDING", "recovery requires quiescence");
            var drain = new SyntheticStopEvidence(Guid.NewGuid(), session.Id, attempt, 1, WorkerExited: true, OutputDrained: true);
            Check(ledger.ExecuteSyntheticOwnerControl(Request(enlisted, 1, SyntheticOwnerOperationKind.ObserveDrain, attempt, drain),
                Witness, _ => true, Observe).Applied, "fixture drain is observed");
            Check(ledger.ExecuteSyntheticOwnerControl(Request(enlisted, 1, SyntheticOwnerOperationKind.Resume, attempt),
                Owner, observeTarget: Observe).Status == "SYNTHETIC_WEBUI_RECOVERY_REQUIRED", "drain alone cannot rearm");
            foreach (var invalid in new[] { proof with { CanaryPassed = false }, proof with { ReadbackObserved = false },
                proof with { TargetIncarnation = Guid.NewGuid() }, proof with { ControlEpoch = 0 } })
                Check(Submit(witnessed with { OperationId = Guid.NewGuid(), WebUiRecovery = invalid }).Status ==
                    "SYNTHETIC_WEBUI_RECOVERY_UNVERIFIED", "missing or stale WebUI evidence is refused");
            Check(Submit(witnessed with { OperationId = Guid.NewGuid() }, verified: false).Status ==
                "SYNTHETIC_WEBUI_RECOVERY_UNVERIFIED", "evidence claims require an independent witness");
            Check(ledger.ExecuteSyntheticOwnerControl(witnessed, Owner, observeTarget: Observe, verifyWebUiRecovery: _ => true).Status ==
                "SYNTHETIC_ADMISSION_REFUSED", "owner cannot attest in the witness seat");
            Check(Submit(witnessed) is { Applied: true, Phase: HumanControlPhase.Quiescent },
                "target readback and canary are recorded without resuming");
        }

        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            SessionLedgerAdmission Owner() => Actor(binding, binding.Owner, "human");
            SessionLedgerAdmission Witness() => Actor(binding, binding.Witness, "automation");
            Check(ledger.ReadSyntheticOwnerControl() is
                { SyntheticWebUiRecoveryVerified: true, Policy.Phase: HumanControlPhase.Quiescent }, "reopen remains paused");
            var revision = readRow(path).Revision;
            Check(ledger.ExecuteSyntheticOwnerControl(witnessed, Witness, observeTarget: Observe,
                verifyWebUiRecovery: _ => throw new InvalidOperationException("Replayed witness callback")).IsReplay,
                "witness replay takes the durable result");
            var resume = Request(binding, 1, SyntheticOwnerOperationKind.Resume, attempt);
            Check(ledger.ExecuteSyntheticOwnerControl(resume, Witness, observeTarget: Observe).Status ==
                "SYNTHETIC_ADMISSION_REFUSED", "the witness cannot resume");
            liveTarget = Guid.NewGuid();
            Check(ledger.ExecuteSyntheticOwnerControl(resume, Owner, observeTarget: Observe).Status ==
                "SYNTHETIC_TARGET_GENERATION_CHANGED" && readRow(path).Revision == revision, "replacement target cannot reuse proof");
            liveTarget = target;
            Check(ledger.ExecuteSyntheticOwnerControl(resume with { OperationId = Guid.NewGuid() }, Owner,
                observeTarget: Observe).Status == "SYNTHETIC_WEBUI_RECOVERY_NO_LONGER_VERIFIED",
                "the persisted proof alone cannot rearm the same target");
            int currentChecks = 0;
            var staleResume = resume with { OperationId = Guid.NewGuid() };
            Check(ledger.ExecuteSyntheticOwnerControl(staleResume, Owner, observeTarget: Observe, verifyWebUiRecovery: proof =>
                {
                    currentChecks++;
                    Check(proof == witnessed.WebUiRecovery, "resume asks about the recorded witness");
                    return false;
                }).Status == "SYNTHETIC_WEBUI_RECOVERY_NO_LONGER_VERIFIED" && currentChecks == 1,
                "same-target recovery loss fences resume");
            Check(ledger.ReadSyntheticOwnerControl().Policy is { Phase: HumanControlPhase.Quiescent, Epoch: 1 },
                "unverified resume leaves the epoch and quiescence unchanged");
            var freshProof = witnessed.WebUiRecovery! with { EvidenceId = Guid.NewGuid() };
            Check(ledger.ExecuteSyntheticOwnerControl(witnessed with { OperationId = Guid.NewGuid(), WebUiRecovery = freshProof },
                Witness, observeTarget: Observe, verifyWebUiRecovery: proof => proof == freshProof).Applied,
                "a fresh canary can be observed independently");
            Check(ledger.ExecuteSyntheticOwnerControl(resume, Owner, observeTarget: Observe,
                verifyWebUiRecovery: proof => proof == freshProof) is
                { Applied: true, Epoch: 2, Phase: HumanControlPhase.Running }, "current owner resumes once with latest readback");
            Check(ledger.ExecuteSyntheticOwnerControl(resume, Owner, observeTarget: Observe,
                verifyWebUiRecovery: _ => throw new InvalidOperationException("Replayed resume callback")).IsReplay,
                "resume replay preserves its original receipt without a new witness call");
            Check(!ledger.ReadSyntheticOwnerControl().SyntheticWebUiRecoveryVerified &&
                ledger.ExecuteSyntheticOwnerControl(witnessed with { OperationId = Guid.NewGuid() }, Witness,
                    observeTarget: Observe, verifyWebUiRecovery: _ => true).Status == "STALE_EPOCH_FENCED",
                "consumed proof cannot rearm a later epoch");
        }
        using (var store = new W9DurableSessionStore(path))
            Check(Open(store).ReadSyntheticOwnerControl().Policy is { Phase: HumanControlPhase.Running, Epoch: 2 },
                "the new stale-proof refusal and completed resume reopen");
        Console.WriteLine("SYNTHETIC_WEBUI_OWNER_RECOVERY_PASS target_bound=true witness_required=true resume_rechecked=true reopen_quiescent=true real_provider=false");
    }

    private static void VerifyStopReserve(string path, Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        var (binding, started) = Seed(path, readRow);
        var worker = Actor(binding, binding.Worker, "agent");
        var owner = Actor(binding, binding.Owner, "human");
        var witness = Actor(binding, binding.Witness, "automation");
        var stop = Request(binding, 0, SyntheticOwnerOperationKind.Stop, started.AttemptId);
        var proof = new SyntheticStopEvidence(Guid.NewGuid(), binding.SessionId, started.AttemptId, 1, true, true);
        var observe = Request(binding, 1, SyntheticOwnerOperationKind.ObserveDrain, started.AttemptId, proof);
        long fullRevision;
        SyntheticOwnerReceipt requested;
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            for (int index = 1; index < 64; index++)
            {
                var staleWork = Request(binding, 1, SyntheticOwnerOperationKind.Start, Guid.NewGuid());
                Check(Execute(ledger, staleWork, worker).Status == "STALE_EPOCH_FENCED", "bounded worker refusal journaled");
            }
            Check(store.Load()!.SyntheticOwnerControl!.Journal.Length == 64, "ordinary journal saturated");
            fullRevision = readRow(path).Revision;
            Check(Execute(ledger, Request(binding, 0, SyntheticOwnerOperationKind.Pause, started.AttemptId), owner).Status ==
                "SYNTHETIC_OWNER_CAPACITY_REACHED", "pause cannot consume the Stop reserve");
            Check(Execute(ledger, stop with { ExpectedEpoch = 1 }, owner).Status == "STALE_EPOCH_FENCED",
                "stale Stop rejected without spending the reserve");
            Check(Execute(ledger, stop, worker).Status == "SYNTHETIC_ADMISSION_REFUSED",
                "worker cannot consume owner reserve");
            Check(readRow(path).Revision == fullRevision, "refusals leave the saturated row intact");
            requested = Execute(ledger, stop, owner);
            Check(requested is { Applied: true, Phase: HumanControlPhase.StopRequested, Epoch: 1 },
                "Stop admitted at ordinary capacity");
            Check(readRow(path).Revision == fullRevision + 1, "Stop commits once in the reserve");
        }

        SyntheticOwnerReceipt witnessed;
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            Check(Execute(ledger, stop, owner) == requested with { IsReplay = true }, "Stop replay keeps original outcome");
            Check(Execute(ledger, stop with { OperationId = Guid.NewGuid(), ExpectedEpoch = 1 }, owner).Status ==
                "SYNTHETIC_OWNER_CAPACITY_REACHED", "repeat Stop leaves the witness entry free");
            Check(Execute(ledger, observe, witness).Status == "SYNTHETIC_DRAIN_UNVERIFIED",
                "unverified proof leaves the witness entry free");
            Check(readRow(path).Revision == fullRevision + 1, "pending Stop remains the only reserved write");
            var source = new SyntheticWorkerSource(binding.SessionId, started.AttemptId);
            source.RecordExit();
            source.RecordDrain(proof.EvidenceId, 1);
            witnessed = Execute(ledger, observe, witness, source.Verify);
            Check(witnessed is { Applied: true, Phase: HumanControlPhase.Stopped, Epoch: 1 },
                "independent witness closes Stop at capacity");
            Check(readRow(path).Revision == fullRevision + 2, "verified witness commits once in the reserve");
        }
        using (var store = new W9DurableSessionStore(path))
        {
            var checkpoint = store.Load()!;
            var journal = checkpoint.SyntheticOwnerControl!;
            Check(journal.Journal.Length == 66, "ordinary journal and both reserved entries recovered");
            var ledger = Open(store);
            Check(Execute(ledger, observe, witness, _ => throw new InvalidOperationException("Replayed witness reverified")) ==
                witnessed with { IsReplay = true }, "witness replay recovers without re-observing");
            Refuse(() => SharedSessionLedger.OpenSyntheticOwnerControlFixture(checkpoint with
                { SyntheticOwnerControl = journal with { Journal = [.. journal.Journal, journal.Journal[0]] } }, store.Save),
                "INVALID_SYNTHETIC_OWNER_JOURNAL");
            Check(readRow(path).Revision == fullRevision + 2, "reserve stays bounded after reopen");
        }
        Console.WriteLine("SYNTHETIC_W9_STOP_RESERVE_PASS ordinary=64 emergency=2 external_stop=false");
    }

    private static void VerifyHostAdmission(string path, Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        var clock = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var key = RandomNumberGenerator.GetBytes(32);
        using var grants = new W12ScopedGrantAuthority(key, () => clock);
        CryptographicOperations.ZeroMemory(key);
        const string owner = "host-observed-owner", guest = "host-observed-guest";
        const string ownerScope = "session.approve", workerScope = "session.propose";
        string Issue(string actor, string audience, string sid, string scope) =>
            grants.Issue(actor, audience, sid, [scope], TimeSpan.FromMinutes(2));
        SessionLedgerAdmission Verify(string token, string? observedPeer, string sid, string scope, string audience)
        {
            var verified = grants.Validate(token, sid, scope, claimedActor: observedPeer, claimedAudience: audience);
            return new(verified.Allowed && observedPeer is not null, verified.ActorId,
                verified.Audience, verified.SessionId, verified.GrantId,
                HumanBootstrapVerified: verified.Allowed && observedPeer is not null && audience == "human");
        }

        string session;
        string ownerGrant;
        string workerGrant;
        SyntheticOwnerOperation start;
        SyntheticOwnerOperation pause;
        SyntheticOwnerReceipt paused;
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            session = ledger.Open("fixture-host-session", "automation", "synthetic peer owner").Session!.Id;
            ownerGrant = Issue(owner, "human", session, ownerScope);
            workerGrant = Issue("fixture-worker", "agent", session, workerScope);
            var guestGrant = Issue(guest, "human", session, ownerScope);
            var foreignGrant = Issue(owner, "human", Guid.NewGuid().ToString("N"), ownerScope);
            var ownerProof = Verify(ownerGrant, owner, session, ownerScope, "human");
            var workerProof = Verify(workerGrant, "fixture-worker", session, workerScope, "agent");
            var binding = new SyntheticOwnerBinding(session, new(owner, Guid.Parse(ownerProof.GrantId!)),
                new("fixture-worker", Guid.Parse(workerProof.GrantId!)), new("fixture-witness", Guid.NewGuid()));
            var before = readRow(path).Revision;
            void DenyEnrollment(string token, string? observedPeer)
            {
                RefuseEnrollment(() => ledger.EnrollSyntheticOwnerControl(binding,
                    () => Verify(token, observedPeer, session, ownerScope, "human")));
                Check(readRow(path).Revision == before, "refused enrollment left the durable row intact");
            }
            DenyEnrollment(ownerGrant, null);
            DenyEnrollment(ownerGrant, guest);
            DenyEnrollment(guestGrant, guest);
            DenyEnrollment(foreignGrant, owner);
            DenyEnrollment(Issue(owner, "human", session, "session.read"), owner);
            ledger.EnrollSyntheticOwnerControl(binding, () => Verify(ownerGrant, owner, session, ownerScope, "human"));
            start = Request(binding, 0, SyntheticOwnerOperationKind.Start, Guid.NewGuid());
            Check(ledger.ExecuteSyntheticOwnerControl(start,
                () => Verify(workerGrant, "fixture-worker", session, workerScope, "agent")).Applied, "verified worker started");
            pause = Request(binding, 0, SyntheticOwnerOperationKind.Pause, start.AttemptId);
            paused = ledger.ExecuteSyntheticOwnerControl(pause, () => Verify(ownerGrant, owner, session, ownerScope, "human"));
            Check(paused is { Applied: true, Phase: HumanControlPhase.PauseRequested, Epoch: 1 }, "signed owner pause persisted");
            Check(!readRow(path).Json.Contains(ownerGrant, StringComparison.Ordinal), "bearer excluded from checkpoint");
        }

        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            Check(ledger.ExecuteSyntheticOwnerControl(pause,
                () => Verify(ownerGrant, guest, session, ownerScope, "human")).Status == "SYNTHETIC_ADMISSION_REFUSED",
                "stolen owner grant cannot replay after reopen");
            Check(ledger.ExecuteSyntheticOwnerControl(pause,
                () => Verify(ownerGrant, owner, session, ownerScope, "human")) == paused with { IsReplay = true },
                "independently verified owner can replay immutable outcome");
            Check(ledger.ExecuteSyntheticOwnerControl(start with { OperationId = Guid.NewGuid() },
                () => Verify(workerGrant, "fixture-worker", session, workerScope, "agent")).Status == "STALE_EPOCH_FENCED",
                "prior worker epoch refused after reopen");
            var state = ledger.Inspect(session)!;
            Check(ledger.Change("fixture-host-archive", "human", session, state.Version, "archive", null).Applied,
                "archive persisted");
        }
        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            var before = readRow(path).Revision;
            Check(ledger.ExecuteSyntheticOwnerControl(pause,
                () => Verify(ownerGrant, owner, session, ownerScope, "human")).Status == "SYNTHETIC_SESSION_INACTIVE",
                "archived owner cannot replay after reopen");
            Check(readRow(path).Revision == before, "inactive refusal did not write");
        }
        Console.WriteLine("SYNTHETIC_W12_W9_OWNER_ENROLLMENT_PASS real_owner=false external_stop=false");
    }

    private static void RefuseEnrollment(Action action)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message == "SYNTHETIC_OWNER_ENROLLMENT_REFUSED") { return; }
        throw new InvalidOperationException("Expected unverified enrollment refusal");
    }

    internal static void CommitCrashPause(string path)
    {
        using var store = new W9DurableSessionStore(path);
        var checkpoint = store.Load()!;
        var binding = checkpoint.SyntheticOwnerControl!.Binding;
        var ledger = SharedSessionLedger.OpenSyntheticOwnerControlFixture(checkpoint, store.Save);
        var request = new SyntheticOwnerOperation(CrashPauseId, binding.SessionId, 0, SyntheticOwnerOperationKind.Pause,
            ledger.ReadSyntheticOwnerControl().AttemptId);
        Check(Execute(ledger, request, Actor(binding, binding.Owner, "human")).Applied, "child pause");
    }

    internal static void VerifyOrdinaryCheckpointJson(SessionLedgerCheckpoint checkpoint, string actualJson, string schema)
    {
        var priorShape = new
        {
            checkpoint.Schema, checkpoint.Sequence, checkpoint.Sessions, checkpoint.Operations,
            checkpoint.Events, checkpoint.RevokedGrantIds, checkpoint.CancellationJournal
        };
        Check(checkpoint.Schema == schema && checkpoint.SyntheticOwnerControl is null &&
            actualJson == JsonSerializer.Serialize(priorShape), "existing checkpoint JSON bytes are unchanged");
    }

    private static (SyntheticOwnerBinding, SyntheticOwnerOperation) Seed(string path,
        Func<string, (long Revision, string Digest, string Json)> readRow)
    {
        using var store = new W9DurableSessionStore(path);
        var ledger = Open(store);
        var session = ledger.Open("synthetic-owner-session", "automation", "synthetic owner control fixture").Session!.Id;
        var legacy = store.Load()!;
        VerifyOrdinaryCheckpointJson(legacy, readRow(path).Json, SharedSessionLedger.Schema);
        _ = new SharedSessionLedger(legacy); // Ordinary codec still reads the legacy shape.
        var binding = new SyntheticOwnerBinding(session, new("fixture-owner", Guid.NewGuid()),
            new("fixture-worker", Guid.NewGuid()), new("fixture-witness", Guid.NewGuid()));
        ledger.EnrollSyntheticOwnerControl(binding, () => Actor(binding, binding.Owner, "human"));
        var start = Request(binding, 0, SyntheticOwnerOperationKind.Start, Guid.NewGuid());
        Check(Execute(ledger, start, Actor(binding, binding.Worker, "agent")).Applied, "one fixture worker starts");
        return (binding, start);
    }

    private static SharedSessionLedger Open(W9DurableSessionStore store) =>
        SharedSessionLedger.OpenSyntheticOwnerControlFixture(store.Load(), store.Save);

    private static SyntheticOwnerOperation Request(SyntheticOwnerBinding binding, long epoch, SyntheticOwnerOperationKind kind,
        Guid attemptId, SyntheticStopEvidence? evidence = null) =>
        new(Guid.NewGuid(), binding.SessionId, epoch, kind, attemptId, evidence);

    private static SessionLedgerAdmission Actor(SyntheticOwnerBinding binding, SyntheticOwnerSeat seat, string audience) =>
        new(true, seat.ActorId, audience, binding.SessionId, seat.GrantId.ToString("N"), audience == "human");

    private static SyntheticOwnerReceipt Execute(SharedSessionLedger ledger, SyntheticOwnerOperation request,
        SessionLedgerAdmission fixtureActor, Func<SyntheticStopEvidence, bool>? verifyDrain = null) =>
        ledger.ExecuteSyntheticOwnerControl(request, () => fixtureActor, verifyDrain);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private static void Refuse(Action action, string reason)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message == reason) { return; }
        throw new InvalidOperationException("Expected refusal: " + reason);
    }

    // The witness reads separate fixture exit and output-drain state. It does
    // not trust the submitted two booleans or execute anything on the worker.
    private sealed class SyntheticWorkerSource(string sessionId, Guid attemptId)
    {
        private bool _exited;
        private SyntheticStopEvidence? _observation;
        internal void RecordExit() => _exited = true;
        internal void RecordDrain(Guid evidenceId, long epoch)
        {
            Check(_exited && _observation is null, "fixture drain after exit");
            _observation = new(evidenceId, sessionId, attemptId, epoch, _exited, OutputDrained: true);
        }
        internal bool Verify(SyntheticStopEvidence evidence) => _observation == evidence;
    }
}
