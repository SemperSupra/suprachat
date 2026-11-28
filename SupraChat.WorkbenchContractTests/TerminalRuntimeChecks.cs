using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SupraChat.Core;

internal static class TerminalRuntimeChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Require(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("TERMINAL_RUNTIME_FAILED_" + name);
            checks++;
        }
        var runtime = new TerminalRuntimeSnapshot("suprachat-terminal-runtime/v1", "linux", "synthetic", "x64",
            "synthetic-pty", true, "synthetic runtime", true, DateTimeOffset.UnixEpoch);
        (string Path, string Source)[] candidates =
        [
            ("relative/bash", "PATH"), ("/missing", "/etc/shells"), ("/bin/bash", "/etc/shells"),
            ("/usr/bin/bash", "PATH"), ("/bin/sh", "/etc/shells"), ("/bin/zsh", "SHELL-environment")
        ];
        bool Exists(string value) => value is "/bin/bash" or "/usr/bin/bash" or "/bin/sh" or "/bin/zsh";
        string Canonical(string value) => value switch
        {
            "/bin/bash" or "/usr/bin/bash" => "/usr/bin/bash#bash",
            "/bin/sh" => "/usr/bin/bash#sh",
            _ => value
        };
        TerminalProfileCatalog Catalog(string? preferred, TerminalRuntimeSnapshot? observed = null) =>
            PosixShellDiscovery.Build(candidates, preferred, observed ?? runtime, isExecutable: Exists,
                canonicalize: Canonical, elevationAvailable: true);
        var catalog = Catalog("/bin/zsh");
        Require(catalog.Profiles.Count == 3, "only_executable_absolute_shells_and_alias_deduplication");
        Require(catalog.Profiles.Single(profile => profile.Name == "zsh").IsDefault, "shell_environment_preference");
        Require(catalog.Profiles.Any(profile => profile.Name == "sh") && catalog.Profiles.Any(profile => profile.Name == "bash"),
            "invoked_shell_name_semantics_preserved");
        Require(catalog.Profiles.All(profile => profile.ArgumentList!.SequenceEqual(["-i"])), "linux_ordinary_interactive_startup");
        Require(catalog.Profiles.All(profile => profile.ElevationAvailable), "observed_native_elevation_capability");
        Require(Catalog(null).Profiles.Single(profile => profile.IsDefault).Name == "bash", "linux_default_when_shell_unset");
        var mac = Catalog(null, runtime with { Os = "macos" });
        Require(mac.Profiles.Single(profile => profile.IsDefault).Name == "zsh" &&
            mac.Profiles.All(profile => profile.ArgumentList!.SequenceEqual(["-l", "-i"])), "macos_default_and_login_startup");
        Require(catalog.Profiles.Select(profile => profile.Id).SequenceEqual(Catalog("/bin/zsh").Profiles.Select(profile => profile.Id)),
            "stable_discovery_ids");
        var absentRuntime = Catalog(null, runtime with { Available = false, NativeDependencyLoaded = false, Reason = "fixture missing" });
        Require(absentRuntime.Profiles.All(profile => !profile.Available) && !absentRuntime.InteractiveSupported &&
            absentRuntime.Notices.Any(notice => notice.Code == "PTY_RUNTIME_UNAVAILABLE"), "missing_native_runtime_reported");
        var empty = PosixShellDiscovery.Build([], null, runtime);
        Require(empty.Profiles.Count == 0 && empty.Notices.Any(notice => notice.Code == "NO_EXECUTABLE_SHELL"), "no_invented_shell");
        Require(JsonSerializer.Serialize(catalog.Describe()).Contains("launches_processes\":false", StringComparison.Ordinal),
            "discovery_is_observation_only");

        Require(TerminalLaunchPlanner.QuoteWindowsArguments(["simple", "two words", ""]) == "simple \"two words\" \"\"", "windows_argument_boundaries");
        Require(TerminalLaunchPlanner.QuoteWindowsArgument("a\"b") == "\"a\\\"b\"", "windows_embedded_quote");
        Require(TerminalLaunchPlanner.QuoteWindowsArgument("C:\\two words\\") == "\"C:\\two words\\\\\"", "windows_trailing_backslash");
        Require(TerminalLaunchPlanner.QuoteWindowsArgument("a\\\"b") == "\"a\\\\\\\"b\"", "windows_slash_before_quote");

        var native = InteractiveTerminalFactory.Observe();
        Require(native.Os == (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unsupported"),
            "runtime_os_observed");
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("Missing fixture executable.");
        var plan = TerminalLaunchPlanner.PlanProgram(program, ["synthetic-secret-argument"],
            environment: new Dictionary<string, string?> { ["SYNTHETIC_SECRET_ENV"] = "synthetic-secret-value" });
        Require(plan.CanStartEmbedded == native.Available && !plan.CanHandoffElevated, "program_plan_matches_runtime");
        Require(!JsonSerializer.Serialize(plan.Describe()).Contains("synthetic-secret", StringComparison.Ordinal), "plan_excludes_argument_and_environment_values");
        Require(TerminalNativeElevation.Launch(plan).Outcome == "ELEVATION_PLAN_REFUSED", "ordinary_plan_cannot_request_elevation");
        Require(!TerminalLaunchPlanner.PlanProgram("suprachat-no-such-program-000000", []).CanStartEmbedded, "missing_program_refused");
        Require(!TerminalLaunchPlanner.PlanProgram(program, ["bad\0argument"]).CanStartEmbedded, "nul_argument_refused");
        Require(!TerminalLaunchPlanner.PlanProgram(program, Enumerable.Repeat("x", 257).ToArray()).CanStartEmbedded, "argument_count_bounded");
        Require(!TerminalLaunchPlanner.PlanProgram(program, [], "relative-directory").CanStartEmbedded, "relative_directory_refused");
        Require(!TerminalLaunchPlanner.PlanProgram(program, [], environment: new Dictionary<string, string?> { ["BAD=KEY"] = "x" }).CanStartEmbedded,
            "invalid_environment_key_refused");
        var elevatedEnvironment = TerminalLaunchPlanner.PlanProgram(program, [], environment: new Dictionary<string, string?> { ["SYNTHETIC"] = "x" }, elevated: true);
        Require(!elevatedEnvironment.CanStartEmbedded && !elevatedEnvironment.CanHandoffElevated && elevatedEnvironment.RequiresElevation,
            "elevated_environment_not_silently_discarded");
        var profile = new TerminalLaunchProfile("fixture", "Fixture", "synthetic", false, false, true, null, [])
        { Platform = native.Os, Executable = program, ArgumentList = [], RequiresElevation = true, ElevationAvailable = true };
        var required = TerminalLaunchPlanner.PlanProfile(profile);
        Require(!required.CanStartEmbedded && !required.CanHandoffElevated && required.RequiresElevation, "required_elevation_no_silent_downgrade");
        Require(!TerminalLaunchPlanner.PlanProfile(profile with { Platform = "different-os" }, elevated: true).CanStartEmbedded,
            "cross_os_profile_not_reinterpreted");
        if (OperatingSystem.IsWindows())
        {
            var elevated = TerminalLaunchPlanner.PlanProgram(program, [], elevated: true);
            Require(elevated.CanHandoffElevated && !elevated.CanStartEmbedded && elevated.Spec!.RequiresExternalElevation &&
                elevated.Delivery == "external-native-uac", "windows_elevation_is_explicit_external_handoff");
            Require(!TerminalLaunchPlanner.PlanProgram(program, [], environment: new Dictionary<string, string?>
                { ["PATH"] = "a", ["path"] = "b" }).CanStartEmbedded, "windows_environment_case_ambiguity_refused");
        }
        else
        {
            var elevated = TerminalLaunchPlanner.PlanProgram(program, ["--version"], elevated: true);
            var sudo = PosixShellDiscovery.ResolveExecutable("sudo");
            Require(elevated.CanStartEmbedded == (native.Available && sudo is not null) && !elevated.CanHandoffElevated,
                "posix_elevation_depends_on_native_sudo_and_pty");
            if (elevated.CanStartEmbedded)
                Require(elevated.Spec!.Executable == sudo && elevated.Spec.ArgumentList!.SequenceEqual(["--", program, "--version"]),
                    "sudo_has_no_password_or_policy_bypass_flags");
        }

        var windowsHost = new TerminalProfileDiscoveryHost
        {
            SystemDirectory = @"C:\Windows\System32", UserDirectory = @"C:\Users\Synthetic",
            FileExists = _ => true, GetEnvironmentVariable = _ => null
        };
        var imported = TerminalProfileCatalog.Build(windowsHost,
            """{"profiles":[{"name":"Admin","commandline":"cmd.exe","elevate":true}]}""");
        var admin = imported.Profiles.Single(value => value.Imported);
        Require(admin.RequiresElevation && admin.ElevationAvailable && !admin.Available && admin.Executable is not null,
            "elevated_import_preserves_launch_configuration");
        var duplicated = TerminalProfileCatalog.Build(windowsHost,
            """{"profiles":[{"name":"Admin","commandline":"cmd.exe","elevate":true},{"name":"Admin","commandline":"cmd.exe","elevate":true}]}""");
        Require(duplicated.Profiles.Where(value => value.Imported).All(value => !value.Available && !value.ElevationAvailable),
            "ambiguous_identity_cannot_bypass_via_elevation");
        Console.WriteLine($"TERMINAL_RUNTIME_CHECKS_PASS cases={checks} launches_processes=false elevation_requested=false synthetic_only=true");
        return checks;
    }

    internal static async Task<int> RunPosixAsync()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Console.WriteLine("POSIX_TERMINAL_NOT_APPLICABLE platform_has_no_posix_backend=true");
            return 0;
        }
        var runtime = InteractiveTerminalFactory.Observe();
        if (!runtime.Available) throw new InvalidOperationException("POSIX_TERMINAL_RUNTIME_UNAVAILABLE: " + runtime.Reason);
        var bash = PosixShellDiscovery.ResolveExecutable("bash") ?? throw new InvalidOperationException("POSIX_TERMINAL_BASH_MISSING");
        var printf = PosixShellDiscovery.ResolveExecutable("printf") ?? throw new InvalidOperationException("POSIX_TERMINAL_PRINTF_MISSING");
        var directory = Path.Combine(Path.GetTempPath(), "SupraChat-POSIX-PTY-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "child"));
        const string inheritedName = "SUPRACHAT_POSIX_INHERITED_FIXTURE";
        const string removedName = "SUPRACHAT_POSIX_REMOVED_FIXTURE";
        const string completionMarker = "SC_COMPLETION_ACTUAL_FILE_CONTENT";
        var previousInherited = Environment.GetEnvironmentVariable(inheritedName);
        var previousRemoved = Environment.GetEnvironmentVariable(removedName);
        Environment.SetEnvironmentVariable(inheritedName, "synthetic inherited");
        Environment.SetEnvironmentVariable(removedName, "synthetic remove");
        File.WriteAllText(Path.Combine(directory, "suprachat-completion-unique.txt"), completionMarker);
        var startup = Path.Combine(directory, "fixture.bashrc");
        var inputrc = Path.Combine(directory, "fixture.inputrc");
        File.WriteAllText(startup, "PS1='SC> '\nHISTSIZE=200\nHISTCONTROL=\nset -o emacs\nprintf 'SC_%s\\n' READY\n");
        File.WriteAllText(inputrc, "set editing-mode emacs\nset enable-bracketed-paste off\n\"\\e[A\": previous-history\n\"\\t\": complete\n");
        var checks = 0;
        var gate = new object();
        var buffer = new StringBuilder();
        IInteractiveTerminal? terminal = null;
        void Output(string value) { lock (gate) buffer.Append(value); }
        string Text() { lock (gate) return Regex.Replace(buffer.ToString(), @"\x1b\[[0-?]*[ -/]*[@-~]", string.Empty); }
        void Pass(string name) { checks++; Console.WriteLine("POSIX_TERMINAL_PASS " + name); }
        async Task WaitFor(Func<string, bool> predicate, string check)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate(Text())) { Pass(check); return; }
                if (terminal?.Completion.IsCompleted == true) break;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("POSIX_TERMINAL_FAILED_" + check);
        }
        void Send(string input)
        {
            if (terminal?.Send(input) != true) throw new InvalidOperationException("POSIX_TERMINAL_INPUT_REFUSED");
        }
        async Task StopOwned()
        {
            if (terminal is null) return;
            terminal.Stop();
            await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            terminal = null;
        }
        try
        {
            var plan = TerminalLaunchPlanner.PlanProgram(bash, ["--noprofile", "--rcfile", startup, "-i"], directory,
                new Dictionary<string, string?>
                {
                    ["HOME"] = directory, ["HISTFILE"] = Path.Combine(directory, "synthetic-history"), ["INPUTRC"] = inputrc,
                    [removedName] = null, ["SUPRACHAT_POSIX_OVERRIDE_FIXTURE"] = "Grüße 日本語 🚀"
                });
            if (!plan.CanStartEmbedded) throw new InvalidOperationException("POSIX_TERMINAL_PLAN_REFUSED: " + plan.BlockingReason);
            terminal = InteractiveTerminalFactory.Start(plan.Spec!, 120, 30, Output);
            await WaitFor(text => text.Contains("SC_READY", StringComparison.Ordinal), "actual_bash_started_with_isolated_startup_file");
            Send("printf 'SC_HIS%s\\n' TORY\r");
            await WaitFor(text => Regex.Matches(text, "SC_HISTORY").Count == 1, "first_command_executed");
            Send("\x1b[A\r");
            await WaitFor(text => Regex.Matches(text, "SC_HISTORY").Count == 2, "up_arrow_recalls_and_runs_history");
            Send("cat ./suprachat-completion-u\t\r");
            await WaitFor(text => text.Contains(completionMarker, StringComparison.Ordinal), "tab_completes_real_file_name");
            Send("sc_fixture=persisted; cd child\r");
            Send("test \"$sc_fixture\" = persisted && test \"${PWD##*/}\" = child && printf 'SC_STATE_%s\\n' PERSISTED\r");
            await WaitFor(text => text.Contains("SC_STATE_PERSISTED", StringComparison.Ordinal), "state_and_directory_persist_between_commands");
            Send("test \"$SUPRACHAT_POSIX_INHERITED_FIXTURE\" = 'synthetic inherited' && test -z \"${SUPRACHAT_POSIX_REMOVED_FIXTURE+x}\" && test \"$SUPRACHAT_POSIX_OVERRIDE_FIXTURE\" = 'Grüße 日本語 🚀' && printf 'SC_ENV_%s\\n' CORRECT\r");
            await WaitFor(text => text.Contains("SC_ENV_CORRECT", StringComparison.Ordinal), "parent_environment_override_and_explicit_deletion");
            Send("printf 'SC_UTF8_%s\\n' 'Grüße_日本語_🚀'\r");
            await WaitFor(text => text.Contains("SC_UTF8_Grüße_日本語_🚀", StringComparison.Ordinal), "unicode_input_and_output");
            terminal.Resize(101, 37);
            Send("printf 'SC_SIZE_%s\\n' \"$(stty size)\"\r");
            await WaitFor(text => text.Contains("SC_SIZE_37 101", StringComparison.Ordinal), "native_pty_resize_observed_by_child");
            Send("exit 23\r");
            if (await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(15)) != 23)
                throw new InvalidOperationException("POSIX_TERMINAL_EXIT_STATUS_INCORRECT");
            if (terminal.Send("ignored")) throw new InvalidOperationException("POSIX_TERMINAL_POST_EXIT_INPUT_ACCEPTED");
            Pass("real_exit_status_and_input_closed");
            await StopOwned();

            lock (gate) buffer.Clear();
            var cliArguments = new[] { "%s|%s|%s|%s", "two words", "a\"b\\c", "; $(not-a-command)", "日本語 🚀" };
            var cli = TerminalLaunchPlanner.PlanProgram(printf, cliArguments, directory);
            if (!cli.CanStartEmbedded) throw new InvalidOperationException("POSIX_PROGRAM_PLAN_REFUSED");
            terminal = InteractiveTerminalFactory.Start(cli.Spec!, 100, 30, Output);
            if (await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(15)) != 0 ||
                Text() != "two words|a\"b\\c|; $(not-a-command)|日本語 🚀")
                throw new InvalidOperationException("POSIX_PROGRAM_ARGUMENT_VECTOR_CORRUPTED");
            Pass("arbitrary_cli_argument_vector_without_shell_reinterpretation");
            await StopOwned();

            lock (gate) buffer.Clear();
            // A single owned process ignores HUP. Stop must observe its forced exit,
            // without using a child process that could escape into a new process group.
            var stop = TerminalLaunchPlanner.PlanProgram(bash,
                ["--noprofile", "--norc", "-c", "trap '' HUP; printf 'SC_STOP_PID_%s\\n' \"$$\"; while :; do :; done"], directory);
            terminal = InteractiveTerminalFactory.Start(stop.Spec!, 100, 30, Output);
            await WaitFor(text => Regex.IsMatch(text, @"SC_STOP_PID_\d+"), "owned_stop_fixture_started");
            var pid = int.Parse(Regex.Match(Text(), @"SC_STOP_PID_(\d+)").Groups[1].Value);
            terminal.Stop();
            await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited) throw new InvalidOperationException("POSIX_TERMINAL_STOP_PROCESS_STILL_RUNNING");
            }
            catch (ArgumentException) { }
            Pass("stop_observes_owned_process_exit_after_hangup_is_ignored");
            await StopOwned();
            Console.WriteLine($"POSIX_TERMINAL_CHECKS_PASS cases={checks} backend={runtime.Backend} os={runtime.Os} history=true completion=true resize=true unicode=true arbitrary_cli=true owned_exit=true elevation_requested=false synthetic_only=true user_startup_profiles=false");
            return 0;
        }
        finally
        {
            try { await StopOwned(); }
            finally
            {
                Environment.SetEnvironmentVariable(inheritedName, previousInherited);
                Environment.SetEnvironmentVariable(removedName, previousRemoved);
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
