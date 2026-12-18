using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;
using SupraChat.Core;

namespace SupraChat.WebViewProbe;

// The parent process owns these inherited streams. The commands address only
// the nonce-bound fixture and the one local runner created for this invocation.
internal sealed class ProgrammaticPairedControl(CoreWebView2 core, FixtureServer server,
    NativeObserver observer, TraceNormalizer trace, LocalTraceSession session,
    SessionTerminalHost terminal, string marker, CancellationToken lifetime, PairedProtocolCapture? protocol)
{
    private const string Schema = "suprachat-paired-control-fixture/v1";
    private static readonly string[] Methods =
        ["webui/read", "webui/activate", "terminal/read", "terminal/run", "terminal/stop"];
    private readonly Uri _page = server.PairedPage();
    private ConversationTurnBinding? _binding;
    private TrafficTraceEvent? _browserResponse;
    private Task<int>? _terminalRun;
    private readonly HashSet<string> _recordedTerminalObservations = [];

    internal static async Task<int> RunAsync(NativeWebView view, Task created, string? protocolReceiptPath)
    {
        var phase = "adapter";
        try
        {
            await created.WaitAsync(TimeSpan.FromSeconds(15));
            if (view.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle ||
                handle.CoreWebView2 == IntPtr.Zero)
                return 1;
            phase = "attach";
            using var trace = new TraceNormalizer();
            var session = trace.CreateSession();
            trace.SetCapture(session, TraceCaptureMode.Metadata);
            var protocol = protocolReceiptPath is null ? null : new PairedProtocolCapture(session.SessionId);
            if (protocolReceiptPath is not null && File.Exists(protocolReceiptPath))
                throw new IOException("PROTOCOL_RECEIPT_ALREADY_EXISTS");
            await using var server = new FixtureServer(protocol);
            using var observer = new NativeObserver(handle.CoreWebView2, server.Origin, server.Nonce, "a");
            await observer.AttachAsync();
            await using var adapter = await WindowsWebViewTraceAdapter.AttachSyntheticAsync(
                handle.CoreWebView2, trace, session, server.Origin);
            var core = CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
            var page = server.PairedPage();
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != page.AbsoluteUri;
            phase = "navigate";
            core.Navigate(page.AbsoluteUri);
            await PairedAttemptChecks.WaitAsync(() =>
                core.Source == page.AbsoluteUri && core.DocumentTitle == "paired-ready");

            phase = "serve";
            // A disconnected parent or hung run must have a bounded lifetime.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            using var terminal = new SessionTerminalHost();
            var directory = Directory.CreateTempSubdirectory("suprachat-paired-control-");
            var marker = Path.Combine(directory.FullName, "witness.txt");
            var controller = new ProgrammaticPairedControl(core, server, observer, trace, session,
                terminal, marker, deadline.Token, protocol);
            try
            {
                await controller.ServeAsync();
            }
            finally
            {
                if (controller._terminalRun is { IsCompleted: false } running)
                {
                    terminal.Stop();
                    await running.WaitAsync(TimeSpan.FromSeconds(5));
                }
                if (terminal.IsRunning) throw new InvalidOperationException("TERMINAL_CLEANUP_UNVERIFIED");
                File.Delete(marker);
                directory.Delete();
            }
            if (protocol is not null) protocol.Write(protocolReceiptPath!);
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine($"CONTROL_FIXTURE_FAILED:{phase}");
            return 1;
        }
    }

    private async Task ServeAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false, true);
        Write(new { jsonrpc = "2.0", method = "control/ready", @params = new
        {
            schema = Schema, session = session.SessionId, scope = "SYNTHETIC_LOOPBACK_ONLY", methods = Methods
        } });
        for (var requests = 0; requests < 160; requests++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            // Synchronous inherited pipe reads belong off the Avalonia thread.
            var line = await Task.Run(ReadFrame).WaitAsync(timeout.Token);
            if (line is null) return;
            if (requests == 0 && line.StartsWith('\uFEFF')) line = line[1..];
            await HandleAsync(line);
        }
        throw new InvalidDataException("CONTROL_REQUEST_LIMIT");
    }

    private static string? ReadFrame()
    {
        var line = new StringBuilder();
        int character;
        while ((character = Console.In.Read()) != -1)
        {
            if (character == '\n') return line.ToString();
            if (line.Length == 2048) throw new InvalidDataException("CONTROL_FRAME_LIMIT");
            line.Append((char)character);
        }
        if (line.Length == 0) return null;
        throw new InvalidDataException("CONTROL_PARTIAL_FRAME");
    }

    private async Task HandleAsync(string line)
    {
        JsonDocument request;
        try { request = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 4 }); }
        catch (JsonException) { Error(null, -32700, "PARSE_ERROR"); return; }
        using (request)
        {
            var body = request.RootElement;
            if (body.ValueKind != JsonValueKind.Object || !ExactKeys(body, "jsonrpc", "id", "method", "params") ||
                ReadString(body, "jsonrpc") != "2.0" || body.GetProperty("id").ValueKind != JsonValueKind.Number ||
                !body.GetProperty("id").TryGetInt32(out var id) || ReadString(body, "method") is not { } method)
            {
                Error(null, -32600, "INVALID_REQUEST");
                return;
            }
            if (!Methods.Contains(method, StringComparer.Ordinal))
            {
                Error(id, -32601, "UNKNOWN_METHOD");
                return;
            }
            var parameters = body.GetProperty("params");
            var keys = method == "terminal/run" ? new[] { "session", "attempt", "mode" } :
                method == "terminal/stop" ? new[] { "session", "attempt" } : new[] { "session" };
            if (parameters.ValueKind != JsonValueKind.Object || !ExactKeys(parameters, keys))
            {
                Error(id, -32602, "INVALID_PARAMS");
                return;
            }
            if (ReadString(parameters, "session") != session.SessionId.ToString("D"))
            {
                Error(id, -32001, "SESSION_MISMATCH");
                return;
            }
            // Only exact, typed fixture frames can enter the plaintext receipt.
            if (protocol is not null &&
                (!parameters.TryGetProperty("attempt", out _) ||
                    Guid.TryParseExact(ReadString(parameters, "attempt"), "D", out _)) &&
                (!parameters.TryGetProperty("mode", out _) || ReadString(parameters, "mode") is "complete" or "hold"))
                protocol.Record("controller", "rpc.request", new { wire = line.TrimEnd('\r') });
            try
            {
                var result = method switch
                {
                    "webui/read" => await ReadWebUiAsync(),
                    "webui/activate" => await ActivateAsync(),
                    "terminal/read" => ReadTerminal(),
                    "terminal/run" => await StartTerminalAsync(parameters),
                    "terminal/stop" => StopTerminal(parameters),
                    _ => throw new InvalidOperationException()
                };
                Write(new { jsonrpc = "2.0", id, result });
            }
            catch (ControlRefused failure) { Error(id, -32002, failure.Message); }
        }
    }

    private async Task<object> ReadWebUiAsync()
    {
        if (core.Source != _page.AbsoluteUri) throw new ControlRefused("WEBUI_OUT_OF_SCOPE");
        var state = core.DocumentTitle switch
        {
            "paired-ready" => "READY",
            "paired-refused" => "REPLAY_REFUSED",
            "paired-accepted" when _binding is not null &&
                await PairedAttemptChecks.ReadEligibleAttemptAsync(core, _page, server) == _binding.AttemptId => "ACCEPTED",
            _ => "UNVERIFIED"
        };
        return new { state, attempt = state == "ACCEPTED" ? _binding?.AttemptId : null };
    }

    private async Task<object> ActivateAsync()
    {
        var count = observer.Counts.GetValueOrDefault("loadingFinished:paired-action");
        if (core.Source != _page.AbsoluteUri) throw new ControlRefused("WEBUI_OUT_OF_SCOPE");
        if (count >= 2) throw new ControlRefused("FIXTURE_ACTION_LIMIT");
        var cursor = trace.Read(session, limit: 256).NextCursor;
        await PairedAttemptChecks.ClickAsync(core, _page);
        await PairedAttemptChecks.WaitAsync(() => observer.Counts.GetValueOrDefault("loadingFinished:paired-action") == count + 1 &&
            core.DocumentTitle == (count == 0 ? "paired-accepted" : "paired-refused"));
        var alias = observer.ReadPairedActionStreamAlias(trace, session, count);
        await PairedAttemptChecks.WaitAsync(() => trace.Read(session, cursor, 256).Events.Any(
            e => e.StreamId == alias && e.EventKind == TraceEventKind.Completed));
        var receipt = trace.Read(session, cursor, 256);
        var observed = receipt.Events.Where(e => e.StreamId == alias && e.Adapter == TraceAdapter.WebView2 &&
            e.EventKind != TraceEventKind.Chunk).ToArray();
        if (receipt.CaptureGap || receipt.TotalEvictedEvents != 0 ||
            !observed.Select(e => e.EventKind).SequenceEqual(
                new[] { TraceEventKind.Request, TraceEventKind.Response, TraceEventKind.Completed }) ||
            observed[1] is not { Outcome: TraceOutcome.Observed, ObservedOrigin: TraceOrigin.Loopback } ||
            observed[1].Status != (count == 0 ? 200 : 409) ||
            server.Count("a", "observed", "paired-action") != count + 1)
            throw new ControlRefused("WEBUI_WITNESS_UNVERIFIED");
        if (count == 0)
        {
            var attempt = await PairedAttemptChecks.ReadEligibleAttemptAsync(core, _page, server) ??
                throw new ControlRefused("WEBUI_EFFECT_UNVERIFIED");
            _binding = new ConversationTurnBinding(session.SessionId, Guid.NewGuid(), attempt);
            _browserResponse = observed[1];
            protocol?.Record("webui", "native.accepted", new
            {
                attempt, turn = _binding.TurnId, native_run = observed[1].HostRunId,
                native_stream = alias, response_event = observed[1].EventId, completion_event = observed[^1].EventId,
                native_completion_sequence = observed[^1].GlobalSequence
            });
        }
        return await ReadWebUiAsync();
    }

    private async Task<object> StartTerminalAsync(JsonElement parameters)
    {
        RequireAttempt(parameters);
        if (_terminalRun is not null) throw new ControlRefused("TERMINAL_ATTEMPT_USED");
        var mode = ReadString(parameters, "mode");
        if (mode is not ("complete" or "hold")) throw new ControlRefused("TERMINAL_MODE_REFUSED");
        if (await PairedAttemptChecks.ReadEligibleAttemptAsync(core, _page, server) != _binding!.AttemptId)
            throw new ControlRefused("WEBUI_EFFECT_UNVERIFIED");
        var path = marker.Replace("'", "''", StringComparison.Ordinal);
        const string verifyClosedInput = "if ([Console]::OpenStandardInput().ReadByte() -ne -1) { exit 97 }; ";
        var command = verifyClosedInput +
            $"Set-Content -LiteralPath '{path}' -Value '{_binding.AttemptId:N}' -NoNewline -ErrorAction Stop";
        if (protocol is not null) command += $"; [Console]::WriteLine('{WitnessLine(_binding.AttemptId)}')";
        if (mode == "hold") command += "; Start-Sleep -Seconds 45";
        _terminalRun = terminal.ExecuteCommandAsync(command, new OwnedTransportTrace(trace, session), lifetime);
        return ReadTerminal();
    }

    private object StopTerminal(JsonElement parameters)
    {
        RequireAttempt(parameters);
        if (!terminal.Status.CanStop) throw new ControlRefused("TERMINAL_STOP_UNAVAILABLE");
        terminal.Stop();
        return new { state = "STOP_REQUESTED" };
    }

    private void RequireAttempt(JsonElement parameters)
    {
        if (_binding is null || ReadString(parameters, "attempt") != _binding.AttemptId.ToString("D"))
            throw new ControlRefused("ATTEMPT_MISMATCH");
    }

    private object ReadTerminal()
    {
        var status = terminal.Status;
        var observed = ReadFileEffect();
        var receipt = trace.Read(session, limit: 256);
        var events = receipt.Events.Where(e => e.ProviderSurface == TraceSurface.SessionTerminal).ToArray();
        var verified = _binding is not null && _browserResponse is not null && events.Length >= 3 &&
            PairedAttemptEvidence.Assess(receipt, _binding,
                new PairedAttemptReference(_binding, _binding, _browserResponse.HostRunId, _browserResponse.EventId,
                    events[0].StreamId!)) == PairedAttemptResult.FixtureSequenceObserved;
        var localExitAfterStop = status.Phase is (SessionTerminalHost.TerminalPhase.LocalExitAfterStop or
            SessionTerminalHost.TerminalPhase.ScopeStopped) &&
            status.Observation is { ProcessExitObserved: true, StdoutEofObserved: true, StderrEofObserved: true } &&
            !receipt.CaptureGap && receipt.TotalEvictedEvents == 0 && TracePageStructure.IsConsistent(receipt) &&
            _browserResponse is not null && events.Length == 4 &&
            events[0].StreamId is { Length: 64 } &&
            events.All(e => e.Adapter == TraceAdapter.LocalProcess && e.Direction == TraceDirection.Local &&
                e.StreamId == events[0].StreamId && e.HostRunId == _browserResponse.HostRunId) &&
            events[0] is { EventKind: TraceEventKind.Request, Outcome: TraceOutcome.Requested } &&
            receipt.Events.Any(e => e.StreamId == _browserResponse.StreamId &&
                e.EventKind == TraceEventKind.Completed && e.GlobalSequence < events[0].GlobalSequence) &&
            events[1] is { EventKind: TraceEventKind.Response, Outcome: TraceOutcome.Observed } &&
            events[2] is { EventKind: TraceEventKind.Cancelled, Outcome: TraceOutcome.Requested } &&
            events[3] is { EventKind: TraceEventKind.Completed, Outcome: TraceOutcome.Observed };
        RecordTerminalProtocol(events, status, observed, verified || localExitAfterStop);
        return new { state = status.Phase.ToString(), exit_code = status.ExitCode, effect_observed = observed,
            sequence_verified = verified, local_exit_after_stop_observed = localExitAfterStop,
            stop_verified = localExitAfterStop && status.Observation?.ScopeEmptyObserved == true, can_stop = status.CanStop };
    }

    private static string WitnessLine(Guid attempt) => $"PAIRED_WITNESS:{attempt:N}";

    private void RecordTerminalProtocol(TrafficTraceEvent[] events, SessionTerminalHost.TerminalStatus status,
        bool fileObserved, bool settled)
    {
        if (protocol is null || _binding is not { } binding) return;
        var attempt = binding.AttemptId;
        var launch = events.FirstOrDefault(e => e.EventKind == TraceEventKind.Response && e.Outcome == TraceOutcome.Observed);
        if (launch is not null && _recordedTerminalObservations.Add("native.launched"))
            protocol.Record("terminal", "native.launched", new
            {
                attempt, turn = binding.TurnId, native_run = launch.HostRunId, native_stream = launch.StreamId,
                event_id = launch.EventId, native_sequence = launch.GlobalSequence
            });
        var stdout = terminal.LastOutput.TrimEnd('\r', '\n');
        if (string.Equals(stdout, WitnessLine(attempt), StringComparison.Ordinal) &&
            _recordedTerminalObservations.Add("stdout.line"))
            protocol.Record("terminal", "stdout.line", new { attempt, body = stdout });
        if (fileObserved && _recordedTerminalObservations.Add("file.readback"))
            protocol.Record("terminal", "file.readback", new { attempt, body = attempt.ToString("N") });
        if (settled && _recordedTerminalObservations.Add("native.settled"))
            protocol.Record("terminal", "native.settled", new
            {
                attempt, phase = status.Phase.ToString(), exit_code = status.ExitCode,
                native_run = events[^1].HostRunId, native_stream = events[^1].StreamId,
                event_id = events[^1].EventId, native_sequence = events[^1].GlobalSequence
            });
    }

    private bool ReadFileEffect()
    {
        if (_binding is null || !File.Exists(marker)) return false;
        try { return File.ReadAllText(marker) == _binding.AttemptId.ToString("N"); }
        catch (IOException) { return false; }
    }

    private static string? ReadString(JsonElement element, string key) =>
        element.GetProperty(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool ExactKeys(JsonElement element, params string[] keys) =>
        element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(keys.Order(StringComparer.Ordinal));

    private void Error(int? id, int code, string message) =>
        Write(new { jsonrpc = "2.0", id, error = new { code, message } });

    private void Write(object value)
    {
        var wire = JsonSerializer.Serialize(value);
        protocol?.Record("controller", "rpc.reply", new { wire });
        Console.WriteLine(wire);
        Console.Out.Flush();
    }

    private sealed class ControlRefused(string reason) : Exception(reason);
}
