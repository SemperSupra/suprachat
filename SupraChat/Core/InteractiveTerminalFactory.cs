using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using MiniPty;

namespace SupraChat.Core;

public interface IInteractiveTerminal
{
    Task<int> Completion { get; }
    bool Send(string input);
    void Resize(int columns, int rows);
    void Stop();
}

public sealed record TerminalRuntimeSnapshot(string Schema, string Os, string OsVersion, string Architecture,
    string Backend, bool Available, string Reason, bool NativeDependencyLoaded, DateTimeOffset ObservedAt);

/// <summary>One platform selection point; no shell is started by Observe.</summary>
public static class InteractiveTerminalFactory
{
    public static TerminalRuntimeSnapshot Observe()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unsupported";
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var available = false;
        var loaded = false;
        var backend = "unavailable";
        var reason = "This operating system has no supported terminal backend.";
        if (os == "windows")
        {
            backend = "windows-conpty";
            available = WindowsInteractiveTerminal.IsSupported;
            reason = available ? "The OS supplies ConPTY. Process launch is verified when requested."
                : "ConPTY requires Windows 10 build 17763 or later.";
            loaded = available;
        }
        else if (os is "linux" or "macos")
        {
            backend = "posix-minipty-1.7.1";
            try
            {
                loaded = NativeLibrary.TryLoad("libminipty_unix", typeof(Pty).Assembly,
                    DllImportSearchPath.SafeDirectories, out var library);
                if (loaded) NativeLibrary.Free(library);
            }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or TypeInitializationException)
            {
                loaded = false;
            }
            available = loaded && (architecture is "x64" or "arm64");
            reason = available ? "The packaged native PTY library loaded. Executable, native helper and process startup are verified when requested."
                : "The matching MiniPty native runtime is missing or incompatible. Repair the SupraChat installation.";
        }
        return new("suprachat-terminal-runtime/v1", os, Environment.OSVersion.VersionString, architecture,
            backend, available, reason, loaded, DateTimeOffset.UtcNow);
    }

    public static IInteractiveTerminal Start(TerminalLaunchSpec spec, int columns, int rows, Action<string> output)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(output);
        var runtime = Observe();
        if (!runtime.Available) throw new PlatformNotSupportedException(runtime.Reason);
        if (spec.RequiresExternalElevation)
            throw new InvalidOperationException("This launch requires an explicit elevated external-terminal handoff.");
        if (!Directory.Exists(spec.Directory)) throw new InvalidOperationException("The terminal startup directory is unavailable.");
        if (OperatingSystem.IsWindows())
        {
            var arguments = spec.ArgumentList is null ? spec.Arguments : TerminalLaunchPlanner.QuoteWindowsArguments(spec.ArgumentList);
            return new WindowsTerminalAdapter(new WindowsInteractiveTerminal(spec.Executable, arguments, spec.Directory,
                spec.Environment, columns, rows, output));
        }
        if (spec.ArgumentList is null && spec.Arguments.Length != 0)
            throw new InvalidOperationException("POSIX program launches require an argument array; Windows command-line strings cannot be reinterpreted.");
        return new PosixInteractiveTerminal(spec, columns, rows, output);
    }

    private sealed class WindowsTerminalAdapter(WindowsInteractiveTerminal terminal) : IInteractiveTerminal
    {
        public Task<int> Completion => terminal.Completion;
        public bool Send(string input) => terminal.Send(input);
        public void Resize(int columns, int rows) => terminal.Resize(columns, rows);
        public void Stop() => terminal.Stop();
    }
}

/// <summary>Thin adapter over MiniPty's native POSIX implementation; xterm remains the renderer.</summary>
internal sealed class PosixInteractiveTerminal : IInteractiveTerminal
{
    private readonly PtySession _session;
    private readonly Channel<string> _input = Channel.CreateBounded<string>(128);
    private readonly CancellationTokenSource _writes = new();
    private readonly CancellationTokenSource _reads = new();
    private readonly TaskCompletionSource<Exception> _stopFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopRequested;
    public Task<int> Completion { get; }

    internal PosixInteractiveTerminal(TerminalLaunchSpec spec, int columns, int rows, Action<string> output)
    {
        _session = Pty.Start(new PtyStartInfo
        {
            FileName = spec.Executable,
            Arguments = spec.ArgumentList ?? [],
            WorkingDirectory = spec.Directory,
            Environment = spec.Environment,
            InheritEnvironment = true,
            TerminalName = "xterm-256color",
            Size = new PtySize(Math.Clamp(columns, 10, 500), Math.Clamp(rows, 3, 200)),
            // Ordinary interactive shells may intentionally launch independent jobs.
            // A terminal is not an isolation boundary or a process-tree supervisor.
            KillProcessTree = false
        });
        var read = ReadOutputAsync(output);
        var write = WriteInputAsync();
        Completion = CompleteAsync(read, write);
    }

    public bool Send(string input) => Volatile.Read(ref _stopRequested) == 0 && _input.Writer.TryWrite(input);

    public void Resize(int columns, int rows)
    {
        if (_session.HasExited) return;
        try { _session.Resize(new PtySize(Math.Clamp(columns, 10, 500), Math.Clamp(rows, 3, 200))); }
        catch (ObjectDisposedException) when (_session.HasExited) { }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
        _input.Writer.TryComplete();
        CancelIfAlive(_writes);
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try
        {
            if (!_session.HasExited) _session.Kill(PtySignal.Hangup);
            try { await _session.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { if (!_session.HasExited) _session.Kill(); }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) when (_session.HasExited) { }
        catch (Exception error) { _stopFailure.TrySetResult(error); }
    }

    private async Task ReadOutputAsync(Action<string> output)
    {
        // StreamReader preserves UTF-8 decoder state across arbitrary PTY read boundaries.
        using var reader = new StreamReader(_session.Output, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), _reads.Token).ConfigureAwait(false)) > 0)
                output(new string(buffer, 0, count));
        }
        catch (OperationCanceledException) when (_reads.IsCancellationRequested) { }
    }

    private async Task WriteInputAsync()
    {
        try
        {
            await foreach (var value in _input.Reader.ReadAllAsync(_writes.Token).ConfigureAwait(false))
                await _session.WriteInputAsync(value, Encoding.UTF8, _writes.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_writes.IsCancellationRequested) { }
        catch (IOException) when (_session.HasExited) { }
    }

    private async Task<int> CompleteAsync(Task read, Task write)
    {
        try
        {
            // A failed reader/writer must not leave an unowned child running indefinitely.
            var exit = _session.WaitForExitAsync();
            _ = read.ContinueWith(_ => Stop(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _ = write.ContinueWith(_ => Stop(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (await Task.WhenAny(exit, _stopFailure.Task).ConfigureAwait(false) == _stopFailure.Task)
                throw new IOException("The terminal could not be stopped; native cleanup will be attempted.", await _stopFailure.Task.ConfigureAwait(false));
            var status = await exit.ConfigureAwait(false);
            _input.Writer.TryComplete();
            CancelIfAlive(_writes);
            await write.ConfigureAwait(false);
            try { await read.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                CancelIfAlive(_reads);
                throw new IOException("Terminal process exited, but output drain did not finish. The session is being closed.");
            }
            return status.ExitCode;
        }
        finally
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            _input.Writer.TryComplete();
            CancelIfAlive(_writes);
            CancelIfAlive(_reads);
            await _session.DisposeAsync().ConfigureAwait(false);
            _writes.Dispose();
            _reads.Dispose();
        }
    }

    private static void CancelIfAlive(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
