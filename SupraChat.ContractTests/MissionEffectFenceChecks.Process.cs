using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SupraChat.Core;

// Test-only, actual independent OS processes; no model, external service,
// real admission, or authority to mutate the ledger in the child.
internal static partial class MissionEffectFenceChecks
{
    private sealed record WorkOrder(MissionIntentSnapshot Intent, string Candidate,
        string Checkpoint, string CheckpointDigest);
    private sealed record ChildReadback(int Pid, string CheckpointDigest, MissionCheckbackEvent[] Events);
    private sealed record ChildProposal(int Pid, string Candidate);
    private sealed record ValidationInput(string Actual, string ExpectedDigest);
    private sealed record ValidationReply(int Pid, string ObservedDigest, bool Passed);

    private static T Decode<T>(string? line) where T : class =>
        line is { Length: > 0 and <= 16384 } ?
            JsonSerializer.Deserialize<T>(line) ?? throw new InvalidOperationException("fixture-null") :
            throw new InvalidOperationException("fixture-line-limit");

    public static void RunProcessFixture()
    {
        var order = Decode<WorkOrder>(Console.ReadLine());
        var checkpointDigest = Digest(order.Checkpoint);
        // Derive interpretation from actual task and checkpoint bytes, not by
        // echoing the parent's terms. Only the synthetic owner can apply it.
        var interpreted = new MissionIntentTerms(Digest(order.Candidate), Digest("set-title"),
            Digest("exact final metadata"), Digest("synthetic only"), 1);
        var intent = order.Intent;
        var binding = intent.Binding;
        var now = DateTimeOffset.UtcNow;
        MissionCheckbackEvent Event(int seq, MissionCheckbackKind kind, MissionIntentTerms? terms = null) =>
            new(Guid.NewGuid(), binding, intent.Revision, binding.ExecutorActorId,
                seq, now.AddMilliseconds(seq), kind, terms);
        var accepted = interpreted == intent.Terms && checkpointDigest == order.CheckpointDigest;
        var events = new[] { Event(1, MissionCheckbackKind.Received),
            Event(2, MissionCheckbackKind.InterpretationReported, interpreted),
            Event(3, accepted ? MissionCheckbackKind.ResponsibilityAccepted : MissionCheckbackKind.Declined) };
        Console.WriteLine(JsonSerializer.Serialize(new ChildReadback(Environment.ProcessId, checkpointDigest, events)));
        Console.Out.Flush();
        if (Console.ReadLine() == "PROPOSE" && accepted)
            Console.WriteLine(JsonSerializer.Serialize(new ChildProposal(Environment.ProcessId, order.Candidate)));
    }

    public static void RunValidatorFixture()
    {
        var input = Decode<ValidationInput>(Console.ReadLine());
        var observed = Digest(input.Actual);
        Console.WriteLine(JsonSerializer.Serialize(new ValidationReply(Environment.ProcessId, observed,
            observed == input.ExpectedDigest)));
    }

    private sealed class Child : IDisposable
    {
        public Process Process { get; }
        private readonly Task<string> _errors;
        public Child(string mode)
        {
            // Same native subprocess launch pattern as GovernedControlChecks.
            var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "../../.."));
            var start = new ProcessStartInfo(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add(mode);
            Process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("fixture-process-start");
            _errors = Process.StandardError.ReadToEndAsync();
        }
        public async Task SendAsync<T>(T value)
        {
            await Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(value));
            await Process.StandardInput.FlushAsync();
        }
        public async Task<T> ReadAsync<T>(CancellationToken token) where T : class =>
            Decode<T>(await Process.StandardOutput.ReadLineAsync(token));
        public async Task ReleaseAsync()
        {
            await Process.StandardInput.WriteLineAsync("PROPOSE");
            await Process.StandardInput.FlushAsync();
            Process.StandardInput.Close();
        }
        public async Task FinishAsync(CancellationToken token)
        {
            await Process.WaitForExitAsync(token);
            Check(Process.ExitCode == 0 && (await _errors.WaitAsync(token)).Length == 0,
                "Child exited with an unexpected error");
            Check(await Process.StandardOutput.ReadLineAsync(token) is null,
                "Child emitted unexpected extra output");
        }
        public void Dispose()
        {
            try { if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(3000); } }
            finally { Process.Dispose(); }
        }
    }

    public static async Task RunProcessChecksAsync()
    {
        var before = _checks;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        SessionLedgerCheckpoint? checkpoint = null;
        var ledger = new SharedSessionLedger(persist: c => checkpoint = c);
        var id = ledger.Open("r7-process-fixture-open", "human", "initial").Session!.Id;
        var actorA = Guid.NewGuid(); var actorB = Guid.NewGuid();
        var grantA = new SessionLedgerAdmission(true, actorA.ToString("N"), "agent", id, Guid.NewGuid().ToString("N"));
        var grantB = new SessionLedgerAdmission(true, actorB.ToString("N"), "agent", id, Guid.NewGuid().ToString("N"));
        var owner = new SessionLedgerAdmission(true, Guid.NewGuid().ToString("N"), "human", id,
            Guid.NewGuid().ToString("N"), HumanBootstrapVerified: true);
        var a = Prepare(id, 0, actorA, "obsolete proposal");
        using var first = new Child("--synthetic-mission-process-fixture");
        await first.SendAsync(new WorkOrder(a.Intent, a.FinalValue, "initial", Digest("initial")));
        var ar = await first.ReadAsync<ChildReadback>(ct);
        Check(ar.Pid == first.Process.Id && ar.CheckpointDigest == Digest("initial") &&
            MissionUnderstandingProjection.Project(a.Intent, ar.Events).Understanding ==
                MissionUnderstandingState.ResponsibilityAccepted, "First actor readback not bound");
        Check(!first.Process.HasExited && ledger.Inspect(id)!.Version == 0,
            "Actor receipt equated to effect");
        Check(ledger.ExecuteAdmitted(new("set-title", id, "r7-owner-correction", 0, "corrected intent"),
            () => owner).Status == "APPLIED", "Owner correction failed");

        // Actual existing ledger checkpoint recovery, distinct fresh actor, and
        // only a narrow synthetic checkpoint projection sent to the child.
        var current = ledger.Inspect(id)!;
        var projection = JsonSerializer.Serialize(new { current.Id, current.Version, current.Title });
        Check(checkpoint is not null, "Missing owner checkpoint");
        var recovered = new SharedSessionLedger(checkpoint, c => checkpoint = c);
        Check(recovered.Inspect(id)!.Title == "corrected intent" &&
            recovered.Inspect(id)!.Version == 1, "Checkpoint did not restore correction");
        var b = Prepare(id, 1, actorB, "corrected result");
        using var second = new Child("--synthetic-mission-process-fixture");
        await second.SendAsync(new WorkOrder(b.Intent, b.FinalValue, projection, Digest(projection)));
        var br = await second.ReadAsync<ChildReadback>(ct);
        Check(!first.Process.HasExited && !second.Process.HasExited &&
            ar.Pid != br.Pid && br.Pid == second.Process.Id && ar.Pid != Environment.ProcessId &&
            br.Pid != Environment.ProcessId, "Independent overlapping actor processes not witnessed");
        Check(br.CheckpointDigest == Digest(projection) &&
            MissionUnderstandingProjection.Project(b.Intent, br.Events).Understanding ==
                MissionUnderstandingState.ResponsibilityAccepted, "Successor checkback or checkpoint mismatch");
        Check(recovered.Inspect(id)!.Version == 1, "Readback mutated recovered ledger");

        // Both actual subprocesses release candidate results, but only the
        // current exact owner binding may apply a side effect.
        using var validator = new Child("--synthetic-mission-validator-fixture");
        Check(!validator.Process.HasExited && validator.Process.Id != first.Process.Id &&
            validator.Process.Id != second.Process.Id, "Separate verifier process not witnessed");
        await Task.WhenAll(first.ReleaseAsync(), second.ReleaseAsync());
        var proposals = await Task.WhenAll(first.ReadAsync<ChildProposal>(ct), second.ReadAsync<ChildProposal>(ct));
        await first.FinishAsync(ct);
        await second.FinishAsync(ct);
        Check(proposals[0].Pid == ar.Pid && proposals[1].Pid == br.Pid,
            "Result producer did not match observed process");
        a = a with { Checkback = ar.Events }; b = b with { Checkback = br.Events };
        Check(Apply(recovered, a, grantA, proposals[0].Candidate)?.Status == "VERSION_CONFLICT" &&
            recovered.Inspect(id)!.Title == "corrected intent", "Obsolete actor escaped fence");
        Check(Apply(recovered, b, grantA, proposals[1].Candidate) is null,
            "Wrong actor accepted");
        Check(Apply(recovered, b, grantB, proposals[1].Candidate)?.Status == "APPLIED" &&
            recovered.Inspect(id)!.Version == 2, "Corrected actual effect missing");
        Check(Apply(recovered, b, grantB, proposals[1].Candidate)?.IsReplay == true &&
            recovered.Inspect(id)!.Version == 2, "Lost ACK caused duplicate effect");

        // A separate deterministic verifier process observes the actual ledger
        // result, not the producer's self-report; its synthetic identity is
        // admitted by this test owner, not inferred from a PID or role string.
        var actual = recovered.Inspect(id)!.Title;
        await validator.SendAsync(new ValidationInput(actual, b.Intent.Terms.ObjectiveSha256));
        var vr = await validator.ReadAsync<ValidationReply>(ct);
        await validator.FinishAsync(ct);
        Check(vr.Pid == validator.Process.Id && vr.Pid != ar.Pid && vr.Pid != br.Pid &&
            vr.Passed && vr.ObservedDigest == Digest(actual) && actual == "corrected result",
            "Independent result witness failed");
        var binding = b.Intent.Binding;
        var now = DateTimeOffset.UtcNow;
        var started = OperationLifecycle.Apply(OperationLifecycle.Initial(binding),
            new(binding, 1, OperationEventKind.Started, now), binding);
        var completed = OperationLifecycle.Apply(started.State,
            new(binding, 2, OperationEventKind.Completed, now.AddMilliseconds(1), vr.ObservedDigest), binding);
        Check(started.Applied && completed.Applied &&
            completed.State.Acceptance == OperationAcceptance.NotEvaluated,
            "Completion fabricated acceptance");
        var verifier = Guid.NewGuid();
        var admission = new OperationValidationAdmission(binding, actorB, verifier, vr.ObservedDigest, true);
        var report = new OperationValidationObservation(binding, 3, now.AddMilliseconds(2),
            verifier, vr.ObservedDigest, Digest("r7-verifier:" + vr.ObservedDigest), vr.Passed);
        Check(!OperationLifecycle.ValidateResult(completed.State, report with { ResultSha256 = Digest("wrong") },
            admission).Applied, "Wrong result validated");
        var accepted = OperationLifecycle.ValidateResult(completed.State, report, admission);
        Check(accepted.Applied && accepted.State.Acceptance == OperationAcceptance.Accepted,
            "Exact result validation missing");
        var link = new MissionEffectLink(binding, b.Intent.Revision, b.Intent.Terms, vr.ObservedDigest);
        Check(MissionUnderstandingProjection.Project(b.Intent, br.Events, accepted.State, link).Effect ==
            MissionEffectEvidence.ValidatorAcceptedForSuppliedLink, "Linked acceptance not projected");
        Console.WriteLine($"SupraChat R7 process teaming PASS ({_checks-before} checks; two overlapping deterministic actor processes; separate verifier process; synthetic owner only)");
    }
}
