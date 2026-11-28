using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SupraChat.Core;

public sealed record TerminalProfileNotice(string Code, string Message);

public sealed record TerminalLaunchSpec(string Executable, string Arguments, string Directory,
    IReadOnlyDictionary<string, string?>? Environment)
{
    [JsonIgnore] public IReadOnlyList<string>? ArgumentList { get; init; }
    public bool RequiresExternalElevation { get; init; }
}

/// <summary>A launch choice, not a running shell. Sensitive launch strings are excluded from JSON discovery.</summary>
public sealed record TerminalLaunchProfile(string Id, string Name, string Source, bool Imported,
    bool IsDefault, bool Available, string? UnavailableReason, IReadOnlyList<TerminalProfileNotice> Notices)
{
    [JsonIgnore] public string? Executable { get; init; }
    [JsonIgnore] public string Arguments { get; init; } = string.Empty;
    [JsonIgnore] public string? StartingDirectory { get; init; }
    [JsonIgnore] public IReadOnlyDictionary<string, string?>? ProfileEnvironment { get; init; }
    [JsonIgnore] public IReadOnlyList<string>? ArgumentList { get; init; }
    public string Platform { get; init; } = "windows";
    public bool RequiresElevation { get; init; }
    public bool ElevationAvailable { get; init; }
    public bool StartingDirectoryConfigured => StartingDirectory is not null;
    public bool EnvironmentConfigured => ProfileEnvironment is { Count: > 0 };

    public TerminalLaunchSpec CreateLaunch(string? workspaceDirectory = null,
        IReadOnlyDictionary<string, string>? environmentOverrides = null) =>
        CreateLaunchForPlan(workspaceDirectory, environmentOverrides, elevated: false);

    internal TerminalLaunchSpec CreateLaunchForPlan(string? workspaceDirectory,
        IReadOnlyDictionary<string, string>? environmentOverrides, bool elevated)
    {
        if (RequiresElevation && !elevated)
            throw new InvalidOperationException("This profile requires an explicit elevated launch.");
        if ((!Available && !(elevated && ElevationAvailable)) || string.IsNullOrWhiteSpace(Executable))
            throw new InvalidOperationException(UnavailableReason ?? "This terminal profile is unavailable.");
        var directory = workspaceDirectory ?? StartingDirectory ?? System.IO.Directory.GetCurrentDirectory();
        if (!System.IO.Directory.Exists(directory))
            throw new InvalidOperationException("The selected terminal startup directory is unavailable. Update the workspace or Windows Terminal profile.");
        var comparer = Platform == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = ProfileEnvironment is null ? new Dictionary<string, string?>(comparer)
            : new Dictionary<string, string?>(ProfileEnvironment, comparer);
        if (environmentOverrides is not null)
            foreach (var (key, value) in environmentOverrides) environment[key] = value;
        return new(Executable, Arguments, directory, environment.Count == 0 ? null : environment)
        { ArgumentList = ArgumentList?.ToArray(), RequiresExternalElevation = elevated && Platform == "windows" };
    }

    public override string ToString() => Imported ? $"{Name} (Windows Terminal)" : Name;
}

/// <summary>
/// Read-only adapter over installed shells and one Windows Terminal settings file.
/// Discovery never starts a shell, WSL distribution, Windows Terminal, or a profile command.
/// This imports launch behavior. Renderer settings and actions remain owned by each terminal;
/// elevated profiles require a separately planned native authorization operation.
/// </summary>
public sealed class TerminalProfileCatalog
{
    public const string Schema = "suprachat-terminal-profiles/v1";
    internal const int MaximumSettingsBytes = 1024 * 1024;
    private static readonly Guid WindowsPowerShellGuid = new("61c54bbd-c2c6-5271-96e7-009a87ff44bf");
    private static readonly Guid CommandPromptGuid = new("0caa0dad-35be-5f56-a8ff-afceeeaa6101");
    private static readonly Guid PowerShellCoreGuid = new("574e775e-4f2a-5b96-ac1e-a2962a402336");
    private static readonly HashSet<string> LaunchFields = new(StringComparer.Ordinal)
    { "guid", "name", "source", "hidden", "commandline", "startingDirectory", "elevate", "environment", "reloadEnvironmentVariables" };

    public IReadOnlyList<TerminalLaunchProfile> Profiles { get; }
    public string? DefaultProfileId { get; }
    public bool DefaultProfileConfigured { get; }
    public IReadOnlyList<TerminalProfileNotice> Notices { get; }
    public string SettingsSource { get; }
    public bool InteractiveSupported { get; }
    public string Backend { get; }
    public TerminalRuntimeSnapshot? Runtime { get; }

    internal TerminalProfileCatalog(IReadOnlyList<TerminalLaunchProfile> profiles,
        IReadOnlyList<TerminalProfileNotice> notices, string settingsSource, bool supported, bool defaultProfileConfigured = false,
        string backend = "windows-conpty", TerminalRuntimeSnapshot? runtime = null)
    {
        Profiles = profiles;
        DefaultProfileId = profiles.FirstOrDefault(profile => profile.IsDefault)?.Id;
        DefaultProfileConfigured = defaultProfileConfigured;
        Notices = notices;
        SettingsSource = settingsSource;
        InteractiveSupported = supported;
        Backend = backend;
        Runtime = runtime;
    }

    public object Describe() => new
    {
        schema = Schema,
        scope = "read-only-launch-configuration",
        interactive_supported = InteractiveSupported,
        backend = Backend,
        runtime = Runtime,
        settings_source = SettingsSource,
        default_profile_id = DefaultProfileId,
        default_profile_configured = DefaultProfileConfigured,
        profiles = Profiles,
        notices = Notices,
        compatibility = "launch-settings-subset",
        environment = "SupraChat process environment, imported profile environment, then explicit workspace overrides; null profile values remove inherited variables; shell startup files may modify it",
        permissions = "SupraChat process user and elevation; higher privileges require an explicit native UAC or sudo operation",
        history_and_completion = "provided by the selected interactive shell and its configuration",
        renderer_settings_imported = false,
        windows_terminal_settings_modified = false,
        launches_processes = false
    };

    public static TerminalProfileCatalog Discover(string? settingsPath = null)
    {
        if (!OperatingSystem.IsWindows())
            return PosixShellDiscovery.Discover(settingsPath);
        var host = TerminalProfileDiscoveryHost.Native();
        var notices = new List<TerminalProfileNotice>();
        var source = "none";
        string? json = null;
        var selectedPath = settingsPath;
        if (selectedPath is null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            (string Label, string Path)[] candidates =
            [
                ("windows-terminal-stable", Path.Combine(local, "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "LocalState", "settings.json")),
                ("windows-terminal-unpackaged", Path.Combine(local, "Microsoft", "Windows Terminal", "settings.json")),
                ("windows-terminal-preview", Path.Combine(local, "Packages", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe", "LocalState", "settings.json")),
                ("windows-terminal-canary", Path.Combine(local, "Packages", "Microsoft.WindowsTerminalCanary_8wekyb3d8bbwe", "LocalState", "settings.json"))
            ];
            foreach (var candidate in candidates)
                if (File.Exists(candidate.Path))
                {
                    selectedPath = candidate.Path;
                    source = candidate.Label;
                    break;
                }
        }
        else source = "windows-terminal-selected-file";

        if (selectedPath is not null)
        {
            try
            {
                // Bound the read itself, not just a racy FileInfo length check.
                using var stream = new FileStream(selectedPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var bounded = new MemoryStream();
                var buffer = new byte[8192];
                int count;
                while ((count = stream.Read(buffer, 0, Math.Min(buffer.Length,
                           MaximumSettingsBytes + 1 - checked((int)bounded.Length)))) > 0)
                {
                    bounded.Write(buffer, 0, count);
                    if (bounded.Length > MaximumSettingsBytes)
                        throw new InvalidDataException("SETTINGS_TOO_LARGE");
                }
                json = new UTF8Encoding(false, true).GetString(bounded.ToArray()).TrimStart('\uFEFF');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException)
            {
                notices.Add(new("SETTINGS_UNREADABLE", "Windows Terminal settings could not be read as a bounded UTF-8 file. Installed shell choices remain available."));
            }
        }
        else notices.Add(new("SETTINGS_NOT_FOUND", "No Windows Terminal settings file was found. Installed shell choices remain available."));
        return Build(host, json, source, notices);
    }

    internal static TerminalProfileCatalog Build(TerminalProfileDiscoveryHost host, string? json,
        string source = "windows-terminal-test", List<TerminalProfileNotice>? notices = null)
    {
        notices ??= [];
        var imported = new List<TerminalLaunchProfile>();
        var overriddenBuiltins = new HashSet<string>(StringComparer.Ordinal);
        string? preferred = null;
        var defaultProfileConfigured = false;
        if (json is not null)
        {
            try
            {
                if (Encoding.UTF8.GetByteCount(json) > MaximumSettingsBytes)
                    throw new JsonException();
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !UniqueProperties(root)) throw new JsonException();
                var defaults = default(JsonElement);
                var list = default(JsonElement);
                if (root.TryGetProperty("profiles", out var profiles))
                {
                    if (profiles.ValueKind == JsonValueKind.Array) list = profiles;
                    else if (profiles.ValueKind == JsonValueKind.Object && UniqueProperties(profiles))
                    {
                        if (profiles.TryGetProperty("defaults", out defaults) &&
                            (defaults.ValueKind != JsonValueKind.Object || !UniqueProperties(defaults))) throw new JsonException();
                        if (profiles.TryGetProperty("list", out list) && list.ValueKind != JsonValueKind.Array) throw new JsonException();
                    }
                    else throw new JsonException();
                }
                var disabled = new HashSet<string>(StringComparer.Ordinal);
                if (root.TryGetProperty("disabledProfileSources", out var disabledElement))
                {
                    if (disabledElement.ValueKind != JsonValueKind.Array) throw new JsonException();
                    foreach (var entry in disabledElement.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String) throw new JsonException();
                        disabled.Add(entry.GetString()!);
                    }
                }
                if (root.TryGetProperty("defaultProfile", out var defaultProfile))
                {
                    defaultProfileConfigured = true;
                    if (defaultProfile.ValueKind != JsonValueKind.String) throw new JsonException();
                    preferred = defaultProfile.GetString();
                }
                if (list.ValueKind == JsonValueKind.Array)
                {
                    if (list.GetArrayLength() > 256) throw new JsonException();
                    var index = 0;
                    foreach (var entry in list.EnumerateArray())
                    {
                        ++index;
                        if (entry.ValueKind != JsonValueKind.Object || !UniqueProperties(entry)) throw new JsonException();
                        var fields = defaults.ValueKind == JsonValueKind.Object
                            ? defaults.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal)
                            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        foreach (var property in entry.EnumerateObject()) fields[property.Name] = property.Value;
                        imported.Add(ParseProfile(host, fields, source, index, disabled));
                    }
                }
                // Duplicate IDs or default names must never silently select a different command.
                foreach (var duplicate in imported.GroupBy(profile => profile.Id, StringComparer.Ordinal).Where(group => group.Count() > 1))
                    foreach (var profile in duplicate.ToArray())
                    {
                        var index = imported.IndexOf(profile);
                        imported[index] = profile with { Available = false, ElevationAvailable = false, UnavailableReason = "Duplicate Windows Terminal profile identity. Correct the settings file before launching." };
                    }
                var matches = imported.Where(profile => profile.Id == $"{source}:{NormalizeIdentity(preferred)}" || profile.Name == preferred).ToArray();
                if (matches.Length == 1)
                {
                    var index = imported.IndexOf(matches[0]);
                    imported[index] = matches[0] with { IsDefault = true };
                }
                if (preferred is not null && (matches.Length != 1 || !matches[0].Available))
                    notices.Add(new("DEFAULT_PROFILE_UNAVAILABLE", "The Windows Terminal default profile is unavailable, hidden, or ambiguous. Select another profile explicitly."));
                foreach (var profile in imported)
                    if (Guid.TryParse(profile.Id[(source.Length + 1)..], out var identity))
                    {
                        if (identity == WindowsPowerShellGuid) overriddenBuiltins.Add("builtin:windows-powershell");
                        else if (identity == CommandPromptGuid) overriddenBuiltins.Add("builtin:cmd");
                        else if (identity == PowerShellCoreGuid) overriddenBuiltins.Add("builtin:powershell");
                        else if (host.WslDistributionNames.Any(distro => WslProfileGuid(distro) == identity))
                            overriddenBuiltins.Add("installed-wsl:" + identity.ToString("D"));
                    }
                imported.RemoveAll(profile => profile.UnavailableReason == "HIDDEN_PROFILE");
                notices.Add(new("PARTIAL_IMPORT", "Only launch settings are reused. Windows Terminal appearance, actions, fragments, shell integration, and window settings are not imported. Unresolved dynamic profiles remain unavailable."));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
            {
                imported.Clear();
                overriddenBuiltins.Clear();
                notices.Add(new("SETTINGS_INVALID", "Windows Terminal settings are invalid, ambiguous, or exceed the supported bounds. Installed shell choices remain available."));
            }
        }
        var builtins = Builtins(host).Where(profile => !overriddenBuiltins.Contains(profile.Id));
        var combined = imported.Concat(builtins).ToList();
        if (!defaultProfileConfigured && !combined.Any(profile => profile.Available && profile.IsDefault))
        {
            var index = combined.FindIndex(profile => profile.Available && !profile.Imported);
            if (index < 0) index = combined.FindIndex(profile => profile.Available);
            if (index >= 0) combined[index] = combined[index] with { IsDefault = true };
        }
        return new(combined, notices, source, host.InteractiveSupported, defaultProfileConfigured,
            "windows-conpty", OperatingSystem.IsWindows() ? InteractiveTerminalFactory.Observe() : null);
    }

    private static TerminalLaunchProfile ParseProfile(TerminalProfileDiscoveryHost host,
        Dictionary<string, JsonElement> fields, string origin, int index, HashSet<string> disabled)
    {
        string? String(string key, bool nullable = false)
        {
            if (!fields.TryGetValue(key, out var value)) return null;
            if (nullable && value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String) throw new JsonException();
            var text = value.GetString()!;
            if (text.Length > 32768 || text.Contains('\0')) throw new JsonException();
            return text;
        }
        bool Flag(string key)
        {
            if (!fields.TryGetValue(key, out var value) || value.ValueKind == JsonValueKind.Null) return false;
            if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False) throw new JsonException();
            return value.GetBoolean();
        }
        var name = String("name") ?? $"Unnamed profile {index}";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl)) throw new JsonException();
        var declaredGuid = String("guid");
        Guid? guid = null;
        if (declaredGuid is not null)
        {
            if (!Guid.TryParse(declaredGuid, out var parsed) || parsed == Guid.Empty) throw new JsonException();
            guid = parsed;
        }
        // No command text is used in an ID, receipt, or diagnostic.
        var id = origin + ":" + (guid?.ToString("D") ?? "name-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant()[..24]);
        var generator = String("source") ?? string.Empty;
        var command = String("commandline");
        Dictionary<string, string?>? profileEnvironment = null;
        if (fields.TryGetValue("environment", out var environment))
        {
            if (environment.ValueKind != JsonValueKind.Object || environment.EnumerateObject().Count() > 128) throw new JsonException();
            profileEnvironment = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in environment.EnumerateObject())
            {
                if (entry.Name.Length is 0 or > 256 || entry.Name.IndexOfAny(['=', '\0']) >= 0 || entry.Name.Any(char.IsControl) ||
                    profileEnvironment.ContainsKey(entry.Name) || entry.Value.ValueKind is not JsonValueKind.String and not JsonValueKind.Null)
                    throw new JsonException();
                var value = entry.Value.ValueKind == JsonValueKind.Null ? null : entry.Value.GetString();
                if (value is not null && (value.Length > 32768 || value.Contains('\0'))) throw new JsonException();
                profileEnvironment[entry.Name] = value is null ? null : Expand(value, host.GetEnvironmentVariable);
            }
        }
        string? LaunchVariable(string name) => profileEnvironment is not null && profileEnvironment.TryGetValue(name, out var value)
            ? value : host.GetEnvironmentVariable(name);
        var notices = new List<TerminalProfileNotice>();
        var unsupported = fields.Keys.Except(LaunchFields, StringComparer.Ordinal).ToArray();
        if (unsupported.Length > 0)
            notices.Add(new("PROFILE_SETTINGS_NOT_IMPORTED", "This profile also contains settings outside the supported launch subset."));
        string? refusal = null;
        var requiresElevation = Flag("elevate");
        if (Flag("hidden")) refusal = "HIDDEN_PROFILE";
        else if (disabled.Contains(generator)) refusal = "This profile's dynamic source is disabled in Windows Terminal settings.";
        else if (Flag("reloadEnvironmentVariables")) refusal = "This profile requests a fresh Windows environment. Use Windows Terminal; SupraChat inherits its process environment.";
        else if (fields.ContainsKey("connectionType")) refusal = "This profile requires a Windows Terminal connection adapter. Use Windows Terminal.";

        if (command is null && refusal is null)
        {
            if (guid == WindowsPowerShellGuid && generator.Length == 0)
                command = Quote(Join(host.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
            else if (guid == CommandPromptGuid && generator.Length == 0)
                command = Quote(Join(host.SystemDirectory, "cmd.exe"));
            else if (guid == PowerShellCoreGuid && generator == "Windows.Terminal.PowershellCore")
                command = "pwsh.exe";
            else if (generator == "Windows.Terminal.Wsl" && guid is { } wslGuid &&
                host.WslDistributionNames.SingleOrDefault(distro => WslProfileGuid(distro) == wslGuid) is { } distro)
                command = Quote(Join(host.SystemDirectory, "wsl.exe")) + " --distribution " + Quote(distro);
            else if (generator.Length == 0) command = "cmd.exe";
            else refusal = "This dynamic profile has no resolved executable. Add an explicit commandline in Windows Terminal settings or use Windows Terminal.";
        }
        string? executable = null;
        var arguments = string.Empty;
        if (command is not null && refusal is null)
        {
            var launchHost = new TerminalProfileDiscoveryHost
            {
                SystemDirectory = host.SystemDirectory, UserDirectory = host.UserDirectory,
                FileExists = host.FileExists, GetEnvironmentVariable = LaunchVariable,
                WslDistributionNames = host.WslDistributionNames, InteractiveSupported = host.InteractiveSupported
            };
            if (!TryResolveCommand(launchHost, Expand(command, LaunchVariable), out executable, out arguments))
                refusal = "The profile executable is missing or the command line is ambiguous. Check its quoted executable path in Windows Terminal settings.";
        }
        var directory = fields.ContainsKey("startingDirectory")
            ? String("startingDirectory", nullable: true)
            : host.UserDirectory;
        if (directory is not null)
        {
            directory = Expand(directory, LaunchVariable);
            if (directory.Length == 0) directory = null;
            else if (!IsAbsolute(directory))
            {
                refusal ??= "The imported starting directory must be an absolute Windows path or null.";
                directory = null;
            }
        }
        return new(id, name, origin, true, false, refusal is null && !requiresElevation && host.InteractiveSupported,
            refusal ?? (requiresElevation ? "This profile requests elevation. Choose Open elevated to use the normal Windows UAC prompt in an external terminal." : null), notices)
        {
            Executable = executable, Arguments = arguments, StartingDirectory = directory, ProfileEnvironment = profileEnvironment,
            RequiresElevation = requiresElevation, ElevationAvailable = refusal is null && executable is not null
        };
    }

    private static List<TerminalLaunchProfile> Builtins(TerminalProfileDiscoveryHost host)
    {
        var result = new List<TerminalLaunchProfile>();
        void Add(string id, string name, string executable, string arguments = "")
        {
            if (ResolveExecutable(host, executable) is not { } resolved) return;
            result.Add(new(id, name, "installed-shell", false, false, host.InteractiveSupported,
                host.InteractiveSupported ? null : "Interactive terminals require Windows 10 build 17763 or later.", [])
            { Executable = resolved, Arguments = arguments, ElevationAvailable = true });
        }
        Add("builtin:windows-powershell", "Windows PowerShell", Join(host.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoLogo");
        Add("builtin:powershell", "PowerShell (pwsh)", "pwsh.exe", "-NoLogo");
        Add("builtin:cmd", "Command Prompt (cmd)", Join(host.SystemDirectory, "cmd.exe"));
        Add("builtin:wsl", "WSL (default distribution)", Join(host.SystemDirectory, "wsl.exe"));
        foreach (var distro in host.WslDistributionNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            Add("installed-wsl:" + WslProfileGuid(distro).ToString("D"), $"WSL: {distro}",
                Join(host.SystemDirectory, "wsl.exe"), "--distribution " + Quote(distro));
        foreach (var root in new[] { host.GetEnvironmentVariable("ProgramFiles"), host.GetEnvironmentVariable("ProgramFiles(x86)"),
                     host.GetEnvironmentVariable("LOCALAPPDATA") is { } local ? Join(local, "Programs") : null })
            if (root is not null && ResolveExecutable(host, Join(root, "Git", "bin", "bash.exe")) is { } gitBash)
            {
                Add("builtin:git-bash", "Git Bash", gitBash, "--login -i");
                break;
            }
        // Other installed shells can also be selected without inventing a Windows
        // Terminal profile or invoking a shell to ask for its version.
        foreach (var (file, name, arguments) in new (string, string, string)[]
        {
            ("bash.exe", "Bash (PATH)", "-i"), ("zsh.exe", "Zsh (PATH)", "-i"),
            ("nu.exe", "Nushell (PATH)", ""), ("xonsh.exe", "Xonsh (PATH)", ""),
            ("elvish.exe", "Elvish (PATH)", "")
        })
            if (ResolveExecutable(host, file) is { } executable &&
                !result.Any(profile => string.Equals(profile.Executable, executable, StringComparison.OrdinalIgnoreCase)))
                Add("builtin:path-" + file[..^4], name, executable, arguments);
        return result;
    }

    internal static bool TryResolveCommand(TerminalProfileDiscoveryHost host, string command,
        out string? executable, out string arguments)
    {
        executable = null;
        arguments = string.Empty;
        command = command.TrimStart();
        if (string.IsNullOrWhiteSpace(command) || command.IndexOfAny(['\0', '\r', '\n']) >= 0) return false;
        if (command[0] == '"')
        {
            var end = command.IndexOf('"', 1);
            if (end < 0 || (end + 1 < command.Length && !char.IsWhiteSpace(command[end + 1]))) return false;
            executable = ResolveExecutable(host, command[1..end]);
            arguments = command[(end + 1)..].TrimStart();
            return executable is not null;
        }
        // Support Microsoft's unquoted Git Bash example only when there is one
        // existing executable prefix. Refuse the classic C:\Program.exe ambiguity.
        var matches = new List<(string Executable, string Arguments)>();
        for (var i = 0; i <= command.Length; ++i)
            if (i == command.Length || char.IsWhiteSpace(command[i]))
                if (ResolveExecutable(host, command[..i]) is { } candidate)
                    matches.Add((candidate, command[i..].TrimStart()));
        if (matches.Count != 1) return false;
        (executable, arguments) = matches[0];
        return true;
    }

    internal static string? ResolveExecutable(TerminalProfileDiscoveryHost host, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['"', '\0', '\r', '\n']) >= 0) return null;
        string? Existing(string candidate)
        {
            if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return host.FileExists(candidate) ? candidate : null;
            // Batch files require an explicit cmd.exe /k or /c profile, never an implicit wrapper.
            var leaf = candidate[(Math.Max(candidate.LastIndexOf('\\'), candidate.LastIndexOf('/')) + 1)..];
            return !leaf.Contains('.') && host.FileExists(candidate + ".exe") ? candidate + ".exe" : null;
        }
        // Enumerating profiles must not connect/authenticate to a network share.
        // UNC starting directories remain inert metadata until the user launches.
        if (value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal)) return null;
        if (IsAbsolute(value)) return Existing(value);
        if (value.Contains('\\') || value.Contains('/')) return null;
        var roots = new[] { host.SystemDirectory }
            .Concat((host.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
            .Append(Join(host.GetEnvironmentVariable("ProgramFiles") ?? string.Empty, "PowerShell", "7"));
        foreach (var item in roots)
        {
            var root = item.Trim().Trim('"');
            if (IsAbsolute(root) && !root.StartsWith("\\\\", StringComparison.Ordinal) && !root.StartsWith("//", StringComparison.Ordinal) &&
                Existing(Join(root, value)) is { } candidate) return candidate;
        }
        return null;
    }

    private static bool UniqueProperties(JsonElement value) => value.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count();
    private static string NormalizeIdentity(string? value) => Guid.TryParse(value, out var guid) ? guid.ToString("D") : value ?? string.Empty;
    private static string Expand(string value, Func<string, string?> environment) => Regex.Replace(value, "%([^%]+)%", match => environment(match.Groups[1].Value) ?? match.Value);
    private static bool IsAbsolute(string value) => value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) ||
        (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/');
    private static string Join(params string[] parts) => string.Join("\\", parts.Select(part => part.TrimEnd('\\', '/')));
    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    // Microsoft Terminal's load-bearing dynamic namespace, UUIDv5 over UTF-16LE:
    // src/cascadia/TerminalSettingsModel/DynamicProfileUtils.h/.cpp and src/types/utils.cpp.
    // Match the installed distro identity, never its editable display name in settings.json.
    internal static Guid WslProfileGuid(string distribution)
    {
        var nameSpace = new Guid("2bde4a90-d05f-401c-9492-e40884ead1d8").ToByteArray(bigEndian: true);
        var hash = SHA1.HashData(nameSpace.Concat(Encoding.Unicode.GetBytes(distribution)).ToArray());
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}

internal sealed class TerminalProfileDiscoveryHost
{
    internal required string SystemDirectory { get; init; }
    internal required string UserDirectory { get; init; }
    internal required Func<string, bool> FileExists { get; init; }
    internal required Func<string, string?> GetEnvironmentVariable { get; init; }
    internal IReadOnlyList<string> WslDistributionNames { get; init; } = [];
    internal bool InteractiveSupported { get; init; } = true;

    internal static TerminalProfileDiscoveryHost Native()
    {
        var distributions = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss", writable: false);
                foreach (var name in root?.GetSubKeyNames().Take(256) ?? [])
                {
                    using var entry = root!.OpenSubKey(name, writable: false);
                    if (entry?.GetValue("DistributionName") is string distro && distro.Length is > 0 and <= 256 &&
                        !distro.Any(character => char.IsControl(character) || character is '"' or '\\'))
                        distributions.Add(distro);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // No subprocess fallback: discovery must not boot WSL or execute user configuration.
            }
        }
        return new()
        {
            SystemDirectory = Environment.SystemDirectory,
            UserDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            GetEnvironmentVariable = Environment.GetEnvironmentVariable,
            FileExists = File.Exists,
            WslDistributionNames = distributions.Distinct(StringComparer.Ordinal).ToArray(),
            InteractiveSupported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
        };
    }
}
