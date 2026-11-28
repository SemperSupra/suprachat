using System.Text.Json;
using SupraChat.Core;

internal static class TerminalProfileChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Require(bool value, string caseName)
        {
            ++checks;
            if (!value) throw new InvalidOperationException("TERMINAL_PROFILE_CHECK_FAILED: " + caseName);
        }
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", @"C:\Windows\System32\cmd.exe",
            @"C:\Windows\System32\wsl.exe", @"C:\Program Files\PowerShell\7\pwsh.exe", @"C:\Program Files\Git\bin\bash.exe"
        };
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Tools;C:\Program Files\PowerShell\7", ["USERPROFILE"] = @"C:\Users\Synthetic",
            ["ProgramFiles"] = @"C:\Program Files", ["SystemRoot"] = @"C:\Windows"
        };
        var host = new TerminalProfileDiscoveryHost
        {
            SystemDirectory = @"C:\Windows\System32", UserDirectory = @"C:\Users\Synthetic",
            FileExists = files.Contains, GetEnvironmentVariable = name => variables.GetValueOrDefault(name),
            WslDistributionNames = ["Ubuntu", "Debian"]
        };
        TerminalProfileCatalog Parse(string json) => TerminalProfileCatalog.Build(host, json);
        TerminalLaunchProfile Profile(string json) => Parse(json).Profiles.First(profile => profile.Imported);
        var fallback = TerminalProfileCatalog.Build(host, null);
        Require(fallback.Profiles.Count == 7, "installed shell and distro enumeration");
        Require(fallback.Profiles.Single(profile => profile.Id == "builtin:cmd").Arguments == "", "cmd AutoRun not suppressed");
        Require(fallback.Profiles.Where(profile => profile.Id.Contains("powershell")).All(profile =>
            !profile.Arguments.Contains("NoProfile") && !profile.Arguments.Contains("ExecutionPolicy")), "interactive profiles retained");
        Require(fallback.DefaultProfileId == "builtin:windows-powershell" && !fallback.DefaultProfileConfigured, "builtin default only without configured default");
        Require(TerminalProfileCatalog.WslProfileGuid("Ubuntu") == new Guid("2c4de342-38b7-51cf-b940-2309a097f518"), "independent known Microsoft Ubuntu GUID");

        const string settings = """
        {
          // Windows Terminal JSONC, including trailing commas.
          "defaultProfile": "{11111111-1111-1111-1111-111111111111}",
          "profiles": {
            "defaults": { "startingDirectory": "%USERPROFILE%\\Projects", "font": { "face": "Cascadia Code" } },
            "list": [
              { "guid": "{11111111-1111-1111-1111-111111111111}", "name": "PowerShell custom",
                "commandline": "\"%ProgramFiles%\\PowerShell\\7\\pwsh.exe\" -NoLogo -NoExit -Command \"Write-Output 'two words'\"", },
              { "guid": "{22222222-2222-2222-2222-222222222222}", "name": "Hidden", "commandline": "cmd.exe", "hidden": true }
            ],
          },
        }
        """;
        var catalog = Parse(settings);
        var custom = catalog.Profiles.Single(profile => profile.Imported);
        Require(custom.Name == "PowerShell custom" && custom.Available, "JSONC visible profile");
        Require(custom.Executable == @"C:\Program Files\PowerShell\7\pwsh.exe", "expanded explicit executable");
        Require(custom.Arguments == "-NoLogo -NoExit -Command \"Write-Output 'two words'\"", "raw remaining arguments preserved");
        Require(custom.StartingDirectory == @"C:\Users\Synthetic\Projects", "defaults inherited and expanded");
        Require(custom.IsDefault && catalog.DefaultProfileId == custom.Id && catalog.DefaultProfileConfigured, "configured GUID default");
        Require(custom.Notices.Any(notice => notice.Code == "PROFILE_SETTINGS_NOT_IMPORTED") && catalog.Notices.Any(notice => notice.Code == "PARTIAL_IMPORT"), "partial compatibility explicit");
        Require(!catalog.Profiles.Any(profile => profile.Name == "Hidden"), "hidden import excluded");
        var hiddenKnown = Parse("""{"profiles":[{"guid":"{0caa0dad-35be-5f56-a8ff-afceeeaa6101}","name":"Command Prompt","hidden":true}]}""");
        Require(!hiddenKnown.Profiles.Any(profile => profile.Id == "builtin:cmd" || profile.Imported), "hidden known identity is not revived as builtin alias");
        Require(Parse(settings.Replace("{11111111-1111-1111-1111-111111111111}\",\n  \"profiles\"", "PowerShell custom\",\n  \"profiles\"", StringComparison.Ordinal)).DefaultProfileId == custom.Id, "stable identity on reread");
        var namedDefault = Parse("""{"defaultProfile":"Named","profiles":[{"name":"Named","commandline":"cmd.exe"}]}""");
        Require(namedDefault.Profiles.Single(profile => profile.Imported).IsDefault, "name default and legacy array supported");

        var wsl = Profile("""{"profiles":{"list":[{"guid":"{2c4de342-38b7-51cf-b940-2309a097f518}","name":"Renamed display","source":"Windows.Terminal.Wsl"}]}}""");
        Require(wsl.Available && wsl.Arguments == "--distribution \"Ubuntu\"", "WSL mapping uses installed identity not renamed display");
        Require(wsl.Executable == @"C:\Windows\System32\wsl.exe", "WSL executable absolute");
        var unknownWsl = Profile("""{"profiles":[{"guid":"{33333333-3333-3333-3333-333333333333}","name":"Ubuntu","source":"Windows.Terminal.Wsl"}]}""");
        Require(!unknownWsl.Available && unknownWsl.Executable is null, "unknown WSL identity cannot infer from display name");
        var explicitWsl = Profile("""{"profiles":[{"name":"Known command","source":"ThirdParty","commandline":"wsl.exe --distribution Debian"}]}""");
        Require(explicitWsl.Available && explicitWsl.Arguments == "--distribution Debian", "explicit command precedes source generator");
        var pwsh = Profile("""{"profiles":[{"guid":"{574e775e-4f2a-5b96-ac1e-a2962a402336}","name":"Renamed PowerShell","source":"Windows.Terminal.PowershellCore"}]}""");
        Require(pwsh.Available && pwsh.Executable!.EndsWith("pwsh.exe", StringComparison.Ordinal), "known PowerShell generator identity");
        Require(!Profile("""{"profiles":[{"name":"Azure","source":"Windows.Terminal.Azure"}]}""").Available, "unsupported generator held");
        Require(!Profile("""{"disabledProfileSources":["Windows.Terminal.Wsl"],"profiles":[{"name":"WSL","source":"Windows.Terminal.Wsl","commandline":"wsl.exe"}]}""").Available, "disabled source held");

        var elevated = Parse("""{"defaultProfile":"Admin","profiles":{"defaults":{"elevate":true},"list":[{"name":"Admin","commandline":"cmd.exe"}]}}""");
        Require(!elevated.Profiles.First().Available && elevated.DefaultProfileId == elevated.Profiles.First().Id && elevated.DefaultProfileConfigured,
            "elevated default preserved without silent downgrade");
        Require(elevated.Profiles.All(profile => !profile.IsDefault || profile.Imported), "elevated default does not silently select builtin");
        Require(Profile("""{"profiles":{"defaults":{"elevate":true},"list":[{"name":"Ordinary","commandline":"cmd.exe","elevate":false}]}}""").Available,
            "profile override wins over inherited elevate");
        var hiddenDefault = Parse("""{"defaultProfile":"Hidden","profiles":[{"name":"Hidden","commandline":"cmd.exe","hidden":true}]}""");
        Require(hiddenDefault.DefaultProfileId is null && hiddenDefault.DefaultProfileConfigured && hiddenDefault.Profiles.All(profile => !profile.IsDefault), "hidden default needs explicit selection");
        var missingDefault = Parse("""{"defaultProfile":"Missing","profiles":[]}""");
        Require(missingDefault.DefaultProfileId is null && missingDefault.DefaultProfileConfigured, "missing default needs explicit selection");
        var duplicates = Parse("""{"defaultProfile":"Same","profiles":[{"name":"Same","commandline":"cmd.exe"},{"name":"Same","commandline":"pwsh.exe"}]}""");
        Require(duplicates.Profiles.Where(profile => profile.Imported).All(profile => !profile.Available) && duplicates.DefaultProfileId is null, "ambiguous name identity held");
        var duplicateGuid = Parse("""{"profiles":[{"guid":"{11111111-1111-1111-1111-111111111111}","name":"A","commandline":"cmd.exe"},{"guid":"{11111111-1111-1111-1111-111111111111}","name":"B","commandline":"pwsh.exe"}]}""");
        Require(duplicateGuid.Profiles.Where(profile => profile.Imported).All(profile => !profile.Available), "duplicate GUID held");

        var environmentProfile = Profile("""{"profiles":[{"name":"Environment","commandline":"cmd.exe /k echo synthetic-secret-command","startingDirectory":null,"environment":{"KEEP":"synthetic-secret-value","REMOVE":null,"PATH":"%PATH%;C:\\Extra"}}]}""");
        Require(environmentProfile.EnvironmentConfigured && environmentProfile.ProfileEnvironment!["REMOVE"] is null, "null means remove inherited variable");
        Require(environmentProfile.ProfileEnvironment!["PATH"] == @"C:\Tools;C:\Program Files\PowerShell\7;C:\Extra", "profile environment expansion");
        files.Add(@"C:\ProfileOnly\custom.exe");
        Require(Profile("""{"profiles":[{"name":"Profile PATH","commandline":"custom.exe","environment":{"PATH":"C:\\ProfileOnly"}}]}""").Executable == @"C:\ProfileOnly\custom.exe",
            "profile PATH participates in executable discovery");
        var launch = environmentProfile.CreateLaunch(Directory.GetCurrentDirectory(), new Dictionary<string, string> { ["keep"] = "workspace-wins" });
        Require(launch.Environment!["KEEP"] == "workspace-wins" && launch.Environment["REMOVE"] is null, "workspace overrides profile environment case insensitively");
        Require(launch.Directory == Directory.GetCurrentDirectory(), "explicit workspace directory wins");
        Require(environmentProfile.StartingDirectory is null && environmentProfile.CreateLaunch().Directory == Directory.GetCurrentDirectory(), "explicit null starting directory inherits current directory");
        Require(!Profile("""{"profiles":[{"name":"Fresh","commandline":"cmd.exe","reloadEnvironmentVariables":true}]}""").Available, "fresh environment request not silently ignored");
        Require(!Profile("""{"profiles":[{"name":"Connection","commandline":"cmd.exe","connectionType":"custom"}]}""").Available, "connection adapter request not silently ignored");
        var serialized = JsonSerializer.Serialize(Parse("""{"profiles":[{"name":"Safe name","commandline":"cmd.exe /k echo synthetic-secret-command","startingDirectory":"C:\\synthetic-secret-directory","environment":{"KEY":"synthetic-secret-value"}}]}""").Describe());
        Require(!serialized.Contains("synthetic-secret", StringComparison.Ordinal) && serialized.Contains("EnvironmentConfigured", StringComparison.Ordinal), "machine metadata excludes launch strings and environment values");

        Require(TerminalProfileCatalog.TryResolveCommand(host, @"C:\Program Files\Git\bin\bash.exe --login -i", out var executable, out var arguments) && executable == @"C:\Program Files\Git\bin\bash.exe" && arguments == "--login -i", "Microsoft unquoted Git Bash example resolves uniquely");
        files.Add(@"C:\Program.exe");
        Require(!TerminalProfileCatalog.TryResolveCommand(host, @"C:\Program Files\Git\bin\bash.exe --login -i", out _, out _), "ambiguous executable prefix refused");
        files.Remove(@"C:\Program.exe");
        Require(TerminalProfileCatalog.TryResolveCommand(host, "\"C:\\Program Files\\Git\\bin\\bash.exe\" --login -i", out _, out _), "quoted executable accepted");
        Require(!TerminalProfileCatalog.TryResolveCommand(host, "\"C:\\Program Files\\Git\\bin\\bash.exe\"suffix", out _, out _), "quoted suffix ambiguity refused");
        Require(!TerminalProfileCatalog.TryResolveCommand(host, "cmd.exe\r\necho something", out _, out _), "multiline launch command refused");
        Require(!Profile("""{"profiles":[{"name":"Relative","commandline":"cmd.exe","startingDirectory":"relative-folder"}]}""").Available, "relative startup directory held");
        Require(Profile("""{"profiles":[{"name":"Implicit cmd"}]}""").Executable == @"C:\Windows\System32\cmd.exe", "documented static cmd default");
        Require(Profile("""{"profiles":[{"name":"UNC","commandline":"cmd.exe","startingDirectory":"\\\\wsl.localhost\\Ubuntu\\home\\test"}]}""").StartingDirectory == @"\\wsl.localhost\Ubuntu\home\test", "WSL UNC directory retained without booting WSL");
        files.Add(@"C:\Tools\setup.cmd");
        Require(!Profile("""{"profiles":[{"name":"Batch","commandline":"C:\\Tools\\setup.cmd"}]}""").Available, "batch requires explicit shell host");
        var fileProbeCalls = 0;
        var inertHost = new TerminalProfileDiscoveryHost
        {
            SystemDirectory = host.SystemDirectory, UserDirectory = host.UserDirectory,
            GetEnvironmentVariable = host.GetEnvironmentVariable, FileExists = _ => { ++fileProbeCalls; return true; }
        };
        Require(!TerminalProfileCatalog.TryResolveCommand(inertHost, "\"\\\\server\\share\\tool.exe\" -x", out _, out _) && fileProbeCalls == 0,
            "UNC executable cannot cause network authentication during discovery");

        string[] invalid =
        [
            "not json", "[]", "{\"profiles\":42}", "{\"profiles\":[{\"name\":\"x\",\"name\":\"y\"}]}",
            "{\"profiles\":[{\"name\":\"x\",\"hidden\":\"false\"}]}", "{\"profiles\":[{\"name\":\"x\",\"guid\":\"not-a-guid\"}]}",
            "{\"profiles\":[{\"name\":\"x\",\"environment\":{\"PATH\":\"a\",\"path\":\"b\"}}]}",
            "{\"profiles\":[{\"name\":\"x\",\"environment\":{\"BAD=NAME\":\"x\"}}]}",
            "{\"profiles\":[{\"name\":\"x\",\"environment\":{\"NAME\":4}}]}",
            "{\"profiles\":[{\"name\":\"x\",\"commandline\":\"cmd.exe\\u0000bad\"}]}",
            new string(' ', TerminalProfileCatalog.MaximumSettingsBytes + 1),
            "{\"profiles\":[" + string.Join(',', Enumerable.Repeat("{\"name\":\"x\"}", 257)) + "]}",
            "{\"profiles\":{\"defaults\":{\"x\":" + new string('[', 33) + "0" + new string(']', 33) + "},\"list\":[]}}"
        ];
        foreach (var json in invalid)
        {
            var rejected = Parse(json);
            Require(rejected.Notices.Any(notice => notice.Code == "SETTINGS_INVALID") && rejected.Profiles.All(profile => !profile.Imported), "invalid config falls back visibly without partial import");
        }
        var absentPwsh = new TerminalProfileDiscoveryHost
        {
            SystemDirectory = host.SystemDirectory, UserDirectory = host.UserDirectory,
            GetEnvironmentVariable = host.GetEnvironmentVariable, FileExists = _ => false
        };
        Require(TerminalProfileCatalog.Build(absentPwsh, null).Profiles.Count == 0, "missing shells not invented");
        Require(TerminalProfileCatalog.Build(host, settings).Profiles.First().Id == custom.Id, "repeat discovery preserves stable IDs");
        var unlaunchable = custom with { Available = false, UnavailableReason = "synthetic-unavailable" };
        try { _ = unlaunchable.CreateLaunch(); Require(false, "unavailable launch must throw"); }
        catch (InvalidOperationException error) when (error.Message == "synthetic-unavailable") { Require(true, "unavailable launch held"); }
        Console.WriteLine($"TERMINAL_PROFILE_CHECKS_PASS cases={checks} subprocesses=0 user_files=false windows_native=false");
        return checks;
    }
}
