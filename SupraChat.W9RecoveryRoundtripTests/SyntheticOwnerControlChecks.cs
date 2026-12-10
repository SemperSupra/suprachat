using System.Text.Json;
using SupraChat.Automation;
using SupraChat.Core;

internal static class SyntheticOwnerControlChecks
{
    private static readonly Guid CrashPauseId = Guid.Parse("47a4043f-7daf-432c-865e-85cc7ce0787c");

    internal static void Verify(string root, Func<string, string, string, int> spawn,
        Func<string, (long Revision, string Digest, string Json)> readRow)
    {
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
            Check(ledger.ExecuteSyntheticOwnerControl(start with { SessionId = differentSession },
                worker with { SessionId = differentSession }).Status == "SYNTHETIC_ADMISSION_REFUSED", "wrong session refused");
            Check(ledger.ExecuteSyntheticOwnerControl(start with { OperationId = Guid.NewGuid() }, worker).Status ==
                "SYNTHETIC_ATTEMPT_ALREADY_BOUND", "one live attempt");
            Check(ledger.ExecuteSyntheticOwnerControl(pause, owner with { HumanBootstrapVerified = false }).Status ==
                "SYNTHETIC_ADMISSION_REFUSED", "owner admission is required in fixture");
            paused = ledger.ExecuteSyntheticOwnerControl(pause, owner);
            Check(paused is { Applied: true, Epoch: 1, Phase: HumanControlPhase.PauseRequested }, "pause requested, unverified");
            Check(ledger.ExecuteSyntheticOwnerControl(pause with { Kind = SyntheticOwnerOperationKind.Stop }, owner).Status ==
                "IDEMPOTENCY_CONFLICT", "same ID changed intent");
            Check(ledger.ExecuteSyntheticOwnerControl(start with { OperationId = Guid.NewGuid() }, worker).Status ==
                "STALE_EPOCH_FENCED", "pre-pause work fenced");
            Check(ledger.ExecuteSyntheticOwnerControl(start with { OperationId = Guid.NewGuid(), ExpectedEpoch = 1 }, worker).Status ==
                "HUMAN_INTERVENTION_FENCED", "current epoch cannot advance during pause");
            denied = ledger.ExecuteSyntheticOwnerControl(earlyResume, owner);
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
            Check(ledger.ExecuteSyntheticOwnerControl(pause, owner) == paused with { IsReplay = true }, "historical accepted outcome");
            Check(ledger.ExecuteSyntheticOwnerControl(observe, worker, _ => true).Status == "SYNTHETIC_ADMISSION_REFUSED",
                "worker cannot self-attest");
            Check(ledger.ExecuteSyntheticOwnerControl(observe, witness with { GrantId = Guid.NewGuid().ToString("N") },
                _ => true).Status == "SYNTHETIC_ADMISSION_REFUSED", "wrong witness grant cannot attest");
            Check(ledger.ExecuteSyntheticOwnerControl(observe with { OperationId = Guid.NewGuid(),
                Evidence = proposedEvidence with { ControlEpoch = 0 } }, witness, _ => true).Status ==
                "SYNTHETIC_DRAIN_UNVERIFIED", "late prior-epoch proof refused");
            Check(ledger.ExecuteSyntheticOwnerControl(observe with { OperationId = Guid.NewGuid(),
                Evidence = proposedEvidence with { AttemptId = Guid.NewGuid() } }, witness, _ => true).Status ==
                "SYNTHETIC_DRAIN_UNVERIFIED", "wrong attempt evidence refused");
            source.RecordExit();
            var unverified = ledger.ExecuteSyntheticOwnerControl(observe, witness, source.Verify);
            Check(unverified.Status == "SYNTHETIC_DRAIN_UNVERIFIED" && !ledger.ReadSyntheticOwnerControl().SyntheticDrainVerified,
                "exit with pending output does not settle");
            source.RecordDrain(proposedEvidence.EvidenceId, 1);
            Check(ledger.ExecuteSyntheticOwnerControl(observe, witness, source.Verify) == unverified with { IsReplay = true },
                "later evidence cannot rewrite first outcome");
            observe = observe with { OperationId = Guid.NewGuid() };
            observed = ledger.ExecuteSyntheticOwnerControl(observe, witness, source.Verify);
            Check(observed is { Applied: true, Phase: HumanControlPhase.Quiescent, Epoch: 1 }, "separately witnessed quiescence");
        }

        using (var store = new W9DurableSessionStore(path))
        {
            var ledger = Open(store);
            Check(ledger.ReadSyntheticOwnerControl().SyntheticDrainVerified, "observed drain recovered");
            Check(ledger.ExecuteSyntheticOwnerControl(observe, witness,
                _ => throw new InvalidOperationException("Replayed receipt tried to reobserve")) == observed with { IsReplay = true },
                "verified receipt survives reopen without redispatch");
            Check(ledger.ExecuteSyntheticOwnerControl(earlyResume, owner) == denied with { IsReplay = true },
                "historical refusal survives progress and reopen");
            var resume = ledger.ExecuteSyntheticOwnerControl(earlyResume with { OperationId = Guid.NewGuid() }, owner);
            Check(resume is { Applied: true, Phase: HumanControlPhase.Running, Epoch: 2 }, "fresh resume rotates epoch");
            Check(ledger.ExecuteSyntheticOwnerControl(start with { OperationId = Guid.NewGuid(), ExpectedEpoch = 2 }, worker).Status ==
                "SYNTHETIC_ATTEMPT_ALREADY_BOUND", "retired attempt cannot be recycled");
            var newAttempt = Guid.NewGuid();
            Check(ledger.ExecuteSyntheticOwnerControl(Request(binding, 2, SyntheticOwnerOperationKind.Start, newAttempt), worker).Applied,
                "new current attempt");
            var stop = ledger.ExecuteSyntheticOwnerControl(Request(binding, 2, SyntheticOwnerOperationKind.Stop, newAttempt), owner);
            Check(stop is { Applied: true, Phase: HumanControlPhase.StopRequested, Epoch: 3 }, "stop requested");
            Check(ledger.ExecuteSyntheticOwnerControl(Request(binding, 3, SyntheticOwnerOperationKind.ObserveDrain, newAttempt,
                proposedEvidence), witness, _ => true).Status == "SYNTHETIC_DRAIN_UNVERIFIED", "earlier attempt proof cannot settle stop");
            var secondSource = new SyntheticWorkerSource(binding.SessionId, newAttempt);
            var secondEvidence = new SyntheticStopEvidence(Guid.NewGuid(), binding.SessionId, newAttempt, 3, true, true);
            secondSource.RecordExit();
            secondSource.RecordDrain(secondEvidence.EvidenceId, 3);
            Check(ledger.ExecuteSyntheticOwnerControl(Request(binding, 3, SyntheticOwnerOperationKind.ObserveDrain, newAttempt,
                secondEvidence), witness, secondSource.Verify).Phase == HumanControlPhase.Stopped, "terminal stop separately witnessed");
            Check(ledger.ExecuteSyntheticOwnerControl(Request(binding, 3, SyntheticOwnerOperationKind.Resume, newAttempt), owner).Status ==
                "OWNER_QUIESCENCE_NOT_VERIFIED", "emergency stop remains terminal");
            Check(ledger.RevokeOwnGrant(binding.Worker.GrantId.ToString("N"), binding.SessionId, "agent"), "persisted fixture grant revocation");
        }

        using (var store = new W9DurableSessionStore(path))
            Check(Open(store).ExecuteSyntheticOwnerControl(start, worker).Status == "SYNTHETIC_ADMISSION_REFUSED",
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
            var retried = ledger.ExecuteSyntheticOwnerControl(operation, Actor(seed, seed.Owner, "human"));
            Check(retried is { Applied: true, Epoch: 1 } && retried.IsReplay == committed,
                "no acknowledgment on rollback; lost acknowledgment replays first outcome");
            Check(readRow(crashPath).Revision == before + 1, "same operation wrote exactly one SQLite revision");
        }
        Console.WriteLine("SYNTHETIC_DURABLE_OWNER_CONTROL_PASS scope=W9_fixture real_owner=false external_stop=false");
    }

    internal static void CommitCrashPause(string path)
    {
        using var store = new W9DurableSessionStore(path);
        var checkpoint = store.Load()!;
        var binding = checkpoint.SyntheticOwnerControl!.Binding;
        var ledger = SharedSessionLedger.OpenSyntheticOwnerControlFixture(checkpoint, store.Save);
        var request = new SyntheticOwnerOperation(CrashPauseId, binding.SessionId, 0, SyntheticOwnerOperationKind.Pause,
            ledger.ReadSyntheticOwnerControl().AttemptId);
        Check(ledger.ExecuteSyntheticOwnerControl(request, Actor(binding, binding.Owner, "human")).Applied, "child pause");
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
        ledger.EnrollSyntheticOwnerControl(binding);
        var start = Request(binding, 0, SyntheticOwnerOperationKind.Start, Guid.NewGuid());
        Check(ledger.ExecuteSyntheticOwnerControl(start, Actor(binding, binding.Worker, "agent")).Applied, "one fixture worker starts");
        return (binding, start);
    }

    private static SharedSessionLedger Open(W9DurableSessionStore store) =>
        SharedSessionLedger.OpenSyntheticOwnerControlFixture(store.Load(), store.Save);

    private static SyntheticOwnerOperation Request(SyntheticOwnerBinding binding, long epoch, SyntheticOwnerOperationKind kind,
        Guid attemptId, SyntheticStopEvidence? evidence = null) =>
        new(Guid.NewGuid(), binding.SessionId, epoch, kind, attemptId, evidence);

    private static SessionLedgerAdmission Actor(SyntheticOwnerBinding binding, SyntheticOwnerSeat seat, string audience) =>
        new(true, seat.ActorId, audience, binding.SessionId, seat.GrantId.ToString("N"), audience == "human");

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
