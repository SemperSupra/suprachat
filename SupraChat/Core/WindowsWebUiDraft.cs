using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace SupraChat.Core;

internal static class WindowsWebUiDraft
{
    internal sealed record Result(string Status, LocalWebUiText? WebUi = null, LocalWebUiDiagnostic? Diagnostic = null);

    internal static async Task<Result> RequestAsync(WindowsWebUiDocument document, string expectedUri, string scope,
        string? revision, string? draft, CancellationToken token, bool diagnosticOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (document.Generation is not { } generation) return new("WEBUI_DOCUMENT_UNAVAILABLE");
        if (document.DraftDispatchPending && !diagnosticOnly) return new("WEBUI_DRAFT_IN_FLIGHT");
        var core = document.Core;
        if (!string.Equals(core.Source, expectedUri, StringComparison.Ordinal))
            return new("CONVERSATION_CHANGED");

        var arguments = JsonSerializer.Serialize(new { expectedUri,
            scope = scope + "/" + generation.ToString("N") + "/" + document.DraftObservationEpoch.ToString("N"),
            revision, draft, diagnosticOnly,
            draftLimit = LocalSessionsControl.DraftLimit, outputLimit = LocalSessionsControl.OutputLimit });
        token.ThrowIfCancellationRequested();
        try
        {
            var result = await document.StartScript($"({Script})({arguments})", draft is not null).WaitAsync(token);
            if (document.Generation != generation || !string.Equals(core.Source, expectedUri, StringComparison.Ordinal))
                return draft is null ? new("CONVERSATION_CHANGED") : UnknownStage();
            var readback = JsonSerializer.Deserialize<Result>(result);
            if (readback is null || readback.Status == "DRAFT_STATE_UNKNOWN")
                return draft is null ? new("WEBUI_UNAVAILABLE") : UnknownStage();
            return readback;
        }
        catch (OperationCanceledException) when (draft is not null)
        {
            return UnknownStage();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException)
        {
            return draft is null ? new("WEBUI_UNAVAILABLE") : UnknownStage();
        }

        Result UnknownStage()
        {
            document.InvalidateDraftObservations();
            return new("DRAFT_STATE_UNKNOWN");
        }
    }

    private const string Script = """
        ({expectedUri, scope, revision, draft, draftLimit, outputLimit, diagnosticOnly}) => {
            if (window !== window.top || location.href !== expectedUri)
                return {Status: 'CONVERSATION_CHANGED'};

            const visible = element =>
                element.checkVisibility({visibilityProperty: true, opacityProperty: true});
            const desktop = '#prompt-textarea';
            const compact = '#mobile-composer-prompt';
            const known = desktop + ', ' + compact;
            const findComposers = () => [...document.querySelectorAll(known)].filter(visible);
            const usable = element => element.isContentEditable &&
                !element.closest('[inert], [aria-disabled="true"], [aria-readonly="true"]');
            const modalOpen = () => [...document.querySelectorAll('dialog[open], [role="dialog"][aria-modal="true"]')]
                .some(visible);
            const composers = findComposers();
            const modal = modalOpen();
            if (diagnosticOnly) {
                const count = elements => Math.min(elements.length, 20);
                const others = [...document.querySelectorAll('form [contenteditable], [role="textbox"][contenteditable]')]
                    .filter(element => !element.matches(known) && visible(element) && usable(element));
                return {Status: 'OBSERVED', Diagnostic: {
                    Adapter: 'chatgpt-webui-composer/v1',
                    Layout: innerWidth < 768 ? 'narrow' : 'wide',
                    Composer: modal ? 'blocked' : composers.length > 1 ? 'ambiguous' :
                        composers.length === 0 ? 'missing' : usable(composers[0]) ? 'ready' : 'unavailable',
                    DesktopCandidates: count(composers.filter(element => element.matches(desktop))),
                    CompactCandidates: count(composers.filter(element => element.matches(compact))),
                    OtherEditableTextboxes: count(others),
                    ModalOpen: modal
                }};
            }
            if (modal || composers.length !== 1 || !usable(composers[0]))
                return {Status: 'COMPOSER_UNAVAILABLE'};
            const composer = composers[0];
            const draftText = () => composer.textContent.length === 0 ? '' : composer.innerText;
            const focused = () => document.hasFocus() && composer.contains(document.activeElement);
            const empty = () => composer.textContent.length === 0 &&
                !composer.querySelector('img, video, audio, input, [contenteditable="false"]');
            const isCurrentComposer = () => {
                const current = findComposers();
                return location.href === expectedUri && current.length === 1 && current[0] === composer &&
                    usable(composer) && !modalOpen();
            };

            const key = Symbol.for('suprachat.webui.draft-observation');
            let observation = composer[key];
            if (!observation) {
                observation = composer[key] = {};
                const invalidate = () => { observation.revision = null; };
                composer.addEventListener('input', invalidate);
                observation.mutations = new MutationObserver(invalidate);
                observation.mutations.observe(composer, {
                    subtree: true, childList: true, characterData: true,
                    attributes: true, attributeFilter: ['id', 'contenteditable', 'inert', 'aria-disabled', 'aria-readonly']
                });
            }
            const refresh = () => {
                if (observation.mutations.takeRecords().length) observation.revision = null;
                const text = draftText();
                if (!observation.revision || observation.scope !== scope || observation.uri !== expectedUri ||
                    observation.text !== text) {
                    Object.assign(observation, {scope, uri: expectedUri, text, revision: crypto.randomUUID()});
                }
                return text;
            };
            const bounded = (text, limit) => {
                const index = limit > 0 && /[\uD800-\uDBFF]/.test(text[limit - 1]) ? limit - 1 : limit;
                return {Text: text.slice(0, index), Truncated: text.length > limit};
            };
            const snapshot = () => {
                const text = refresh();
                const reply = [...document.querySelectorAll('[data-message-author-role="assistant"]')].filter(visible).at(-1);
                return {
                    Draft: {Revision: observation.revision, Content: bounded(text, draftLimit),
                        CanStage: empty() && !focused()},
                    LatestVisibleReply: reply ? bounded(reply.innerText, outputLimit) : null
                };
            };
            if (draft === null) return {Status: 'OBSERVED', WebUi: snapshot()};
            refresh();
            if (revision !== observation.revision) return {Status: 'STALE_DRAFT'};
            if (focused()) return {Status: 'DRAFT_IN_USE'};
            if (!empty()) return {Status: 'DRAFT_OCCUPIED'};

            const previous = document.activeElement;
            const selection = document.getSelection();
            const range = selection?.rangeCount ? selection.getRangeAt(0).cloneRange() : null;
            let inserted;
            try {
                composer.focus({preventScroll: true});
                // Focusing can synchronously replace or mutate the editor.
                refresh();
                if (!isCurrentComposer() || revision !== observation.revision ||
                    !composer.contains(document.activeElement) || !empty())
                    return {Status: 'COMPOSER_CHANGED'};
                selection?.selectAllChildren(composer);
                selection?.collapseToEnd();
                inserted = document.execCommand('insertText', false, draft);
            } finally {
                if (previous?.isConnected && previous !== composer) previous.focus({preventScroll: true});
                if (composer.contains(document.activeElement) && previous !== composer) composer.blur();
                if (range?.startContainer.isConnected && range.endContainer.isConnected) {
                    selection.removeAllRanges();
                    selection.addRange(range);
                }
            }
            if (!inserted || !isCurrentComposer()) return {Status: 'DRAFT_STATE_UNKNOWN'};
            const observed = snapshot();
            return observed.Draft.Content.Text === draft && !observed.Draft.Content.Truncated
                ? {Status: 'STAGED', WebUi: observed} : {Status: 'DRAFT_STATE_UNKNOWN'};
        }
        """;
}
