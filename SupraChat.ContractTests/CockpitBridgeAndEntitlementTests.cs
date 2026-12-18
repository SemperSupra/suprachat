using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.ContractTests;

public static class CockpitBridgeAndEntitlementTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        // ====================================================================
        // 1. Subscription Entitlement Guardrails
        // ====================================================================

        // A. Permitted subscription route (/v1/responses) with CHAT intent
        var chatResult = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "CHAT",
            storeParameter: false);

        Require(chatResult.Admitted, "Standard CHAT request on /v1/responses must be admitted");
        Require(chatResult.EntitlementTier == EntitlementGuard.SubscriptionTier, "Entitlement tier must be SUBSCRIPTION_CHAT");
        Require(!chatResult.WorkSpendIncurred, "Zero Work spend required for subscription CHAT");
        Require(chatResult.Reason == "PERMITTED_SUBSCRIPTION_CHAT_NO_WORK_SPEND", "Reason mismatch for permitted CHAT");
        Require(!string.IsNullOrEmpty(chatResult.AuditReceiptId), "Audit receipt ID must be generated");

        // B. Disallowed route -> REFUSED
        var invalidRoute = EntitlementGuard.Evaluate(
            route: "/v1/work/task-runner",
            intent: "CHAT",
            storeParameter: false);

        Require(!invalidRoute.Admitted, "Disallowed route must be refused");
        Require(invalidRoute.Reason == "REFUSED_ROUTE_NOT_PERMITTED_UNDER_SUBSCRIPTION", "Reason mismatch for invalid route");

        // C. store: true forbidden under subscription guardrails -> REFUSED
        var storeTrueResult = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "CHAT",
            storeParameter: true);

        Require(!storeTrueResult.Admitted, "store: true must be refused under subscription guardrails");
        Require(storeTrueResult.Reason == "REFUSED_STORE_TRUE_FORBIDDEN_UNDER_SUBSCRIPTION", "Reason mismatch for store: true");

        // D. Outbound Work-pool billing headers stripped and sanitized
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer test-token",
            ["OpenAI-Organization-Work-Pool"] = "pool-enterprise-alpha",
            ["X-OpenAI-Work-Context"] = "ctx-456"
        };

        var headerResult = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "CHAT",
            storeParameter: false,
            headers: headers);

        Require(headerResult.Admitted, "Sanitized CHAT request must be admitted");
        Require(headerResult.ForbiddenHeadersBlocked.Count == 2, "Both forbidden Work headers must be detected and blocked");
        Require(!headers.ContainsKey("OpenAI-Organization-Work-Pool"), "Work-pool header must be stripped from outbound dictionary");
        Require(!headers.ContainsKey("X-OpenAI-Work-Context"), "Work-context header must be stripped from outbound dictionary");
        Require(headers.ContainsKey("Authorization"), "Legitimate Authorization header must be preserved");

        // E. Unconsented WORK intent -> REFUSED (Zero Work spend)
        var unapprovedWork = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "WORK",
            storeParameter: false);

        Require(!unapprovedWork.Admitted, "Unapproved WORK intent must be refused");
        Require(unapprovedWork.Reason == "REFUSED_WORK_INTENT_REQUIRES_OPERATOR_APPROVAL", "Work refusal reason mismatch");
        Require(!unapprovedWork.WorkSpendIncurred, "No Work spend must be incurred on refusal");

        // F. Confirmed operator work lease -> ADMITTED
        var nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var confirmedLease = new BrowserExperienceModePolicy.HostWorkLease(
            Type: "EXPLICIT_HOST_WORK_LEASE",
            Session: "session-operator-1",
            Epoch: 1,
            Confirmed: true,
            Expires: nowSeconds + 300);

        var approvedWork = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "WORK",
            storeParameter: false,
            operatorWorkLease: confirmedLease,
            nowUnixSeconds: nowSeconds);

        Require(approvedWork.Admitted, "Explicitly confirmed operator work lease must be admitted");
        Require(approvedWork.WorkSpendIncurred, "Work spend flag must be accurately recorded on approved lease");
        Require(approvedWork.EntitlementTier == EntitlementGuard.WorkTier, "Entitlement tier must be METERED_WORK_CREDITS");

        // G. Expired operator work lease -> REFUSED
        var expiredLease = new BrowserExperienceModePolicy.HostWorkLease(
            Type: "EXPLICIT_HOST_WORK_LEASE",
            Session: "session-operator-1",
            Epoch: 1,
            Confirmed: true,
            Expires: nowSeconds - 300);

        var expiredResult = EntitlementGuard.Evaluate(
            route: "/v1/responses",
            intent: "WORK",
            storeParameter: false,
            operatorWorkLease: expiredLease,
            nowUnixSeconds: nowSeconds);

        Require(!expiredResult.Admitted, "Expired operator work lease must be refused");

        // ====================================================================
        // 2. Terminal Transfer Bridge & Granular Selection
        // ====================================================================

        // A. ANSI escape sequence stripping
        var ansiRaw = "\x1B[31mError:\x1B[0m Process exited with \x1B[1mcode 1\x1B[0m\r\n";
        var ansiClean = TerminalTransferBridge.StripAnsi(ansiRaw);
        Require(ansiClean == "Error: Process exited with code 1\r\n", "ANSI stripping failed: " + ansiClean);

        // B. Markdown code block extraction
        var markdownSample = @"
Here are two separate commands to run:

```bash
git fetch origin
git status
```

And to verify tests:
```powershell
dotnet test
```
";
        var snippets = TerminalTransferBridge.ExtractCodeSnippets(markdownSample);
        Require(snippets.Count == 2, "Expected 2 code snippets, got " + snippets.Count);
        Require(snippets[0].Language == "bash", "Snippet 1 language mismatch");
        Require(snippets[0].Lines.Count == 2, "Snippet 1 line count mismatch");
        Require(snippets[0].Lines[0] == "git fetch origin", "Snippet 1 line 1 mismatch");
        Require(snippets[1].Language == "powershell", "Snippet 2 language mismatch");
        Require(snippets[1].Lines[0] == "dotnet test", "Snippet 2 line 1 mismatch");

        // C. Secret redaction filter
        var textWithSecret = "API call failed with token sk-abcdef1234567890abcdef12345678 and Bearer eyJhbGciOiJIUzI1NiJ9";
        var redacted = TerminalTransferBridge.RedactSecrets(textWithSecret);
        Require(!redacted.Contains("sk-abcdef1234567890abcdef12345678"), "Raw OpenAI secret must be redacted");
        Require(redacted.Contains("[REDACTED_SECRET]"), "Secret replacement token missing");

        // D. Last command output extraction from terminal buffer
        var bufferSample = @"
PS C:\Users\Mark\Projects> git status
On branch main
Your branch is up to date with 'origin/main'.
nothing to commit, working tree clean
PS C:\Users\Mark\Projects> 
";
        var execBlock = TerminalTransferBridge.ExtractLastCommandOutput(bufferSample);
        Require(execBlock.Command == "git status", "Command extraction mismatch: " + execBlock.Command);
        Require(execBlock.Output.Contains("working tree clean"), "Command stdout missing");
        Require(!execBlock.ContainsError, "Clean status should not report error");

        // E. Error detection in terminal output
        var errorBuffer = @"
PS C:\Users\Mark\Projects> dotnet run --invalid
Unhandled exception: System.InvalidOperationException: Command not found
PS C:\Users\Mark\Projects> 
";
        var errorBlock = TerminalTransferBridge.ExtractLastCommandOutput(errorBuffer);
        Require(errorBlock.ContainsError, "Error pattern must be detected");

        // F. Format output for chat
        var formatted = TerminalTransferBridge.FormatTerminalOutputForChat("git status", "working tree clean", 0);
        Require(formatted.Contains("Command: `git status`"), "Formatted command header missing");
        Require(formatted.Contains("Exit Code: `0`"), "Formatted exit code missing");
        Require(formatted.Contains("```terminal-output"), "Terminal output markdown block missing");

        // G. Error trace extraction
        var stackTraceBuffer = @"
Unhandled exception: System.NullReferenceException: Object reference not set to an instance of an object.
   at SupraChat.Core.Example.Run() in C:\Projects\Example.cs:line 42
   at Program.Main(String[] args) in C:\Projects\Program.cs:line 10
";
        var extractedTrace = TerminalTransferBridge.ExtractErrorTrace(stackTraceBuffer);
        Require(extractedTrace.Contains("NullReferenceException"), "Error trace must capture exception line");
        Require(extractedTrace.Contains("line 42"), "Error trace must capture call stack frame");

        // H. Sensitive token detection
        Require(TerminalTransferBridge.ContainsSensitiveTokens("bearer sk-123456789012345678901234"), "Must detect OpenAI secret token");
        Require(!TerminalTransferBridge.ContainsSensitiveTokens("public static void Main()"), "Safe text must not report sensitive tokens");

        // ====================================================================
        // 3. SessionTerminalHost Execution & State Checks
        // ====================================================================
        using var terminalHost = new SessionTerminalHost();
        using var terminalTrace = new LocalTraceController();
        Require(!terminalHost.IsRunning, "Terminal host must be initially idle");
        Require(terminalHost.Status.Observation is null, "Idle terminal has no command observation");
        var exit = await terminalHost.ExecuteCommandAsync("echo test-cockpit-terminal", terminalTrace.Binding);
        Require(exit == 0, "Echo command exit code must be 0, got " + exit);
        Require(terminalHost.LastOutput.Contains("test-cockpit-terminal"), "LastOutput must contain echoed text");
        Require(terminalHost.LastCommand == "echo test-cockpit-terminal", "LastCommand mismatch");
        Require(!terminalHost.IsRunning, "Terminal host must return to idle state after completion");
        Require(terminalHost.Status.Observation is { ProcessExitObserved: true, StdoutEofObserved: true, StderrEofObserved: true },
            "Natural completion retains shell exit and both stream end observations");

        terminalHost.ClearScrollback();
        Require(string.IsNullOrEmpty(terminalHost.LastOutput), "LastOutput must be empty after ClearScrollback");

        if (OperatingSystem.IsWindows()) await VerifyWindowsScopeAfterOutputAsync();
        Require(ReadTrace(terminalTrace).Events.Count == 0, "Terminal metadata starts off");
        terminalTrace.Execute("start");
        await VerifyStopAfterShellExitAsync(terminalHost, terminalTrace);
        await VerifyTerminalStopAsync(terminalHost, terminalTrace);
        var events = ReadTrace(terminalTrace).Events;
        var runs = events.GroupBy(e => e.StreamId).ToArray();
        Require(runs.Length == 2 && runs.All(run => run.Key is { Length: 64 }) &&
            events.All(e => e.ProviderSurface == TraceSurface.SessionTerminal &&
                e.Adapter == TraceAdapter.LocalProcess && e.Direction == TraceDirection.Local &&
                e.ObservedOrigin == TraceOrigin.Unknown && e.ByteCount == 0 && e.Status is null),
            "Terminal trace must use two opaque run IDs and typed local lifecycle fields");
        var stopSequence = new[]
        {
            (TraceEventKind.Request, TraceOutcome.Requested), (TraceEventKind.Response, TraceOutcome.Observed),
            (TraceEventKind.Cancelled, TraceOutcome.Requested), (TraceEventKind.Completed, TraceOutcome.Observed)
        };
        var interrupted = runs[1].Select(e => (e.EventKind, e.Outcome)).ToArray();
        var lateStopSequence = stopSequence.Take(3).Append((TraceEventKind.Cancelled, TraceOutcome.Unknown)).Append(stopSequence[^1]);
        Require(interrupted.SequenceEqual(stopSequence) || interrupted.SequenceEqual(lateStopSequence),
            "A repeated stop must record one request and one observed completion");
        var export = terminalTrace.Execute("export").GetRawText();
        Require(!export.Contains("terminal-stop-fixture-ready") && !export.Contains("Write-Output") &&
            !export.Contains("sleep") && terminalTrace.Binding.RecorderFailures == 0,
            "Terminal trace must exclude command and output text");
        Console.WriteLine("TERMINAL_LIFECYCLE_METADATA_PASS capture_off=true separate_attempts=2 exit_and_drain=true command_output_exported=false");

        return;
    }

    private static TracePage ReadTrace(LocalTraceController trace) =>
        trace.Execute("read").GetProperty("page").Deserialize<TracePage>(TraceNormalizer.JsonOptions) ??
        throw new InvalidOperationException("Trace page missing");

    private static async Task VerifyStopAfterShellExitAsync(SessionTerminalHost terminalHost, LocalTraceController trace)
    {
        var processes = new TaskCompletionSource<(int Shell, int Descendant)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopUnverified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drain = new ManualResetEventSlim();
        void HoldOutput(string line)
        {
            var ids = line.Split(':');
            if (ids.Length != 2 || !int.TryParse(ids[0], out var shell) ||
                !int.TryParse(ids[1], out var descendant) || shell <= 0 || descendant <= 0) return;
            processes.TrySetResult((shell, descendant));
            drain.Wait(TimeSpan.FromSeconds(20));
        }
        void ObserveUnverifiedStop()
        {
            if (terminalHost.Status.Phase == SessionTerminalHost.TerminalPhase.StopUnverified)
                stopUnverified.TrySetResult();
        }

        Process? descendantProcess = null;
        var command = OperatingSystem.IsWindows() ? WindowsDetachedChildCommand()
            : "sleep 40 </dev/null >/dev/null 2>&1 & echo $$:$!";

        try
        {
            terminalHost.OutputReceived += HoldOutput;
            terminalHost.StatusChanged += ObserveUnverifiedStop;
            var executing = terminalHost.ExecuteCommandAsync(command, trace.Binding);
            try
            {
                var ids = await processes.Task.WaitAsync(TimeSpan.FromSeconds(20));
                descendantProcess = Process.GetProcessById(ids.Descendant);
                Process? shell;
                try { shell = Process.GetProcessById(ids.Shell); }
                catch (ArgumentException) { shell = null; } // The shell already exited.
                using (shell)
                    if (shell is not null) await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Require(terminalHost.IsRunning && !executing.IsCompleted, "An exited shell must retain its slot while output is pending");
                terminalHost.Stop();
                await stopUnverified.Task.WaitAsync(TimeSpan.FromSeconds(12));
                Require(terminalHost.Status is { Phase: SessionTerminalHost.TerminalPhase.StopUnverified, CanStop: false,
                        Observation: { ProcessExitObserved: true, StdoutEofObserved: false } } &&
                    terminalHost.IsRunning && !executing.IsCompleted,
                    "Observed shell exit must stay distinct from pending output and keep the replacement fence");
                Require(terminalHost.ReadOutput(0).Status.Observation ==
                    terminalHost.Status.Observation, "Paged output sees the same held-drain observation");
                bool refused = false;
                try { await terminalHost.ExecuteCommandAsync("echo shell-first-replacement-must-refuse"); }
                catch (InvalidOperationException) { refused = true; }
                Require(refused, "Unverified output completion must fence a replacement command");
                var beforeDrain = ReadTrace(trace).Events;
                Require(beforeDrain.Count == 4 && beforeDrain[^1] is
                    { EventKind: TraceEventKind.Cancelled, Outcome: TraceOutcome.Unknown } &&
                    beforeDrain.All(e => e.EventKind != TraceEventKind.Completed),
                    "A shell exit with pending output must remain unverified in telemetry");
            }
            finally
            {
                drain.Set();
                terminalHost.OutputReceived -= HoldOutput;
                terminalHost.StatusChanged -= ObserveUnverifiedStop;
            }
            if (OperatingSystem.IsWindows())
            {
                await descendantProcess!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                descendantProcess.Dispose();
                descendantProcess = null;
            }
            Require(await executing.WaitAsync(TimeSpan.FromSeconds(20)) == -1 &&
                terminalHost.Status is
                    { Observation: { ProcessExitObserved: true, StdoutEofObserved: true, StderrEofObserved: true } } &&
                terminalHost.Status.Phase == ObservedStopPhase && !terminalHost.IsRunning,
                "The stop completes only after shell exit and output drainage");
            Require(OperatingSystem.IsWindows()
                ? terminalHost.Status.Observation?.ScopeEmptyObserved == true
                : descendantProcess is { HasExited: false } && terminalHost.Status.Observation?.ScopeEmptyObserved is null,
                "Local shell completion and descendant shutdown require separate evidence");
            var afterDrain = ReadTrace(trace).Events;
            Require(afterDrain.Count == 5 && afterDrain[^1] is
                { EventKind: TraceEventKind.Completed, Outcome: TraceOutcome.Observed } &&
                afterDrain.All(e => e.StreamId == afterDrain[0].StreamId),
                "Exit and drained output must close only the witnessed attempt");
            Console.WriteLine(OperatingSystem.IsWindows()
                ? "TERMINAL_JOB_STOP_PASS root_exited=true streams_drained=true descendant_exited=true"
                : "TERMINAL_LOCAL_EXIT_ONLY_PASS root_exited=true streams_drained=true descendant_alive=true");
        }
        finally
        {
            using (descendantProcess)
            {
                if (descendantProcess is { HasExited: false }) descendantProcess.Kill();
                if (OperatingSystem.IsWindows() && descendantProcess is not null &&
                    !descendantProcess.WaitForExit(5000))
                    throw new InvalidOperationException("Disposable descendant cleanup did not complete");
            }
        }
    }

    private static SessionTerminalHost.TerminalPhase ObservedStopPhase => OperatingSystem.IsWindows()
        ? SessionTerminalHost.TerminalPhase.ScopeStopped : SessionTerminalHost.TerminalPhase.LocalExitAfterStop;

    private static string WindowsDetachedChildCommand()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Fixture process path unavailable");
        static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
        var assembly = string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? " " + Quote(typeof(CockpitBridgeAndEntitlementTests).Assembly.Location) : "";
        // The test apphost creates the child with handle inheritance disabled.
        return $"$child = & {Quote(executable)}{assembly} --synthetic-terminal-detached-child; " +
            "if ($LASTEXITCODE -ne 0) { exit 91 }; Write-Output ($PID.ToString() + ':' + $child)";
    }

    private static async Task VerifyWindowsScopeAfterOutputAsync()
    {
        using var unrelated = new SessionTerminalHost();
        using var owned = new SessionTerminalHost();
        var unrelatedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descendantId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        unrelated.OutputReceived += line =>
        {
            if (line == "unrelated-job-ready") unrelatedStarted.TrySetResult();
        };
        owned.StatusChanged += () =>
        {
            if (owned.Status.Phase == SessionTerminalHost.TerminalPhase.ScopeDraining)
                draining.TrySetResult();
        };
        owned.OutputReceived += line =>
        {
            var ids = line.Split(':');
            if (ids.Length == 2 && int.TryParse(ids[0], out _) && int.TryParse(ids[1], out var child))
                descendantId.TrySetResult(child);
        };
        var unrelatedRun = unrelated.ExecuteCommandAsync("Write-Output 'unrelated-job-ready'; Start-Sleep -Seconds 40");
        await unrelatedStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var ownedRun = owned.ExecuteCommandAsync(WindowsDetachedChildCommand());
        await draining.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Require(owned.Status is { CanStop: true, Observation:
            { ProcessExitObserved: true, StdoutEofObserved: true, StderrEofObserved: true, ScopeEmptyObserved: false } }
            && !ownedRun.IsCompleted, "A live descendant retains the Windows slot and Stop after shell exit and both EOFs");
        bool refused = false;
        try { await owned.ExecuteCommandAsync("Write-Output 'replacement-must-refuse'"); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "A live owned descendant fences replacement after both EOFs");
        var childId = await descendantId.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var child = Process.GetProcessById(childId))
        {
            Require(!child.HasExited, "The retained slot corresponds to a real live descendant");
            owned.Stop();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Require(await ownedRun.WaitAsync(TimeSpan.FromSeconds(10)) == -1 &&
            owned.Status is { Phase: SessionTerminalHost.TerminalPhase.ScopeStopped,
                Observation.ScopeEmptyObserved: true } &&
            !unrelatedRun.IsCompleted && unrelated.Status.Observation?.ProcessExitObserved == false,
            "Stop verifies the owned job while a separate terminal job stays live");
        unrelated.Stop();
        Require(await unrelatedRun.WaitAsync(TimeSpan.FromSeconds(10)) == -1, "The unrelated fixture cleans up independently");
        var exitCode = await owned.ExecuteCommandAsync("""
            Write-Output 'quoted "content"'
            [Console]::Error.WriteLine('fixed diagnostic')
            exit 17
            """).WaitAsync(TimeSpan.FromSeconds(10));
        Require(exitCode == 17 && owned.LastOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Order().SequenceEqual(new[] { "[stderr] fixed diagnostic", "quoted \"content\"" }.Order()),
            "The Windows bootstrap preserves multiline commands, separate streams, and an explicit exit code");
        Console.WriteLine("TERMINAL_JOB_SCOPE_FENCE_PASS both_eof_before_stop=true unrelated_job_survived=true");
    }

    private static async Task VerifyTerminalStopAsync(SessionTerminalHost terminalHost, LocalTraceController trace)
    {
        const string marker = "terminal-stop-fixture-ready";
        var inertWait = OperatingSystem.IsWindows()
            ? $"Write-Output {marker}; Start-Sleep -Seconds 45"
            : $"echo {marker}; sleep 45";
        var outputReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drain = new ManualResetEventSlim();
        void HoldOutput(string line)
        {
            if (line != marker) return;
            outputReady.TrySetResult();
            drain.Wait(TimeSpan.FromSeconds(20));
        }

        terminalHost.OutputReceived += HoldOutput;
        var executing = terminalHost.ExecuteCommandAsync(inertWait, trace.Binding);
        try
        {
            await outputReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            terminalHost.Stop();
            terminalHost.Stop();
            Require(terminalHost.Status.Phase == SessionTerminalHost.TerminalPhase.StopRequested &&
                terminalHost.IsRunning && !executing.IsCompleted, "Stop request must leave the terminal busy while output is pending");

            var refused = false;
            try { await terminalHost.ExecuteCommandAsync("echo terminal-stop-must-refuse"); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused && terminalHost.LastCommand == inertWait, "A stop request must fence replacement commands");
        }
        finally
        {
            drain.Set();
            terminalHost.OutputReceived -= HoldOutput;
        }

        Require(await executing.WaitAsync(TimeSpan.FromSeconds(20)) == -1, "The stop must interrupt the inert wait");
        Require(terminalHost.Status.Phase == ObservedStopPhase &&
            !terminalHost.IsRunning && terminalHost.LastOutput.Contains(marker),
            "The local command must finish and retain drained output before the slot is released");

        Require(await terminalHost.ExecuteCommandAsync("echo terminal-after-observed-stop") == 0 &&
            terminalHost.Status.Phase == SessionTerminalHost.TerminalPhase.Exited &&
            terminalHost.LastOutput.Contains("terminal-after-observed-stop"),
            "An independently completed stop must permit the next command with its own output");

        Require(await terminalHost.ExecuteCommandAsync("echo cancelled-terminal-must-not-start", new CancellationToken(true)) == -1 &&
            terminalHost.LastCommand == "echo terminal-after-observed-stop",
            "An already-cancelled run must skip launch and keep the previous command");

        var disposalReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        terminalHost.OutputReceived += line => { if (line == marker) disposalReady.TrySetResult(); };
        var disposing = terminalHost.ExecuteCommandAsync(inertWait);
        await disposalReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
        terminalHost.Dispose();
        terminalHost.Dispose();
        Require(await disposing.WaitAsync(TimeSpan.FromSeconds(20)) == -1 &&
            terminalHost.Status.Phase == ObservedStopPhase,
            "Disposal must request stop and allow local observation to finish");
        var disposedRefused = false;
        try { await terminalHost.ExecuteCommandAsync("echo disposed-terminal-must-refuse"); }
        catch (ObjectDisposedException) { disposedRefused = true; }
        Require(disposedRefused, "A disposed terminal must refuse new commands");
        Console.WriteLine("Terminal local stop checks PASS (shell-first deadline, late output drainage, replacement fence, disposal; synthetic child only)");
    }
}
