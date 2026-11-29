using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SupraChat;
using SupraChat.Core;

internal static class DriftWatchExperienceChecks
{
    public static void Run(Action<bool, string> check, string output)
    {
        var directory = Path.Combine(Path.GetTempPath(), "suprachat-watch-ui-" + Guid.NewGuid().ToString("N"));
        var replacementDirectory = directory + "-replacement";
        var handler = new SyntheticPublicMetadata();
        var replacementHandler = new SyntheticPublicMetadata();
        var clock = new ManualClock();
        var service = new LocalDriftWatchService(directory, handler, clock);
        var replacement = new LocalDriftWatchService(replacementDirectory, replacementHandler, clock);
        var workbench = new WorkbenchView(enableNativeTerminal: false);
        var window = new Window { Content = workbench, Width = 1120, Height = 850 };
        void Flush() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        void Until(Func<bool> condition, string failure, Func<string>? diagnostic = null)
        {
            var deadline = Stopwatch.StartNew();
            while (!condition())
            {
                if (deadline.Elapsed > TimeSpan.FromSeconds(10))
                    throw new InvalidOperationException(failure + (diagnostic is null ? "" : " " + diagnostic()));
                Flush();
                Thread.Sleep(5);
            }
            Flush();
        }
        void Complete(Task task)
        {
            Until(() => task.IsCompleted, "Local watch UI operation did not finish.");
            task.GetAwaiter().GetResult();
        }
        try
        {
            window.Show();
            Flush();
            var shellDraft = workbench.FindControl<TextBox>("TerminalCommandInput")!;
            shellDraft.Text = "preserved local terminal draft";
            var watchMode = workbench.FindControl<Button>("DriftWatchModeButton")!;
            watchMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            var host = workbench.FindControl<ContentControl>("DriftWatchHost")!;
            var view = (DriftWatchView)host.Content!;
            T Named<T>(string name) where T : Control => view.FindControl<T>(name) ?? throw new InvalidOperationException("Missing " + name);
            check(view.Snapshot is null && !Named<Button>("WatchStartPauseButton").IsEnabled && handler.Requests == 0,
                "local_watch_preview_creates_no_owner_or_network_request");
            workbench.AttachDriftWatch(service);
            Until(() => view.Snapshot is not null, "Attached watch status unavailable.");
            check(!view.Snapshot!.Settings.Enabled && !view.Snapshot.IsRunningInThisProcess && handler.Requests == 0,
                "opening_local_watch_is_default_off_and_does_not_run_it");
            check(workbench.FindControl<ContentControl>("AgentWorkbenchHost")!.Content is null,
                "local_watch_works_without_creating_native_agent");
            check(Named<TextBox>("WatchSourcesText").Text?.Contains("https://api.github.com/repos/openai/codex/releases/latest") == true &&
                Named<TextBox>("WatchSourcesText").IsReadOnly && handler.Requests == 0,
                "local_watch_discloses_fixed_public_sources_before_request");
            var toggle = Named<Button>("WatchStartPauseButton");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.Settings.Enabled && toggle.IsEnabled, "Start setting was not confirmed.");
            check(view.Snapshot!.State == "ENABLED_NO_RUNNER_OBSERVED" && handler.Requests == 0,
                "local_watch_saved_enable_is_not_mislabeled_as_running");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => !view.Snapshot!.Settings.Enabled && toggle.IsEnabled, "Pause setting was not confirmed.");
            var cadence = Named<ComboBox>("WatchCadenceInput");
            cadence.SelectedItem = 30;
            Complete(service.UpdateSettingsAsync(cadenceMinutes: 120));
            Complete(view.RefreshStatusAsync());
            check(Equals(cadence.SelectedItem, 30), "local_watch_external_update_preserves_human_cadence_edit");
            Named<Button>("WatchApplyCadenceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.Settings.CadenceMinutes == 30 && toggle.IsEnabled, "Cadence update did not finish.");
            check(!view.Snapshot!.Settings.Enabled && handler.Requests == 0,
                "local_watch_cadence_update_preserves_pause_without_network");
            Named<Button>("WatchCheckNowButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.LatestReceipt is not null && !view.Snapshot.IsChecking && Named<Button>("WatchCheckNowButton").IsEnabled,
                "Explicit synthetic Check now did not finish.");
            var receipt = view.Snapshot!.LatestReceipt!;
            check(!view.Snapshot.Settings.Enabled && handler.Requests == 6 && receipt.Complete && !receipt.ModelInvoked && !receipt.UpgradeAuthorized,
                "local_watch_check_now_is_one_metadata_pass_while_paused");
            check(Named<TextBlock>("WatchNoticeText").Text?.Contains("completed and saved its receipt") == true,
                "local_watch_manual_completion_requires_its_committed_receipt");
            check(Named<TextBox>("WatchFindingsText").Text?.Contains("Available version differs from the pin") == true,
                "local_watch_source_findings_do_not_claim_regression_or_model_qualification");
            var findings = Named<TextBox>("WatchFindingsText").Text!;
            check(findings.Contains("Codex native agent runtime") && findings.Contains("Windows browser SDK (WebView2)") &&
                !findings.Contains("nuget:") && !findings.Contains("UPSTREAM_VERSION_DIFFERENCE") &&
                !findings.Contains("AVAILABLE_VERSION_DIFFERS_FROM_PIN"),
                "local_watch_findings_use_human_source_names_and_reasons");
            Named<Button>("WatchPrepareReviewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => !string.IsNullOrEmpty(Named<TextBox>("WatchReviewText").Text), "Review packet not prepared.");
            var reviewBeforeAge = Named<TextBox>("WatchReviewText").Text;
            using (var packet = JsonDocument.Parse(reviewBeforeAge!))
                check(packet.RootElement.GetProperty("receipt_fresh_when_reviewed").GetBoolean() &&
                    !packet.RootElement.GetProperty("automatic_execution_authorized").GetBoolean(),
                    "local_watch_review_packet_does_not_grant_execution_authority");
            clock.Advance(TimeSpan.FromMinutes(40));
            // No runner is present to repaint freshness. Copy must perform its
            // own new local read before labelling a cached packet current.
            Named<Button>("WatchCopyReviewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => !view.Snapshot!.LatestReceiptFresh, "Copy did not re-read elapsed freshness.");
            check(!Named<Button>("WatchCopyReviewButton").IsEnabled && Named<TextBox>("WatchReviewText").Text == reviewBeforeAge &&
                Named<TextBlock>("WatchNoticeText").Text?.Contains("freshness changed") == true,
                "local_watch_copy_refuses_cached_freshness_without_overwriting_review");
            check(Named<TextBox>("WatchFindingsText").Text?.StartsWith("Historical or incomplete receipt") == true,
                "local_watch_historical_receipt_is_identified_before_its_findings");
            Named<Button>("WatchPrepareReviewButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => Named<TextBox>("WatchReviewText").Text != reviewBeforeAge, "Stale packet was not prepared as historical evidence.");
            using (var packet = JsonDocument.Parse(Named<TextBox>("WatchReviewText").Text!))
                check(!packet.RootElement.GetProperty("receipt_fresh_when_reviewed").GetBoolean() &&
                    view.Snapshot!.LatestReceipt!.Observations.All(x => x.ObservedAtUtc == receipt.Observations.First(y => y.SourceId == x.SourceId).ObservedAtUtc),
                    "local_watch_review_refresh_preserves_original_observation_timestamps");

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.Settings.Enabled && toggle.IsEnabled, "Watch could not be enabled for pause fixture.");
            handler.Hold = true;
            Named<Button>("WatchCheckNowButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.IsChecking && handler.Pending > 0, "Synthetic check did not enter hold.");
            check(toggle.IsEnabled && Equals(toggle.Content, "Pause watch"), "local_watch_pause_remains_usable_during_manual_check");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => !view.Snapshot!.Settings.Enabled && !view.Snapshot.IsChecking && handler.Pending == 0,
                "Pause did not fence in-flight local check.");
            check(view.Snapshot!.LatestReceipt!.CheckId == receipt.CheckId,
                "local_watch_cancelled_check_does_not_replace_historical_receipt");
            Until(() => Named<TextBlock>("WatchNoticeText").Text?.Contains("stopped by a pause") == true,
                "Paused check did not report its own action disposition.");
            check(Named<TextBlock>("WatchNoticeText").Text?.Contains("completed") != true,
                "local_watch_paused_action_does_not_claim_historical_receipt_completed_it");

            var pauseEpoch = view.Snapshot!.Settings.PauseEpoch;
            Named<Button>("WatchCheckNowButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.IsChecking && handler.Pending > 0, "Paused manual check did not enter hold.");
            check(!view.Snapshot!.Settings.Enabled && toggle.IsEnabled && Equals(toggle.Content, "Stop check"),
                "local_watch_paused_manual_check_exposes_stop_control");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => !view.Snapshot!.IsChecking && handler.Pending == 0 && Named<Button>("WatchCheckNowButton").IsEnabled,
                "Stop check did not cancel the paused manual request.",
                () => $"state={view.Snapshot?.State}; checking={view.Snapshot?.IsChecking}; pending={handler.Pending}; " +
                    $"checkButton={Named<Button>("WatchCheckNowButton").IsEnabled}; toggleEnabled={toggle.IsEnabled}; " +
                    $"toggleLabel={toggle.Content}; savedEnabled={view.Snapshot?.Settings.Enabled}; " +
                    $"pauseEpochChanged={view.Snapshot?.Settings.PauseEpoch != pauseEpoch}; notice={Named<TextBlock>("WatchNoticeText").Text}");
            check(!view.Snapshot!.Settings.Enabled && view.Snapshot.Settings.PauseEpoch != pauseEpoch &&
                view.Snapshot.LatestReceipt!.CheckId == receipt.CheckId && Equals(toggle.Content, "Start watch"),
                "local_watch_stop_check_advances_pause_epoch_without_enabling_or_replacing_receipt");
            check(Named<TextBlock>("WatchNoticeText").Text?.Contains("stopped by a pause") == true,
                "local_watch_stopped_manual_request_reports_its_own_disposition");
            workbench.FocusCommandInput();
            Flush();
            check(AutomationProperties.GetAutomationId(cadence) == "DriftWatch.Cadence" &&
                !string.IsNullOrEmpty(AutomationProperties.GetName(cadence)), "local_watch_controls_have_native_semantics");
            using (var image = window.CaptureRenderedFrame()) image?.Save(Path.Combine(output, "local-drift-watch.png"));
            window.Width = 900; window.Height = 480; window.FontSize = 28;
            Flush();
            var scroll = Named<ScrollViewer>("WatchScroll");
            check(scroll.Viewport.Height > 0 && scroll.Extent.Height >= scroll.Viewport.Height,
                "local_watch_compact_large_text_is_vertically_navigable");
            using (var image = window.CaptureRenderedFrame()) image?.Save(Path.Combine(output, "local-drift-watch-compact.png"));
            watchMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            check(!host.IsVisible && shellDraft.Text == "preserved local terminal draft", "local_watch_mode_preserves_terminal_draft");
            watchMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            check(ReferenceEquals(host.Content, view) && view.Snapshot!.LatestReceipt!.CheckId == receipt.CheckId,
                "local_watch_mode_switch_reuses_shared_controls_client");

            Named<Button>("WatchCheckNowButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => view.Snapshot!.IsChecking && handler.Pending > 0, "Old owner did not enter reattachment fixture.");
            workbench.AttachDriftWatch(replacement);
            Complete(service.DisposeAsync().AsTask());
            Until(() => view.Snapshot is { IsChecking: false, LatestReceipt: null } && Named<Button>("WatchCheckNowButton").IsEnabled,
                "Replacement owner did not clear stale busy state.");
            check(replacementHandler.Requests == 0 && string.IsNullOrEmpty(Named<TextBox>("WatchReviewText").Text),
                "local_watch_reattach_fences_old_receipt_completion_and_review");
            workbench.CloseWorkspace();
            Flush();
            check(view.Snapshot is null && !Named<Button>("WatchCheckNowButton").IsEnabled,
                "closed_workspace_detaches_local_watch_controls");
            Complete(replacement.ReadStatusAsync());
            check(replacementHandler.Requests == 0, "workspace_close_does_not_dispose_or_run_application_watch_owner");
        }
        finally
        {
            workbench.CloseWorkspace();
            Complete(service.DisposeAsync().AsTask());
            Complete(replacement.DisposeAsync().AsTask());
            window.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            if (Directory.Exists(replacementDirectory)) Directory.Delete(replacementDirectory, recursive: true);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now = DateTimeOffset.Parse("2026-11-29T00:00:00Z").ToUnixTimeMilliseconds();
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _now));
        internal void Advance(TimeSpan time) => Interlocked.Add(ref _now, (long)time.TotalMilliseconds);
    }

    private sealed class SyntheticPublicMetadata : HttpMessageHandler
    {
        private int _requests;
        private int _pending;
        internal bool Hold { get; set; }
        internal int Requests => Volatile.Read(ref _requests);
        internal int Pending => Volatile.Read(ref _pending);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (Hold)
            {
                Interlocked.Increment(ref _pending);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                finally { Interlocked.Decrement(ref _pending); }
            }
            var payload = request.RequestUri!.Host == "api.github.com"
                ? "{\"tag_name\":\"rust-v99.0.0\",\"draft\":false,\"prerelease\":false,\"published_at\":\"2026-11-28T00:00:00Z\"}"
                : "{\"versions\":[\"99.0.0\"]}";
            return new(HttpStatusCode.OK) { Content = new StringContent(payload), RequestMessage = request };
        }
    }
}
