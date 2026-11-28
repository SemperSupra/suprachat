using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

public sealed record TerminalLaunchPlan(string PlanId, DateTimeOffset ObservedAt, string Delivery,
    bool RequiresElevation, bool CanStartEmbedded, bool CanHandoffElevated, string? BlockingReason,
    TerminalRuntimeSnapshot Runtime)
{
    [JsonIgnore] public TerminalLaunchSpec? Spec { get; init; }
    [JsonIgnore] internal long ExecutableLength { get; init; }
    [JsonIgnore] internal DateTime ExecutableLastWriteUtc { get; init; }

    public object Describe() => new
    {
        schema = "suprachat-terminal-launch-plan/v1",
        plan_id = PlanId,
        observed_at = ObservedAt,
        delivery = Delivery,
        requires_elevation = RequiresElevation,
        can_start_embedded = CanStartEmbedded,
        can_handoff_elevated = CanHandoffElevated,
        blocking_reason = BlockingReason,
        runtime = Runtime,
        argument_array_configured = Spec?.ArgumentList is not null,
        environment_overrides_configured = Spec?.Environment is { Count: > 0 },
        launches_processes = false,
        execution_verified = false,
        authorization = RequiresElevation ? "native OS policy and interactive authorization" : "current process user and privilege",
        stop_scope = "owned terminal and process; independently detached descendants may survive"
    };
}

public sealed record TerminalLaunchReceipt(string Schema, string PlanId, string Outcome, bool Launched,
    bool EffectVerified, string Delivery, int? ProcessId = null, int? NativeErrorCode = null);

public static class TerminalLaunchPlanner
{
    public static TerminalLaunchPlan PlanProfile(TerminalLaunchProfile profile, string? workspaceDirectory = null,
        IReadOnlyDictionary<string, string>? environmentOverrides = null, bool elevated = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var runtime = InteractiveTerminalFactory.Observe();
        if (profile.Platform != runtime.Os)
            return Blocked(runtime, elevated, "This profile belongs to a different operating system. Discover available profiles on this host.");
        if (profile.RequiresElevation && !elevated)
            return Blocked(runtime, true, "This profile requires an explicit elevated launch.");
        try
        {
            return Build(profile.CreateLaunchForPlan(workspaceDirectory, environmentOverrides, elevated), runtime, elevated);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            return Blocked(runtime, elevated, error.Message);
        }
    }

    public static TerminalLaunchPlan PlanProgram(string executable, IReadOnlyList<string> arguments,
        string? directory = null, IReadOnlyDictionary<string, string?>? environment = null, bool elevated = false)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var runtime = InteractiveTerminalFactory.Observe();
        if (string.IsNullOrWhiteSpace(executable) || executable.Length > 32768 || executable.Contains('\0') ||
            arguments.Count > 256 || arguments.Any(argument => argument is null || argument.Contains('\0')) ||
            arguments.Sum(argument => (long)argument.Length) > 128 * 1024)
            return Blocked(runtime, elevated, "The program path or argument array is invalid or exceeds the supported bound.");
        var targetDirectory = directory ?? Directory.GetCurrentDirectory();
        if (!Path.IsPathFullyQualified(targetDirectory) || !Directory.Exists(targetDirectory))
            return Blocked(runtime, elevated, "The program startup directory must be an existing absolute path.");
        if (environment is { Count: > 256 } || environment?.Any(item => string.IsNullOrEmpty(item.Key) || item.Key.Length > 256 ||
            item.Key.IndexOfAny(['=', '\0']) >= 0 || item.Value?.Contains('\0') == true || item.Value?.Length > 32768) == true)
            return Blocked(runtime, elevated, "The program environment overrides are invalid.");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (environment is not null && environment.Keys.Distinct(comparer).Count() != environment.Count)
            return Blocked(runtime, elevated, "The program environment contains ambiguous variable names.");
        string? resolved;
        if (OperatingSystem.IsWindows())
        {
            var host = TerminalProfileDiscoveryHost.Native();
            var launchHost = new TerminalProfileDiscoveryHost
            {
                SystemDirectory = host.SystemDirectory, UserDirectory = host.UserDirectory, FileExists = host.FileExists,
                GetEnvironmentVariable = key => environment?.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } item
                    ? item.Value : host.GetEnvironmentVariable(key)
            };
            resolved = TerminalProfileCatalog.ResolveExecutable(launchHost, executable);
        }
        else resolved = PosixShellDiscovery.ResolveExecutable(executable, environment, targetDirectory);
        if (resolved is null)
            return Blocked(runtime, elevated, "The executable is missing, not executable, or unsupported. Use an absolute executable path; run scripts through their explicit shell.");
        if (OperatingSystem.IsWindows() && resolved.Length + QuoteWindowsArguments(arguments).Length + 4 > 32767)
            return Blocked(runtime, elevated, "The program command line exceeds the Windows process limit.");
        var copy = environment is null ? null : new Dictionary<string, string?>(environment, comparer);
        var spec = new TerminalLaunchSpec(resolved, string.Empty, targetDirectory, copy)
        { ArgumentList = arguments.ToArray(), RequiresExternalElevation = elevated && OperatingSystem.IsWindows() };
        return Build(spec, runtime, elevated);
    }

    private static TerminalLaunchPlan Build(TerminalLaunchSpec spec, TerminalRuntimeSnapshot runtime, bool elevated)
    {
        if (elevated && OperatingSystem.IsWindows())
        {
            if (spec.Environment is { Count: > 0 })
                return Blocked(runtime, true, "An elevated external launch cannot preserve custom environment overrides. Use an ordinary terminal or a Windows Terminal profile; an embedded elevation broker is not implemented.");
            spec = spec with { RequiresExternalElevation = true };
        }
        else
        {
            if (!runtime.Available) return Blocked(runtime, elevated, runtime.Reason);
            if (elevated)
            {
                if (spec.Environment is { Count: > 0 })
                    return Blocked(runtime, true, "Elevated POSIX launches use sudo's environment policy. Remove custom environment overrides or run sudo explicitly in your ordinary terminal.");
                var sudo = PosixShellDiscovery.ResolveExecutable("sudo");
                if (sudo is null) return Blocked(runtime, true, "sudo is not installed or executable. Use the administrator workflow supported by this operating system.");
                // No -S, -A, password argument, environment preservation or policy bypass.
                spec = new(sudo, string.Empty, spec.Directory, null)
                { ArgumentList = new[] { "--", spec.Executable }.Concat(spec.ArgumentList ?? []).ToArray() };
            }
        }
        try
        {
            var file = new FileInfo(spec.Executable);
            if (!file.Exists) return Blocked(runtime, elevated, "The selected executable is no longer available. Discover and plan again.");
            return new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
                elevated && OperatingSystem.IsWindows() ? "external-native-uac" : elevated ? "embedded-sudo" : "embedded-pty",
                elevated, !(elevated && OperatingSystem.IsWindows()), elevated && OperatingSystem.IsWindows(), null, runtime)
            { Spec = spec, ExecutableLength = file.Length, ExecutableLastWriteUtc = file.LastWriteTimeUtc };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Blocked(runtime, elevated, "The executable could not be inspected. Discover and plan again.");
        }
    }

    private static TerminalLaunchPlan Blocked(TerminalRuntimeSnapshot runtime, bool elevated, string reason) =>
        new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, "unavailable", elevated, false, false, reason, runtime);

    // MSVCRT/UCRT command-line quoting. No shell parses ordinary .exe launches.
    internal static string QuoteWindowsArguments(IReadOnlyList<string> arguments) => string.Join(" ", arguments.Select(QuoteWindowsArgument));

    internal static string QuoteWindowsArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '"')) return argument;
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\') { ++slashes; continue; }
            if (character == '"') result.Append('\\', slashes * 2 + 1).Append('"');
            else result.Append('\\', slashes).Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }
}

public static class TerminalNativeElevation
{
    /// <summary>Call only for an explicit user launch; Windows owns the UAC prompt and decision.</summary>
    public static TerminalLaunchReceipt Launch(TerminalLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        TerminalLaunchReceipt Receipt(string outcome, bool launched, int? processId = null, int? nativeCode = null) =>
            new("suprachat-terminal-launch-receipt/v1", plan.PlanId, outcome, launched, false,
                "external-native-uac", processId, nativeCode);
        if (!OperatingSystem.IsWindows() || !plan.CanHandoffElevated || plan.Spec is not { } spec ||
            !spec.RequiresExternalElevation || spec.Environment is { Count: > 0 })
            return Receipt("ELEVATION_PLAN_REFUSED", false);
        try
        {
            var file = new FileInfo(spec.Executable);
            if (!file.Exists || file.Length != plan.ExecutableLength || file.LastWriteTimeUtc != plan.ExecutableLastWriteUtc)
                return Receipt("EXECUTABLE_CHANGED_REPLAN_REQUIRED", false);
            var start = new ProcessStartInfo(spec.Executable)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = spec.Directory,
                Arguments = spec.ArgumentList is null ? spec.Arguments : TerminalLaunchPlanner.QuoteWindowsArguments(spec.ArgumentList),
                WindowStyle = ProcessWindowStyle.Normal
            };
            using var process = Process.Start(start);
            return Receipt("EXTERNAL_ELEVATED_LAUNCH_REQUESTED", true, process?.Id);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return Receipt("UAC_CANCELLED", false, nativeCode: 1223); }
        catch (Win32Exception error) { return Receipt("NATIVE_LAUNCH_FAILED", false, nativeCode: error.NativeErrorCode); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return Receipt("NATIVE_LAUNCH_FAILED", false); }
    }
}
