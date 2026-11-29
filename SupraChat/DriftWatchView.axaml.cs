using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

/// <summary>A controls client of the one application-owned local watch runner.</summary>
public partial class DriftWatchView : UserControl
{
    private LocalDriftWatchService? _service;
    private LocalDriftWatchStatus? _status;
    private long _attachment;
    private long _readRevision;
    private long _cadenceRevision;
    private bool _cadenceDirty;
    private bool _restoringCadence;
    private bool _controlBusy;
    private bool _checkBusy;
    private int _refreshPosted;
    private CancellationTokenSource _readLifetime = new();
    private string? _notice;
    private Guid? _reviewCheck;
    private long _reviewAttachment;
    private bool _reviewReceiptFresh;

    public DriftWatchView()
    {
        InitializeComponent();
        var contract = LocalDriftWatchService.DescribeContract();
        WatchSourcesText.Text = string.Join("\n\n", contract.Sources.Select(source =>
            SourceName(source.SourceId) + "\n" + source.SourceUri + "\nProject pin: " + (source.PinnedVersion ?? "unknown") +
            "\nPin source: " + PinSourceName(source.PinSource)));
        WatchCadenceInput.ItemsSource = new[] { 15, 30, 60, 120, 240, 720, 1440 };
        WatchCadenceInput.SelectedItem = 60;
        WatchCadenceInput.SelectionChanged += (_, _) =>
        {
            if (_restoringCadence) return;
            _cadenceRevision++;
            _cadenceDirty = true;
            Render();
        };
        Render();
    }

    internal LocalDriftWatchStatus? Snapshot => _status;
    internal void FocusPrimaryAction()
    {
        if (WatchStartPauseButton.IsEnabled) WatchStartPauseButton.Focus();
        else if (WatchRefreshButton.IsEnabled) WatchRefreshButton.Focus();
        else WatchFindingsText.Focus();
    }

    internal void Attach(LocalDriftWatchService? service)
    {
        if (ReferenceEquals(_service, service)) { if (service is not null) QueueRefresh(); return; }
        if (_service is not null) _service.Changed -= QueueRefresh;
        _attachment++;
        _readRevision++;
        _readLifetime.Cancel();
        _readLifetime.Dispose();
        _readLifetime = new CancellationTokenSource();
        _service = service;
        _status = null;
        _controlBusy = _checkBusy = false;
        _notice = null;
        _reviewCheck = null;
        WatchReviewText.Text = "";
        // Human cadence edits survive status refreshes, but not a change of
        // application owner. No persisted state is read in an unattached preview.
        _cadenceDirty = false;
        if (service is not null)
        {
            service.Changed += QueueRefresh;
            QueueRefresh();
        }
        Render();
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            await RefreshStatusAsync();
        }, DispatcherPriority.Background);
    }

    internal async Task RefreshStatusAsync() => _ = await ReadFreshStatusAsync();

    private async Task<LocalDriftWatchStatus?> ReadFreshStatusAsync()
    {
        if (_service is not { } service) return null;
        var attachment = _attachment;
        var read = ++_readRevision;
        var cancellation = _readLifetime.Token;
        try
        {
            var status = await service.ReadStatusAsync(cancellation);
            if (attachment != _attachment || read != _readRevision || !ReferenceEquals(_service, service)) return null;
            _status = status;
            Render();
            return status;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (attachment != _attachment || read != _readRevision) return null;
            _status = null;
            _notice = "The local watch owner is unavailable. Refresh status to reconnect.";
            Render();
            return null;
        }
    }

    private void Render()
    {
        var available = _service is not null && _status is not null;
        var valid = available && _status!.State != "STATE_INVALID";
        var checking = _checkBusy || _status?.IsChecking == true;
        WatchStartPauseButton.Content = _status?.Settings.Enabled == true ? "Pause watch" : checking ? "Stop check" : "Start watch";
        WatchStartPauseButton.IsEnabled = valid && !_controlBusy;
        WatchCheckNowButton.IsEnabled = valid && !_checkBusy && !_status!.IsChecking;
        WatchRefreshButton.IsEnabled = _service is not null;
        WatchCadenceInput.IsEnabled = valid;
        WatchApplyCadenceButton.IsEnabled = valid && !_controlBusy && _cadenceDirty && WatchCadenceInput.SelectedItem is int;
        WatchPrepareReviewButton.IsEnabled = _status?.LatestReceipt is not null;
        WatchCopyReviewButton.IsEnabled = _reviewCheck is not null && _reviewAttachment == _attachment &&
            _reviewCheck == _status?.LatestReceipt?.CheckId && _reviewReceiptFresh == _status?.LatestReceiptFresh &&
            !string.IsNullOrEmpty(WatchReviewText.Text);
        if (_status is { } status)
        {
            if (!_cadenceDirty)
            {
                _restoringCadence = true;
                try
                {
                    var choices = new[] { 15, 30, 60, 120, 240, 720, 1440, status.Settings.CadenceMinutes }.Distinct().Order().ToArray();
                    if (!WatchCadenceInput.Items.Cast<int>().SequenceEqual(choices)) WatchCadenceInput.ItemsSource = choices;
                    if (!Equals(WatchCadenceInput.SelectedItem, status.Settings.CadenceMinutes))
                        WatchCadenceInput.SelectedItem = status.Settings.CadenceMinutes;
                }
                finally { _restoringCadence = false; }
            }
            WatchStatusText.Text = status.State switch
            {
                "PAUSED" => "Paused — automatic checks are off.",
                "WAITING" => "Running locally — waiting for the next check.",
                "CHECKING" => "Checking public upstream version metadata…",
                "CHECK_ACTIVE_ELSEWHERE" => "Another local process owns the current check.",
                "ENABLED_NO_RUNNER_OBSERVED" => "Enabled in local settings; a running watcher has not been observed.",
                "STATE_INVALID" => "Local watch state is invalid. Checks are blocked.",
                _ => "Local watch state: " + status.State
            };
            if (_checkBusy && !status.IsChecking) WatchStatusText.Text += " One-time check requested.";
            WatchTimingText.Text = "Cadence: " + status.Settings.CadenceMinutes + " minutes · Runner: " + Runner(status.RunnerPresence) +
                "\nLast completed check: " + DisplayTime(status.LatestReceipt?.CompletedAtUtc) +
                "\nNext due: " + DisplayTime(status.NextCheckDueAtUtc) +
                (status.LatestReceipt is not null && !status.LatestReceiptFresh ? "\nThe retained receipt is historical or incomplete; its original timestamps are preserved." : "");
            WatchFindingsText.Text = FormatFindings(status);
        }
        else
        {
            WatchStatusText.Text = _service is null ? "Local watch is unavailable in this preview." : "Reading local watch status…";
            WatchTimingText.Text = "No upstream request is made by opening this view.";
            WatchFindingsText.Text = "No local check receipt available.";
        }
        WatchNoticeText.Text = _notice;
        WatchNoticeText.IsVisible = !string.IsNullOrWhiteSpace(_notice);
    }

    private static string FormatFindings(LocalDriftWatchStatus status)
    {
        if (status.LatestReceipt is not { } receipt) return "No local check receipt yet. Use Check now for one bounded pass.";
        return (status.LatestReceiptFresh ? "Recent metadata receipt" : "Historical or incomplete receipt — original observation times are shown") +
            "\n" + ReceiptOutcome(receipt.Outcome) +
            "\nCompared with previous receipt: " + (receipt.ChangedFromPrevious ? "changed" : "unchanged or no prior comparison") + "\n\n" +
            string.Join("\n\n", receipt.Observations.Select(source =>
                SourceName(source.SourceId) + " · " + ObservationState(source.State) + "\nProject pin: " + (source.PinnedVersion ?? "unknown") +
                " · Last observed: " + (source.LastObservedVersion ?? "unknown") +
                "\nObserved at: " + DisplayTime(source.ObservedAtUtc) +
                "\n" + ObservationReason(source.Reason)));
    }

    // Presentation names only. Endpoints and pins come from the shared contract.
    private static string SourceName(string value) => value switch
    {
        "nuget:avalonia" => "Avalonia desktop UI",
        "nuget:avalonia.controls.webview" => "Embedded browser control (Avalonia WebView)",
        "nuget:microsoft.web.webview2" => "Windows browser SDK (WebView2)",
        "nuget:microsoft.playwright" => "Browser automation (Playwright)",
        "nuget:minipty" => "Terminal process support (MiniPty)",
        "github:openai/codex" => "Codex native agent runtime",
        _ => "Unrecognized public source"
    };

    private static string PinSourceName(string value) => value switch
    {
        "EMBEDDED_PROJECT_PACKAGE_REFERENCE" => "SupraChat project package reference",
        "EMBEDDED_CODEX_CAPABILITY_CATALOG" => "SupraChat Codex runtime catalog",
        _ => "Unrecognized pin source"
    };

    private static string ReceiptOutcome(string value) => value switch
    {
        "UPSTREAM_VERSION_DIFFERENCE" => "Available releases differ from the project pins. Review compatibility before changing a pin.",
        "UPSTREAM_PIN_MATCH" => "Available releases match the project pins.",
        _ => "Some upstream metadata could not be verified. Any retained versions keep their original observation times."
    };

    private static string ObservationReason(string value) => value switch
    {
        "AVAILABLE_VERSION_EQUALS_PIN" => "The latest stable release matches this build's pin.",
        "AVAILABLE_VERSION_DIFFERS_FROM_PIN" => "The latest stable release differs from this build's pin.",
        "PIN_UNAVAILABLE" => "This build does not contain a usable version pin for this source.",
        "REDIRECT_REFUSED" => "The source redirected the request; no release metadata was accepted.",
        "HTTP_RATE_OR_ACCESS_LIMIT" => "The source limited access or the request rate; release metadata could not be checked.",
        "HTTP_FAILURE" => "The source returned an unsuccessful response.",
        "RESPONSE_SOURCE_MISMATCH" => "The response came from a different source and was not accepted.",
        "RESPONSE_LIMIT" => "The response exceeded the metadata size limit.",
        "INVALID_OR_INCOMPLETE_RESPONSE" => "The response did not contain a valid stable release version.",
        "CANCELLED" => "The request was cancelled.",
        "REQUEST_TIMEOUT" => "The source did not respond within the time limit.",
        "NETWORK_FAILURE" => "The source could not be reached.",
        _ => "The source could not be verified. Review the metadata packet for details."
    };

    private static string ObservationState(LocalDriftWatchObservationState state) => state switch
    {
        LocalDriftWatchObservationState.PinMatch => "Matches the pin",
        LocalDriftWatchObservationState.VersionDifference => "Available version differs from the pin",
        _ => "Unknown"
    };

    private static string Runner(string value) => value switch
    {
        "THIS_PROCESS" => "this application",
        "OTHER_PROCESS_CHECK_ACTIVE" => "another local process is checking",
        "NOT_OBSERVED" => "not observed",
        _ => value
    };
    private static string DisplayTime(DateTimeOffset? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "none";

    private async void StartPause_Click(object? sender, RoutedEventArgs e)
    {
        if (_status is null) return;
        // Writing false advances the shared pause epoch even when periodic
        // checks are already off, so an in-flight one-time check can be stopped.
        var enable = !_status.Settings.Enabled && !_status.IsChecking && !_checkBusy;
        await RunControlAsync(service => service.UpdateSettingsAsync(enabled: enable));
    }
    private async void ApplyCadence_Click(object? sender, RoutedEventArgs e)
    {
        if (WatchCadenceInput.SelectedItem is not int cadence) return;
        var revision = _cadenceRevision;
        var accepted = await RunControlAsync(service => service.UpdateSettingsAsync(cadenceMinutes: cadence));
        if (accepted && revision == _cadenceRevision)
        {
            _cadenceDirty = false;
            await RefreshStatusAsync();
        }
    }
    private async Task<bool> RunControlAsync(Func<LocalDriftWatchService, Task<LocalDriftWatchStatus>> action)
    {
        if (_service is not { } service || _controlBusy) return false;
        var attachment = _attachment;
        _controlBusy = true;
        _readRevision++;
        _notice = null;
        Render();
        try
        {
            await action(service);
            if (attachment != _attachment || !ReferenceEquals(service, _service)) return false;
            await RefreshStatusAsync();
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (attachment == _attachment) _notice = "The local setting was not confirmed. Refresh status before trying again.";
            return false;
        }
        finally
        {
            if (attachment == _attachment) { _controlBusy = false; Render(); }
        }
    }
    private async void CheckNow_Click(object? sender, RoutedEventArgs e)
    {
        if (_service is not { } service || _checkBusy) return;
        var attachment = _attachment;
        _checkBusy = true;
        _notice = null;
        Render();
        try
        {
            // The application-owned service owns cancellation/lifetime. Detaching
            // one workspace view does not stop a shared local observation.
            var result = await service.CheckNowAsync();
            if (attachment == _attachment && ReferenceEquals(service, _service))
            {
                await RefreshStatusAsync();
                if (attachment != _attachment || !ReferenceEquals(service, _service)) return;
                var committed = result.CommittedCheckId is { } checkId && result.LatestReceipt?.CheckId == checkId;
                _notice = result.CheckDisposition switch
                {
                    "COMPLETED" when committed => "The requested local check completed and saved its receipt.",
                    "UNKNOWN" when committed => "The check saved an incomplete metadata receipt. Review the source findings below.",
                    "ALREADY_CHECKING" => "A check is already in progress in this application. Follow its current status below.",
                    "ACTIVE_ELSEWHERE" => "The local watch is busy with another operation. Refresh status before checking again.",
                    "PAUSED_DURING_CHECK" => "This check was stopped by a pause. Retained findings keep their original timestamps.",
                    "CANCELLED" => "This check was cancelled. Retained findings keep their original timestamps.",
                    "STATE_INVALID" => "The check was refused because local state is invalid. Refresh status before trying again.",
                    "STORAGE_FAILURE" => "The check could not save a receipt. Refresh status to review the local state.",
                    _ => "The requested check did not confirm a new receipt. Refresh local status."
                };
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (attachment == _attachment) _notice = "The one-time check was cancelled or failed. Previous observation timestamps remain unchanged.";
        }
        finally { if (attachment == _attachment) { _checkBusy = false; Render(); } }
    }
    private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshStatusAsync();

    private async void PrepareReview_Click(object? sender, RoutedEventArgs e)
    {
        var attachment = _attachment;
        var requestedCheck = _status?.LatestReceipt?.CheckId;
        var fresh = await ReadFreshStatusAsync();
        if (attachment != _attachment || fresh?.LatestReceipt is not { } receipt) return;
        if (receipt.CheckId != requestedCheck)
        {
            _notice = "The latest check changed. Review its findings and prepare the packet again.";
            Render();
            return;
        }
        _reviewCheck = receipt.CheckId;
        _reviewAttachment = _attachment;
        _reviewReceiptFresh = fresh.LatestReceiptFresh;
        WatchReviewText.Text = JsonSerializer.Serialize(new
        {
            schema = "suprachat-local-drift-review/v1",
            receipt,
            receipt_fresh_when_reviewed = fresh.LatestReceiptFresh,
            reviewed_at_utc = DateTimeOffset.UtcNow,
            required_next_step = "Reacquire the current DLE assignment, repository state, requirements and acceptance gates before planning any adaptation.",
            automatic_execution_authorized = false,
            model_behavior_qualified = false
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        Render();
    }
    private async void CopyReview_Click(object? sender, RoutedEventArgs e)
    {
        if (_reviewCheck is null || _reviewAttachment != _attachment || _reviewCheck != _status?.LatestReceipt?.CheckId ||
            _reviewReceiptFresh != _status?.LatestReceiptFresh) return;
        var attachment = _attachment;
        var reviewedCheck = _reviewCheck;
        var reviewedText = WatchReviewText.Text ?? "";
        var fresh = await ReadFreshStatusAsync();
        if (attachment != _attachment || fresh is null) return;
        if (fresh.LatestReceipt?.CheckId != reviewedCheck || fresh.LatestReceiptFresh != _reviewReceiptFresh ||
            reviewedCheck != _reviewCheck || WatchReviewText.Text != reviewedText)
        {
            _notice = "The reviewed receipt or its freshness changed. Prepare and review the packet again before copying.";
            Render();
            return;
        }
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) throw new InvalidOperationException();
            await clipboard.SetTextAsync(reviewedText);
            if (attachment == _attachment) _notice = "Reviewed metadata packet copied. It grants no task or execution authority.";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (attachment == _attachment) _notice = "Clipboard unavailable. Select and copy the reviewed text manually."; }
        if (attachment == _attachment) Render();
    }
}
