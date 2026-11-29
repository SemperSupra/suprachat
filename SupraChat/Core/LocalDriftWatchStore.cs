using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

internal sealed record LocalDriftWatchStoredState(LocalDriftWatchSettings Settings, bool SettingsValid,
    LocalDriftWatchReceipt? Receipt, bool ReceiptValid);

/// <summary>Only local intent and the latest bounded receipt. Lock files carry no task authority.</summary>
internal sealed class LocalDriftWatchStore
{
    internal const int MaximumStateBytes = 65536;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        MaxDepth = 16
    };
    private readonly string _directory;
    private readonly IReadOnlyList<LocalDriftWatchSource> _sources;

    internal LocalDriftWatchStore(string? directory, IReadOnlyList<LocalDriftWatchSource> sources)
    {
        directory ??= Path.Combine(AppState.DirectoryPath, "drift-watch");
        if (!Path.IsPathFullyQualified(directory) || Path.GetPathRoot(directory) == Path.GetFullPath(directory))
            throw new ArgumentException("DRIFT_WATCH_ABSOLUTE_STATE_DIRECTORY_REQUIRED", nameof(directory));
        _directory = Path.GetFullPath(directory);
        _sources = sources;
    }

    internal string DirectoryPath => _directory;
    internal static LocalDriftWatchSettings Defaults => new(LocalDriftWatchService.SettingsSchema, false,
        LocalDriftWatchService.DefaultCadenceMinutes, Guid.Empty, Guid.Empty);

    internal async Task<LocalDriftWatchStoredState> ReadAsync(CancellationToken cancellationToken)
    {
        var (settings, settingsValid) = await ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        var bytes = await ReadFileAsync("latest.json", cancellationToken).ConfigureAwait(false);
        if (bytes is null) return new(settings, settingsValid, null, true);
        try
        {
            using var document = LocalDriftWatchSources.ParseJson(bytes);
            if (!ValidReceiptLiterals(document.RootElement)) return new(settings, settingsValid, null, false);
            var receipt = document.RootElement.Deserialize<LocalDriftWatchReceipt>(Json);
            return ValidReceipt(receipt) ? new(settings, settingsValid, receipt, true) : new(settings, settingsValid, null, false);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        { return new(settings, settingsValid, null, false); }
    }

    internal async Task<(LocalDriftWatchSettings Settings, bool Valid)> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        var bytes = await ReadFileAsync("settings.json", cancellationToken).ConfigureAwait(false);
        if (bytes is null) return (Defaults, true);
        try
        {
            using var document = LocalDriftWatchSources.ParseJson(bytes);
            var root = document.RootElement;
            string[] fields = ["schema", "enabled", "cadence_minutes", "revision", "pause_epoch"];
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != fields.Length ||
                fields.Any(field => !root.TryGetProperty(field, out _))) return (Defaults, false);
            var value = root.Deserialize<LocalDriftWatchSettings>(Json);
            return value is not null && value.Schema == LocalDriftWatchService.SettingsSchema && value.Revision != Guid.Empty &&
                value.CadenceMinutes is >= LocalDriftWatchService.MinimumCadenceMinutes and <= LocalDriftWatchService.MaximumCadenceMinutes
                ? (value, true) : (Defaults, false);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        { return (Defaults, false); }
    }

    internal async Task UpdateAsync(bool? enabled, int? cadenceMinutes, CancellationToken cancellationToken)
    {
        await using var lease = await AcquireSettingsLockAsync(cancellationToken).ConfigureAwait(false);
        var (current, valid) = await ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!valid) throw new InvalidOperationException("DRIFT_WATCH_SETTINGS_INVALID");
        // Partial writes read under the lock. A cadence edit cannot restore a stale Enabled=true.
        var next = current with
        {
            Enabled = enabled ?? current.Enabled,
            CadenceMinutes = cadenceMinutes ?? current.CadenceMinutes,
            Revision = Guid.NewGuid(),
            PauseEpoch = enabled == false ? Guid.NewGuid() : current.PauseEpoch
        };
        await WriteAtomicAsync("settings.json", next, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> CommitAsync(LocalDriftWatchReceipt receipt, Guid pauseEpoch, bool automatic,
        CancellationToken cancellationToken)
    {
        await using var lease = await AcquireSettingsLockAsync(cancellationToken).ConfigureAwait(false);
        var (current, valid) = await ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        // This fence is atomic with respect to Pause. A quick Pause/Start cannot revive an old check.
        if (!valid || current.PauseEpoch != pauseEpoch || automatic && !current.Enabled) return false;
        await WriteAtomicAsync("latest.json", receipt, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal FileStream? TryAcquireCheckLease()
    {
        EnsureDirectory();
        return TryLock(Path.Combine(_directory, "check.lock"), FileMode.OpenOrCreate);
    }

    internal bool CheckLeaseBusy()
    {
        string path = Path.Combine(_directory, "check.lock");
        if (!File.Exists(path)) return false;
        try { using var lease = TryOpenStatusProbe(); return lease is null; }
        catch (FileNotFoundException) { return false; }
    }

    internal FileStream? TryOpenStatusProbe()
    {
        try
        {
            // Observers share read access so they cannot report each other as an exclusive checker.
            // Actual ownership still uses a separately verified FileShare.None handle.
            return new FileStream(Path.Combine(_directory, "check.lock"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 1, FileOptions.None);
        }
        catch (IOException error) when (IsLeaseContention(error.HResult, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()))
        { return null; }
    }

    private async Task<FileStream> AcquireSettingsLockAsync(CancellationToken cancellationToken)
    {
        EnsureDirectory();
        long deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = TryLock(Path.Combine(_directory, "settings.lock"), FileMode.OpenOrCreate);
            if (lease is not null) return lease;
            if (Environment.TickCount64 >= deadline) throw new IOException("DRIFT_WATCH_SETTINGS_BUSY");
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FileStream? TryLock(string path, FileMode mode)
    {
        try
        {
            var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            try
            {
                // Unix FileStream treats unsupported advisory locks as best-effort success.
                // Our single-owner contract requires evidence that another exclusive open is denied.
                if (!OperatingSystem.IsWindows()) VerifyExclusiveLock(path);
                AppState.TryRestrict(path);
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }
        catch (IOException error) when (IsLeaseContention(error.HResult, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()))
        { return null; }
    }

    // Windows uses full HRESULTs; Unix FileStream exposes raw EWOULDBLOCK errno.
    // In particular Darwin's 35 is not Linux's 11. Other I/O faults are never "busy".
    internal static bool IsLeaseContention(int hResult, bool windows, bool macOS) => windows
        ? hResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : hResult == (macOS ? 35 : 11);

    internal static void VerifyExclusiveLock(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException error) when (IsLeaseContention(error.HResult, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()))
        { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        { throw new InvalidOperationException("DRIFT_WATCH_EXCLUSIVE_LEASE_UNVERIFIED"); }
        throw new InvalidOperationException("DRIFT_WATCH_EXCLUSIVE_LEASE_UNVERIFIED");
    }

    private void EnsureDirectory()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_directory);
        else Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private async Task<byte[]?> ReadFileAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(Path.Combine(_directory, name), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // An over-bound state file becomes invalid JSON, not an unbounded allocation or a new default-on state.
            if (stream.Length > MaximumStateBytes) return Array.Empty<byte>();
            return await LocalDriftWatchSources.ReadBoundedAsync(stream, MaximumStateBytes, cancellationToken).ConfigureAwait(false)
                   ?? Array.Empty<byte>();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private async Task WriteAtomicAsync<T>(string name, T value, CancellationToken cancellationToken)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumStateBytes) throw new IOException("DRIFT_WATCH_STATE_LIMIT");
        EnsureDirectory();
        string temporary = Path.Combine(_directory, "." + name + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                8192, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                AppState.TryRestrict(temporary);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, Path.Combine(_directory, name), overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private bool ValidReceipt(LocalDriftWatchReceipt? value)
    {
        if (value is null || value.Schema != LocalDriftWatchService.ReceiptSchema || value.CheckId == Guid.Empty ||
            value.AttemptedAtUtc == default || value.CompletedAtUtc < value.AttemptedAtUtc ||
            value.CompletedAtUtc > DateTimeOffset.MaxValue.AddMinutes(-LocalDriftWatchService.MaximumCadenceMinutes - 5) ||
            !Digest(value.Fingerprint) || value.Observations is null || value.Observations.Count != _sources.Count ||
            value.Outcome is not ("UPSTREAM_PIN_MATCH" or "UPSTREAM_VERSION_DIFFERENCE" or "UNKNOWN") ||
            value.Complete != value.Observations.All(observation => observation is { Complete: true })) return false;
        string expectedOutcome = value.Complete
            ? value.Observations.Any(observation => observation.State == LocalDriftWatchObservationState.VersionDifference)
                ? "UPSTREAM_VERSION_DIFFERENCE" : "UPSTREAM_PIN_MATCH" : "UNKNOWN";
        if (value.Outcome != expectedOutcome) return false;
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in value.Observations)
        {
            if (observation is null || !found.Add(observation.SourceId)) return false;
            var source = _sources.FirstOrDefault(item => item.SourceId == observation.SourceId);
            if (source is null || observation.SourceUri != source.SourceUri || observation.PinSource != source.PinSource ||
                observation.PinnedVersion is not null && !LocalDriftWatchSources.TryStableVersion(observation.PinnedVersion, out _, out _) ||
                observation.PinEvidenceDigest is not null && !Digest(observation.PinEvidenceDigest) ||
                !Enum.IsDefined(observation.State) || observation.Complete != (observation.State != LocalDriftWatchObservationState.Unknown) ||
                !KnownReason(observation.Reason) ||
                observation.State == LocalDriftWatchObservationState.PinMatch && observation.Reason != "AVAILABLE_VERSION_EQUALS_PIN" ||
                observation.State == LocalDriftWatchObservationState.VersionDifference && observation.Reason != "AVAILABLE_VERSION_DIFFERS_FROM_PIN" ||
                observation.State == LocalDriftWatchObservationState.Unknown && observation.Reason is "AVAILABLE_VERSION_EQUALS_PIN" or "AVAILABLE_VERSION_DIFFERS_FROM_PIN") return false;
            bool hasEvidence = observation.LastObservedVersion is not null && observation.ObservedAtUtc is not null && observation.EvidenceDigest is not null;
            bool noEvidence = observation.LastObservedVersion is null && observation.ObservedAtUtc is null && observation.EvidenceDigest is null;
            if (!hasEvidence && !noEvidence || observation.Complete && !hasEvidence ||
                hasEvidence && (!LocalDriftWatchSources.TryStableVersion(observation.LastObservedVersion, out _, out _) ||
                    !Digest(observation.EvidenceDigest) || observation.ObservedAtUtc == default(DateTimeOffset) ||
                    observation.ObservedAtUtc > value.CompletedAtUtc.AddSeconds(5))) return false;
            if (observation.Complete &&
                (!LocalDriftWatchSources.TryStableVersion(observation.PinnedVersion, out var pin, out _) ||
                 !LocalDriftWatchSources.TryStableVersion(observation.LastObservedVersion, out var observed, out _) ||
                 (pin!.CompareTo(observed) == 0) != (observation.State == LocalDriftWatchObservationState.PinMatch))) return false;
        }
        return value.Fingerprint == LocalDriftWatchService.Fingerprint(value.Observations);
    }

    private static bool ValidReceiptLiterals(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("evidence_scope", out var scope) || scope.ValueKind != JsonValueKind.String ||
            scope.GetString() != "PUBLIC_UPSTREAM_VERSION_AVAILABILITY_ONLY") return false;
        string[] flags = ["runtime_regression_proven", "model_behavior_qualified", "upgrade_authorized",
            "patch_execution_authorized", "model_invoked", "credentials_used"];
        return flags.All(name => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.False);
    }

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool KnownReason(string reason) => reason is
        "AVAILABLE_VERSION_EQUALS_PIN" or "AVAILABLE_VERSION_DIFFERS_FROM_PIN" or "PIN_UNAVAILABLE" or
        "REDIRECT_REFUSED" or "HTTP_RATE_OR_ACCESS_LIMIT" or "HTTP_FAILURE" or "RESPONSE_SOURCE_MISMATCH" or
        "RESPONSE_LIMIT" or "INVALID_OR_INCOMPLETE_RESPONSE" or "CANCELLED" or "REQUEST_TIMEOUT" or "NETWORK_FAILURE";
}
