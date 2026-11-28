using System;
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
    private Process? _activeProcess;
    private CancellationTokenSource? _activeCts;
    private readonly StringBuilder _consoleBuffer = new();
    private readonly StringBuilder _lastCommandOutput = new();
    private const int MaxBufferLength = 256 * 1024; // 256 KiB console scrollback limit

    public event Action<string>? OutputReceived;
    public event Action<bool>? StateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _activeProcess is not null && !_activeProcess.HasExited;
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

    public string WorkingDirectory { get; set; } = Directory.GetCurrentDirectory();
    internal string? StartupDirectory { get; set; }
    internal IReadOnlyDictionary<string, string>? EnvironmentOverrides { get; set; }

    public async Task<int> ExecuteCommandAsync(string command, CancellationToken externalCt = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command cannot be empty", nameof(command));

        CancellationTokenSource linkedCts;
        Process process;

        lock (_lock)
        {
            if (_activeProcess is not null && !_activeProcess.HasExited)
                throw new InvalidOperationException("A command is already executing in this paired terminal.");

            if (StartupDirectory is not null && !Directory.Exists(StartupDirectory))
                throw new InvalidOperationException("The workspace startup directory is unavailable. Update workspace settings before running a command.");

            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            linkedCts = _activeCts;

            LastCommand = command;
            _lastCommandOutput.Clear();
            AppendToBuffer($"\n> {command}\n");

            var resolvedDir = StartupDirectory ??
                (Directory.Exists(WorkingDirectory) ? WorkingDirectory : Directory.GetCurrentDirectory());
            var psi = BuildStartInfo(command, OperatingSystem.IsWindows(), resolvedDir, EnvironmentOverrides);

            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _activeProcess = process;
        }

        var started = false;
        StateChanged?.Invoke(true);

        try
        {
            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data is not null)
                {
                    lock (_lock)
                    {
                        AppendToBuffer(e.Data + Environment.NewLine);
                        _lastCommandOutput.AppendLine(e.Data);
                    }
                    OutputReceived?.Invoke(e.Data);
                }
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data is not null)
                {
                    lock (_lock)
                    {
                        AppendToBuffer("[stderr] " + e.Data + Environment.NewLine);
                        _lastCommandOutput.AppendLine("[stderr] " + e.Data);
                    }
                    OutputReceived?.Invoke("[stderr] " + e.Data);
                }
            };

            started = process.Start();
            if (!started) throw new InvalidOperationException("The command process did not start.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var reg = linkedCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { /* Ignore race on exit */ }
            });

            await process.WaitForExitAsync(linkedCts.Token);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            lock (_lock) AppendToBuffer("\n[Command cancelled by operator]\n");
            return -1;
        }
        catch (Exception ex)
        {
            lock (_lock) AppendToBuffer($"\n[Terminal execution error: {ex.Message}]\n");
            return -1;
        }
        finally
        {
            // Cancelling a wait is not proof that the process has exited. Keep
            // completion pending until the owned process is actually gone;
            // application shutdown can then await this exact task safely.
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            lock (_lock)
            {
                if (ReferenceEquals(_activeProcess, process)) _activeProcess = null;
            }
            process.Dispose();
            StateChanged?.Invoke(false);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            try
            {
                _activeCts?.Cancel();
                if (_activeProcess is not null && !_activeProcess.HasExited)
                {
                    _activeProcess.Kill(entireProcessTree: true);
                }
            }
            catch { /* Ignore */ }
        }
    }

    public void ClearScrollback()
    {
        lock (_lock)
        {
            _consoleBuffer.Clear();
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

    internal static ProcessStartInfo BuildStartInfo(string command, bool windows, string directory,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        var info = new ProcessStartInfo(windows ? "powershell.exe" : "bash")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (windows)
        {
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-ExecutionPolicy");
            info.ArgumentList.Add("Bypass");
            info.ArgumentList.Add("-Command");
        }
        else info.ArgumentList.Add("-c");
        // The shell source is one argument. Re-quoting it would change quotes,
        // backslashes and multiline snippets before the selected shell sees it.
        info.ArgumentList.Add(command);
        if (environmentOverrides is not null)
            foreach (var (key, value) in environmentOverrides) info.Environment[key] = value;
        return info;
    }

    public void Dispose()
    {
        Stop();
        _activeCts?.Dispose();
        _activeProcess?.Dispose();
    }
}
