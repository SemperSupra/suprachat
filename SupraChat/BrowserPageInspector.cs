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
    private readonly NativeWebView _view;
    private readonly Func<bool> _ownerAlive;
    private readonly Func<string, Task<bool>> _reviewPageText;
    private readonly Func<BrowserPromptDraft?> _promptDraft;
    private readonly BrowserDomObservation _observation;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _follow = new() { Content = "Follow changes", IsChecked = true };
    private readonly CheckBox _includeText = new() { Content = "Include page text in this window" };
    private readonly TextBox _page = Reader("Page text and semantic regions");
    private readonly TextBox _dom = Reader("Bounded DOM snapshot");
    private readonly TextBox _drift = Reader("Changes since previous observation");
    private readonly Button _stage = new() { Content = "Stage reviewed chat draft in page" };
    private readonly Button _review = new() { Content = "Review response for terminal" };
    private bool _busy;
    private bool _closed;
    private bool _refreshPending;

    internal BrowserPageInspector(Guid workspace, string name, NativeWebView view, Window owner, double scale,
        Func<bool> ownerAlive, Func<string, Task<bool>> reviewPageText, Func<BrowserPromptDraft?> promptDraft)
    {
        _view = view; _ownerAlive = ownerAlive; _reviewPageText = reviewPageText; _promptDraft = promptDraft;
        _observation = new BrowserDomObservation(workspace);
        Title = "Page inspector — " + name;
        Width = Math.Min(940 * scale, Math.Max(360, owner.Bounds.Width - 24));
        Height = Math.Min(700 * scale, Math.Max(420, owner.Bounds.Height - 24));
        MinWidth = 340; MinHeight = 340; CanResize = true; FontSize = 14 * scale;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "Browser.PageInspector");
        var refresh = new Button { Content = "Refresh" };
        var save = new Button { Content = "Save structure snapshot…" };
        var close = new Button { Content = "Close", IsCancel = true };
        var controls = new (Control Value, string Id, string Name)[]
        {
            (_status, "Browser.PageStatus", "Page observation status"),
            (_follow, "Browser.PageFollow", "Follow page changes"),
            (_includeText, "Browser.PageIncludeText", "Include page text in this window"),
            (_page, "Browser.PageText", "Observed page text"), (_dom, "Browser.PageDom", "DOM snapshot"),
            (_drift, "Browser.PageDrift", "Page changes"), (refresh, "Browser.PageRefresh", "Refresh page observation"),
            (_stage, "Browser.PageStagePrompt", "Stage reviewed chat draft in page, without sending"),
            (_review, "Browser.PageReviewResponse", "Review observed response for terminal"),
            (save, "Browser.PageSaveStructure", "Save structure snapshot without page text"), (close, "Browser.PageClose", "Close page inspector")
        };
        foreach (var (control, id, accessibleName) in controls)
        { AutomationProperties.SetAutomationId(control, id); AutomationProperties.SetName(control, accessibleName); }
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var control in new Control[] { refresh, _follow, _includeText, save, close }) actions.Children.Add(control);
        var transfers = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        transfers.Children.Add(_review); transfers.Children.Add(_stage);
        var header = new StackPanel { Spacing = 8 };
        header.Children.Add(new TextBlock
        {
            Text = "Inspect this workspace's embedded page. Page text stays in this window's memory; structure exports omit text and input values. Staging changes a draft and does not submit it.",
            TextWrapping = TextWrapping.Wrap
        });
        header.Children.Add(actions); header.Children.Add(_status); header.Children.Add(transfers);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Page", Content = _page },
                new TabItem { Header = "DOM", Content = _dom },
                new TabItem { Header = "Changes", Content = _drift }
            }
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(14), RowSpacing = 10 };
        grid.Children.Add(header); Grid.SetRow(tabs, 1); grid.Children.Add(tabs); Content = grid;
        refresh.Click += async (_, _) => await RefreshAsync();
        _includeText.IsCheckedChanged += (_, _) =>
        {
            if (_includeText.IsChecked != true) _observation.RevokeTextCapture();
            ClearDisplayedContent(); RequestRefresh();
        };
        _follow.IsCheckedChanged += (_, _) => { if (_follow.IsChecked == true) _timer.Start(); else _timer.Stop(); };
        _stage.Click += async (_, _) => await StageAsync();
        _review.Click += async (_, _) => await ReviewResponseAsync();
        save.Click += async (_, _) => await SaveStructureAsync();
        close.Click += (_, _) => Close();
        _timer.Tick += async (_, _) => { if (!_closed && _follow.IsChecked == true) await RefreshAsync(); };
        Opened += async (_, _) => { _timer.Start(); await RefreshAsync(); };
        Closed += (_, _) => Stop();
        _stage.IsEnabled = _review.IsEnabled = false;
    }

    private static TextBox Reader(string name)
    {
        var reader = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"), VerticalAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(reader, name); return reader;
    }

    internal void NavigationChanged()
    {
        _observation.Detach(); ClearDisplayedContent();
        _status.Text = "Page changed. Waiting for a fresh observation of this document.";
    }

    internal void NavigationCompleted()
    { if (!_closed && _follow.IsChecked == true) _ = RefreshAsync(); }

    private void ClearDisplayedContent()
    { _page.Text = _dom.Text = _drift.Text = string.Empty; _stage.IsEnabled = _review.IsEnabled = false; }

    private void RequestRefresh()
    {
        if (_closed || !_ownerAlive()) return;
        if (_busy) _refreshPending = true;
        else _ = RefreshAsync();
    }

    private void FinishBusyOperation()
    {
        _busy = false;
        if (!_refreshPending) return;
        _refreshPending = false;
        if (!_closed && _ownerAlive()) Dispatcher.UIThread.Post(RequestRefresh);
    }

    private async Task RefreshAsync()
    {
        if (_busy || _closed || !_ownerAlive()) return;
        _busy = true;
        try
        {
            var source = _view.Source;
            if (source is null) { _status.Text = "The page is not ready."; return; }
            if (_observation.DocumentToken is null)
            {
                var install = _observation.BeginDocument(source);
                var installGeneration = _observation.Generation;
                await _view.InvokeScript(install).WaitAsync(TimeSpan.FromSeconds(15));
                if (_closed || !_ownerAlive() || installGeneration != _observation.Generation) return;
            }
            var generation = _observation.Generation;
            var includeText = _includeText.IsChecked == true;
            var result = await _view.InvokeScript(_observation.SnapshotScript(includeText)).WaitAsync(TimeSpan.FromSeconds(15));
            if (_closed || !_ownerAlive() || generation != _observation.Generation || includeText != (_includeText.IsChecked == true)) return;
            if (!_observation.TryAccept(result, _view.Source, out var status))
            {
                ClearDisplayedContent(); _status.Text = "Page observation unavailable: " + status + ". Refresh after the page finishes loading."; return;
            }
            var snapshot = _observation.Current!;
            _status.Text = $"Observed {snapshot.Nodes.Count} nodes; {snapshot.AccessibleFrameCount} accessible and {snapshot.InaccessibleFrameCount} inaccessible frames; " +
                $"{snapshot.OpenShadowRootCount} open shadow roots. " + (snapshot.Truncation.Any ? "The snapshot reached a bound; it is incomplete." : "Observation is bounded to accessible DOM surfaces.");
            _page.Text = snapshot.TextIncluded
                ? string.Join("\n\n", snapshot.Messages.Select(message => $"{message.Role}:\n{message.Text}")) +
                  "\n\nComposer matches: " + snapshot.ComposerCount + "\nStreaming: " + snapshot.StreamingState
                : "Enable Include page text to inspect observed messages. Text and input values are excluded by default.\n\n" +
                  "Composer matches: " + snapshot.ComposerCount + "\nStreaming: " + snapshot.StreamingState;
            _dom.Text = JsonSerializer.Serialize(snapshot, DisplayJson);
            _drift.Text = JsonSerializer.Serialize(_observation.Drift, DisplayJson) + "\n\nLimits:\n" + string.Join("\n", snapshot.Limitations);
            _stage.IsEnabled = snapshot.ComposerCount == 1 && snapshot.Composer?.Disabled == false;
            _review.IsEnabled = snapshot.TextIncluded && snapshot.Messages.Any(message => message.Role == "assistant" && message.Text.Length > 0);
        }
        catch (TimeoutException)
        { if (!_closed) { _follow.IsChecked = false; ClearDisplayedContent(); _observation.Detach(); _status.Text = "The page did not respond in time. Following is paused; refresh to observe it again."; } }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
        { if (!_closed) { ClearDisplayedContent(); _status.Text = "This page could not be observed. Open ChatGPT in this workspace and refresh the inspector."; } }
        finally { FinishBusyOperation(); }
    }

    private async Task StageAsync()
    {
        if (_busy || _closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { } current) return;
        var draft = _promptDraft();
        if (draft is null || string.IsNullOrWhiteSpace(draft.Text)) { _status.Text = "Review and stage a chat draft in this workspace's Session drafts first."; return; }
        if (!draft.StillCurrent()) { _status.Text = "The selected session or draft changed. Review it again."; return; }
        _busy = true; _stage.IsEnabled = false;
        var generation = _observation.Generation;
        try
        {
            var script = _observation.StagePromptScript(draft.Text, current.Revision);
            if (!draft.StillCurrent() || !_ownerAlive()) return;
            var result = await _view.InvokeScript(script).WaitAsync(TimeSpan.FromSeconds(15));
            if (_closed || !_ownerAlive() || generation != _observation.Generation) return;
            if (!draft.StillCurrent()) { _status.Text = "The session changed during staging. Inspect the page draft before continuing."; return; }
            _status.Text = _observation.TryAcceptStageResult(result, out var receipt)
                ? receipt!.Staged ? "Draft inserted and read back from the page. Review it in ChatGPT; it has not been sent."
                    : receipt.Status == "READBACK_MISMATCH" ? "A staging attempt occurred, but its effect could not be verified. Inspect the page draft before another action."
                    : "Draft was not staged: " + receipt.Status + ". The composer must be empty and the observation current."
                : "Staging could not be verified. Inspect the page draft before trying again.";
        }
        catch (TimeoutException)
        { if (!_closed) { _follow.IsChecked = false; _observation.Detach(); _status.Text = "Staging timed out and its effect is unverified. Inspect the page draft before any further action. No retry was made."; } }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { if (!_closed) _status.Text = "Could not stage the draft. Refresh the observation and review the page."; }
        finally { FinishBusyOperation(); }
    }

    private async Task ReviewResponseAsync()
    {
        if (_busy || _closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { TextIncluded: true } current) return;
        var text = !string.IsNullOrWhiteSpace(_page.SelectedText) ? _page.SelectedText
            : current.Messages.LastOrDefault(message => message.Role == "assistant")?.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (current.Truncation.Any && string.IsNullOrWhiteSpace(_page.SelectedText))
        { _status.Text = "Text was truncated. Select the exact visible text you want to review."; return; }
        if (await _reviewPageText(text)) Close();
    }

    private async Task SaveStructureAsync()
    {
        if (_closed || !_ownerAlive() || !_observation.IsConnected || _observation.Current is not { } current || !StorageProvider.CanSave) return;
        var capturedDrift = _observation.Drift;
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
            await JsonSerializer.SerializeAsync(stream, new { snapshot = structure, drift = capturedDrift,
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
    { try { await _view.InvokeScript(script).WaitAsync(TimeSpan.FromSeconds(15)); } catch { /* Closing a view may already have destroyed its document. */ } }
}
