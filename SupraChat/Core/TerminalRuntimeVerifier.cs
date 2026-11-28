using System.Text;
using System.Text.RegularExpressions;

namespace SupraChat.Core;

public sealed record TerminalRuntimeVerificationReceipt(string Schema, bool Passed, TerminalRuntimeSnapshot Runtime,
    bool ProcessStarted, bool MarkerObserved, bool ExitObserved, int? ExitCode, bool OwnedDirectoryRemoved,
    string? FailureCode, bool LateCleanupPending)
{
    public bool ElevationRequested => false;
    public bool UserStartupFilesRequested => false;
    public bool RawOutputExported => false;
}

/// <summary>A fixed, benign native PTY check for the actual packaged executable.</summary>
public static class TerminalRuntimeVerifier
{
    private const string Marker = "SUPRACHAT_NATIVE_PTY_RUNTIME_OK";

    public static async Task<TerminalRuntimeVerificationReceipt> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var runtime = InteractiveTerminalFactory.Observe();
        var directory = Path.Combine(Path.GetTempPath(), "SupraChat-Runtime-Verify-" + Guid.NewGuid().ToString("N"));
        var gate = new object();
        var output = new StringBuilder();
        var overflow = false;
        var started = false;
        var markerObserved = false;
        var exitObserved = false;
        var removed = false;
        var lateCleanup = false;
        int? exitCode = null;
        string? failure = null;
        IInteractiveTerminal? terminal = null;
        Task<IInteractiveTerminal>? starting = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (!runtime.Available) failure = "PTY_RUNTIME_UNAVAILABLE";
            else
            {
                Directory.CreateDirectory(directory);
                var executable = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                string[] arguments = OperatingSystem.IsWindows() ? ["/d", "/c", "echo " + Marker]
                    : ["-c", "printf '" + Marker + "\\n'"];
                var environment = OperatingSystem.IsWindows() ? null : new Dictionary<string, string?> { ["ENV"] = null, ["BASH_ENV"] = null };
                var plan = TerminalLaunchPlanner.PlanProgram(executable, arguments, directory, environment);
                if (!plan.CanStartEmbedded) failure = "NATIVE_FIXTURE_PLAN_REFUSED";
                else
                {
                    starting = Task.Run(() => InteractiveTerminalFactory.Start(plan.Spec!, 100, 24, value =>
                    {
                        lock (gate)
                        {
                            if (output.Length + value.Length > 4096) overflow = true;
                            var keep = Math.Min(value.Length, 4096 - output.Length);
                            if (keep > 0) output.Append(value.AsSpan(0, keep));
                        }
                    }));
                    terminal = await starting.WaitAsync(deadline.Token).ConfigureAwait(false);
                    started = true;
                    exitCode = await terminal.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
                    exitObserved = true;
                    lock (gate)
                    {
                        var text = Regex.Replace(output.ToString(), @"\x1b\[[0-?]*[ -/]*[@-~]", string.Empty);
                        text = Regex.Replace(text, @"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", string.Empty);
                        markerObserved = !overflow && text.Trim() == Marker;
                    }
                    if (exitCode != 0) failure = "NATIVE_FIXTURE_NONZERO_EXIT";
                    else if (!markerObserved) failure = "NATIVE_FIXTURE_MARKER_MISMATCH";
                }
            }
        }
        catch (OperationCanceledException)
        { failure = cancellationToken.IsCancellationRequested ? "VERIFICATION_CANCELED" : "VERIFICATION_TIMEOUT"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or PlatformNotSupportedException)
        { failure = "NATIVE_FIXTURE_START_OR_IO_FAILED"; }
        finally
        {
            if (terminal is null && starting?.IsCompletedSuccessfully == true)
            { terminal = starting.Result; started = true; }
            if (terminal is not null)
            {
                try
                {
                    terminal.Stop();
                    exitCode = await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    exitObserved = true;
                }
                catch (Exception) { failure ??= "NATIVE_FIXTURE_CLEANUP_UNVERIFIED"; }
            }
            else if (starting is { IsCompleted: false })
            {
                // A native start cannot be forcibly canceled safely. Retain responsibility
                // for a late result while reporting that cleanup is not yet verified.
                lateCleanup = true;
                _ = CleanupLateStartAsync(starting, directory);
            }
            if (!lateCleanup)
            {
                try
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory);
                    removed = !Directory.Exists(directory);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { failure ??= "OWNED_DIRECTORY_CLEANUP_FAILED"; }
            }
        }
        return new("suprachat-terminal-runtime-verification/v1",
            failure is null && started && markerObserved && exitObserved && exitCode == 0 && removed && !lateCleanup,
            runtime, started, markerObserved, exitObserved, exitCode, removed, failure, lateCleanup);
    }

    private static async Task CleanupLateStartAsync(Task<IInteractiveTerminal> starting, string directory)
    {
        try
        {
            var terminal = await starting.ConfigureAwait(false);
            terminal.Stop();
            await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception) { }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
