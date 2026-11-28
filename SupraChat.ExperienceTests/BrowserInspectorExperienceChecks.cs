using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat;
using SupraChat.Core;

// These tests exercise the owned inspector and its async lifetimes with a script
// host double. No JavaScript executes, no browser/provider is contacted, and no
// native accessibility or provider/extension behavior is qualified by this file.
internal static class BrowserInspectorExperienceChecks
{
    internal static void Run(Action<bool, string> check, string output)
    {
        InactiveWorkspaceRefusesBothTransfers(check);
        ReviewCompletionIsFenced(check, revokeText: false);
        ReviewCompletionIsFenced(check, revokeText: true);
        StagingIsSerializedAndRefreshesWithoutRetry(check);
        SmallWindowLayout(check, output);
    }

    private static void InactiveWorkspaceRefusesBothTransfers(Action<bool, string> check)
    {
        using var fixture = new Fixture();
        fixture.IncludeText();
        fixture.TargetCurrent = false;
        Complete(fixture.Inspector.ReviewResponseAsync(), fixture);
        Complete(fixture.Inspector.StageAsync(), fixture);
        check(fixture.ReviewCalls == 0 && fixture.Host.StageCalls == 0 && fixture.Inspector.IsVisible,
            "inspector_host_double_inactive_workspace_refuses_both_transfers_and_stays_open");
        check(fixture.TransferStatus.Text?.Contains("Switch to this inspector's workspace", StringComparison.Ordinal) == true,
            "inspector_host_double_inactive_workspace_explains_exact_destination");
    }

    private static void ReviewCompletionIsFenced(Action<bool, string> check, bool revokeText)
    {
        using var fixture = new Fixture();
        fixture.IncludeText();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? stillCurrent = null;
        fixture.Review = async (_, current) =>
        {
            stillCurrent = current;
            // Deliberately return success even after invalidation. The inspector
            // itself must not accept a delayed callback's uncorrelated success.
            await gate.Task;
            return true;
        };
        var pending = fixture.Inspector.ReviewResponseAsync();
        check(!pending.IsCompleted && fixture.ReviewCalls == 1 && stillCurrent?.Invoke() == true,
            $"inspector_host_double_{Scope()}_review_captures_live_scope");
        Complete(fixture.Inspector.ReviewResponseAsync(), fixture);
        Complete(fixture.Inspector.StageAsync(), fixture);
        check(fixture.ReviewCalls == 1 && fixture.Host.StageCalls == 0 &&
            !fixture.Named<Button>("Browser.PageReviewResponse").IsEnabled &&
            !fixture.Named<Button>("Browser.PageStagePrompt").IsEnabled,
            $"inspector_host_double_{Scope()}_pending_review_serializes_transfer_actions");

        if (revokeText) fixture.Named<CheckBox>("Browser.PageIncludeText").IsChecked = false;
        else fixture.Inspector.NavigationChanged();
        check(stillCurrent?.Invoke() == false,
            $"inspector_host_double_{Scope()}_invalidates_callback_scope_immediately");
        gate.SetResult(true);
        Complete(pending, fixture);
        check(fixture.Inspector.IsVisible && fixture.ReviewCalls == 1 && fixture.Host.StageCalls == 0,
            $"inspector_host_double_{Scope()}_late_success_cannot_close_or_stage");
        check(!fixture.Named<TextBox>("Browser.PageText").Text!.Contains(ScriptHost.ResponseText, StringComparison.Ordinal) &&
            !fixture.Named<TextBox>("Browser.PageDom").Text!.Contains(ScriptHost.ResponseText, StringComparison.Ordinal),
            $"inspector_host_double_{Scope()}_clears_displayed_page_text");

        string Scope() => revokeText ? "text_optout" : "navigation";
    }

    private static void StagingIsSerializedAndRefreshesWithoutRetry(Action<bool, string> check)
    {
        using var fixture = new Fixture();
        fixture.IncludeText();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.NextStage = gate;
        var readsBefore = fixture.Host.SnapshotCalls;
        var pending = fixture.Inspector.StageAsync();
        check(!pending.IsCompleted && fixture.Host.StageCalls == 1,
            "inspector_host_double_staging_has_one_pending_effect");
        Complete(fixture.Inspector.StageAsync(), fixture);
        Complete(fixture.Inspector.ReviewResponseAsync(), fixture);
        check(fixture.Host.StageCalls == 1 && fixture.ReviewCalls == 0,
            "inspector_host_double_pending_stage_refuses_duplicate_and_review");

        gate.SetResult(fixture.Host.RefusedStageReceipt());
        Complete(pending, fixture);
        check(fixture.Named<CheckBox>("Browser.PageFollow").IsChecked == false &&
            fixture.Host.StageCalls == 1 && fixture.Host.SnapshotCalls > readsBefore &&
            fixture.Named<Button>("Browser.PageStagePrompt").IsEnabled,
            "inspector_host_double_follow_off_staging_refusal_refreshes_read_only_without_retry");
        var transferNotice = fixture.TransferStatus.Text;
        Complete(fixture.Inspector.RefreshAsync(), fixture);
        check(transferNotice?.Contains("REFUSED_DRAFT_CHANGED", StringComparison.Ordinal) == true &&
            fixture.TransferStatus.Text == transferNotice && fixture.Host.StageCalls == 1,
            "inspector_host_double_observation_preserves_transfer_result");
        check(AutomationProperties.GetLiveSetting(fixture.TransferStatus) == AutomationLiveSetting.Polite &&
            AutomationProperties.GetLiveSetting(fixture.Named<TextBlock>("Browser.PageStatus")) != AutomationLiveSetting.Polite,
            "inspector_host_double_transfer_result_announced_without_polling_chatter");
    }

    private static void SmallWindowLayout(Action<bool, string> check, string output)
    {
        foreach (var scale in new[] { 1.0, 2.0 })
        {
            using var fixture = new Fixture(scale);
            foreach (var (width, height) in new[] { (340, 340), (876, 456) })
            {
                fixture.Inspector.Width = width;
                fixture.Inspector.Height = height;
                fixture.Flush();
                var tag = $"{width}x{height}_text{scale * 100:0}";
                var reader = fixture.Named<TextBox>("Browser.PageText");
                var scroll = fixture.Named<ScrollViewer>("Browser.PageCommands");
                var stage = fixture.Named<Button>("Browser.PageStagePrompt");
                var commandControls = scroll.GetVisualDescendants().OfType<Control>()
                    .Where(control => control is Button or CheckBox &&
                        AutomationProperties.GetAutomationId(control)?.StartsWith("Browser.Page", StringComparison.Ordinal) == true)
                    .ToArray();
                // Check the effective font on realized text, not Window.FontSize:
                // application styles and tab templates can override inheritance.
                var commandLabels = commandControls.SelectMany(control => control.GetVisualDescendants().OfType<TextBlock>()).ToArray();
                var notices = scroll.GetVisualDescendants().OfType<TextBlock>().Except(commandLabels).ToArray();
                var readerText = reader.GetVisualDescendants().OfType<TextPresenter>().ToArray();
                var tabs = fixture.Inspector.GetVisualDescendants().OfType<TabItem>().ToArray();
                check(commandLabels.Length == 7 && commandLabels.All(label => label.FontSize == 14 * scale),
                    $"inspector_owned_text_command_labels_apply_scale_{tag}");
                check(notices.Length >= 3 && notices.All(notice => notice.FontSize == 14 * scale),
                    $"inspector_owned_text_help_and_both_statuses_apply_scale_{tag}");
                check(readerText.Length == 1 && readerText[0].FontSize == 14 * scale,
                    $"inspector_owned_text_realized_reader_applies_scale_{tag}");
                check(tabs.Length == 3 && tabs.All(tab => tab.Header is TextBlock label &&
                    label.FontSize == 14 * scale && tab.GetVisualDescendants().Contains(label)),
                    $"inspector_owned_text_all_realized_tab_labels_apply_scale_{tag}");
                check(tabs.Length == 3 && tabs.All(tab => tab.Header is TextBlock label &&
                    label.Bounds.Width > 0 && label.Bounds.Height > 0 && Fits(label, tab) &&
                    Fits(tab, fixture.Inspector) && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(tab))),
                    $"inspector_owned_layout_all_tab_labels_fit_and_are_named_{tag}");
                check(reader.Bounds.Height >= 70 && reader.Bounds.Width >= 220 &&
                    Fits(reader, fixture.Inspector), $"inspector_owned_layout_reader_usable_{tag}");
                check(commandControls.Length >= 7 && commandControls.All(control =>
                    control.Bounds.Width <= scroll.Viewport.Width + 1 &&
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetName(control))),
                    $"inspector_owned_layout_commands_wrap_and_are_named_{tag}");
                check(scroll.Viewport.Height >= 90 && scroll.Viewport.Height < fixture.Inspector.Bounds.Height * 0.6 &&
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetName(scroll)),
                    $"inspector_owned_layout_command_scroll_preserves_reader_{tag}");

                stage.Focus();
                fixture.Flush();
                var stagePoint = stage.TranslatePoint(default, scroll);
                check(stagePoint is { } point && point.Y >= -1 &&
                    point.Y + stage.Bounds.Height <= scroll.Viewport.Height + 1,
                    $"inspector_owned_layout_focus_reveals_transfer_{tag}");
                using var frame = fixture.Inspector.CaptureRenderedFrame();
                frame?.Save(Path.Combine(output, $"inspector-{width}x{height}-text{scale * 100:0}.png"), PngBitmapEncoderOptions.Default);
            }
        }
    }

    private static bool Fits(Control control, Control container)
    {
        var point = control.TranslatePoint(default, container);
        return point is { } p && p.X >= -1 && p.Y >= -1 &&
            p.X + control.Bounds.Width <= container.Bounds.Width + 1 &&
            p.Y + control.Bounds.Height <= container.Bounds.Height + 1;
    }

    private static void Complete(Task task, Fixture fixture)
    {
        var deadline = Stopwatch.StartNew();
        while (!task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(3))
        {
            fixture.Flush();
            Thread.Sleep(1);
        }
        if (!task.IsCompleted) throw new TimeoutException("The headless inspector operation did not finish within its fixture deadline.");
        task.GetAwaiter().GetResult();
        fixture.Flush();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Window _owner = new() { Width = 900, Height = 480 };
        internal ScriptHost Host { get; } = new();
        internal BrowserPageInspector Inspector { get; }
        internal bool TargetCurrent { get; set; } = true;
        internal int ReviewCalls { get; private set; }
        internal Func<string, Func<bool>, Task<bool>> Review { get; set; } = (_, _) => Task.FromResult(false);
        internal TextBlock TransferStatus => Named<TextBlock>("Browser.TransferStatus");

        internal Fixture(double scale = 1)
        {
            _owner.Show();
            Inspector = new BrowserPageInspector(Guid.NewGuid(), "Synthetic workspace A", _owner, scale,
                () => new Uri("https://chatgpt.com/"), Host.InvokeAsync, () => true, () => TargetCurrent,
                (text, current) => { ReviewCalls++; return Review(text, current); },
                () => new BrowserPromptDraft("Synthetic reviewed draft", () => TargetCurrent));
            Inspector.Show(_owner);
            Flush();
            Named<CheckBox>("Browser.PageFollow").IsChecked = false;
            Flush();
        }

        internal T Named<T>(string id) where T : Control
        {
            // TabControl realizes only its selected content in the visual tree.
            // Inspect the actual retained tab contents as well, so the privacy
            // assertion checks a hidden reader rather than pretending it is visible.
            var visual = Inspector.GetVisualDescendants().OfType<Control>().ToArray();
            var tabContents = visual.OfType<TabControl>().SelectMany(tabs => tabs.Items.OfType<TabItem>())
                .Select(tab => tab.Content).OfType<Control>();
            return visual.Concat(tabContents).OfType<T>().Distinct()
                .Single(control => AutomationProperties.GetAutomationId(control) == id);
        }

        internal void IncludeText()
        {
            Named<CheckBox>("Browser.PageIncludeText").IsChecked = true;
            Flush();
            if (!Named<TextBox>("Browser.PageText").Text!.Contains(ScriptHost.ResponseText, StringComparison.Ordinal))
                throw new InvalidOperationException("The inspector fixture did not accept its synthetic response snapshot.");
        }

        internal void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            _owner.UpdateLayout();
            Inspector.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose()
        {
            Inspector.Close();
            _owner.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class ScriptHost
    {
        internal const string ResponseText = "Synthetic response from the headless host double";
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private string _documentToken = string.Empty;
        private long _revision;
        internal int SnapshotCalls { get; private set; }
        internal int StageCalls { get; private set; }
        internal TaskCompletionSource<string?>? NextStage { get; set; }

        internal Task<string?> InvokeAsync(string script)
        {
            const string configuration = "const configuration = ";
            var start = script.IndexOf(configuration, StringComparison.Ordinal);
            if (start >= 0)
            {
                start += configuration.Length;
                using var value = JsonDocument.Parse(script[start..script.IndexOf(';', start)]);
                _documentToken = value.RootElement.GetProperty("documentToken").GetString()!;
                _revision = 0;
                return Task.FromResult<string?>("{}");
            }
            if (script.Contains("?.snapshot(", StringComparison.Ordinal))
            {
                SnapshotCalls++;
                var text = script.Contains(", true)", StringComparison.Ordinal);
                var snapshot = new BrowserDomSnapshot(BrowserDomObservation.SnapshotSchema, "OBSERVED", _documentToken,
                    "https://chatgpt.com", 1, ++_revision, 0, text,
                    [new BrowserDomNode("d", "", "html", "", "top", 0, false, false, false, "", "")],
                    [new BrowserDomMessage("d/0", "assistant", text ? ResponseText : "")],
                    1, new BrowserDomComposer("d/1", "textarea", false, text ? "" : null), "UNKNOWN", 3, 1, 0, 0, 0, 0,
                    new BrowserDomTruncation(false, false, false, false, false, false, false, false),
                    ["HEADLESS_SCRIPT_HOST_DOUBLE"]);
                return Task.FromResult<string?>(JsonSerializer.Serialize(snapshot, Json));
            }
            if (script.Contains("?.stagePrompt(", StringComparison.Ordinal))
            {
                StageCalls++;
                if (NextStage is { } deferred) { NextStage = null; return deferred.Task; }
                return Task.FromResult<string?>(RefusedStageReceipt());
            }
            if (script.Contains("?.stop(", StringComparison.Ordinal)) return Task.FromResult<string?>("{}");
            throw new InvalidOperationException("Unexpected operation in the headless script host double.");
        }

        internal string RefusedStageReceipt() => JsonSerializer.Serialize(new BrowserDomStageResult(
            "suprachat-dom-stage/v1", "REFUSED_DRAFT_CHANGED", false, false, _documentToken, _revision, null, 0), Json);
    }
}
