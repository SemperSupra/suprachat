using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SupraChat.Core;

internal static class PosixShellDiscovery
{
    internal static TerminalProfileCatalog Discover(string? windowsSettingsPath)
    {
        var runtime = InteractiveTerminalFactory.Observe();
        var notices = new List<TerminalProfileNotice>();
        if (windowsSettingsPath is not null)
            notices.Add(new("WINDOWS_SETTINGS_NOT_APPLICABLE", "Windows Terminal launch profiles apply on Windows. This platform uses its installed shells and normal startup files."));
        var candidates = new List<(string Path, string Source)>();
        var environmentShell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(environmentShell)) candidates.Add((environmentShell, "SHELL-environment"));
        try
        {
            if (File.Exists("/etc/shells"))
            {
                using var stream = new FileStream("/etc/shells", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096);
                var buffer = new char[64 * 1024 + 1];
                var length = reader.ReadBlock(buffer, 0, buffer.Length);
                if (length == buffer.Length) notices.Add(new("SHELLS_FILE_TOO_LARGE", "The system shell list exceeds the discovery limit; PATH and SHELL candidates remain available."));
                else
                    foreach (var line in new string(buffer, 0, length).Split('\n'))
                    {
                        var path = line.Split('#', 2)[0].Trim();
                        if (path.StartsWith('/') && !path.Any(char.IsControl)) candidates.Add((path, "/etc/shells"));
                    }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notices.Add(new("SHELLS_FILE_UNREADABLE", "The system shell list could not be read; PATH and SHELL candidates remain available."));
        }
        foreach (var shell in new[] { "bash", "zsh", "fish", "ksh", "sh", "dash", "pwsh", "nu", "xonsh", "elvish" })
            if (ResolveExecutable(shell) is { } executable) candidates.Add((executable, "PATH"));
        return Build(candidates, environmentShell, runtime, notices,
            elevationAvailable: ResolveExecutable("sudo") is not null);
    }

    internal static TerminalProfileCatalog Build(IEnumerable<(string Path, string Source)> candidates, string? preferred,
        TerminalRuntimeSnapshot runtime, List<TerminalProfileNotice>? notices = null,
        Func<string, bool>? isExecutable = null, Func<string, string>? canonicalize = null,
        bool elevationAvailable = false)
    {
        notices ??= [];
        isExecutable ??= IsExecutable;
        canonicalize ??= Canonicalize;
        var profiles = new List<TerminalLaunchProfile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? canonicalPreferred = null;
        if (preferred is not null && IsAbsolute(preferred) && isExecutable(preferred)) canonicalPreferred = canonicalize(preferred);
        var bounded = candidates.Take(257).ToArray();
        if (bounded.Length > 256)
            notices.Add(new("SHELL_CANDIDATES_TRUNCATED", "Only the first 256 shell candidates were inspected. Additional programs can be selected by their executable path."));
        foreach (var (path, source) in bounded.Take(256))
        {
            if (!IsAbsolute(path) || path.Any(char.IsControl) || !isExecutable(path)) continue;
            var canonical = canonicalize(path);
            if (!seen.Add(canonical)) continue;
            var name = Path.GetFileName(path);
            // Invoke the actual entrypoint (e.g. sh vs bash), retaining its shell semantics.
            // Deduplicate symlink aliases only for the same basename; sh may intentionally be dash.
            var args = name is "bash" or "zsh" or "ksh" or "fish" or "sh" or "dash" or "rbash"
                ? runtime.Os == "macos" ? new[] { "-l", "-i" } : new[] { "-i" }
                : name == "pwsh" ? new[] { "-NoLogo" } : Array.Empty<string>();
            profiles.Add(new("posix:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()[..24],
                name, source, false, canonical == canonicalPreferred, runtime.Available,
                runtime.Available ? null : runtime.Reason, [])
            {
                Executable = path, ArgumentList = args, Platform = runtime.Os,
                ElevationAvailable = runtime.Available && elevationAvailable
            });
        }
        if (!profiles.Any(profile => profile.IsDefault) && profiles.Count > 0)
        {
            var preferredName = runtime.Os == "macos" ? "zsh" : "bash";
            var index = profiles.FindIndex(profile => profile.Name == preferredName);
            if (index < 0) index = 0;
            profiles[index] = profiles[index] with { IsDefault = true };
        }
        if (!runtime.Available) notices.Add(new("PTY_RUNTIME_UNAVAILABLE", runtime.Reason));
        if (profiles.Count == 0) notices.Add(new("NO_EXECUTABLE_SHELL", "No executable shell was discovered. Choose an installed program by its absolute path."));
        notices.Add(new("DISCOVERY_ONLY", "Shell paths and execution permissions were observed without starting them. Startup files, interactive behavior and exit are verified only when a session runs."));
        return new(profiles, notices, "native-posix-shells", runtime.Available, false, runtime.Backend, runtime);
    }

    internal static string? ResolveExecutable(string value, IReadOnlyDictionary<string, string?>? environment = null,
        string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\0', '\r', '\n']) >= 0) return null;
        if (value.Contains('/'))
        {
            var candidate = IsAbsolute(value) ? value : Path.GetFullPath(value, workingDirectory ?? Directory.GetCurrentDirectory());
            return IsExecutable(candidate) ? candidate : null;
        }
        var path = environment is not null && environment.TryGetValue("PATH", out var custom) ? custom
            : Environment.GetEnvironmentVariable("PATH");
        foreach (var root in (path ?? "/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            // Discovery does not make an implicit current-directory executable choice.
            if (!IsAbsolute(root)) continue;
            var candidate = Path.Combine(root, value);
            if (IsExecutable(candidate)) return candidate;
        }
        return null;
    }

    internal static bool IsExecutable(string value) => !OperatingSystem.IsWindows() && IsAbsolute(value) &&
        File.Exists(value) && access(value, 1) == 0;

    private static bool IsAbsolute(string path) => path.StartsWith('/') && !path.Contains('\0');

    private static string Canonicalize(string path)
    {
        // Resolve parent-directory links too (/bin -> /usr/bin is common).
        // Keep the invoked basename because sh and bash can share a binary but differ in behavior.
        var resolved = realpath(path, IntPtr.Zero);
        if (resolved != IntPtr.Zero)
        {
            try { return Marshal.PtrToStringUTF8(resolved) + "#" + Path.GetFileName(path); }
            finally { free(resolved); }
        }
        return Path.GetFullPath(path) + "#" + Path.GetFileName(path);
    }

    [DllImport("libc", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int mode);

    [DllImport("libc", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc", CallingConvention = CallingConvention.Cdecl)]
    private static extern void free(IntPtr allocation);
}
