using SupraChat.Core;

namespace SupraChat.WebViewProbe;

internal enum PairedAttemptResult
{
    FixtureSequenceObserved, AttemptMismatch, RecorderMismatch, Incomplete, ShapeMismatch, OrderMismatch
}

internal sealed record PairedAttemptReference(
    ConversationTurnBinding BrowserBinding, ConversationTurnBinding TerminalBinding,
    Guid RecorderRunId, Guid BrowserResponseEventId, string TerminalAlias);

// Probe-only assessment. The fixture controller owns the attempt bindings.
// Recorder order is a witness of sequence within one run.
internal static class PairedAttemptEvidence
{
    internal static PairedAttemptResult Assess(TracePage page, ConversationTurnBinding expected,
        PairedAttemptReference reference) => Assess(page, expected, reference, stopped: false);

    internal static PairedAttemptResult AssessStop(TracePage page, ConversationTurnBinding expected,
        PairedAttemptReference reference) => Assess(page, expected, reference, stopped: true);

    private static PairedAttemptResult Assess(TracePage page, ConversationTurnBinding expected,
        PairedAttemptReference reference, bool stopped)
    {
        if (reference.BrowserBinding != expected || reference.TerminalBinding != expected)
            return PairedAttemptResult.AttemptMismatch;
        if (page.SessionId != expected.SessionId || !TracePageStructure.IsConsistent(page) ||
            page.Events.Any(e => e.HostRunId != reference.RecorderRunId))
            return PairedAttemptResult.RecorderMismatch;
        if (page.CaptureGap || page.TotalEvictedEvents > 0)
            return PairedAttemptResult.Incomplete;

        var response = page.Events.SingleOrDefault(e => e.EventId == reference.BrowserResponseEventId);
        var terminalFrames = page.Events.Where(e => e.ProviderSurface == TraceSurface.SessionTerminal).ToArray();
        var terminal = terminalFrames.Where(e => e.StreamId == reference.TerminalAlias).ToArray();
        if (response is null || terminal.Length < (stopped ? 4 : 3))
            return PairedAttemptResult.Incomplete;
        if (response is not { ProviderSurface: TraceSurface.Synthetic, Adapter: TraceAdapter.WebView2,
                EventKind: TraceEventKind.Response, Outcome: TraceOutcome.Observed,
                ObservedOrigin: TraceOrigin.Loopback, Status: 200, StreamId.Length: 64 } ||
            response.StreamId == reference.TerminalAlias || reference.TerminalAlias.Length != 64 ||
            terminal.Any(e => e.Adapter != TraceAdapter.LocalProcess || e.Direction != TraceDirection.Local) ||
            stopped && terminal.Length != terminalFrames.Length ||
            !MatchesTerminalSequence(terminal, stopped))
            return PairedAttemptResult.ShapeMismatch;
        var browser = page.Events.Where(e => e.Adapter == TraceAdapter.WebView2 &&
            e.StreamId == response.StreamId && e.EventKind != TraceEventKind.Chunk).ToArray();
        if (browser.Length < 3)
            return PairedAttemptResult.Incomplete;
        if (!browser.Select(e => e.EventKind).SequenceEqual(new[]
            { TraceEventKind.Request, TraceEventKind.Response, TraceEventKind.Completed }))
            return PairedAttemptResult.ShapeMismatch;
        return browser[^1].GlobalSequence < terminal[0].GlobalSequence
            ? PairedAttemptResult.FixtureSequenceObserved
            : PairedAttemptResult.OrderMismatch;
    }

    private static bool MatchesTerminalSequence(TrafficTraceEvent[] terminal, bool stopped)
    {
        if (terminal[0] is not { EventKind: TraceEventKind.Request, Outcome: TraceOutcome.Requested } ||
            terminal[1] is not { EventKind: TraceEventKind.Response, Outcome: TraceOutcome.Observed } ||
            terminal[^1] is not { EventKind: TraceEventKind.Completed, Outcome: TraceOutcome.Observed })
            return false;
        if (!stopped) return terminal.Length == 3;
        // A grace timeout remains a historical observation. Only a later, same-stream
        // completion can settle the sequence, and the caller also witnesses process scope.
        return terminal[2] is { EventKind: TraceEventKind.Cancelled, Outcome: TraceOutcome.Requested } &&
            (terminal.Length == 4 || terminal.Length == 5 &&
                terminal[3] is { EventKind: TraceEventKind.Cancelled, Outcome: TraceOutcome.Unknown });
    }
}
