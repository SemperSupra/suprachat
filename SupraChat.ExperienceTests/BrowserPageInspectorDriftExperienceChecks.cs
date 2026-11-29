using System.Diagnostics;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat;
using SupraChat.Core;

// Owned inspector + script-host DTO double. No JavaScript, native runtime, provider,
// or authenticated page executes here; this suite qualifies only the host UI fences.
internal static class BrowserPageInspectorDriftExperienceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        MetadataReviewIsFreshAndExplicit(check);
        PendingReviewIsDocumentAndWorkspaceBound(check, navigation: true);
        PendingReviewIsDocumentAndWorkspaceBound(check, navigation: false);
        FollowReadsWithoutActing(check);
    }

    private static void MetadataReviewIsFreshAndExplicit(Action<bool, string> check)
    {
        using var fixture = new Fixture();
        var readsBefore = fixture.Reads;
        string? packet = null;
        fixture.Review = (text, current) => { packet = text; return Task.FromResult(current()); };
        fixture.Complete(fixture.Inspector.ReviewAdaptationAsync());
        check(fixture.Reads == readsBefore + 1 && fixture.Reviews == 1 && packet is not null,
            "inspector_drift_host_double_request_requires_fresh_serialized_readback");
        using var json = JsonDocument.Parse(packet!);
        check(json.RootElement.GetProperty("schema").GetString() == BrowserDriftIntegration.RequestSchema &&
            !json.RootElement.GetProperty("submissionRequested").GetBoolean() &&
            !json.RootElement.GetProperty("patchActivationAuthorized").GetBoolean() &&
            fixture.Named<CheckBox>("Browser.PageIncludeText").IsChecked != true,
            "inspector_drift_host_double_metadata_review_requires_no_page_text_and_grants_no_action");
        check(!packet!.Contains("private-route", StringComparison.Ordinal) &&
            !packet.Contains("private-workspace-name", StringComparison.Ordinal) && fixture.Stages == 0 && fixture.Inspector.IsVisible,
            "inspector_drift_host_double_review_excludes_url_name_and_keeps_observer_open_without_staging");
        var feedback = fixture.Named<TextBlock>("Browser.TransferStatus").Text;
        fixture.Complete(fixture.Inspector.RefreshAsync());
        check(feedback?.Contains("Nothing was submitted or activated", StringComparison.Ordinal) == true &&
            fixture.Named<TextBlock>("Browser.TransferStatus").Text == feedback,
            "inspector_drift_host_double_observation_preserves_adaptation_review_feedback");

        fixture.CurrentWorkspace = false;
        var previousReads = fixture.Reads;
        fixture.Complete(fixture.Inspector.ReviewAdaptationAsync());
        check(fixture.Reviews == 1 && fixture.Reads == previousReads && fixture.Stages == 0,
            "inspector_drift_host_double_inactive_workspace_refuses_adaptation_before_read_or_transfer");
    }

    private static void PendingReviewIsDocumentAndWorkspaceBound(Action<bool, string> check, bool navigation)
    {
        using var fixture = new Fixture();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? scope = null;
        fixture.Review = async (_, current) => { scope = current; return await gate.Task; };
        var pending = fixture.Inspector.ReviewAdaptationAsync();
        var reads = fixture.Reads;
        fixture.Complete(fixture.Inspector.ReviewAdaptationAsync());
        fixture.Complete(fixture.Inspector.StageAsync());
        check(!pending.IsCompleted && fixture.Reviews == 1 && fixture.Reads == reads && fixture.Stages == 0 && scope?.Invoke() == true,
            $"inspector_drift_host_double_{Kind()}_pending_metadata_review_serializes_effects");
        if (navigation) fixture.Inspector.NavigationChanged();
        else fixture.CurrentWorkspace = false;
        check(scope?.Invoke() == false, $"inspector_drift_host_double_{Kind()}_invalidates_pending_metadata_review");
        gate.SetResult(true);
        fixture.Complete(pending);
        check(fixture.Inspector.IsVisible && fixture.Stages == 0 && fixture.Reviews == 1 &&
            fixture.Named<TextBlock>("Browser.TransferStatus").Text?.Contains("review changed", StringComparison.Ordinal) == true,
            $"inspector_drift_host_double_{Kind()}_late_success_cannot_activate_or_close");
        if (navigation)
            check(fixture.Inspector.DriftReport.DocumentToken is null && fixture.Inspector.DriftReport.Assessment is null,
                "inspector_drift_host_double_navigation_clears_runtime_comparison_binding");
        string Kind() => navigation ? "navigation" : "workspace";
    }

    private static void FollowReadsWithoutActing(Action<bool, string> check)
    {
        using var fixture = new Fixture();
        var before = fixture.Reads;
        using var timerRead = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        fixture.ReadObserved = () => Dispatcher.UIThread.Post(() => timerRead.Cancel());
        fixture.Named<CheckBox>("Browser.PageFollow").IsChecked = true;
        // RunJobs deliberately ignores platform events. Pump the real headless
        // dispatcher loop so the inspector's existing DispatcherTimer must fire.
        // Only a script-host readback (or the failure deadline) ends this loop.
        Dispatcher.UIThread.MainLoop(timerRead.Token);
        fixture.ReadObserved = null;
        fixture.Flush();
        check(fixture.Reads > before && fixture.Inspector.DriftReport.Following &&
            fixture.Inspector.DriftReport.Assessment is not null && fixture.Reviews == 0 && fixture.Stages == 0,
            "inspector_drift_host_double_follow_reuses_existing_timer_for_bounded_read_only_assessment");
        fixture.Named<CheckBox>("Browser.PageFollow").IsChecked = false;
        check(!fixture.Inspector.DriftReport.Following,
            "inspector_drift_host_double_follow_pause_is_reflected_in_semantic_report");
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private readonly Window _owner = new() { Width = 900, Height = 500 };
        private readonly Guid _workspace = Guid.NewGuid();
        private string _document = "";
        private long _revision;
        internal BrowserPageInspector Inspector { get; }
        internal bool CurrentWorkspace { get; set; } = true;
        internal int Reads { get; private set; }
        internal int Reviews { get; private set; }
        internal int Stages { get; private set; }
        internal Action? ReadObserved { get; set; }
        internal Func<string, Func<bool>, Task<bool>> Review { get; set; } = (_, _) => Task.FromResult(false);

        internal Fixture()
        {
            _owner.Show();
            Inspector = new BrowserPageInspector(_workspace, "private-workspace-name", _owner, 1,
                () => new Uri("https://chatgpt.com/c/private-route?private-query=value"), InvokeAsync,
                () => true, () => CurrentWorkspace,
                (text, current) => { Reviews++; return Review(text, current); },
                () => new BrowserPromptDraft("Fixture draft", () => CurrentWorkspace),
                connected => BrowserRuntimeCapabilities.Describe(_workspace, "NATIVE_HANDLE_OBSERVED", "WebView2", "Blink",
                    "157.0.1", "NATIVE_CORE_ENVIRONMENT", true, connected, ["HEADLESS_HOST_DTO_FIXTURE"]));
            Inspector.Show(_owner);
            Flush();
            Named<CheckBox>("Browser.PageFollow").IsChecked = false;
            Flush();
        }

        internal T Named<T>(string id) where T : Control => Inspector.GetVisualDescendants().OfType<T>()
            .Single(control => AutomationProperties.GetAutomationId(control) == id);

        private Task<string?> InvokeAsync(string script)
        {
            const string marker = "const configuration = ";
            var start = script.IndexOf(marker, StringComparison.Ordinal);
            if (start >= 0)
            {
                start += marker.Length;
                using var parsed = JsonDocument.Parse(script[start..script.IndexOf(';', start)]);
                _document = parsed.RootElement.GetProperty("documentToken").GetString()!;
                _revision = 0;
                return Task.FromResult<string?>("{}");
            }
            if (script.Contains("?.snapshot(", StringComparison.Ordinal))
            {
                Reads++;
                ReadObserved?.Invoke();
                var snapshot = new BrowserDomSnapshot(BrowserDomObservation.SnapshotSchema, "OBSERVED", _document,
                    "https://chatgpt.com", 1, ++_revision, 0, false,
                    [new BrowserDomNode("d", "", "html", "", "top", 0, false, false, false, "", "")], [],
                    1, new BrowserDomComposer("d/1", "textarea", false, null), "UNKNOWN", 2, 1, 0, 0, 0, 0,
                    new BrowserDomTruncation(false, false, false, false, false, false, false, false), ["HEADLESS_HOST_DTO_FIXTURE"])
                    { DocumentState = new BrowserDomDocumentState("complete", "visible", true, 900, 600, null) };
                return Task.FromResult<string?>(JsonSerializer.Serialize(snapshot, Json));
            }
            if (script.Contains("?.stagePrompt(", StringComparison.Ordinal))
            { Stages++; throw new InvalidOperationException("No staging is expected in this fixture."); }
            if (script.Contains("?.stop(", StringComparison.Ordinal)) return Task.FromResult<string?>("{}");
            throw new InvalidOperationException("Unexpected script operation in metadata-only inspector fixture.");
        }

        internal void Complete(Task task)
        {
            var elapsed = Stopwatch.StartNew();
            while (!task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(3)) { Flush(); Thread.Sleep(1); }
            if (!task.IsCompleted) throw new TimeoutException("Inspector host fixture did not complete.");
            task.GetAwaiter().GetResult(); Flush();
        }

        internal void Flush() { Dispatcher.UIThread.RunJobs(); _owner.UpdateLayout(); Inspector.UpdateLayout(); }
        public void Dispose() { Inspector.Close(); _owner.Close(); Dispatcher.UIThread.RunJobs(); }
    }
}
