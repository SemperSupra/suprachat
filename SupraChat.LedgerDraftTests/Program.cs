using SupraChat.Core;

static class Program
{
    static int passed;
    static void Check(bool yes, string label)
    {
        if (!yes) throw new InvalidOperationException("LEDGER_DRAFT_TEST_FAILED_" + label);
        passed++;
    }

    static void Refuse(Action action, string label)
    {
        try { action(); }
        catch (ArgumentException) { passed++; return; }
        catch (InvalidOperationException) { passed++; return; }
        throw new InvalidOperationException("LEDGER_DRAFT_REFUSAL_MISSING_" + label);
    }

    static async Task RefuseAsync(Func<Task> action, string label)
    {
        try { await action(); }
        catch (ArgumentException) { passed++; return; }
        catch (InvalidOperationException) { passed++; return; }
        throw new InvalidOperationException("LEDGER_DRAFT_ASYNC_REFUSAL_MISSING_" + label);
    }

    static async Task<int> Main()
    {
        // 1. Synchronous SharedSessionLedger test suite
        var ledger = new SharedSessionLedger();
        var a = ledger.Open("draft-open-key-001", "human", "Erste Sitzung");
        var b = ledger.Open("draft-open-key-002", "human", "ห้องสนทนา");
        Check(a.Applied && b.Applied && a.Session is not null && b.Session is not null,
            "two_authoritative_ledger_ids");
        var baseline = ledger.InspectAll().Sequence;
        var clock = new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
        using var drafts = new LedgerLocalDrafts(ledger, () => clock);
        Refuse(() => drafts.Prepare("chat-to-terminal", "synthetic"), "selection_required");
        Refuse(() => drafts.Select("fake-session"), "unknown_session");
        drafts.Select(a.Session!.Id);
        Check(drafts.SelectedId == a.Session.Id, "selected_ledger_id");

        var review = drafts.Prepare("chat-to-terminal", "ONLY_SYNTHETIC_DRAFT");
        Check(review.Schema == LedgerLocalDrafts.Schema && !review.Applied &&
            !review.ChatSubmitted && !review.CommandExecuted, "review_no_effect");
        Refuse(() => drafts.StageReviewed(review.ReviewId, "CHANGED"), "changed_input_refused");
        Refuse(() => drafts.StageReviewed(review.ReviewId, "ONLY_SYNTHETIC_DRAFT"),
            "changed_review_is_consumed");
        review = drafts.Prepare("chat-to-terminal", "ONLY_SYNTHETIC_DRAFT");
        var stage = drafts.StageReviewed(review.ReviewId, "ONLY_SYNTHETIC_DRAFT");
        Check(stage.Staged && !stage.CommandExecuted && !stage.ChatSubmitted &&
            !stage.RemoteRequestCreated && stage.Destination == "LOCAL_DRAFT_ONLY", "stage_never_executes");
        Check(drafts.ReadSelected().TerminalInput == "ONLY_SYNTHETIC_DRAFT", "local_buffer");
        Refuse(() => drafts.StageReviewed(review.ReviewId, "ONLY_SYNTHETIC_DRAFT"), "one_use");

        drafts.Select(b.Session!.Id);
        Check(drafts.ReadSelected().TerminalInput.Length == 0 &&
              drafts.ReadSelected().ChatInput.Length == 0, "session_isolation");
        var secondReview = drafts.Prepare("terminal-to-chat", "UNSUBMITTED_ONLY");
        drafts.Select(a.Session.Id);
        Refuse(() => drafts.StageReviewed(secondReview.ReviewId, "UNSUBMITTED_ONLY"),
            "cross_selection_invalidation");
        Check(drafts.ReadSelected().TerminalInput == "ONLY_SYNTHETIC_DRAFT",
            "prior_draft_not_overwritten");
        drafts.Select(b.Session.Id);
        secondReview = drafts.Prepare("terminal-to-chat", "UNSUBMITTED_ONLY");
        Check(drafts.StageReviewed(secondReview.ReviewId, "UNSUBMITTED_ONLY").Staged,
            "second_direction_staged_only");
        Check(drafts.ReadSelected().ChatInput == "UNSUBMITTED_ONLY", "chat_buffer_only");
        drafts.Select(a.Session.Id);

        var stale = drafts.Prepare("chat-to-terminal", "OLD_VERSION_REVIEW");
        var change = ledger.Change("draft-change-key-01", "human", a.Session.Id,
            a.Session.Version, "set-title", "Renamed");
        Check(change.Applied, "authoritative_ledger_change");
        Refuse(() => drafts.StageReviewed(stale.ReviewId, "OLD_VERSION_REVIEW"),
            "ledger_version_fence");
        Check(drafts.ReadSelected().TerminalInput == "ONLY_SYNTHETIC_DRAFT",
            "version_refusal_keeps_old_content");

        var expiring = drafts.Prepare("chat-to-terminal", "EXPIRE_ME");
        clock = clock.AddMinutes(3);
        Refuse(() => drafts.StageReviewed(expiring.ReviewId, "EXPIRE_ME"), "expired");
        var future = drafts.Prepare("chat-to-terminal", "CLOCK_TEST");
        clock = clock.AddMinutes(-4);
        Refuse(() => drafts.StageReviewed(future.ReviewId, "CLOCK_TEST"),
            "backward_clock");
        Refuse(() => drafts.Prepare("invalid-direction", "TEST"), "direction");
        Refuse(() => drafts.Prepare("chat-to-terminal", new string('界', 6000)),
            "utf8_byte_limit");
        Refuse(() => drafts.Prepare("chat-to-terminal", "text\0bad"), "nul_refusal");

        Check(ledger.InspectAll().Sequence == baseline + 1,
            "no_new_ledger_mutation_from_local_staging");
        drafts.Forget(a.Session.Id);
        Refuse(() => drafts.ReadSelected(), "forget_clears_selection");
        drafts.Select(b.Session.Id);
        Check(drafts.ReadSelected().ChatInput == "UNSUBMITTED_ONLY",
            "forget_does_not_erase_other_session");
        drafts.Dispose();
        Refuse(() => drafts.ReadSelected(), "disposed_refusal");

        // 2. Asynchronous IWorkbenchSessionAuthority test suite
        IWorkbenchSessionAuthority authority = new ExperimentalLocalWorkbenchSessionAuthority();
        var c = await authority.CreateAsync("auth-operation-001", "Authority Session 1");
        var d = await authority.CreateAsync("auth-operation-002", "Authority Session 2");
        Check(c.Applied && d.Applied && c.Session is not null && d.Session is not null,
            "authority_sessions_created");

        using var asyncDrafts = new LedgerLocalDrafts(authority, () => clock);
        await RefuseAsync(async () => await asyncDrafts.PrepareAsync("chat-to-terminal", "async text"), "async_selection_required");
        await RefuseAsync(async () => await asyncDrafts.SelectAsync("nonexistent-id"), "async_unknown_session");
        await asyncDrafts.SelectAsync(c.Session!.Id);
        Check(asyncDrafts.SelectedId == c.Session.Id, "async_selected_ledger_id");

        var asyncReview = await asyncDrafts.PrepareAsync("chat-to-terminal", "ASYNC_SYNTHETIC_DRAFT");
        Check(asyncReview.Schema == LedgerLocalDrafts.Schema && !asyncReview.Applied, "async_review_prepared");
        await RefuseAsync(async () => await asyncDrafts.StageReviewedAsync(asyncReview.ReviewId, "TAMPERED"), "async_tampered_refused");
        await RefuseAsync(async () => await asyncDrafts.StageReviewedAsync(asyncReview.ReviewId, "ASYNC_SYNTHETIC_DRAFT"), "async_consumed_refused");

        asyncReview = await asyncDrafts.PrepareAsync("chat-to-terminal", "ASYNC_SYNTHETIC_DRAFT");
        var asyncStage = await asyncDrafts.StageReviewedAsync(asyncReview.ReviewId, "ASYNC_SYNTHETIC_DRAFT");
        Check(asyncStage.Staged && asyncStage.Destination == "LOCAL_DRAFT_ONLY", "async_staged");
        Check(asyncDrafts.ReadSelected().TerminalInput == "ASYNC_SYNTHETIC_DRAFT", "async_buffer_read");

        // Async version fence check
        var asyncReview2 = await asyncDrafts.PrepareAsync("chat-to-terminal", "BEFORE_RENAME");
        var renameResult = await authority.RenameAsync("rename-operation-001", c.Session.Id, c.Session.Version, "Renamed Authority Session");
        Check(renameResult.Applied, "authority_session_renamed");
        await RefuseAsync(async () => await asyncDrafts.StageReviewedAsync(asyncReview2.ReviewId, "BEFORE_RENAME"), "async_version_fence");

        await CloseReconciliationAsync();
        await DelayedDraftsAsync();
        await ReadOnlyRecoveryAndRestoreAsync();
        await EditorIsolationAndRacesAsync();
        await FinalTeardownAsync();
        Console.WriteLine($"LEDGER_DRAFT_LOCAL_ONLY_PASS cases={passed} " +
            "provider_contact=false terminal_execution=false persistent_state=false " +
            "actor_authentication=false payloads_logged=false");
        return 0;
    }

    private static async Task CloseReconciliationAsync()
    {
        var authority = new DelayedCloseAuthority();
        var closer = new WorkbenchSessionClose(authority);
        var a = (await authority.CreateAsync("close-fixture-a-001", "A")).Session!;
        var b = (await authority.CreateAsync("close-fixture-b-001", "B")).Session!;
        var selected = a.Id;
        bool ASelected() => selected == a.Id;
        Check((await closer.ExecuteAsync(a.Id, ASelected, retryOnly: true)).Status == "NO_PENDING_CLOSE" &&
            authority.Requests.Count == 0, "close_reconcile_without_pending_never_dispatches");
        var first = closer.ExecuteAsync(a.Id, ASelected).AsTask();
        Check(authority.Requests.Count == 1 && !first.IsCompleted, "close_dispatch_waits");
        Check((await closer.ExecuteAsync(a.Id, ASelected)).Status == "CLOSE_PENDING",
            "close_duplicate_in_flight_refused");
        selected = b.Id;
        await authority.CompleteAsync(loseAcknowledgment: true);
        Check((await first).Status == "OUTCOME_UNKNOWN", "close_lost_ack_unknown");
        Check(closer.PendingSessions().SequenceEqual([a.Id]), "close_lost_ack_remains_discoverable");
        Check((await authority.InspectAsync(b.Id))?.Version == b.Version, "close_unrelated_b_untouched");
        var archived = (await authority.InspectAsync(a.Id))!;
        Check(archived.IsArchived && archived.Version == a.Version + 1, "close_committed_once");

        selected = a.Id;
        var replay = closer.ExecuteAsync(a.Id, ASelected, retryOnly: true).AsTask();
        Check(authority.Requests[0] == authority.Requests[1], "close_retry_exact_request");
        await authority.CompleteAsync();
        var replayed = await replay;
        Check(replayed.Status == "ARCHIVED" && !replayed.MayDiscardDrafts,
            "historical_replay_cannot_discard_drafts");

        var restored = (await authority.RestoreAsync("close-restore-a-001", a.Id, archived.Version)).Session!;
        var closing = closer.ExecuteAsync(a.Id, ASelected).AsTask();
        await authority.CompleteAsync(beforeAcknowledgment: async receipt =>
        {
            await authority.RestoreAsync("close-restore-a-002", a.Id, receipt.Session!.Version);
        });
        var superseded = await closing;
        Check(superseded.Status == "ARCHIVE_SUPERSEDED" && !superseded.MayDiscardDrafts,
            "late_close_after_restore_keeps_drafts");
        Check(authority.Requests[2].Version == restored.Version, "new_close_binds_current_revision");

        var other = closer.ExecuteAsync(a.Id, ASelected).AsTask();
        selected = b.Id;
        await authority.CompleteAsync();
        Check(!(await other).MayDiscardDrafts, "late_close_after_switch_keeps_drafts");
        var closeB = closer.ExecuteAsync(b.Id, () => selected == b.Id).AsTask();
        await authority.CompleteAsync();
        Check((await closeB).MayDiscardDrafts, "confirmed_current_close_can_discard_prior_drafts");
        archived = (await authority.InspectAsync(a.Id))!;
        var explicitRestore = await authority.RestoreAsync("close-restore-a-003", a.Id, archived.Version);
        Check(explicitRestore.Applied && explicitRestore.Session is { IsArchived: false } reopened && reopened.Id == a.Id,
            "explicit_restore_targets_a");
        Check((await authority.InspectAsync(b.Id)) is { IsArchived: true }, "explicit_restore_leaves_b_archived");
        var conflict = closer.ExecuteAsync(a.Id, () => true).AsTask();
        await authority.RenameAsync("close-rename-a-001", a.Id, explicitRestore.Session!.Version, "A renamed");
        await authority.CompleteAsync();
        var refused = await conflict;
        Check(refused.Status == "VERSION_CONFLICT" && !refused.MayDiscardDrafts && closer.PendingSessions().Length == 0,
            "known_close_refusal_does_not_discard_or_require_replay");
    }

    private static async Task DelayedDraftsAsync()
    {
        var authority = new DelayedCloseAuthority();
        var a = (await authority.CreateAsync("draft-delay-a-001", "A")).Session!;
        var b = (await authority.CreateAsync("draft-delay-b-001", "B")).Session!;
        using var drafts = new LedgerLocalDrafts(authority);
        var delayed = authority.DelayNextInspection();
        var selectA = drafts.SelectAsync(a.Id).AsTask();
        await drafts.SelectAsync(b.Id);
        delayed.SetResult(a);
        await selectA;
        Check(drafts.SelectedId == b.Id, "late_selection_cannot_replace_newer_selection");

        await drafts.SelectAsync(a.Id);
        var reviewA = await drafts.PrepareAsync("chat-to-terminal", "SYNTHETIC_A");
        delayed = authority.DelayNextInspection();
        var stageA = drafts.StageReviewedAsync(reviewA.ReviewId, reviewA.PreviewText).AsTask();
        await drafts.SelectAsync(b.Id);
        var reviewB = await drafts.PrepareAsync("chat-to-terminal", "SYNTHETIC_B");
        delayed.SetResult(a);
        await RefuseAsync(async () => await stageA, "late_stage_refused_after_selection_change");
        await drafts.StageReviewedAsync(reviewB.ReviewId, reviewB.PreviewText);
        Check(drafts.ReadSelected().TerminalInput == "SYNTHETIC_B", "newer_target_review_preserved");
        await drafts.SelectAsync(a.Id);
        Check(drafts.ReadSelected().TerminalInput.Length == 0, "late_stage_cannot_recreate_old_buffer");
    }

    private static async Task ReadOnlyRecoveryAndRestoreAsync()
    {
        var authority = new DelayedCloseAuthority();
        var close = new WorkbenchSessionClose(authority);
        var restore = new WorkbenchSessionRestore(authority);
        var a = (await authority.CreateAsync("intent-a-0001", "Archive target")).Session!;
        var pending = close.ExecuteAsync(a.Id, () => true).AsTask();
        authority.FailWithoutApplying();
        Check((await pending).Status == "OUTCOME_UNKNOWN", "uncommitted_archive_retained");
        var request = close.PendingRequests().Single();
        Check(request.Title == a.Title && request.SessionId == a.Id && request.Version == a.Version && request.Action == "Archive",
            "recovery_exposes_target_title_revision_and_action");
        var requestsBefore = authority.Requests.Count;
        Check((await close.ExecuteAsync(a.Id, () => true)).Status == "PENDING_REQUEST_REQUIRES_EXPLICIT_RETRY" &&
            authority.Requests.Count == requestsBefore, "ordinary_archive_does_not_implicitly_retry_unknown_intent");
        Check((await close.ObserveAsync(a.Id)).Status == "NOT_APPLIED_OBSERVED", "read_only_observation_sees_uncommitted_archive");
        Check(authority.Requests.Count == requestsBefore && (await authority.InspectAsync(a.Id)) is { IsArchived: false },
            "check_state_never_dispatches_archive");
        Check(close.PendingRequests().Single().OperationId == request.OperationId, "observation_retains_original_retry_identity");
        var retry = close.ExecuteAsync(a.Id, () => true, retryOnly: true).AsTask();
        Check(authority.Requests[0] == authority.Requests[1], "explicit_retry_preserves_full_archive_intent");
        await authority.CompleteAsync();
        Check((await retry).Status == "ARCHIVED", "explicit_retry_can_apply_uncommitted_archive");

        authority.DelayRestore = true;
        var restoring = restore.ExecuteAsync(a.Id, () => true).AsTask();
        await authority.CompleteRestoreAsync(loseAcknowledgment: true);
        Check((await restoring).Status == "OUTCOME_UNKNOWN", "lost_restore_ack_retained");
        var restoreRequest = restore.PendingRequests().Single();
        Check(restoreRequest.Action == "Restore" && restoreRequest.SessionId == a.Id, "restore_intent_discoverable");
        var restoreCount = authority.RestoreRequests.Count;
        Check((await restore.ObserveAsync(a.Id)).Status == "RESTORED_OBSERVED" && authority.RestoreRequests.Count == restoreCount,
            "restore_observation_never_retries");
        var restoringAgain = restore.ExecuteAsync(a.Id, () => true, retryOnly: true).AsTask();
        Check(authority.RestoreRequests[0] == authority.RestoreRequests[1], "restore_retry_exact_key_target_revision");
        await authority.CompleteRestoreAsync();
        Check((await restoringAgain).Status == "RESTORED", "restore_replay_confirms_current_state");

        var abandoned = close.ExecuteAsync(a.Id, () => true).AsTask();
        authority.FailWithoutApplying();
        await abandoned;
        requestsBefore = authority.Requests.Count;
        Check(close.ForgetPending(a.Id) && close.PendingRequests().Length == 0, "forget_removes_only_local_intent");
        Check(authority.Requests.Count == requestsBefore && (await authority.InspectAsync(a.Id)) is { IsArchived: false },
            "forget_is_not_a_cancel_or_mutation");
    }

    private static async Task EditorIsolationAndRacesAsync()
    {
        var authority = new DelayedCloseAuthority();
        var a = (await authority.CreateAsync("editor-a-0001", "Editor A")).Session!;
        var b = (await authority.CreateAsync("editor-b-0001", "Editor B")).Session!;
        using var drafts = new LedgerLocalDrafts(authority);
        await drafts.SelectAsync(a.Id);
        drafts.SaveEditor(a.Id, "A unreviewed", "A command\nsecond line");
        var delayed = authority.DelayNextInspection();
        var selectB = drafts.SelectAsync(b.Id).AsTask();
        Check(drafts.SelectedId is null, "pending_selection_never_exposes_previous_target");
        await RefuseAsync(async () => await drafts.PrepareAsync(a.Id, "chat-to-terminal", "WRONG_TARGET"),
            "review_during_pending_selection_refused");
        delayed.SetResult(b);
        await selectB;
        drafts.SaveEditor(b.Id, "B unreviewed", "B command");
        Check(drafts.ReadEditor(b.Id).Input == "B unreviewed" && drafts.ReadEditor(a.Id).Input == "A unreviewed",
            "unreviewed_inputs_are_target_specific");
        await drafts.SelectAsync(a.Id);
        Check(drafts.ReadEditor(a.Id).CommandInput == "A command\nsecond line", "command_draft_and_line_breaks_survive_switch");
        await RefuseAsync(async () => await drafts.PrepareAsync(b.Id, "chat-to-terminal", "MISMATCH"),
            "prepare_expected_target_must_match_selection");

        delayed = authority.DelayNextInspection();
        var oldPrepare = drafts.PrepareAsync(a.Id, "chat-to-terminal", "OLD_PREPARE").AsTask();
        await drafts.SelectAsync(b.Id);
        await drafts.SelectAsync(a.Id);
        delayed.SetResult(a);
        await RefuseAsync(async () => await oldPrepare, "aba_selection_invalidates_delayed_prepare");

        var review = await drafts.PrepareAsync(a.Id, "chat-to-terminal", "OLD_STAGE");
        delayed = authority.DelayNextInspection();
        var oldStage = drafts.StageReviewedAsync(review.ReviewId, review.PreviewText).AsTask();
        drafts.SaveEditor(a.Id, "New typing while stage waits", "Unchanged command");
        delayed.SetResult(a);
        await RefuseAsync(async () => await oldStage, "typing_invalidates_waiting_stage");
        Check(drafts.ReadEditor(a.Id).Input == "New typing while stage waits" && drafts.ReadSelected().TerminalInput.Length == 0,
            "late_stage_preserves_new_editor_and_staged_buffer");

        var discarded = drafts.DiscardSelected(a.Id);
        Check(drafts.SelectedId == a.Id && drafts.ReadEditor(a.Id).Input.Length == 0, "discard_is_synchronous_without_reselection");
        await drafts.SelectAsync(b.Id);
        Refuse(() => drafts.UndoDiscard(discarded), "undo_cannot_target_another_session");
        Check(drafts.ReadEditor(b.Id).Input == "B unreviewed", "discard_and_undo_preserve_other_target");
        await drafts.SelectAsync(a.Id);
        drafts.SaveEditor(a.Id, "New replacement", "");
        Refuse(() => drafts.UndoDiscard(discarded), "undo_never_overwrites_newer_text");
        drafts.DiscardSelected(a.Id);
        drafts.UndoDiscard(discarded);
        Check(drafts.ReadEditor(a.Id).Input == "New typing while stage waits", "undo_recovers_discarded_editor");

        var snapshot = drafts.ExportSnapshot();
        delayed = authority.DelayNextInspection();
        var beforeRestore = drafts.PrepareAsync(a.Id, "terminal-to-chat", "BEFORE_SNAPSHOT").AsTask();
        drafts.RestoreSnapshot(snapshot);
        delayed.SetResult(a);
        await RefuseAsync(async () => await beforeRestore, "snapshot_restore_fences_inflight_review");
        Check(drafts.ReadEditor(b.Id).Input == "B unreviewed", "snapshot_keeps_target_editor_isolation");

        review = await drafts.PrepareAsync(a.Id, "terminal-to-chat", "BEFORE_ARCHIVE");
        var closing = new WorkbenchSessionClose(authority).ExecuteAsync(a.Id, () => true).AsTask();
        await authority.CompleteAsync();
        await closing;
        await RefuseAsync(async () => await drafts.StageReviewedAsync(review.ReviewId, review.PreviewText),
            "archived_stage_refused");
        await RefuseAsync(async () => await drafts.PrepareAsync(a.Id, "chat-to-terminal", "ARCHIVED"),
            "archived_prepare_refused");
        Check(drafts.ReadEditor(a.Id).Input == "New typing while stage waits", "archive_preserves_unreviewed_text");
    }

    private static async Task FinalTeardownAsync()
    {
        var authority = new DelayedCloseAuthority();
        var a = (await authority.CreateAsync("teardown-a-0001", "Teardown A")).Session!;
        var drafts = new LedgerLocalDrafts(authority);
        await drafts.SelectAsync(a.Id);
        drafts.SaveEditor(a.Id, "PRIVATE_UNREVIEWED", "PRIVATE_COMMAND");
        Check(drafts.HasContent, "close_gate_detects_unreviewed_text");
        var delayed = authority.DelayNextInspection();
        var preparing = drafts.PrepareAsync(a.Id, "chat-to-terminal", "PRIVATE_REVIEW").AsTask();
        drafts.Dispose();
        delayed.SetResult(a);
        await RefuseAsync(async () => await preparing, "final_close_refuses_late_prepare");
        Check(!drafts.HasContent && drafts.SelectedId is null, "final_close_clears_all_draft_state");
        Refuse(() => drafts.ReadEditor(a.Id), "final_close_editor_cannot_be_repopulated");

        drafts = new LedgerLocalDrafts(authority);
        await drafts.SelectAsync(a.Id);
        var review = await drafts.PrepareAsync(a.Id, "terminal-to-chat", "PRIVATE_STAGED");
        delayed = authority.DelayNextInspection();
        var staging = drafts.StageReviewedAsync(review.ReviewId, review.PreviewText).AsTask();
        drafts.Dispose();
        delayed.SetResult(a);
        await RefuseAsync(async () => await staging, "final_close_refuses_late_stage");
        Check(!drafts.HasContent, "late_stage_does_not_restore_disposed_buffers");
    }

    private sealed class DelayedCloseAuthority : IWorkbenchSessionAuthority
    {
        private readonly ExperimentalLocalWorkbenchSessionAuthority _owner = new();
        private TaskCompletionSource<SessionLedgerResult>? _pending;
        private TaskCompletionSource<SessionLedgerState?>? _inspection;
        private TaskCompletionSource<SessionLedgerResult>? _pendingRestore;
        public bool DelayRestore { get; set; }
        public List<(string Key, string Id, long Version)> RestoreRequests { get; } = [];
        public List<(string Key, string Id, long Version)> Requests { get; } = [];

        public ValueTask<SessionLedgerResult> CloseAsync(string operationId, string sessionId,
            long expectedVersion, CancellationToken token = default)
        {
            Requests.Add((operationId, sessionId, expectedVersion));
            _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(_pending.Task);
        }

        public async Task CompleteAsync(bool loseAcknowledgment = false,
            Func<SessionLedgerResult, Task>? beforeAcknowledgment = null)
        {
            var pending = _pending!;
            var (key, id, version) = Requests[^1];
            var receipt = await _owner.CloseAsync(key, id, version);
            if (beforeAcknowledgment is not null)
                await beforeAcknowledgment(receipt);
            if (loseAcknowledgment)
                pending.SetException(new TimeoutException());
            else
                pending.SetResult(receipt);
        }

        public void FailWithoutApplying() => _pending!.SetException(new TimeoutException());

        public async Task CompleteRestoreAsync(bool loseAcknowledgment = false)
        {
            var (key, id, version) = RestoreRequests[^1];
            var receipt = await _owner.RestoreAsync(key, id, version);
            if (loseAcknowledgment) _pendingRestore!.SetException(new TimeoutException());
            else _pendingRestore!.SetResult(receipt);
        }

        public TaskCompletionSource<SessionLedgerState?> DelayNextInspection() =>
            _inspection = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<SessionLedgerState?> InspectAsync(string sessionId, CancellationToken token = default)
        {
            var delayed = _inspection;
            _inspection = null;
            return delayed is null ? _owner.InspectAsync(sessionId, token) : new(delayed.Task);
        }

        public ValueTask<SessionLedgerResult> CreateAsync(string operationId, string title,
            string? conversationUrl = null, string? workspaceKey = null, CancellationToken token = default) =>
            _owner.CreateAsync(operationId, title, conversationUrl, workspaceKey, token);

        public ValueTask<SessionLedgerResult> RestoreAsync(string operationId, string sessionId,
            long expectedVersion, CancellationToken token = default)
        {
            if (!DelayRestore) return _owner.RestoreAsync(operationId, sessionId, expectedVersion, token);
            RestoreRequests.Add((operationId, sessionId, expectedVersion));
            _pendingRestore = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(_pendingRestore.Task);
        }

        public ValueTask<LedgerWorkbenchReadReceipt> ReadAsync(string? selectedSessionId = null,
            CancellationToken token = default) => throw new NotSupportedException();

        public ValueTask<SessionLedgerResult> RenameAsync(string operationId, string sessionId,
            long expectedVersion, string title, CancellationToken token = default) =>
            _owner.RenameAsync(operationId, sessionId, expectedVersion, title, token);

        public ValueTask<SessionLedgerResult> SetStatusAsync(string operationId, string sessionId,
            long expectedVersion, string status, CancellationToken token = default) => throw new NotSupportedException();

        public ValueTask<SessionLedgerResult> SetUnreadAsync(string operationId, string sessionId,
            long expectedVersion, bool hasUnread, CancellationToken token = default) => throw new NotSupportedException();
    }
}
