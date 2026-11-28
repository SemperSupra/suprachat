using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace SupraChat.Core;

public sealed class PreparedBrowserExtension
{
    [JsonIgnore] public string DirectoryPath { get; }
    [JsonIgnore] public string ArchivePath { get; }
    public string Version => WindowsBrowserExtensions.Version;
    public string ArchiveSha256 => WindowsBrowserExtensions.ArchiveSha256;
    internal IReadOnlyDictionary<string, ExtensionFile> Files { get; }
    internal PreparedBrowserExtension(string directoryPath, string archivePath, IReadOnlyDictionary<string, ExtensionFile> files)
    { DirectoryPath = directoryPath; ArchivePath = archivePath; Files = files; }
}

internal sealed record ExtensionFile(long Length, string Sha256);
public sealed record WindowsBrowserExtensionInfo(string Id, string Name, bool Enabled);
public sealed record WindowsBrowserExtensionRegistration(string Schema, string ExtensionId, string Name,
    string Version, string ArchiveSha256, bool Enabled, bool InventoryVerified, bool GmApiExecutionVerified = false);

/// <summary>
/// The pinned upstream Violentmonkey package only. This is not a general extension
/// installer. Registration, dashboard navigation and actual userscript execution
/// are separate observations; installing a manager proves only registration.
/// </summary>
public static class WindowsBrowserExtensions
{
    public const string Version = "2.50.0";
    public const string ArchiveSha256 = "72f1de5a2edc4bc3cd3b3ca06c2b3631cdde4f06f8ed9e8b2b565bf77258b36c";
    public const string PackageFileName = "Violentmonkey-mv3-v2.50.0.zip";
    public const string PackageUrl = "https://github.com/violentmonkey/violentmonkey/releases/download/v2.50.0/Violentmonkey-mv3-v2.50.0.zip";
    public const string ExecutionQualification = "Embedded userscript execution is not qualified: the tested WebView2 runtime lacked the required userScripts API. " +
        "Official MCP is also unqualified; its current integration requires Violentmonkey 2.50.1 or newer, beyond this pinned package.";
    private const long MaximumArchiveBytes = 64L * 1024 * 1024;
    private const long MaximumExpandedBytes = 128L * 1024 * 1024;
    private static readonly SemaphoreSlim PrepareGate = new(1, 1);

    public static async Task<PreparedBrowserExtension> PreparePinnedAsync(string zipPath, string ownedRoot,
        CancellationToken cancellationToken = default)
    {
        await PrepareGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => PreparePinned(zipPath, ownedRoot, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { PrepareGate.Release(); }
    }

    public static async Task<WindowsBrowserExtensionRegistration> InstallAsync(IntPtr coreWebView2Pointer,
        PreparedBrowserExtension prepared, CancellationToken cancellationToken = default)
    {
        WindowsBrowserEnvironment.RequireSta();
        ArgumentNullException.ThrowIfNull(prepared);
        await Task.Run(() => VerifyDirectory(prepared.DirectoryPath, prepared.Files, cancellationToken), cancellationToken);
        WindowsBrowserEnvironment.RequireSta();
        var core = FromPointer(coreWebView2Pointer);
        var added = await core.Profile.AddBrowserExtensionAsync(prepared.DirectoryPath).WaitAsync(cancellationToken);
        var inventory = await core.Profile.GetBrowserExtensionsAsync().WaitAsync(cancellationToken);
        var observed = inventory.SingleOrDefault(value => value.Id == added.Id)
            ?? throw new InvalidOperationException("The userscript manager was not observed in the browser profile after registration.");
        ValidateId(observed.Id);
        return new("suprachat-browser-extension-registration/v1", observed.Id, observed.Name, Version, ArchiveSha256,
            observed.IsEnabled, true);
    }

    public static async Task<IReadOnlyList<WindowsBrowserExtensionInfo>> InventoryAsync(IntPtr coreWebView2Pointer,
        CancellationToken cancellationToken = default)
    {
        WindowsBrowserEnvironment.RequireSta();
        var inventory = await FromPointer(coreWebView2Pointer).Profile.GetBrowserExtensionsAsync().WaitAsync(cancellationToken);
        return inventory.Select(value => new WindowsBrowserExtensionInfo(value.Id, value.Name, value.IsEnabled)).ToArray();
    }

    /// <summary>Requests navigation. Observe NavigationCompleted and the actual dashboard separately.</summary>
    public static void OpenDashboard(IntPtr coreWebView2Pointer, string extensionId)
    {
        WindowsBrowserEnvironment.RequireSta();
        FromPointer(coreWebView2Pointer).Navigate(DashboardUri(extensionId).AbsoluteUri);
    }

    public static Uri DashboardUri(string extensionId)
    {
        ValidateId(extensionId);
        return new Uri($"chrome-extension://{extensionId}/options/index.html");
    }

    private static CoreWebView2 FromPointer(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("The native browser view is not ready.");
        return CoreWebView2.CreateFromComICoreWebView2(pointer);
    }

    private static void ValidateId(string value)
    {
        if (value is null || !Regex.IsMatch(value, "\\A[a-p]{32}\\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("The browser did not supply a valid extension identity.", nameof(value));
    }

    private static PreparedBrowserExtension PreparePinned(string zipPath, string ownedRoot, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(zipPath) || !Path.IsPathFullyQualified(ownedRoot))
            throw new ArgumentException("The package and application-owned extension directory must be absolute paths.");
        RequireNoLinks(ownedRoot);
        Directory.CreateDirectory(ownedRoot);
        var archivePath = Path.Combine(ownedRoot, PackageFileName);
        var target = Path.Combine(ownedRoot, "violentmonkey-" + Version + "-" + ArchiveSha256[..16]);
        if (File.Exists(archivePath)) VerifyArchive(archivePath, token);
        else
        {
            var stagedArchive = Path.Combine(ownedRoot, "package-staging-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                CopyBounded(zipPath, stagedArchive, token);
                VerifyArchive(stagedArchive, token);
                try { File.Move(stagedArchive, archivePath, overwrite: false); }
                catch (IOException) when (File.Exists(archivePath)) { VerifyArchive(archivePath, token); }
                File.SetAttributes(archivePath, File.GetAttributes(archivePath) | FileAttributes.ReadOnly);
            }
            finally { if (File.Exists(stagedArchive)) File.Delete(stagedArchive); }
        }
        // Even if a cache exists, a caller-supplied different file must pass the exact pin.
        if (!string.Equals(Path.GetFullPath(zipPath), Path.GetFullPath(archivePath), StringComparison.OrdinalIgnoreCase))
            VerifyArchive(zipPath, token);
        var staging = Path.Combine(ownedRoot, "extension-staging-" + Guid.NewGuid().ToString("N"));
        var files = new Dictionary<string, ExtensionFile>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(staging);
            using (var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                if (archive.Entries.Count > 4096) throw new InvalidDataException("The userscript manager package exceeds its file-count bound.");
                long expanded = 0;
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var path = entry.FullName;
                    var pieces = path.TrimEnd('/').Split('/');
                    if (path.Length > 512 || path.Contains('\\') || path.StartsWith('/') || path.Any(char.IsControl) ||
                        pieces.Any(piece => piece.Length == 0 || piece is "." or ".." || piece.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0) ||
                        ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                        throw new InvalidDataException("The userscript manager package contains an unsafe file path.");
                    var destination = Path.Combine(staging, Path.Combine(pieces));
                    if (path.EndsWith('/')) { Directory.CreateDirectory(destination); continue; }
                    expanded = checked(expanded + entry.Length);
                    if (entry.Length > 32L * 1024 * 1024 || expanded > MaximumExpandedBytes || files.ContainsKey(path))
                        throw new InvalidDataException("The userscript manager package exceeds its content bound or has duplicate files.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using (var input = entry.Open())
                    using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        CopyBounded(input, output, entry.Length, token);
                    using var extracted = File.OpenRead(destination);
                    files.Add(path, new(entry.Length, Convert.ToHexString(SHA256.HashData(extracted)).ToLowerInvariant()));
                }
            }
            VerifyManifest(staging);
            if (Directory.Exists(target)) VerifyDirectory(target, files, token);
            else
            {
                foreach (var file in files.Keys)
                {
                    var path = Path.Combine(staging, file.Replace('/', Path.DirectorySeparatorChar));
                    File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                }
                try { Directory.Move(staging, target); }
                catch (IOException) when (Directory.Exists(target)) { VerifyDirectory(target, files, token); }
            }
            return new(target, archivePath, files);
        }
        finally { DeleteStaging(staging); }
    }

    private static void VerifyArchive(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireNoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumArchiveBytes ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This is not the pinned upstream Violentmonkey MV3 2.50.0 package. Its SHA-256 does not match.");
    }

    private static void VerifyManifest(string directory)
    {
        using var stream = File.OpenRead(Path.Combine(directory, "manifest.json"));
        if (stream.Length > 1024 * 1024) throw new InvalidDataException("The extension manifest exceeds its bound.");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
        var manifest = document.RootElement;
        if (!manifest.TryGetProperty("manifest_version", out var mv) || mv.GetInt32() != 3 ||
            !manifest.TryGetProperty("version", out var version) || version.GetString() != Version ||
            !manifest.TryGetProperty("options_ui", out var options) || !options.TryGetProperty("page", out var page) ||
            page.GetString() is not ("options/index.html" or "options/index.html#settings"))
            throw new InvalidDataException("The pinned userscript manager manifest does not match the supported MV3 version and dashboard.");
        if (!File.Exists(Path.Combine(directory, "options", "index.html")))
            throw new InvalidDataException("The pinned userscript manager dashboard is missing.");
    }

    private static void VerifyDirectory(string directory, IReadOnlyDictionary<string, ExtensionFile> expected, CancellationToken token)
    {
        RequireNoLinks(directory);
        var directories = new Queue<string>();
        directories.Enqueue(directory);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (directories.TryDequeue(out var current))
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("The owned extension contains a filesystem link.");
                if (attributes.HasFlag(FileAttributes.Directory)) { directories.Enqueue(path); continue; }
                var relative = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
                if (!found.Add(relative) || !expected.TryGetValue(relative, out var declared))
                    throw new InvalidDataException("The owned extension contains an unexpected file. Reinstall from the pinned package in a fresh directory.");
                using var stream = File.OpenRead(path);
                if (stream.Length != declared.Length ||
                    !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), declared.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The owned extension has changed. Reinstall from the pinned package in a fresh directory.");
            }
        if (found.Count != expected.Count) throw new InvalidDataException("The owned extension is incomplete. Reinstall from the pinned package.");
    }

    private static void RequireNoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Use an application-owned extension directory without filesystem links.");
    }

    private static void CopyBounded(string source, string destination, CancellationToken token)
    {
        RequireNoLinks(source);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        CopyBounded(input, output, MaximumArchiveBytes, token);
    }

    private static void CopyBounded(Stream input, Stream output, long maximum, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        long written = 0;
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            written += count;
            if (written > maximum) throw new InvalidDataException("The userscript manager package exceeds its content bound.");
            output.Write(buffer, 0, count);
        }
    }

    private static void DeleteStaging(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
