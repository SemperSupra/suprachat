using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat;
using SupraChat.Core;

internal static class WorkbenchExperienceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var authority = new DeferredAuthority();
        var a = authority.CreateAsync("headless-editor-a-001", "A").Result.Session!;
        var b = authority.CreateAsync("headless-editor-b-001", "B").Result.Session!;
        var view = new WorkbenchView(authority, enableNativeTerminal: false);
        var window = new Window { Content = view, Width = 1200, Height = 900 };
        window.Show();
        void Flush() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Named<T>(string name) where T : Control => view.FindControl<T>(name)!;
        void Click(string id) => view.GetVisualDescendants().OfType<Button>()
            .First(button => AutomationProperties.GetAutomationId(button) == id)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var sessions = Named<ListBox>("W0Sessions");
        var input = Named<TextBox>("W2DraftInput");
        var command = Named<TextBox>("TerminalCommandInput");
        var preview = Named<TextBox>("W2ReviewOutput");
        var terminalDraft = Named<TextBox>("W2TerminalDraft");
        void Select(string id)
        {
            sessions.SelectedItem = sessions.Items.Cast<WorkbenchSession>().Single(session => session.Id == id);
            Flush();
        }
        try
        {
            Flush();
            Select(a.Id);
            input.Text = "Synthetic A review";
            // Intentionally no dispatcher flush here: TextChanged is deferred in
            // Avalonia, while transfer actions can set text and prepare immediately.
            Click("Sessions.ReviewToTerminal");
            Flush();
            check(preview.Text == "Synthetic A review", "workbench_programmatic_input_keeps_its_immediate_review");
            Click("Sessions.StageDraft");
            Flush();
            check(terminalDraft.Text == "Synthetic A review" && input.Text == "Synthetic A review",
                "workbench_stage_retains_editor_text");

            input.Text = "A unreviewed edit";
            command.Text = "A command\nsecond line";
            Select(b.Id);
            check(string.IsNullOrEmpty(input.Text) && string.IsNullOrEmpty(command.Text) && string.IsNullOrEmpty(terminalDraft.Text),
                "workbench_new_target_has_no_foreign_editor_or_command");
            input.Text = "B unreviewed edit";
            Select(a.Id);
            check(input.Text == "A unreviewed edit" && command.Text == "A command\nsecond line" && terminalDraft.Text == "Synthetic A review",
                "workbench_return_restores_exact_target_drafts");
            Click("Sessions.DiscardDrafts");
            Flush();
            check(string.IsNullOrEmpty(input.Text) && string.IsNullOrEmpty(command.Text) && string.IsNullOrEmpty(terminalDraft.Text),
                "workbench_discard_clears_only_current_target");
            Select(b.Id);
            check(input.Text == "B unreviewed edit", "workbench_discard_keeps_other_target_editor");
            Select(a.Id);
            Click("Sessions.UndoDiscard");
            Flush();
            check(input.Text == "A unreviewed edit" && command.Text == "A command\nsecond line" && terminalDraft.Text == "Synthetic A review",
                "workbench_undo_recovers_current_target_without_review_authority");

            input.Text = string.Empty;
            var stalePageInspection = authority.DelayNextInspection();
            var oldPageReview = view.ReviewObservedPageTextAsync("Observed response A", () => true);
            check(!oldPageReview.IsCompleted, "page_review_waits_for_its_exact_owner_inspection");
            Select(b.Id);
            input.Text = "Newer B review";
            Click("Sessions.ReviewToTerminal");
            Flush();
            stalePageInspection.SetResult(a);
            var pageDeadline = Stopwatch.StartNew();
            while (!oldPageReview.IsCompleted && pageDeadline.Elapsed < TimeSpan.FromSeconds(3))
            { Flush(); Thread.Sleep(1); }
            check(oldPageReview.IsCompletedSuccessfully && !oldPageReview.Result && preview.Text == "Newer B review",
                "page_review_cannot_report_an_unrelated_newer_session_review_as_success");

            Select(a.Id);
            input.Text = string.Empty;
            var pageCurrent = true;
            var navigationInspection = authority.DelayNextInspection();
            var navigatedReview = view.ReviewObservedPageTextAsync("Retained response before navigation", () => pageCurrent);
            pageCurrent = false;
            navigationInspection.SetResult(a);
            pageDeadline.Restart();
            while (!navigatedReview.IsCompleted && pageDeadline.Elapsed < TimeSpan.FromSeconds(3))
            { Flush(); Thread.Sleep(1); }
            check(navigatedReview.IsCompletedSuccessfully && !navigatedReview.Result &&
                string.IsNullOrEmpty(preview.Text) && input.Text == "Retained response before navigation",
                "page_navigation_fences_review_acceptance_but_retains_user_text_for_recovery");

            view.ApplyTerminalSettings(new PairedWorkspaceSettings(Guid.NewGuid(), "Synthetic unavailable directory",
                StartupDirectory: Path.Combine(Path.GetTempPath(), "missing-suprachat-" + Guid.NewGuid().ToString("N"))));
            command.Text = "SYNTHETIC_NEVER_EXECUTED";
            Click("Terminal.Run");
            Flush();
            var stopped = view.StopForApplicationCloseAsync();
            Flush();
            check(stopped.IsCompletedSuccessfully && command.Text == "SYNTHETIC_NEVER_EXECUTED",
                "workbench_predispatch_refusal_retains_text_and_does_not_block_shutdown");

            var delayed = authority.DelayNextInspection();
            Click("Sessions.ReviewToChat");
            check(view.HasTransientWork, "workbench_close_gate_detects_local_drafts_and_pending_review");
            view.CloseWorkspace();
            delayed.SetResult(a);
            var deadline = Stopwatch.StartNew();
            while (!authority.DelayedInspectionReturned && deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                Flush();
                Thread.Sleep(1);
            }
            Flush();
            check(authority.DelayedInspectionReturned && !view.HasTransientWork && string.IsNullOrEmpty(preview.Text) &&
                string.IsNullOrEmpty(input.Text) && string.IsNullOrEmpty(command.Text),
                "workbench_late_owner_reply_cannot_repopulate_finally_closed_view");
        }
        finally
        {
            view.CloseWorkspace();
            window.Close();
        }
    }

    private sealed class DeferredAuthority : IWorkbenchSessionAuthority
    {
        private readonly ExperimentalLocalWorkbenchSessionAuthority _owner = new();
        private TaskCompletionSource<SessionLedgerState?>? _nextInspection;
        internal bool DelayedInspectionReturned { get; private set; }
        internal TaskCompletionSource<SessionLedgerState?> DelayNextInspection()
        {
            DelayedInspectionReturned = false;
            return _nextInspection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public async ValueTask<SessionLedgerState?> InspectAsync(string id, CancellationToken token = default)
        {
            var delayed = _nextInspection;
            _nextInspection = null;
            if (delayed is null) return await _owner.InspectAsync(id, token);
            var value = await delayed.Task;
            DelayedInspectionReturned = true;
            return value;
        }
        public ValueTask<LedgerWorkbenchReadReceipt> ReadAsync(string? id = null, CancellationToken token = default) => _owner.ReadAsync(id, token);
        public ValueTask<SessionLedgerResult> CreateAsync(string key, string title, string? url = null, string? workspace = null, CancellationToken token = default) => _owner.CreateAsync(key, title, url, workspace, token);
        public ValueTask<SessionLedgerResult> RenameAsync(string key, string id, long version, string title, CancellationToken token = default) => _owner.RenameAsync(key, id, version, title, token);
        public ValueTask<SessionLedgerResult> SetStatusAsync(string key, string id, long version, string status, CancellationToken token = default) => _owner.SetStatusAsync(key, id, version, status, token);
        public ValueTask<SessionLedgerResult> SetUnreadAsync(string key, string id, long version, bool unread, CancellationToken token = default) => _owner.SetUnreadAsync(key, id, version, unread, token);
        public ValueTask<SessionLedgerResult> CloseAsync(string key, string id, long version, CancellationToken token = default) => _owner.CloseAsync(key, id, version, token);
        public ValueTask<SessionLedgerResult> RestoreAsync(string key, string id, long version, CancellationToken token = default) => _owner.RestoreAsync(key, id, version, token);
    }
}
