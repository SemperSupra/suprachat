using System.Text.Json;

namespace SupraChat.Core;

/// <summary>
/// Locally controlled public-upstream watch. The caller owns its lifetime. No hosted task, OS task,
/// account/model call, tool execution, upgrade, DLE, transcript store, or generic job scheduler exists here.
/// </summary>
public sealed class LocalDriftWatchService : IAsyncDisposable
{
    public const int MinimumCadenceMinutes = 15;
    public const int MaximumCadenceMinutes = 1440;
    public const int DefaultCadenceMinutes = 60;
    public const int MaximumResponseBytes = 1048576;
    public const int RequestTimeoutSeconds = 12;
    public const string SettingsSchema = "suprachat-local-drift-watch-settings/v1";
    public const string ReceiptSchema = "suprachat-local-drift-watch-receipt/v1";
    public const string StatusSchema = "suprachat-local-drift-watch-status/v1";
    private readonly LocalDriftWatchStore _store;
    private readonly IReadOnlyList<LocalDriftWatchSource> _sources;
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _loopInterval;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private readonly HashSet<Task> _manualOperations = new();
    private Task? _runner;
    private Task? _dispose;
    private volatile bool _running;
    private volatile bool _checking;
    private volatile bool _storageFault;
    private string? _lastPublishedStatus;

    public LocalDriftWatchService(string? stateDirectory = null)
        : this(stateDirectory, null, TimeProvider.System, TimeSpan.FromSeconds(1)) { }

    internal LocalDriftWatchService(string? stateDirectory, HttpMessageHandler? handler,
        TimeProvider clock, TimeSpan? loopInterval = null)
    {
        _sources = LocalDriftWatchSources.Load();
        _store = new(stateDirectory, _sources);
        _clock = clock;
        _loopInterval = loopInterval ?? TimeSpan.FromSeconds(1);
        _client = LocalDriftWatchSources.CreateClient(handler);
    }

    public event Action? Changed;

    public static LocalDriftWatchContract DescribeContract() => new(
        "suprachat-local-drift-watch-contract/v1", false, DefaultCadenceMinutes, MinimumCadenceMinutes,
        MaximumCadenceMinutes, MaximumResponseBytes, RequestTimeoutSeconds, "AppState/drift-watch",
        LocalDriftWatchSources.Load());

    public Task<LocalDriftWatchStatus> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return ReadStatusCoreAsync(cancellationToken);
    }

    public Task<LocalDriftWatchStatus> UpdateSettingsAsync(bool? enabled = null, int? cadenceMinutes = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (cadenceMinutes is < MinimumCadenceMinutes or > MaximumCadenceMinutes)
            throw new ArgumentOutOfRangeException(nameof(cadenceMinutes), "DRIFT_WATCH_CADENCE_OUT_OF_RANGE");
        if (enabled is null && cadenceMinutes is null) throw new ArgumentException("DRIFT_WATCH_NO_SETTING_CHANGE");
        return TrackManual(() => UpdateSettingsCoreAsync(enabled, cadenceMinutes, cancellationToken));
    }

    private async Task<LocalDriftWatchStatus> UpdateSettingsCoreAsync(bool? enabled, int? cadenceMinutes,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            await _store.UpdateAsync(enabled, cadenceMinutes, linked.Token).ConfigureAwait(false);
            _storageFault = false;
        }
        catch (Exception error) when (StateFailure(error))
        {
            _storageFault = true;
            Notify();
            throw new InvalidOperationException("DRIFT_WATCH_SETTINGS_UNCONFIRMED");
        }
        var status = await ReadStatusCoreAsync(linked.Token).ConfigureAwait(false);
        Publish(status);
        return status;
    }

    /// <summary>One explicit bounded pass, including while paused. Never changes saved Enabled intent.</summary>
    public Task<LocalDriftWatchStatus> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return TrackManual(() => CheckAsync(automatic: false, cancellationToken));
    }

    /// <summary>Observe saved intent for this foreground/app lifetime. Calling Run never enables it.</summary>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_runner is { IsCompleted: false }) return _runner;
            return _runner = RunCoreAsync(cancellationToken);
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _running = true;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var status = await ReadStatusCoreAsync(linked.Token).ConfigureAwait(false);
                Publish(status);
                if (status.Settings.Enabled && status.State != "STATE_INVALID" && !_storageFault &&
                    status.NextCheckDueAtUtc is { } due && _clock.GetUtcNow() >= due && !status.IsChecking)
                    await CheckAsync(automatic: true, linked.Token).ConfigureAwait(false);
                await Task.Delay(_loopInterval, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception error) when (StateFailure(error)) { _storageFault = true; }
        finally
        {
            _running = false;
            Notify();
        }
    }

    private async Task<LocalDriftWatchStatus> CheckAsync(bool automatic, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        if (!await _operation.WaitAsync(0, linked.Token).ConfigureAwait(false))
            return (await ReadStatusCoreAsync(linked.Token).ConfigureAwait(false)) with { CheckDisposition = "ALREADY_CHECKING" };
        string disposition = "STATE_INVALID";
        Guid? committed = null;
        try
        {
            await using var owner = _store.TryAcquireCheckLease();
            if (owner is null) return (await ReadStatusCoreAsync(linked.Token).ConfigureAwait(false)) with { CheckDisposition = "ACTIVE_ELSEWHERE" };
            var stored = await _store.ReadAsync(linked.Token).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            if (!stored.SettingsValid || automatic && (!stored.Settings.Enabled || !stored.ReceiptValid || _storageFault) ||
                stored.Receipt is { } timed && timed.CompletedAtUtc > now)
                return (await ReadStatusCoreAsync(linked.Token, ignoreOwnLease: true).ConfigureAwait(false)) with { CheckDisposition = "STATE_INVALID" };
            // The shared cadence is a rate fence across builds, including historical pin identities.
            // Otherwise two builds can alternately overwrite latest.json and poll on every loop tick.
            if (automatic && stored.Receipt is { } prior &&
                now < prior.CompletedAtUtc.AddMinutes(stored.Settings.CadenceMinutes))
                return await ReadStatusCoreAsync(linked.Token, ignoreOwnLease: true).ConfigureAwait(false);

            _checking = true;
            Notify();
            Guid pauseEpoch = stored.Settings.PauseEpoch;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            using var monitorStop = new CancellationTokenSource();
            var monitor = ObservePauseAsync(pauseEpoch, automatic, request, monitorStop.Token);
            LocalDriftWatchObservation[] observations;
            try
            {
                observations = await Task.WhenAll(_sources.Select(source => LocalDriftWatchSources.ObserveAsync(
                    _client, source, stored.Receipt?.Observations.FirstOrDefault(value => value.SourceId == source.SourceId),
                    _clock, request.Token))).ConfigureAwait(false);
            }
            finally
            {
                monitorStop.Cancel();
                await monitor.ConfigureAwait(false);
            }
            // Read again before the atomic commit fence; a fast Pause/Start cannot produce a successful receipt.
            var (currentSettings, valid) = await _store.ReadSettingsAsync(CancellationToken.None).ConfigureAwait(false);
            bool fenced = !valid || currentSettings.PauseEpoch != pauseEpoch || automatic && !currentSettings.Enabled;
            // A recovered final settings read cannot revive a cohort already cancelled by its monitor.
            string? blockReason = CommitBlockReason(valid, fenced, linked.IsCancellationRequested,
                request.IsCancellationRequested, _storageFault);
            disposition = blockReason ?? "CANCELLED";
            if (blockReason is null)
            {
                string fingerprint = Fingerprint(observations);
                bool complete = observations.All(value => value.Complete);
                var receipt = new LocalDriftWatchReceipt(ReceiptSchema, Guid.NewGuid(), now, _clock.GetUtcNow(),
                    complete ? observations.Any(value => value.State == LocalDriftWatchObservationState.VersionDifference)
                        ? "UPSTREAM_VERSION_DIFFERENCE" : "UPSTREAM_PIN_MATCH" : "UNKNOWN",
                    complete, fingerprint, stored.Receipt is not null && stored.Receipt.Fingerprint != fingerprint,
                    Array.AsReadOnly(observations.OrderBy(value => value.SourceId, StringComparer.Ordinal).ToArray()));
                if (await _store.CommitAsync(receipt, pauseEpoch, automatic, linked.Token).ConfigureAwait(false))
                {
                    _storageFault = false;
                    committed = receipt.CheckId;
                    disposition = complete ? "COMPLETED" : "UNKNOWN";
                }
                else disposition = "PAUSED_DURING_CHECK";
            }
            // A cancelled/fenced pass cannot refresh historical evidence, and never changes saved Enabled.
            // Capture the action receipt before releasing the check lease, so another process cannot
            // replace latest.json between this commit and its acknowledgement to the caller.
            _checking = false;
            var completedStatus = await ReadStatusCoreAsync(CancellationToken.None, ignoreOwnLease: true).ConfigureAwait(false);
            Publish(completedStatus);
            return completedStatus with { CheckDisposition = disposition, CommittedCheckId = committed };
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { disposition = "CANCELLED"; }
        catch (Exception error) when (StateFailure(error)) { _storageFault = true; disposition = "STORAGE_FAILURE"; }
        finally
        {
            _checking = false;
            _operation.Release();
            Notify();
        }
        var result = await ReadStatusCoreAsync(CancellationToken.None).ConfigureAwait(false);
        Publish(result);
        return result with { CheckDisposition = disposition, CommittedCheckId = committed };
    }

    internal static string? CommitBlockReason(bool settingsValid, bool fenced, bool callerCancelled,
        bool requestCancelled, bool storageFault)
    {
        if (!settingsValid) return "STATE_INVALID";
        if (fenced) return "PAUSED_DURING_CHECK";
        if (callerCancelled) return "CANCELLED";
        if (requestCancelled) return storageFault ? "STORAGE_FAILURE" : "CANCELLED";
        return null; // Explicit noncancelled recovery after an earlier storage fault remains possible.
    }

    private async Task ObservePauseAsync(Guid epoch, bool automatic, CancellationTokenSource request, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var (settings, valid) = await _store.ReadSettingsAsync(stop).ConfigureAwait(false);
                if (!valid || settings.PauseEpoch != epoch || automatic && !settings.Enabled)
                { request.Cancel(); return; }
                await Task.Delay(100, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (StateFailure(error)) { _storageFault = true; request.Cancel(); }
    }

    private async Task<LocalDriftWatchStatus> ReadStatusCoreAsync(CancellationToken cancellationToken, bool ignoreOwnLease = false)
    {
        try
        {
            var stored = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            bool busy = _checking || !ignoreOwnLease && _store.CheckLeaseBusy();
            bool future = stored.Receipt is { } value && (value.CompletedAtUtc > now ||
                value.Observations.Any(observation => observation.ObservedAtUtc > now));
            bool valid = stored.SettingsValid && stored.ReceiptValid && !_storageFault && !future;
            bool fresh = valid && ReceiptUsesCurrentPins(stored.Receipt) && stored.Receipt is { Complete: true } receipt &&
                receipt.Observations.All(observation => observation.ObservedAtUtc is { } time &&
                    now >= time && now - time <= TimeSpan.FromMinutes(stored.Settings.CadenceMinutes + 5));
            DateTimeOffset? due = stored.Settings.Enabled && valid
                ? stored.Receipt is { } previous
                    ? previous.CompletedAtUtc.AddMinutes(stored.Settings.CadenceMinutes) : now
                : null;
            string state = !valid ? "STATE_INVALID" : _checking ? "CHECKING" : busy ? "CHECK_ACTIVE_ELSEWHERE" :
                !stored.Settings.Enabled ? "PAUSED" : _running ? "WAITING" : "ENABLED_NO_RUNNER_OBSERVED";
            return new(StatusSchema, state, stored.Settings, stored.Receipt, busy, _running,
                _running ? "THIS_PROCESS" : busy ? "OTHER_PROCESS_CHECK_ACTIVE" : "NOT_OBSERVED", due, fresh);
        }
        catch (Exception error) when (StateFailure(error))
        {
            _storageFault = true;
            return new(StatusSchema, "STATE_INVALID", LocalDriftWatchStore.Defaults, null, _checking,
                _running, _running ? "THIS_PROCESS" : "NOT_OBSERVED", null, false);
        }
    }

    private bool ReceiptUsesCurrentPins(LocalDriftWatchReceipt? receipt) => receipt is not null &&
        _sources.All(source => receipt.Observations.Any(observation => observation.SourceId == source.SourceId &&
            observation.PinnedVersion == source.PinnedVersion && observation.PinEvidenceDigest == source.PinEvidenceDigest));

    internal static string Fingerprint(IReadOnlyList<LocalDriftWatchObservation> observations) =>
        LocalDriftWatchSources.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "suprachat-local-drift-watch-semantic/v1",
            Sources = observations.OrderBy(value => value.SourceId, StringComparer.Ordinal).Select(value => new
            {
                value.SourceId, value.PinnedVersion, value.State, value.LastObservedVersion, value.Complete, value.Reason
            }).ToArray()
        }));

    private void Publish(LocalDriftWatchStatus status)
    {
        string signature = string.Join('|', status.Settings.Revision, status.State, status.LatestReceipt?.CheckId,
            status.IsChecking, status.IsRunningInThisProcess, status.RunnerPresence, status.LatestReceiptFresh);
        bool changed;
        lock (_sync) { changed = _lastPublishedStatus != signature; _lastPublishedStatus = signature; }
        if (changed) Notify();
    }

    private void Notify()
    {
        if (Changed is not { } subscribers) return;
        foreach (Action subscriber in subscribers.GetInvocationList())
            try { subscriber(); } catch (Exception) { /* UI observers cannot become watch authority or stop cleanup. */ }
    }

    private static bool StateFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or NotSupportedException;

    private Task<LocalDriftWatchStatus> TrackManual(Func<Task<LocalDriftWatchStatus>> operation)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var task = operation();
            _manualOperations.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (_sync) _manualOperations.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_lifetime.IsCancellationRequested) throw new ObjectDisposedException(nameof(LocalDriftWatchService));
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync) return new(_dispose ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _lifetime.Cancel();
        // Cancels manual checks as well as the loop. Shared saved intent is deliberately untouched.
        await _operation.WaitAsync().ConfigureAwait(false);
        _operation.Release();
        Task? runner;
        Task[] manual;
        lock (_sync) { runner = _runner; manual = _manualOperations.ToArray(); }
        if (runner is not null) await runner.ConfigureAwait(false);
        try { await Task.WhenAll(manual).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException || StateFailure(error)) { }
        _client.Dispose();
        _running = false;
        Notify();
    }
}
