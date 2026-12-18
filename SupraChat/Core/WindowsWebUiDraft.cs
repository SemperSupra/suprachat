using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace SupraChat.Core;

internal static class WindowsWebUiDraft
{
    internal sealed record Result(string Status, LocalWebUiText? WebUi = null);

    internal static async Task<Result> RequestAsync(CoreWebView2 core, string expectedUri, string scope,
        string? revision, string? draft, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!string.Equals(core.Source, expectedUri, StringComparison.Ordinal))
            return new("CONVERSATION_CHANGED");

        var arguments = JsonSerializer.Serialize(new { expectedUri, scope, revision, draft,
            draftLimit = LocalSessionsControl.DraftLimit, outputLimit = LocalSessionsControl.OutputLimit });
        try
        {
            var result = await core.ExecuteScriptAsync($"({Script})({arguments})").WaitAsync(token);
            if (!string.Equals(core.Source, expectedUri, StringComparison.Ordinal))
                return new(draft is null ? "CONVERSATION_CHANGED" : "DRAFT_STATE_UNKNOWN");
            return JsonSerializer.Deserialize<Result>(result) ?? new("WEBUI_UNAVAILABLE");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException)
        {
            return new(draft is null ? "WEBUI_UNAVAILABLE" : "DRAFT_STATE_UNKNOWN");
        }
    }

    private const string Script = """
        ({expectedUri, scope, revision, draft, draftLimit, outputLimit}) => {
            if (window !== window.top || location.href !== expectedUri)
                return {Status: 'CONVERSATION_CHANGED'};

            const visible = element =>
                element.checkVisibility({visibilityProperty: true, opacityProperty: true});
            const composers = [...document.querySelectorAll('#prompt-textarea')].filter(visible);
            if (composers.length !== 1 || !composers[0].isContentEditable ||
                composers[0].closest('[inert], [aria-disabled="true"]'))
                return {Status: 'COMPOSER_UNAVAILABLE'};
            const composer = composers[0];
            const draftText = () => composer.textContent.length === 0 ? '' : composer.innerText;
            const focused = () => document.hasFocus() && composer.contains(document.activeElement);
            const empty = () => composer.textContent.length === 0 &&
                !composer.querySelector('img, video, audio, input, [contenteditable="false"]');

            const key = Symbol.for('suprachat.webui.draft-observation');
            let observation = composer[key];
            if (!observation) {
                observation = composer[key] = {};
                composer.addEventListener('input', () => { observation.revision = null; });
            }
            const refresh = () => {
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
            try {
                composer.focus({preventScroll: true});
                // Focusing can synchronously replace or populate the editor.
                if (location.href !== expectedUri || !composer.isConnected ||
                    !composer.contains(document.activeElement) || !empty())
                    return {Status: 'COMPOSER_CHANGED'};
                selection?.selectAllChildren(composer);
                selection?.collapseToEnd();
                document.execCommand('insertText', false, draft);
            } finally {
                if (previous?.isConnected && previous !== composer) previous.focus({preventScroll: true});
                if (composer.contains(document.activeElement) && previous !== composer) composer.blur();
                if (range?.startContainer.isConnected && range.endContainer.isConnected) {
                    selection.removeAllRanges();
                    selection.addRange(range);
                }
            }
            if (location.href !== expectedUri || !composer.isConnected) return {Status: 'DRAFT_STATE_UNKNOWN'};
            const observed = snapshot();
            return observed.Draft.Content.Text === draft && !observed.Draft.Content.Truncated
                ? {Status: 'STAGED', WebUi: observed} : {Status: 'DRAFT_STATE_UNKNOWN'};
        }
        """;
}
