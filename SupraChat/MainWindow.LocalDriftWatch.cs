using SupraChat.Core;

namespace SupraChat;

public partial class MainWindow
{
    // One application-owned service supplies all workspace views. A workspace is
    // a projection, not a second scheduler or settings authority.
    private LocalDriftWatchService? _localDriftWatch;
    private CancellationTokenSource? _localDriftWatchLifetime;
    private Task _localDriftWatchRun = Task.CompletedTask;
    private Task? _localDriftWatchStop;

    private void InitializeLocalDriftWatch()
    {
        if (_previewMode) return;
        _localDriftWatch = new LocalDriftWatchService();
        Opened += (_, _) => StartLocalDriftWatch();
    }

    private void StartLocalDriftWatch()
    {
        if (_previewMode || _windowClosed || _applicationShutdownRequested ||
            _localDriftWatch is null || _localDriftWatchLifetime is not null) return;
        _localDriftWatchLifetime = new CancellationTokenSource();
        var watch = _localDriftWatch;
        var token = _localDriftWatchLifetime.Token;
        _localDriftWatchRun = RunLocalDriftWatchOwnedAsync(watch, token);
    }

    private static async Task RunLocalDriftWatchOwnedAsync(LocalDriftWatchService watch, CancellationToken token)
    {
        try { await watch.RunAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // Keep storage/protocol faults on the watch's status/control surface.
        // They must not become an unobserved exception or close the application.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private Task StopLocalDriftWatchAsync() =>
        _localDriftWatchStop ??= StopLocalDriftWatchCoreAsync();

    private async Task StopLocalDriftWatchCoreAsync()
    {
        _localDriftWatchLifetime?.Cancel();
        if (_localDriftWatch is { } watch) await watch.DisposeAsync();
        await _localDriftWatchRun;
        _localDriftWatchLifetime?.Dispose();
        _localDriftWatchLifetime = null;
    }

    private void ResumeLocalDriftWatchAfterIncompleteClose()
    {
        if (_previewMode || _windowClosed || _localDriftWatchStop is not { IsCompletedSuccessfully: true }) return;
        _localDriftWatchStop = null;
        _localDriftWatch = new LocalDriftWatchService();
        foreach (var workspace in _pairedChatSessions)
            workspace.Workbench.AttachDriftWatch(_localDriftWatch);
        StartLocalDriftWatch();
    }
}
