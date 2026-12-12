using System.IO.Pipes;
using Microsoft.Web.WebView2.Core;
using SupraChat.Core;

namespace SupraChat.WebViewProbe;

internal static class WebUiDraftChecks
{
    internal static string Phase { get; private set; } = "not-started";

    internal static async Task<object> RunAsync(CoreWebView2 core, Uri page, Uri alternatePage)
    {
        Phase = "navigation";
        var uri = page.AbsoluteUri;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var scope = Guid.NewGuid().ToString("N");
        using var document = new WindowsWebUiDocument(core);
        var initialGeneration = document.Generation;
        core.Navigate(uri);
        await PairedAttemptChecks.WaitAsync(() => core.Source == uri && core.DocumentTitle == "composer-ready" &&
            document.Generation is { } generation && generation != initialGeneration);
        Require(document.LastRendererObservation == DesktopRendererObservation.NavigationSucceeded,
            "native-renderer-navigation-not-observed");
        Phase = "initial-composer";
        async Task Mutate(string script, string check) =>
            Require(await core.ExecuteScriptAsync("(() => {\n" + script + "\nreturn true; })()")
                .WaitAsync(lifetime.Token) == "true", check);

        await Mutate("""
            window.fixtureEffects = {inputs: 0, submits: 0};
            document.querySelector('#prompt-textarea').addEventListener('input', () => fixtureEffects.inputs++);
            document.querySelector('form').addEventListener('submit', event => {
                event.preventDefault();
                fixtureEffects.submits++;
            });
            """, "fixture-listeners-installed");

        Task<WindowsWebUiDraft.Result> Request(string? revision = null, string? draft = null, string? grant = null) =>
            WindowsWebUiDraft.RequestAsync(document, uri, grant ?? scope, revision, draft, lifetime.Token);
        Task<WindowsWebUiDraft.Result> Diagnose() =>
            WindowsWebUiDraft.RequestAsync(document, uri, "", null, null, lifetime.Token, diagnosticOnly: true);

        Require(await Diagnose() is { Status: "OBSERVED", WebUi: null,
            Diagnostic: { Composer: "ready", DesktopCandidates: 1, CompactCandidates: 0 } },
            "desktop-structural-observation-without-text");
        var initial = await Request();
        Require(initial is { Status: "OBSERVED", WebUi: { Draft: { CanStage: true, Content.Text: "" },
            LatestVisibleReply.Text: "Latest visible reply" } }, "initial-draft-and-latest-visible-reply");
        var revision = initial.WebUi!.Draft!.Revision;
        await Mutate("""
            const editor = document.querySelector('#prompt-textarea');
            editor.textContent = 'Human input';
            editor.dispatchEvent(new InputEvent('input'));
            editor.textContent = '';
            editor.dispatchEvent(new InputEvent('input'));
            """, "fixture-human-edit");
        Require((await Request(revision, "Agent proposal")).Status == "STALE_DRAFT", "human-edit-invalidated-revision");

        Phase = "composer-mutation-and-staging";
        var current = (await Request()).WebUi!.Draft!;
        await Mutate("""
            const editor = document.querySelector('#prompt-textarea');
            fixtureEffects.beforeSilentEditInputs = fixtureEffects.inputs;
            editor.textContent = 'Transient programmatic edit';
            editor.textContent = '';
            """, "fixture-silent-edit-and-revert");
        Require((await Request(current.Revision, "Unobserved change")).Status == "STALE_DRAFT",
            "same-text-mutation-invalidates-revision");
        Require(await core.ExecuteScriptAsync("""
            document.querySelector('#prompt-textarea').textContent === '' &&
                fixtureEffects.inputs === fixtureEffects.beforeSilentEditInputs && fixtureEffects.submits === 0
            """).WaitAsync(lifetime.Token) == "true", "silent-edit-refusal-left-page-unchanged");
        current = (await Request()).WebUi!.Draft!;
        Require((await Request(current.Revision, "Agent proposal", "another-scope")).Status == "STALE_DRAFT",
            "other-grant-invalidated-revision");
        current = (await Request()).WebUi!.Draft!;
        const string text = "Agent proposal: <literal> & 'quoted'";
        var staged = await Request(current.Revision, text);
        Require(staged is { Status: "STAGED", WebUi.Draft: { CanStage: false } } &&
            staged.WebUi.Draft.Content.Text == text, "draft-staged-as-text");
        Require((await Request(current.Revision, "Replay")).Status == "STALE_DRAFT", "replay-refused");
        Require((await Request(staged.WebUi!.Draft!.Revision, "Replacement")).Status is "DRAFT_OCCUPIED" or "DRAFT_IN_USE",
            "existing-draft-preserved");
        Require(await core.ExecuteScriptAsync("fixtureEffects.inputs >= 3 && fixtureEffects.submits === 0")
            .WaitAsync(lifetime.Token) == "true", "input-observed-without-submission");

        Phase = "compact-composer";
        await Mutate("""
            const editor = document.querySelector('#prompt-textarea');
            editor.id = 'mobile-composer-prompt';
            editor.textContent = '';
            editor.dispatchEvent(new InputEvent('input'));
            """, "fixture-compact-editor");
        Require(await Diagnose() is { WebUi: null,
            Diagnostic: { Composer: "ready", DesktopCandidates: 0, CompactCandidates: 1 } }, "compact-composer-ready");
        var compact = (await Request()).WebUi!.Draft!;
        var compactStaged = await Request(compact.Revision, text);
        Require(compactStaged is { Status: "STAGED", WebUi: { Draft.Content.Text: text,
            LatestVisibleReply.Text: "Latest visible reply" } }, "compact-exact-text-and-reply-readback");
        Require((await Request(compactStaged.WebUi!.Draft!.Revision, "Replacement")).Status is
            "DRAFT_OCCUPIED" or "DRAFT_IN_USE", "compact-existing-draft-preserved");

        Phase = "drift-observation";
        await Mutate("""
            const duplicate = document.createElement('div');
            duplicate.id = 'prompt-textarea';
            duplicate.contentEditable = 'true';
            duplicate.textContent = 'Other editor';
            document.querySelector('form').appendChild(duplicate);
            """, "fixture-duplicate-editor");
        Require(await Diagnose() is { Diagnostic: { Composer: "ambiguous", DesktopCandidates: 1, CompactCandidates: 1 } } &&
            (await Request()).Status == "COMPOSER_UNAVAILABLE", "ambiguous-composer-refused");

        await Mutate("""
            document.querySelector('#prompt-textarea').remove();
            const modal = document.createElement('dialog');
            document.body.appendChild(modal);
            modal.showModal();
            """, "fixture-open-modal");
        Require(await Diagnose() is { Diagnostic: { Composer: "blocked", ModalOpen: true } } &&
            (await Request()).Status == "COMPOSER_UNAVAILABLE", "modal-classified-without-repair");

        await Mutate("""
            document.querySelector('dialog').remove();
            const editor = document.querySelector('#mobile-composer-prompt');
            editor.id = 'synthetic-new-composer';
            Object.assign(fixtureEffects, {
                beforeDriftFocus: document.activeElement,
                beforeDriftInputs: fixtureEffects.inputs,
                beforeDriftText: editor.textContent
            });
            """, "fixture-rename-editor");
        var drift = await Diagnose();
        Require(drift is { Status: "OBSERVED", WebUi: null, Diagnostic:
            { Composer: "missing", DesktopCandidates: 0, CompactCandidates: 0, OtherEditableTextboxes: 1 } } &&
            (await Request()).Status == "COMPOSER_UNAVAILABLE", "unknown-composer-reports-redacted-drift");
        Require((await Request(compactStaged.WebUi!.Draft!.Revision, "Replacement")).Status == "COMPOSER_UNAVAILABLE",
            "unknown-composer-stage-refused");
        Require(await core.ExecuteScriptAsync("""
            document.querySelector('#synthetic-new-composer').textContent === fixtureEffects.beforeDriftText &&
                document.activeElement === fixtureEffects.beforeDriftFocus &&
                fixtureEffects.inputs === fixtureEffects.beforeDriftInputs && fixtureEffects.submits === 0
            """)
            .WaitAsync(lifetime.Token) == "true", "drift-left-draft-and-send-untouched");

        Phase = "composer-replacement";
        await Mutate("""
            const editor = document.querySelector('#synthetic-new-composer');
            editor.id = 'mobile-composer-prompt';
            editor.textContent = '';
            editor.addEventListener('input', () => {
                editor.id = 'synthetic-retired-composer';
                editor.hidden = true;
                const replacement = document.createElement('div');
                replacement.id = 'mobile-composer-prompt';
                replacement.contentEditable = 'true';
                editor.after(replacement);
            }, {once: true});
            """, "fixture-replace-composer-during-input");
        var replaceDuringStage = (await Request()).WebUi!.Draft!;
        var replacementResult = await Request(replaceDuringStage.Revision, text);
        Require(replacementResult is { Status: "DRAFT_STATE_UNKNOWN", WebUi: null },
            "retired-composer-cannot-confirm-staged-text");
        Require((await Request()).WebUi?.Draft is { CanStage: true, Content.Text: "" } &&
            await core.ExecuteScriptAsync("""
                document.querySelector('#synthetic-retired-composer').isConnected &&
                    fixtureEffects.inputs === fixtureEffects.beforeDriftInputs + 1 && fixtureEffects.submits === 0
                """).WaitAsync(lifetime.Token) == "true", "replacement-observed-without-retry-or-send");

        Phase = "same-url-reload";
        var beforeReload = (await Request()).WebUi!.Draft!.Revision;
        var beforeReloadGeneration = document.Generation;
        bool navigationBlocked = false;
        void ObserveReload(object? sender, CoreWebView2NavigationStartingEventArgs args) =>
            navigationBlocked = document.Generation is null;
        core.NavigationStarting += ObserveReload;
        try
        {
            core.Reload();
            await PairedAttemptChecks.WaitAsync(() => navigationBlocked && core.Source == uri &&
                document.Generation is { } generation && generation != beforeReloadGeneration);
        }
        finally { core.NavigationStarting -= ObserveReload; }
        Require((await Request(beforeReload, "Old document proposal")).Status == "STALE_DRAFT" &&
            (await Request()).WebUi?.Draft is { CanStage: true, Content.Text: "" },
            "same-url-reload-retires-previous-document");

        Phase = "foreign-document";
        core.Navigate(alternatePage.AbsoluteUri);
        await PairedAttemptChecks.WaitAsync(() => core.Source == alternatePage.AbsoluteUri && document.Generation is not null);
        Require((await Request()).Status == "CONVERSATION_CHANGED", "foreign-document-refused");

        using var reconciliationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Phase = "reconciliation-navigation";
        core.Navigate(uri);
        await PairedAttemptChecks.WaitAsync(() => core.Source == uri && core.DocumentTitle == "composer-ready" &&
            document.Generation is not null);
        await VerifyCancelledStageAsync(core, uri, reconciliationDeadline.Token);
        var pipeReceiptCases = await VerifyPipeReceiptAsync();
        Phase = "complete";
        return new { latest_visible_reply = true, intervening_edit_refused = true, existing_draft_preserved = true,
            foreign_document_refused = true, staged_without_send = true, compact_composer_verified = true,
            ambiguous_and_blocked_refused = true, silent_edit_refused = true,
            replaced_target_outcome_unknown = true, same_url_reload_fenced = true,
            native_renderer_navigation_observed = true, cancelled_stage_outcome_unknown = true,
            in_flight_stage_fenced = true, missing_stage_receipt_unknown = true,
            pipe_receipt_cases = pipeReceiptCases, drift = drift.Diagnostic };
    }

    private static async Task VerifyCancelledStageAsync(CoreWebView2 core, string uri, CancellationToken lifetime)
    {
        Phase = "cancelled-fixture-listeners";
        const string lateDraft = "Fixture edit after caller cancellation";
        const string scope = "fixture-cancelled-stage";
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdNext = false;
        using var document = new WindowsWebUiDocument(core, ExecuteAsync);
        async Task<string> ExecuteAsync(string script)
        {
            if (holdNext)
            {
                holdNext = false;
                dispatched.SetResult();
                await release.Task.WaitAsync(lifetime);
            }
            return await core.ExecuteScriptAsync(script);
        }

        Require(await core.ExecuteScriptAsync("""
            (() => {
                window.cancelFixture = {inputs: 0, submits: 0};
                document.querySelector('#prompt-textarea').addEventListener('input', () => cancelFixture.inputs++);
                document.querySelector('form').addEventListener('submit', event => {
                    event.preventDefault();
                    cancelFixture.submits++;
                });
                return true;
            })()
            """).WaitAsync(lifetime) == "true", "cancelled-fixture-listeners");
        var initial = await WindowsWebUiDraft.RequestAsync(document, uri, scope, null, null, lifetime);
        Require(initial.WebUi?.Draft is { CanStage: true, Content.Text: "" }, "cancelled-fixture-initial-composer");
        var revision = initial.WebUi!.Draft!.Revision;
        var epoch = document.DraftObservationEpoch;
        var generation = document.Generation;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        holdNext = true;
        Phase = "cancelled-fixture-dispatch";
        var pending = WindowsWebUiDraft.RequestAsync(document, uri, scope, revision, lateDraft, cancel.Token);
        try
        {
            await dispatched.Task.WaitAsync(lifetime);
            cancel.Cancel();
            Phase = "cancelled-fixture-fence";
            Require(await pending is { Status: "DRAFT_STATE_UNKNOWN", WebUi: null } &&
                document.DraftObservationEpoch != epoch && document.Generation == generation,
                "caller-cancellation-must-retire-evidence-and-preserve-document-identity");
            Require((await WindowsWebUiDraft.RequestAsync(document, uri, scope, revision, lateDraft, lifetime)).Status ==
                "WEBUI_DRAFT_IN_FLIGHT", "pending-edit-must-refuse-overlapping-stage");
            Require((await WindowsWebUiDraft.RequestAsync(document, uri, scope, null, null, lifetime)).Status ==
                "WEBUI_DRAFT_IN_FLIGHT", "pending-edit-must-not-publish-stable-draft-read");
            Require(await WindowsWebUiDraft.RequestAsync(document, uri, "", null, null, lifetime, diagnosticOnly: true)
                is { Status: "OBSERVED", WebUi: null, Diagnostic.Composer: "ready" },
                "pending-edit-keeps-structural-observation");
        }
        finally { release.TrySetResult(); }

        Phase = "cancelled-fixture-settlement";
        await PairedAttemptChecks.WaitAsync(() => !document.DraftDispatchPending);
        var reconciled = await WindowsWebUiDraft.RequestAsync(document, uri, scope, null, null, lifetime);
        Require(reconciled.WebUi?.Draft is { CanStage: false, Content.Text: lateDraft } &&
            reconciled.WebUi.Draft.Revision != revision, "late-edit-needs-fresh-readback");
        Require(await core.ExecuteScriptAsync("window.cancelFixture.inputs === 1 && window.cancelFixture.submits === 0")
            .WaitAsync(lifetime) == "true", "cancelled-edit-may-stage-once-without-send");
    }

    private static async Task<int> VerifyPipeReceiptAsync()
    {
        var cases = new (string, string, string?)[]
        {
            ("webui/stage", "DRAFT_STATE_UNKNOWN", null),
            ("terminal/stage", "DRAFT_STATE_UNKNOWN", null),
            ("show", "PANE_STATE_UNKNOWN", null),
            ("webui/read", "ENDPOINT_UNAVAILABLE", null),
            ("terminal/stage", "DRAFT_STATE_UNKNOWN", " "),
            ("show", "PANE_STATE_UNKNOWN", " "),
            ("webui/read", "INVALID_REPLY", " "),
            ("terminal/stage", "STALE_DRAFT", "STALE_DRAFT")
        };
        foreach (var (operation, status, response) in cases)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Phase = "pipe-receipt-classification";
            var endpoint = LocalSessionsControl.Prefix + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var connected = server.WaitForConnectionAsync(timeout.Token);
            var result = LocalSessionsControl.RequestAsync(endpoint, new LocalSessionsRequest(operation));
            await Task.WhenAny(connected, result);
            Require(connected.IsCompletedSuccessfully, "missing-receipt-fixture-client-did-not-connect");
            var request = await LocalSessionsControl.ReadAsync<LocalSessionsRequest>(server, timeout.Token);
            Require(request.Operation == operation, "missing-receipt-fixture-observed-dispatch");
            if (response is null)
                server.Disconnect();
            else
                await LocalSessionsControl.WriteAsync(server, new LocalSessionsResponse(response), timeout.Token);
            Require((await result.WaitAsync(timeout.Token)).Status == status,
                $"pipe-receipt-classification:{operation}:{status}");
        }
        return cases.Length;
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new ProbeApp.ProbeAssertionException(check);
    }
}
