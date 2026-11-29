using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

internal sealed record BrowserPromptDraft(string Text, Func<bool> StillCurrent);

/// <summary>Native, per-workspace inspection of the actual embedded view. Content stays in memory.</summary>
internal sealed class BrowserPageInspector : Window
{
    private static readonly JsonSerializerOptions DisplayJson = new() { WriteIndented = true };
    private readonly Func<Uri?> _source;
    private readonly Func<string, Task<string?>> _invokeScript;
    private readonly Func<bool> _ownerAlive;
    private readonly Func<bool> _transferTargetCurrent;
    private readonly Func<string, Func<bool>, Task<bool>> _reviewPageText;
    private readonly Func<BrowserPromptDraft?> _promptDraft;
    private readonly Func<bool, BrowserRuntimeReport> _runtimeProbe;
    private readonly BrowserDomObservation _observation;
    private readonly BrowserDriftIntegration _driftIntegration;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _transferStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _follow = new() { Content = "Follow changes", IsChecked = true };
    private readonly CheckBox _includeText = new() { Content = "Include page text in this window" };
    private readonly TextBox _page = Reader("Page text and semantic regions");
    private readonly TextBox _dom = Reader("Bounded DOM snapshot");
    private readonly TextBox _drift = Reader("Changes since previous observation");
    private readonly Button _stage = new() { Content = "Stage reviewed chat draft in page" };
    private readonly Button _review = new() { Content = "Review response for terminal" };
    private readonly Button _adapt = new() { Content = "Review adaptation request" };
    private bool _busy;
    private bool _closed;
    private bool _refreshPending;

    internal BrowserPageInspector(Guid workspace, string name, NativeWebView view, Window owner, double scale,
        Func<bool> ownerAlive, Func<bool> transferTargetCurrent,
        Func<string, Func<bool>, Task<bool>> reviewPageText, Func<BrowserPromptDraft?> promptDraft)
        : this(workspace, name, owner, scale, () => view.Source, script => view.InvokeScript(script),
            ownerAlive, transferTargetCurrent, reviewPageText, promptDraft,
            connected => BrowserRuntimeCapabilities.Observe(workspace, view, connected)) { }

    // The same per-view script/source delegates permit deterministic lifetime tests
    // without presenting a headless test double as a native browser observation.
    internal BrowserPageInspector(Guid workspace, string name, Window owner, double scale,
        Func<Uri?> source, Func<string, Task<string?>> invokeScript, Func<bool> ownerAlive,
        Func<bool> transferTargetCurrent, Func<string, Func<bool>, Task<bool>> reviewPageText,
        Func<BrowserPromptDraft?> promptDraft, Func<bool, BrowserRuntimeReport>? runtimeProbe = null)
    {
        _source = source; _invokeScript = invokeScript; _ownerAlive = ownerAlive;
        _transferTargetCurrent = transferTargetCurrent; _reviewPageText = reviewPageText; _promptDraft = promptDraft;
        _observation = new BrowserDomObservation(workspace);
        _runtimeProbe = runtimeProbe ?? (connected => BrowserRuntimeCapabilities.Unavailable(workspace, connected));
        _driftIntegration = new BrowserDriftIntegration(workspace);
        Title = "Page inspector — " + name;
        Width = Math.Min(940 * scale, Math.Max(360, owner.Bounds.Width - 24));
        Height = Math.Min(700 * scale, Math.Max(420, owner.Bounds.Height - 24));
        MinWidth = 340; MinHeight = 340; CanResize = true; FontSize = 14 * scale;
        // App text styles override inherited Window.FontSize. Keep this window's
        // requested scale local, including when its owner has different resources.
        Resources["TextBodySize"] = FontSize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "Browser.PageInspector");
        var refresh = new Button { Content = "Refresh" };
        var save = new Button { Content = "Save structure snapshot…" };
        var close = new Button { Content = "Close", IsCancel = true };
        var controls = new (Control Value, string Id, string Name)[]
        {
            (_status, "Browser.PageStatus", "Page observation status"),
            (_transferStatus, "Browser.TransferStatus", "Page transfer result"),
            (_follow, "Browser.PageFollow", "Follow page changes"),
            (_includeText, "Browser.PageIncludeText", "Include page text in this window"),
            (_page, "Browser.PageText", "Observed page text"), (_dom, "Browser.PageDom", "DOM snapshot"),
            (_drift, "Browser.PageDrift", "Page changes"), (refresh, "Browser.PageRefresh", "Refresh page observation"),
            (_stage, "Browser.PageStagePrompt", "Stage reviewed chat draft in page, without sending"),
            (_review, "Browser.PageReviewResponse", "Review observed response for terminal"),
            (_adapt, "Browser.PageReviewAdaptation", "Review metadata-only browser adaptation request"),
            (save, "Browser.PageSaveStructure", "Save structure snapshot without page text"), (close, "Browser.PageClose", "Close page inspector")
        };
        foreach (var (control, id, accessibleName) in controls)
        { AutomationProperties.SetAutomationId(control, id); AutomationProperties.SetName(control, accessibleName); }
        AutomationProperties.SetLiveSetting(_transferStatus, AutomationLiveSetting.Polite);
        // Polling observations are available to readers without announcing every second.
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var control in new Control[] { refresh, _follow, _includeText, save, close }) actions.Children.Add(control);
        var transfers = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        transfers.Children.Add(_review); transfers.Children.Add(_stage); transfers.Children.Add(_adapt);
        var header = new StackPanel { Spacing = 8 };
        header.Children.Add(new TextBlock
        {
            Text = "Inspect this workspace's page. Text is optional and stays in memory. Exports omit text; transfers require review. SupraChat does not request Send or run commands here.",
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(actions); header.Children.Add(_status); header.Children.Add(transfers); header.Children.Add(_transferStatus);
        foreach (var control in actions.Children.Concat(transfers.Children))
        {
            if (control is Button { Content: string label } button)
                button.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            if (control is CheckBox { Content: string caption } checkbox)
                checkbox.Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap };
        }
        var tabs = new TabControl
        {
            Items =
            {
                ReaderTab("Page", _page),
                ReaderTab("DOM", _dom),
                ReaderTab("Changes", _drift)
            }
        };
        TabItem ReaderTab(string label, TextBox reader)
        {
            // The theme gives string tab headers a fixed 24px font. Body-sized
            // labels scale with the inspector and keep all three tabs in reach.
            var tab = new TabItem
            {
                Header = new TextBlock { Text = label, FontSize = FontSize, TextWrapping = TextWrapping.Wrap },
                Content = reader, Padding = new Thickness(6, 4)
            };
            AutomationProperties.SetName(tab, label);
            return tab;
        }
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(14), RowSpacing = 10 };
        var headerScroll = new ScrollViewer { Content = header,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        AutomationProperties.SetAutomationId(headerScroll, "Browser.PageCommands");
        AutomationProperties.SetName(headerScroll, "Page inspection commands and status");
        void FitCommands()
        {
            headerScroll.MaxHeight = Math.Max(100, (Bounds.Height - 40) * 0.5);
            var available = Math.Max(160, Bounds.Width - 58);
            foreach (var control in actions.Children.Concat(transfers.Children)) control.MaxWidth = available;
        }
        SizeChanged += (_, _) => FitCommands();
        FitCommands();
        grid.Children.Add(headerScroll); Grid.SetRow(tabs, 1); grid.Children.Add(tabs); Content = grid;
        refresh.Click += async (_, _) => await RefreshAsync();
        _includeText.IsCheckedChanged += (_, _) =>
        {
            if (_includeText.IsChecked != true) _observation.RevokeTextCapture();
            ClearDisplayedContent(); RequestRefresh();
        };
        _follow.IsCheckedChanged += (_, _) =>
        {
            if (_follow.IsChecked == true) _timer.Start(); else _timer.Stop();
            _driftIntegration.SetFollowing(_follow.IsChecked == true);
            if (_observation.IsConnected) ShowDriftReport();
        };
        _stage.Click += async (_, _) => await StageAsync();
        _review.Click += async (_, _) => await ReviewResponseAsync();
        _adapt.Click += async (_, _) => await ReviewAdaptationAsync();
        save.Click += async (_, _) => await SaveStructureAsync();
        close.Click += (_, _) => Close();
        _timer.Tick += async (_, _) => { if (!_closed && _follow.IsChecked == true) await RefreshAsync(); };
        Opened += async (_, _) => { FitCommands(); if (_follow.IsChecked == true) _timer.Start(); await RefreshAsync(); };
        Closed += (_, _) => Stop();
        _stage.IsEnabled = _review.IsEnabled = _adapt.IsEnabled = false;
    }

    internal BrowserDriftReport DriftReport => _driftIntegration.ReadCurrent(DateTimeOffset.UtcNow);
    internal bool HasCurrentObservation => _observation.IsConnected && DriftReport is
        { DocumentToken: not null, State: "OBSERVED_METADATA" or "INCOMPLETE_OR_TRANSIENT_OBSERVATION" };

    private static TextBox Reader(string name)
    {
        var reader = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"), VerticalAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(reader, name); return reader;
    }

    internal void NavigationChanged()
    {
        _observation.Detach(); ClearDisplayedContent();
        _transferStatus.Text = string.Empty;
        _status.Text = "Page changed. Waiting for a fresh observation of this document.";
    }

    internal void NavigationCompleted()
    { if (!_closed && _follow.IsChecked == true) _ = RefreshAsync(); }

    private void ClearDisplayedContent()
    {
        _page.Text = _dom.Text = _drift.Text = string.Empty;
        _driftIntegration.Reset(_follow.IsChecked == true);
        _stage.IsEnabled = _review.IsEnabled = _adapt.IsEnabled = false;
    }

    private void RequestRefresh()
    {
        if (_closed || !_ownerAlive()) return;
        if (_busy) _refreshPending = true;
        else _ = RefreshAsync();
    }

    private void FinishBusyOperation()
    {
        _busy = false;
        UpdateTransferControls();
        if (!_refreshPending) return;
        _refreshPending = false;
        if (!_closed && _ownerAlive()) Dispatcher.UIThread.Post(RequestRefresh);
    }

    private void UpdateTransferControls()
    {
        var current = !_busy && !_closed && _ownerAlive() && _observation.IsConnected ? _observation.Current : null;
        _stage.IsEnabled = current?.ComposerCount == 1 && current.Composer?.Disabled == false;
        _review.IsEnabled = current?.TextIncluded == true && current.Messages.Any(message => message.Role == "assistant" && message.Text.Length > 0);
        _adapt.IsEnabled = current is not null && _driftIntegration.Current.Assessment is not null;
    }

    internal async Task RefreshAsync()
    {
        if (_busy || _closed || !_ownerAlive()) return;
        _busy = true;
        UpdateTransferControls();
        try
        {
            var source = _source();
            if (source is null) { _observation.Detach(); ClearDisplayedContent(); _status.Text = "The page is not ready."; return; }
            if (_observation.DocumentToken is null)
            {
                var install = _observation.BeginDocument(source);
                var installGeneration = _observation.Generation;
                await _invokeScript(install).WaitAsync(TimeSpan.FromSeconds(15));
                if (_closed || !_ownerAlive() || installGeneration != _observation.Generation) return;
            }
            var generation = _observation.Generation;
            var includeText = _includeText.IsChecked == true;
            var result = await _invokeScript(_observation.SnapshotScript(includeText)).WaitAsync(TimeSpan.FromSeconds(15));
            if (_closed || !_ownerAlive() || generation != _observation.Generation || includeText != (_includeText.IsChecked == true)) return;
            if (!_observation.TryAccept(result, _source(), out var status))
            {
                ClearDisplayedContent(); _status.Text = "Page observation unavailable: " + status + ". Refresh after the page finishes loading."; return;
            }
            var snapshot = _observation.Current!;
            var runtime = _runtimeProbe(true);
            var checkedDrift = _driftIntegration.Observe(_observation, runtime, _follow.IsChecked == true);
            _status.Text = $"Observed {snapshot.Nodes.Count} nodes; {snapshot.AccessibleFrameCount} accessible and {snapshot.InaccessibleFrameCount} inaccessible frames; " +
                $"{snapshot.OpenShadowRootCount} open shadow roots. " + (snapshot.Truncation.Any ? "The snapshot reached a bound; it is incomplete. " : "Observation is bounded to accessible DOM surfaces. ") +
                runtime.HumanSummary + " Drift check: " + (checkedDrift.Assessment?.Status.ToString().ToUpperInvariant() ?? "UNKNOWN") + ". " +
                "A match compares metadata with a local candidate reference; native acceptance remains separate.";
            _page.Text = snapshot.TextIncluded
                ? string.Join("\n\n", snapshot.Messages.Select(message => $"{message.Role}:\n{message.Text}")) +
                  "\n\nComposer matches: " + snapshot.ComposerCount + "\nStreaming: " + snapshot.StreamingState
                : "Enable Include page text to inspect observed messages. Text and input values are excluded by default.\n\n" +
                  "Composer matches: " + snapshot.ComposerCount + "\nStreaming: " + snapshot.StreamingState;
            _dom.Text = JsonSerializer.Serialize(snapshot, DisplayJson);
            ShowDriftReport();
        }
        catch (TimeoutException)
        { if (!_closed) { _follow.IsChecked = false; ClearDisplayedContent(); _observation.Detach(); _status.Text = "The page did not respond in time. Following is paused; refresh to observe it again."; } }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
        { if (!_closed) { _observation.Detach(); ClearDisplayedContent(); _status.Text = "This page could not be observed. Open ChatGPT in this workspace and refresh the inspector."; } }
        finally { FinishBusyOperation(); }
    }

    private void ShowDriftReport() => _drift.Text = JsonSerializer.Serialize(new
    {
        runtime_and_drift = DriftReport,
        changes_since_previous_read = _observation.Drift,
        limits = _observation.Current?.Limitations,
        structural_change_is_not_automatically_a_contract_violation = true
    }, DisplayJson);

    private bool RequireActiveTransferTarget()
    {
        if (_transferTargetCurrent()) return true;
        _transferStatus.Text = "Switch to this inspector's workspace before transferring text. No transfer was made.";
        return false;
    }

    internal async Task StageAsync()
    {
        if (_busy || _closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { } current) return;
        if (!RequireActiveTransferTarget()) return;
        var draft = _promptDraft();
        if (draft is null || string.IsNullOrWhiteSpace(draft.Text)) { _transferStatus.Text = "Review and stage a chat draft in this workspace's Session drafts first."; return; }
        if (!draft.StillCurrent()) { _transferStatus.Text = "The selected session or draft changed. Review it again."; return; }
        _busy = true; UpdateTransferControls();
        var generation = _observation.Generation;
        try
        {
            var script = _observation.StagePromptScript(draft.Text, current.Revision);
            if (!draft.StillCurrent() || !_ownerAlive() || !RequireActiveTransferTarget()) return;
            var result = await _invokeScript(script).WaitAsync(TimeSpan.FromSeconds(15));
            if (_closed || !_ownerAlive() || generation != _observation.Generation) return;
            if (!draft.StillCurrent() || !_transferTargetCurrent())
            { _transferStatus.Text = "The workspace or session changed during staging. Inspect this workspace's page draft before continuing; the effect may already have occurred."; return; }
            _transferStatus.Text = _observation.TryAcceptStageResult(result, out var receipt)
                ? receipt!.Staged ? "Draft inserted and read back from the page. SupraChat did not request Send; review the page before continuing."
                    : receipt.Status == "READBACK_MISMATCH" ? "A staging attempt occurred, but its effect could not be verified. Inspect the page draft before another action."
                    : "Draft was not staged: " + receipt.Status + ". The composer must be empty and the observation current."
                : "Staging could not be verified. Inspect the page draft before trying again.";
            // A new observation may re-enable a refused transfer even with Follow
            // off. This is a read only; never repeat the staging operation.
            _refreshPending = true;
        }
        catch (TimeoutException)
        { if (!_closed) { _follow.IsChecked = false; _observation.Detach(); ClearDisplayedContent(); _transferStatus.Text = "Staging timed out and its effect is unverified. Inspect the page draft before any further action. No retry was made."; } }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { if (!_closed) { _observation.Detach(); ClearDisplayedContent(); _transferStatus.Text = "Could not verify staging. Inspect the page draft, then refresh the observation. No retry was made."; } }
        finally { FinishBusyOperation(); }
    }

    internal async Task ReviewResponseAsync()
    {
        if (_busy || _closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { TextIncluded: true } current) return;
        if (!RequireActiveTransferTarget()) return;
        var text = !string.IsNullOrWhiteSpace(_page.SelectedText) ? _page.SelectedText
            : current.Messages.LastOrDefault(message => message.Role == "assistant")?.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (current.Truncation.Any && string.IsNullOrWhiteSpace(_page.SelectedText))
        { _transferStatus.Text = "Text was truncated. Select the exact visible text you want to review."; return; }
        var generation = _observation.Generation;
        bool StillCurrent() => !_closed && _ownerAlive() && _transferTargetCurrent() &&
            generation == _observation.Generation && _includeText.IsChecked == true;
        _busy = true; UpdateTransferControls();
        try
        {
            if (await _reviewPageText(text, StillCurrent) && StillCurrent()) Close();
            else if (!_closed) _transferStatus.Text = "The page or draft review changed, or the review editor already contains text. The inspector remains open; check this workspace's Session drafts.";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        { if (!_closed) _transferStatus.Text = "The response review could not be verified. Check this workspace's Session drafts before trying again."; }
        finally { FinishBusyOperation(); }
    }

    internal async Task ReviewAdaptationAsync()
    {
        if (_busy || _closed || !_ownerAlive() || !RequireActiveTransferTarget()) return;
        // Always acquire a new readback before preparing the metadata packet. The
        // existing serialized read path validates document, origin, revision, and scope.
        await RefreshAsync();
        if (_busy || _closed || !_ownerAlive() || !_observation.IsConnected || !RequireActiveTransferTarget()) return;
        if (!_driftIntegration.TryPrepareAdaptationRequest(DateTimeOffset.UtcNow, out var request))
        { _transferStatus.Text = "A fresh observation of this document is required to prepare an adaptation request."; return; }
        var evidence = request!.Evidence;
        var source = _source(); // Retained only for equality; URLs are never included in the request.
        bool StillCurrent() => !_closed && _ownerAlive() && _transferTargetCurrent() && _observation.IsConnected &&
            evidence.Generation == _observation.Generation && evidence.DocumentToken == _observation.DocumentToken &&
            evidence.Revision == _observation.Current?.Revision && evidence.RouteVersion == _observation.Current?.RouteVersion &&
            string.Equals(source?.AbsoluteUri, _source()?.AbsoluteUri, StringComparison.Ordinal);
        if (!StillCurrent()) return;
        _busy = true; UpdateTransferControls();
        try
        {
            var text = BrowserDriftIntegration.SerializeRequest(request);
            if (await _reviewPageText(text, StillCurrent) && StillCurrent())
                _transferStatus.Text = "Metadata-only adaptation request prepared in this workspace's Session drafts. Review its candidate changes and tests before any action. Nothing was submitted or activated.";
            else if (!_closed)
                _transferStatus.Text = "The document, workspace, or review changed, or the review editor already contains text. Check this workspace's Session drafts; no adaptation was activated.";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        { if (!_closed) _transferStatus.Text = "The adaptation review could not be verified. Check this workspace's Session drafts before continuing."; }
        finally { FinishBusyOperation(); }
    }

    private async Task SaveStructureAsync()
    {
        if (_closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { } current || !StorageProvider.CanSave) return;
        var capturedDrift = _observation.Drift;
        var capturedRuntimeAndDrift = DriftReport;
        var structure = current with
        {
            TextIncluded = false,
            Nodes = current.Nodes.Select(node => node with { Name = string.Empty, Text = string.Empty }).ToArray(),
            Messages = current.Messages.Select(message => message with { Text = string.Empty }).ToArray(),
            Composer = current.Composer is null ? null : current.Composer with { Value = null }
        };
        var generation = _observation.Generation;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            { Title = "Save structure snapshot without page text", SuggestedFileName = "suprachat-dom-structure.json", DefaultExtension = "json" });
            if (file is null || _closed || generation != _observation.Generation) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await JsonSerializer.SerializeAsync(stream, new { snapshot = structure, drift = capturedDrift, runtime_and_drift = capturedRuntimeAndDrift,
                observation = "NATIVE_PAGE_DOM_READBACK", page_text_exported = false, input_values_exported = false }, DisplayJson);
            if (!_closed) _status.Text = "Structure snapshot saved. Page text and input values were excluded.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { if (!_closed) _status.Text = "The structure snapshot could not be saved."; }
    }

    private void Stop()
    {
        if (_closed) return;
        _closed = true; _timer.Stop();
        if (_observation.DocumentToken is not null && _ownerAlive())
        { var stop = _observation.StopScript(); _ = StopNativeAsync(stop); }
        _observation.Detach(); ClearDisplayedContent();
    }

    private async Task StopNativeAsync(string script)
    { try { await _invokeScript(script).WaitAsync(TimeSpan.FromSeconds(15)); } catch { /* Closing a view may already have destroyed its document. */ } }
}
