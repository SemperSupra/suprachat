using System.Diagnostics;
using SupraChat.Core;

internal static class TerminalCommandArgumentChecks
{
    internal static async Task<int> RunAsync()
    {
        // A separate opt-in integration mode: only these fixed synthetic strings
        // enter the host shell. No provider, user files, profile or network access.
        string[] literals = ["double \" quote", "single ' quote", @"back\slash\", "$HOME `literal` $(literal)",
            "line one\nline two", "Grüße — ห้องสนทนา"];
        var windows = OperatingSystem.IsWindows();
        var command = windows
            ? "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false);\n" +
              string.Join("\n", literals.Select(value => "[Console]::WriteLine('" + value.Replace("'", "''") + "')")) +
              "\n[Console]::WriteLine($env:SUPRACHAT_SYNTHETIC_ARGUMENT_TEST)"
            : "printf '%s\\n' " + string.Join(" ", literals.Select(value => "'" + value.Replace("'", "'\"'\"'") + "'")) +
              "\nprintf '%s\\n' \"$SUPRACHAT_SYNTHETIC_ARGUMENT_TEST\"";
        var directory = Path.Combine(Path.GetTempPath(), "SupraChat argument test " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var info = SessionTerminalHost.BuildStartInfo(command, windows, directory,
                new Dictionary<string, string> { ["SUPRACHAT_SYNTHETIC_ARGUMENT_TEST"] = "synthetic value with spaces" });
            using var process = new Process { StartInfo = info };
            if (!process.Start()) throw new InvalidOperationException("SYNTHETIC_SHELL_START_FAILED");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var expected = string.Join("\n", literals) + "\nsynthetic value with spaces\n";
            var actual = (await output).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (process.ExitCode != 0 || (await error).Length != 0 || actual != expected)
                throw new InvalidOperationException("TERMINAL_ARGUMENT_BOUNDARY_FAILED");
            using var host = new SessionTerminalHost { WorkingDirectory = directory };
            var running = host.ExecuteCommandAsync(windows ? "Start-Sleep -Seconds 30" : "sleep 30");
            if (running.IsCompleted) throw new InvalidOperationException("SYNTHETIC_COMMAND_DID_NOT_START");
            host.Stop();
            if (await running.WaitAsync(TimeSpan.FromSeconds(10)) != -1 || host.IsRunning)
                throw new InvalidOperationException("COMMAND_STOP_COMPLETION_NOT_VERIFIED");
            Console.WriteLine("TERMINAL_ARGUMENT_BOUNDARY_PASS cases=9 terminal_execution=true synthetic_only=true provider_contact=false user_files=false");
            return 0;
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
