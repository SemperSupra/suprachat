using System.Text;
using System.Text.RegularExpressions;
using SupraChat.Core;

internal static class InteractiveTerminalChecks
{
    internal static async Task<int> RunAsync()
    {
        if (!WindowsInteractiveTerminal.IsSupported)
        {
            Console.WriteLine("INTERACTIVE_TERMINAL_NOT_APPLICABLE platform_has_no_conpty=true");
            return 0;
        }
        // Own a disposable shell, directory and history configuration. This tests
        // actual ConPTY keyboard behavior, not the user's shell startup files.
        var directory = Path.Combine(Path.GetTempPath(), "SupraChat-PTY-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "child"));
        const string completionMarker = "SC_COMPLETION_ACTUAL_FILE_CONTENT";
        File.WriteAllText(Path.Combine(directory, "suprachat-completion-unique.txt"), completionMarker);
        const string inheritedName = "SUPRACHAT_PTY_INHERITED_FIXTURE";
        const string removedName = "SUPRACHAT_PTY_REMOVED_FIXTURE";
        var oldInherited = Environment.GetEnvironmentVariable(inheritedName);
        var oldRemoved = Environment.GetEnvironmentVariable(removedName);
        Environment.SetEnvironmentVariable(inheritedName, "synthetic inherited");
        Environment.SetEnvironmentVariable(removedName, "synthetic remove");
        WindowsInteractiveTerminal? shell = null;
        var gate = new object();
        var output = new StringBuilder();
        var cursorQuery = 0;
        var checks = 0;
        string Text()
        {
            lock (gate)
                return Regex.Replace(output.ToString(), @"\x1b\[[0-?]*[ -/]*[@-~]", string.Empty);
        }
        async Task WaitFor(Func<string, bool> predicate, string check)
        {
            var end = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < end)
            {
                if (Interlocked.Exchange(ref cursorQuery, 0) != 0) shell?.Send("\x1b[1;1R");
                if (predicate(Text())) { checks++; Console.WriteLine("INTERACTIVE_TERMINAL_PASS " + check); return; }
                if (shell?.Completion.IsCompleted == true) break;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("INTERACTIVE_TERMINAL_FAILED_" + check);
        }
        void Send(string command)
        {
            if (shell?.Send(command) != true) throw new InvalidOperationException("INTERACTIVE_TERMINAL_INPUT_REFUSED");
        }
        try
        {
            var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var setup = "Import-Module PSReadLine; Set-PSReadLineOption -HistorySaveStyle SaveNothing -EditMode Windows; " +
                "function prompt { 'SC> ' }; Write-Output ('SC_'+'READY')";
            shell = new WindowsInteractiveTerminal(executable, "-NoLogo -NoProfile -NoExit -Command \"" + setup + "\"", directory,
                new Dictionary<string, string?> { [removedName] = null, ["SUPRACHAT_PTY_OVERRIDE_FIXTURE"] = "Grüße synthetic" },
                120, 30, text =>
                {
                    lock (gate)
                    {
                        output.Append(text);
                        if (output.Length > 256 * 1024) output.Remove(0, output.Length - 256 * 1024);
                    }
                    if (text.Contains("\x1b[6n", StringComparison.Ordinal)) Interlocked.Exchange(ref cursorQuery, 1);
                });
            await WaitFor(text => text.Contains("SC_READY", StringComparison.Ordinal), "real_shell_started");
            Send("Write-Output ('SC_HIS'+'TORY')\r");
            await WaitFor(text => Regex.Matches(text, "SC_HISTORY").Count == 1, "first_command_executed");
            Send("\x1b[A\r");
            await WaitFor(text => Regex.Matches(text, "SC_HISTORY").Count == 2, "up_arrow_recalls_and_runs_history");
            Send("Get-Content .\\suprachat-completion-u\t\r");
            await WaitFor(text => text.Contains(completionMarker, StringComparison.Ordinal), "tab_completes_real_file_name");
            Send("$global:SupraChatFixture='persisted'; Set-Location .\\child\r");
            Send("if ($global:SupraChatFixture -eq 'persisted' -and (Split-Path (Get-Location) -Leaf) -eq 'child') { Write-Output ('SC_STATE_'+'PERSISTED') }\r");
            await WaitFor(text => text.Contains("SC_STATE_PERSISTED", StringComparison.Ordinal), "state_and_directory_persist_between_commands");
            Send("if ($env:SUPRACHAT_PTY_INHERITED_FIXTURE -eq 'synthetic inherited' -and $null -eq $env:SUPRACHAT_PTY_REMOVED_FIXTURE -and $env:SUPRACHAT_PTY_OVERRIDE_FIXTURE -eq 'Grüße synthetic') { Write-Output ('SC_ENV_'+'CORRECT') }\r");
            await WaitFor(text => text.Contains("SC_ENV_CORRECT", StringComparison.Ordinal), "parent_environment_override_and_explicit_deletion");
            Send("exit\r");
            if (await shell.Completion.WaitAsync(TimeSpan.FromSeconds(15)) != 0)
                throw new InvalidOperationException("INTERACTIVE_TERMINAL_EXIT_FAILED");
            checks++;
            Console.WriteLine($"INTERACTIVE_TERMINAL_PASS cases={checks} conpty=true history=true completion=true persistent_state=true synthetic_only=true user_startup_profiles=false provider_contact=false");
            return 0;
        }
        finally
        {
            if (shell is not null)
            {
                shell.Stop();
                await shell.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Environment.SetEnvironmentVariable(inheritedName, oldInherited);
            Environment.SetEnvironmentVariable(removedName, oldRemoved);
            Directory.Delete(directory, recursive: true);
        }
    }
}
