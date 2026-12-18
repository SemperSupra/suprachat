using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SupraChat.Core;

/// <summary>
/// Manages a paired local terminal runner bound to a session workbench.
/// Executes commands locally, captures stdout/stderr, and bridges cleanly
/// with TerminalTransferBridge for selective draft staging.
/// </summary>
public sealed class SessionTerminalHost : IDisposable
{
    private readonly object _lock = new();
    private CommandRun? _activeRun;
    private TerminalStatus _status = new(TerminalPhase.Ready);
    private bool _disposed;
    private readonly StringBuilder _consoleBuffer = new();
    private readonly StringBuilder _lastCommandOutput = new();
    private long _outputStartCursor;
    private const int MaxBufferLength = 256 * 1024; // 256 KiB console scrollback limit
    private static readonly TimeSpan StopObservationGrace = TimeSpan.FromSeconds(3);
    // The fixed bootstrap must receive both lines before it can execute user code.
    // The supervisor releases the second line only after confirming job membership.
    private static readonly string WindowsBootstrap = Convert.ToBase64String(Encoding.Unicode.GetBytes("""
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $terminalPayload = [Console]::ReadLine()
        if ($null -eq $terminalPayload -or [Console]::ReadLine() -cne 'run') { exit 125 }
        . ([scriptblock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($terminalPayload))))
        if ($?) { exit 0 }
        exit 1
        """));

    public event Action<string>? OutputReceived;
    public event Action<bool>? StateChanged;
    internal event Action? StatusChanged;

    internal enum TerminalPhase { Ready, Running, ScopeDraining, StopRequested, StopUnverified, LocalExitAfterStop, ScopeStopped, Exited, Failed }
    internal sealed record TerminalStatus(TerminalPhase Phase, int? ExitCode = null, bool CanStop = false,
        LocalTerminalObservation? Observation = null);
    private enum CompletionSignal { ProcessExit, StdoutEof, StderrEof }

    private sealed class CommandRun(Process process, OwnedTransportTrace? trace)
    {
        private readonly string _traceId = trace is null ? string.Empty : Guid.NewGuid().ToString("N");

        internal Process Process { get; } = process;
        internal WindowsOwnedProcessScope? Scope { get; set; }
        internal Task? StopAttempt { get; set; }
        internal bool StopFailed { get; set; }
        internal bool ExitAndOutputObserved { get; set; }
        internal bool ObservationFailed { get; set; }
        internal bool CleanupScheduled { get; set; }
        internal LocalTerminalObservation Observation { get; set; } = new(false, false, false);
        internal bool CanStop => (Scope is null ? !ExitAndOutputObserved : Observation.ScopeEmptyObserved != true) &&
            !CleanupScheduled && (StopAttempt is null || StopFailed);

        internal void Observe(TraceEventKind kind, TraceOutcome outcome) =>
            trace?.Record(TraceSurface.SessionTerminal, TraceAdapter.LocalProcess, TraceDirection.Local,
                kind, _traceId, outcome: outcome);
    }

    internal TerminalStatus Status
    {
        get { lock (_lock) return SnapshotStatus(); }
    }

    // Called with the host lock held so observations and command output share a snapshot.
    private TerminalStatus SnapshotStatus() => _activeRun is { } run
        ? _status with { CanStop = run.CanStop, Observation = run.Observation }
        : _status;

    // The slot stays busy through exit observation and output drainage.
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _activeRun is not null;
            }
        }
    }

    public string? LastCommand { get; private set; }
    public string LastOutput
    {
        get
        {
            lock (_lock)
            {
                return _lastCommandOutput.ToString();
            }
        }
    }

    public string FullScrollback
    {
        get
        {
            lock (_lock)
            {
                return _consoleBuffer.ToString();
            }
        }
    }

    internal sealed record CompletedExchange(string Command, string Output, bool OutputPartial,
        TerminalPhase Phase, int? ExitCode);

    internal CompletedExchange? ReadCompletedExchange()
    {
        lock (_lock)
        {
            if (_activeRun is not null || LastCommand is not { } command ||
                _status.Phase is not (TerminalPhase.Exited or TerminalPhase.LocalExitAfterStop or TerminalPhase.ScopeStopped))
                return null;

            var retained = Math.Min(_lastCommandOutput.Length, LocalInteractionLog.TextLimit);
            if (retained < _lastCommandOutput.Length && retained > 0 &&
                char.IsHighSurrogate(_lastCommandOutput[retained - 1]))
                retained--;
            return new(command, _lastCommandOutput.ToString(0, retained),
                _outputStartCursor != 0 || retained < _lastCommandOutput.Length, _status.Phase, _status.ExitCode);
        }
    }

    internal (TerminalStatus Status, LocalTerminalOutput? Output) ReadOutput(long cursor)
    {
        lock (_lock)
        {
            var start = Math.Max(cursor, _outputStartCursor);
            var end = _outputStartCursor + _lastCommandOutput.Length;
            if (cursor < 0 || start > end) return (SnapshotStatus(), null);
            var index = (int)(start - _outputStartCursor);
            if (index > 0 && index < _lastCommandOutput.Length &&
                char.IsHighSurrogate(_lastCommandOutput[index - 1]) && char.IsLowSurrogate(_lastCommandOutput[index]))
                return (SnapshotStatus(), null);
            var count = Math.Min(LocalSessionsControl.OutputLimit, _lastCommandOutput.Length - index);
            if (index + count < _lastCommandOutput.Length && count > 0 &&
                char.IsHighSurrogate(_lastCommandOutput[index + count - 1]))
                count--;
            var next = start + count;
            return (SnapshotStatus(), new(start, next, cursor < start, next < end, _lastCommandOutput.ToString(index, count)));
        }
    }

    public string WorkingDirectory { get; set; } = Directory.GetCurrentDirectory();

    public Task<int> ExecuteCommandAsync(string command, CancellationToken externalCt = default) =>
        ExecuteCommandAsync(command, trace: null, externalCt: externalCt);

    internal async Task<int> ExecuteCommandAsync(string command, OwnedTransportTrace? trace,
        CancellationToken externalCt = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command cannot be empty", nameof(command));

        CommandRun run;
        bool started = false;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRun is not null)
                throw new InvalidOperationException("A command is already executing in this paired terminal.");
            if (externalCt.IsCancellationRequested) return -1;

            LastCommand = command;
            _lastCommandOutput.Clear();
            _outputStartCursor = 0;
            AppendToBuffer($"\n> {command}\n");

            var isWindows = OperatingSystem.IsWindows();
            var shell = isWindows ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe") : "bash";
            var args = isWindows
                ? "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                    $"& ([scriptblock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{WindowsBootstrap}'))))"
                : $"-c \"{command.Replace("\"", "\\\"")}\"";

            var resolvedDir = Directory.Exists(WorkingDirectory) ? WorkingDirectory : Directory.GetCurrentDirectory();

            var psi = new ProcessStartInfo(shell, args)
            {
                WorkingDirectory = resolvedDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            };

            run = new(new Process { StartInfo = psi }, trace);
            run.Process.Exited += (_, _) => MarkCompletion(run, CompletionSignal.ProcessExit);
            run.Process.OutputDataReceived += (_, e) => RecordOutput(run, e.Data, CompletionSignal.StdoutEof);
            run.Process.ErrorDataReceived += (_, e) => RecordOutput(run, e.Data, CompletionSignal.StderrEof);
            try
            {
                if (!externalCt.IsCancellationRequested)
                {
                    run.Observe(TraceEventKind.Request, TraceOutcome.Requested);
                    if (OperatingSystem.IsWindows())
                        StartWindowsShell(run);
                    else
                        StartProcess(run.Process);
                    started = true;
                    _activeRun = run;
                    _status = new(TerminalPhase.Running);
                    run.Observe(TraceEventKind.Response, TraceOutcome.Observed);
                }
            }
            catch (Exception ex)
            {
                AppendToBuffer($"\n[Terminal execution error: {ex.Message}]\n");
                _status = new(TerminalPhase.Failed);
                run.Observe(TraceEventKind.Error, TraceOutcome.Observed);
            }
        }

        if (!started)
        {
            if (OperatingSystem.IsWindows()) run.Scope?.Dispose();
            run.Process.Dispose();
            StatusChanged?.Invoke();
            return -1;
        }
        StateChanged?.Invoke(true);
        StatusChanged?.Invoke();
        using var cancellation = externalCt.Register(() => RequestStop(run));
        try
        {
            run.Process.EnableRaisingEvents = true;
            if (run.Process.HasExited) MarkCompletion(run, CompletionSignal.ProcessExit);
            run.Process.BeginOutputReadLine();
            run.Process.BeginErrorReadLine();
            if (OperatingSystem.IsWindows())
                await ReleaseWindowsShellAsync(run.Process.StandardInput, command, externalCt).ConfigureAwait(false);
            else
                run.Process.StandardInput.Close();
            // With both asynchronous readers started, this waits for the exact
            // process to exit and for both redirected streams to reach EOF.
            await run.Process.WaitForExitAsync().ConfigureAwait(false);
            return await FinishAsync(run, run.Process.ExitCode).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                AppendToBuffer($"\n[Terminal execution error: {ex.Message}]\n");
                run.ObservationFailed = true;
                _status = new(TerminalPhase.StopUnverified);
                run.Observe(TraceEventKind.CaptureGap, TraceOutcome.Unknown);
            }
            ReleaseFailedObservationOnDispose();
            StatusChanged?.Invoke();
            return -1;
        }
    }

    private static void StartProcess(Process process)
    {
        if (!process.Start()) throw new InvalidOperationException("The terminal could not start a process.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void StartWindowsShell(CommandRun run)
    {
        run.Scope = new WindowsOwnedProcessScope();
        StartProcess(run.Process);
        try { run.Scope.AttachBlockedRoot(run.Process.SafeHandle); }
        catch
        {
            // No payload has been sent. Closing stdin also releases a bootstrap
            // that cannot be assigned to a job on this host.
            run.Process.StandardInput.Close();
            throw;
        }
    }

    private static async Task ReleaseWindowsShellAsync(StreamWriter input, string command, CancellationToken cancellation)
    {
        try
        {
            using (input)
            {
                if (cancellation.IsCancellationRequested) return;
                await input.WriteLineAsync(Convert.ToBase64String(Encoding.Unicode.GetBytes(command))).ConfigureAwait(false);
                if (!cancellation.IsCancellationRequested)
                    await input.WriteLineAsync("run").ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The shell can be stopped while it awaits input. Its exit and job
            // still need observation even if the delivery pipe broke.
        }
    }

    private void MarkCompletion(CommandRun run, CompletionSignal signal)
    {
        lock (_lock)
        {
            if (_activeRun != run) return;
            var before = run.Observation;
            var after = signal switch
            {
                CompletionSignal.ProcessExit => before with { ProcessExitObserved = true },
                CompletionSignal.StdoutEof => before with { StdoutEofObserved = true },
                CompletionSignal.StderrEof => before with { StderrEofObserved = true },
                _ => throw new ArgumentOutOfRangeException(nameof(signal))
            };
            if (after == before) return;
            run.Observation = after;
        }
        StatusChanged?.Invoke();
    }

    private void RecordOutput(CommandRun run, string? data, CompletionSignal endOfStream)
    {
        if (data is null)
        {
            MarkCompletion(run, endOfStream);
            return;
        }
        var line = endOfStream == CompletionSignal.StderrEof ? "[stderr] " + data : data;
        lock (_lock)
        {
            if (_activeRun != run) return;
            AppendToBuffer(line + Environment.NewLine);
            _lastCommandOutput.AppendLine(line);
        }
        OutputReceived?.Invoke(line);
    }

    private async Task<int> FinishAsync(CommandRun run, int exitCode)
    {
        Task? pendingStop;
        lock (_lock)
        {
            run.ExitAndOutputObserved = true;
            run.Observation = run.Observation with { ProcessExitObserved = true };
        }
        if (OperatingSystem.IsWindows() && run.Scope is { } scope)
        {
            run.Process.Dispose();
            await ObserveEmptyScopeAsync(run, scope).ConfigureAwait(false);
        }
        lock (_lock)
        {
            pendingStop = run.StopAttempt;
        }
        if (pendingStop is not null) await pendingStop.ConfigureAwait(false);

        lock (_lock)
        {
            var phase = pendingStop is null ? TerminalPhase.Exited
                : run.Observation.ScopeEmptyObserved == true ? TerminalPhase.ScopeStopped
                : TerminalPhase.LocalExitAfterStop;
            _status = new(phase, exitCode, Observation: run.Observation);
            run.Observe(TraceEventKind.Completed, TraceOutcome.Observed);
            _activeRun = null;
        }
        if (OperatingSystem.IsWindows()) run.Scope?.Dispose();
        run.Process.Dispose();
        StateChanged?.Invoke(false);
        StatusChanged?.Invoke();
        return pendingStop is null ? exitCode : -1;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task ObserveEmptyScopeAsync(CommandRun run, WindowsOwnedProcessScope scope)
    {
        while (true)
        {
            bool statusChanged;
            lock (_lock)
            {
                if (scope.ReadActiveProcessCount() == 0)
                {
                    run.Observation = run.Observation with { ScopeEmptyObserved = true };
                    return;
                }
                statusChanged = run.Observation.ScopeEmptyObserved is null;
                run.Observation = run.Observation with { ScopeEmptyObserved = false };
                if (run.StopAttempt is null) _status = new(TerminalPhase.ScopeDraining);
            }
            if (statusChanged) StatusChanged?.Invoke();
            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        }
    }

    public void Stop() => RequestStop(null);

    private void RequestStop(CommandRun? expected)
    {
        CommandRun run;
        Task stopAttempt;
        lock (_lock)
        {
            if (_activeRun is not { CanStop: true } current ||
                expected is not null && current != expected)
                return;
            run = current;
            if (!run.ObservationFailed) _status = new(TerminalPhase.StopRequested);
            run.StopFailed = false;
            run.Observe(TraceEventKind.Cancelled, TraceOutcome.Requested);
            stopAttempt = run.StopAttempt = Task.Run(() => SignalStop(run));
        }
        _ = MarkStopUnverifiedAfterGraceAsync(run, stopAttempt);
        StatusChanged?.Invoke();
    }

    private async Task MarkStopUnverifiedAfterGraceAsync(CommandRun run, Task stopAttempt)
    {
        await Task.Delay(StopObservationGrace).ConfigureAwait(false);
        lock (_lock)
        {
            if (_activeRun != run || run.StopAttempt != stopAttempt || _status.Phase != TerminalPhase.StopRequested)
                return;
            _status = new(TerminalPhase.StopUnverified);
            run.Observe(TraceEventKind.Cancelled, TraceOutcome.Unknown);
        }
        StatusChanged?.Invoke();
    }

    private void SignalStop(CommandRun run)
    {
        try
        {
            if (OperatingSystem.IsWindows() && run.Scope is { } scope)
                scope.RequestStop();
            else if (!run.Process.HasExited)
                run.Process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or AggregateException)
        {
            lock (_lock)
            {
                if (_activeRun != run || (run.Scope is null && run.ExitAndOutputObserved) ||
                    run.Observation.ScopeEmptyObserved == true) return;
                run.StopFailed = true;
                if (_status.Phase != TerminalPhase.StopUnverified)
                    run.Observe(TraceEventKind.Cancelled, TraceOutcome.Unknown);
                _status = new(TerminalPhase.StopUnverified);
            }
            StatusChanged?.Invoke();
        }
    }

    public void ClearScrollback()
    {
        lock (_lock)
        {
            _consoleBuffer.Clear();
            _outputStartCursor += _lastCommandOutput.Length;
            _lastCommandOutput.Clear();
        }
        OutputReceived?.Invoke("\x1Bc"); // ANSI terminal clear signal
    }

    private void AppendToBuffer(string text)
    {
        _consoleBuffer.Append(text);
        if (_consoleBuffer.Length > MaxBufferLength)
        {
            _consoleBuffer.Remove(0, _consoleBuffer.Length - MaxBufferLength);
        }
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        Stop();
        ReleaseFailedObservationOnDispose();
    }

    private void ReleaseFailedObservationOnDispose()
    {
        CommandRun cleanup;
        Task pendingStop;
        lock (_lock)
        {
            if (!_disposed || _activeRun is not { ObservationFailed: true, CleanupScheduled: false } run ||
                run.StopAttempt is not { } stopAttempt)
                return;
            // Only a disposed host can release an unverified process handle.
            // Wait for the scoped stop worker to finish using that handle first.
            run.CleanupScheduled = true;
            cleanup = run;
            pendingStop = stopAttempt;
        }
        _ = DisposeRunAfterStopAsync(cleanup, pendingStop);
    }

    private static async Task DisposeRunAfterStopAsync(CommandRun run, Task stopAttempt)
    {
        try { await stopAttempt.ConfigureAwait(false); }
        finally
        {
            if (OperatingSystem.IsWindows()) run.Scope?.Dispose();
            run.Process.Dispose();
        }
    }
}
