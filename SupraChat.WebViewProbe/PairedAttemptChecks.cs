using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SupraChat.Core;

namespace SupraChat.WebViewProbe;

internal static class PairedAttemptChecks
{
    internal static async Task<object> RunAsync(CoreWebView2 core, FixtureServer server, NativeObserver observer,
        TraceNormalizer trace, LocalTraceSession session, LocalTraceSession foreign)
    {
        var page = server.PairedPage();
        core.Navigate(page.AbsoluteUri);
        await WaitAsync(() => core.Source == page.AbsoluteUri && core.DocumentTitle == "paired-ready");
        var cursor = trace.Read(session, limit: 256).NextCursor;
        Require(server.AcceptedPairedAttempt is null && server.Count("a", "observed", "paired-action") == 0,
            "fixture-precondition");
        await ClickAsync(core, page);
        await WaitAsync(() => core.DocumentTitle == "paired-accepted" &&
            observer.Counts.GetValueOrDefault("loadingFinished:paired-action") == 1);
        var accepted = await ReadEligibleAttemptAsync(core, page, server) ??
            throw new ProbeApp.ProbeAssertionException("server-acceptance-missing");
        Require(server.Count("a", "observed", "paired-action") == 1 &&
            observer.Counts.GetValueOrDefault("requestWillBeSent:paired-action") == 1 &&
            observer.Counts.GetValueOrDefault("responseReceived:paired-action") == 1,
            "accepted-action-readback");

        var nativeAlias = observer.ReadPairedActionStreamAlias(trace, session);
        await WaitAsync(() => trace.Read(session, cursor, 256).Events.Any(e =>
            e.Adapter == TraceAdapter.WebView2 && e.StreamId == nativeAlias && e.EventKind == TraceEventKind.Completed));
        var before = trace.Read(session, cursor, 256);
        var actionEvents = before.Events.Where(e => e.StreamId == nativeAlias &&
            e.Adapter == TraceAdapter.WebView2 && e.EventKind != TraceEventKind.Chunk).ToArray();
        Require(!before.CaptureGap && before.TotalEvictedEvents == 0 &&
            actionEvents.Select(e => e.EventKind).SequenceEqual(
                new[] { TraceEventKind.Request, TraceEventKind.Response, TraceEventKind.Completed }) &&
            actionEvents[1] is { Status: 200, Outcome: TraceOutcome.Observed },
            "native-action-witness");

        var browserBinding = new ConversationTurnBinding(session.SessionId, Guid.NewGuid(), accepted);
        // The controller binds the local operation after it has witnessed the accepted action.
        var terminalBinding = new ConversationTurnBinding(session.SessionId, browserBinding.TurnId, accepted);
        using var terminal = new SessionTerminalHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var directory = Directory.CreateTempSubdirectory("suprachat-paired-");
        var marker = Path.Combine(directory.FullName, "witness.txt");
        var quotedPath = marker.Replace("'", "''", StringComparison.Ordinal);
        TracePage paired;
        try
        {
            Require(!File.Exists(marker), "effect-precondition");
            var exitCode = await terminal.ExecuteCommandAsync(
                $"Set-Content -LiteralPath '{quotedPath}' -Value '{terminalBinding.AttemptId:N}' -NoNewline",
                new OwnedTransportTrace(trace, session), deadline.Token).WaitAsync(TimeSpan.FromSeconds(8));
            Require(exitCode == 0 && File.ReadAllText(marker) == terminalBinding.AttemptId.ToString("N"),
                "local-effect-readback");
            paired = trace.Read(session, cursor, 256);
        }
        finally
        {
            if (!terminal.IsRunning)
            {
                File.Delete(marker);
                directory.Delete();
            }
        }

        var terminalEvents = paired.Events.Where(e => e.ProviderSurface == TraceSurface.SessionTerminal).ToArray();
        var terminalAlias = terminalEvents.Select(e => e.StreamId).Distinct().Single();
        Require(terminalAlias is { Length: 64 }, "terminal-identity");
        var reference = new PairedAttemptReference(browserBinding, terminalBinding, actionEvents[1].HostRunId,
            actionEvents[1].EventId, terminalAlias!);
        Require(PairedAttemptEvidence.Assess(paired, browserBinding, reference) ==
            PairedAttemptResult.FixtureSequenceObserved, "fixture-sequence");
        Require(PairedAttemptEvidence.Assess(paired, browserBinding, reference with
        {
            TerminalBinding = terminalBinding with { AttemptId = Guid.NewGuid() }
        }) == PairedAttemptResult.AttemptMismatch, "wrong-attempt-refused");
        Require(PairedAttemptEvidence.Assess(paired, browserBinding, reference with
        {
            BrowserResponseEventId = Guid.NewGuid()
        }) == PairedAttemptResult.Incomplete, "missing-witness-unresolved");
        Require(PairedAttemptEvidence.Assess(trace.Read(foreign, limit: 256), browserBinding, reference) ==
            PairedAttemptResult.RecorderMismatch, "foreign-session-refused");

        var replayCursor = paired.NextCursor;
        await ClickAsync(core, page);
        await WaitAsync(() => core.DocumentTitle == "paired-refused" &&
            observer.Counts.GetValueOrDefault("loadingFinished:paired-action") == 2);
        await WaitAsync(() => trace.Read(session, replayCursor, 256).Events.Any(e =>
            e.Adapter == TraceAdapter.WebView2 && e.Status == 409));
        var refused = trace.Read(session, replayCursor, 256);
        Require(await ReadEligibleAttemptAsync(core, page, server) is null &&
            server.Count("a", "observed", "paired-action") == 2 && server.AcceptedPairedAttempt == accepted &&
            refused.Events.Any(e => e.Adapter == TraceAdapter.WebView2 && e.Status == 409 &&
                e.StreamId != nativeAlias) &&
            refused.Events.All(e => e.ProviderSurface != TraceSurface.SessionTerminal), "replay-refused");
        var serialized = JsonSerializer.Serialize(paired, TraceNormalizer.JsonOptions);
        Require(!serialized.Contains(accepted.ToString("N"), StringComparison.Ordinal) &&
            !serialized.Contains("witness.txt", StringComparison.Ordinal), "fixture-content-excluded");
        return new
        {
            scripted_owned_ui_action = true,
            server_and_visible_receipt_match = true,
            exact_native_browser_witness = true,
            shared_fixture_attempt = true,
            monotonic_recorder_order = true,
            browser_completion_sequence = actionEvents[^1].GlobalSequence,
            terminal_launch_sequence = terminalEvents[0].GlobalSequence,
            terminal_completion_sequence = terminalEvents[^1].GlobalSequence,
            local_exit_and_drain = true,
            separate_file_effect_readback = true,
            replay_refused_without_new_terminal_run = true,
            wrong_attempt_refused = true,
            foreign_session_refused = true,
            missing_witness_unresolved = true,
            production_admitted = false
        };
    }

    internal static async Task ClickAsync(CoreWebView2 core, Uri exactPage)
    {
        Require(core.Source == exactPage.AbsoluteUri, "owned-action-page");
        var clicked = await core.ExecuteScriptAsync(
            $"(() => {{ if (location.href !== {JsonSerializer.Serialize(exactPage.AbsoluteUri)}) return false; " +
            "document.querySelector('#paired-action').click(); return true; })()")
            .WaitAsync(TimeSpan.FromSeconds(4));
        Require(clicked == "true", "owned-action-dispatch");
    }

    internal static async Task<Guid?> ReadEligibleAttemptAsync(CoreWebView2 core, Uri exactPage, FixtureServer server)
    {
        Require(core.Source == exactPage.AbsoluteUri, "owned-action-readback-page");
        if (core.DocumentTitle != "paired-accepted" || server.AcceptedPairedAttempt is not { } expected)
            return null;
        var visible = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(
            "document.querySelector('#paired-result').textContent").WaitAsync(TimeSpan.FromSeconds(4)));
        return visible == expected.ToString("N") ? expected : null;
    }

    internal static async Task WaitAsync(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!ready())
        {
            Require(DateTime.UtcNow < until, "paired-view-timeout");
            await Task.Delay(35);
        }
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new ProbeApp.ProbeAssertionException(check);
    }
}
