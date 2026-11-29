using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace SupraChat.Core;

public sealed record CodexProtocolEvent(
    string Kind,
    string? Id,
    string? Method,
    JsonElement Payload);

public sealed record CodexInterviewResult(
    bool Completed,
    string Status,
    string Text,
    string ThreadId,
    string TurnId,
    string Model,
    string ModelProvider);

public sealed class CodexRpcException : Exception
{
    public CodexRpcException(string method, int? code, string message)
        : base(code is null ? $"{method}: {message}" : $"{method} ({code}): {message}")
    {
        Method = method;
        Code = code;
    }

    public string Method { get; }
    public int? Code { get; }
}

public sealed class CodexProtocolException(string code) : IOException(code)
{
    public string Code { get; } = code;
}

public sealed record CodexProtocolHealth(bool Connected, string? FailureCode, long LegacyEventsDropped,
    int PendingRequests, int PendingServerRequests, int EventCapacity, int MaximumFrameCharacters);

public sealed class CodexAppServerClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();
    internal const int EventCapacity = 256;
    internal const int MaximumFrameCharacters = 1024 * 1024;
    // The legacy observation queue is deliberately lossy. Subscriptions used for
    // lifecycle/approvals fail closed on overflow instead of losing an action.
    private readonly Channel<CodexProtocolEvent> _events;
    private readonly ConcurrentDictionary<Guid, Channel<CodexProtocolEvent>> _subscribers = new();
    private readonly ConcurrentDictionary<string, JsonElement> _serverRequests = new();
    private long _legacyEventsDropped;
    private int _terminated;
    private int _disposed;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private string? _failureCode;
    private readonly StringBuilder _stderr = new();
    private readonly Task _readerTask;
    private readonly Task _stderrTask;
    private bool _initialized;
    private readonly OwnedTransportTrace? _trace;
    private readonly string _traceId = Guid.NewGuid().ToString("N");
    private readonly LocalOwnedStreamControls? _controls;
    private readonly ConcurrentDictionary<(string Thread, string Turn), ControlledTurn> _controlledTurns = new();
    private sealed record ControlledTurn(LocalOwnedStreamControls.OwnedStreamLease Lease, CancellationTokenRegistration Registration);

    private sealed record PendingRequest(string Method, TaskCompletionSource<JsonElement> Completion, string? ThreadId = null);

    public sealed class CodexEventSubscription : IAsyncDisposable
    {
        private readonly CodexAppServerClient _owner;
        private readonly Guid _id;
        private int _disposed;

        internal CodexEventSubscription(
            CodexAppServerClient owner,
            Guid id,
            ChannelReader<CodexProtocolEvent> reader)
        {
            _owner = owner;
            _id = id;
            Reader = reader;
        }

        public ChannelReader<CodexProtocolEvent> Reader { get; }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.RemoveSubscriber(_id);
            return ValueTask.CompletedTask;
        }
    }

    internal CodexAppServerClient(Process process, OwnedTransportTrace? trace = null, LocalOwnedStreamControls? controls = null)
    {
        _trace = trace;
        _controls = controls;
        _process = process;
        _events = Channel.CreateBounded<CodexProtocolEvent>(new BoundedChannelOptions(EventCapacity)
        { SingleReader = false, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest },
            _ => Interlocked.Increment(ref _legacyEventsDropped));
        _stdin = process.StandardInput;
        _stdout = process.StandardOutput;
        _readerTask = Task.Run(ReadLoopAsync);
        _stderrTask = Task.Run(DrainStderrAsync);
    }

    public int ProcessId => _process.Id;
    public string? ServerUserAgent { get; private set; }
    public bool IsRunning => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _terminated) == 0 && !_process.HasExited;
    public ChannelReader<CodexProtocolEvent> Events => _events.Reader;
    public CodexProtocolHealth ProtocolHealth => new(IsRunning, _failureCode,
        Interlocked.Read(ref _legacyEventsDropped), _pending.Count, _serverRequests.Count,
        EventCapacity, MaximumFrameCharacters);

    public CodexEventSubscription SubscribeEvents()
    {
        var id = Guid.NewGuid();
        ThrowIfExited();
        if (_subscribers.Count >= 16) throw new CodexProtocolException("CODEX_SUBSCRIBER_LIMIT");
        var channel = Channel.CreateBounded<CodexProtocolEvent>(
            new BoundedChannelOptions(EventCapacity)
            { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        if (!_subscribers.TryAdd(id, channel))
            throw new InvalidOperationException("Could not create Codex event subscription.");
        if (Volatile.Read(ref _terminated) != 0)
            channel.Writer.TryComplete(new CodexProtocolException(_failureCode ?? "CODEX_TRANSPORT_CLOSED"));
        return new CodexEventSubscription(this, id, channel.Reader);
    }

    private void RemoveSubscriber(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel))
            channel.Writer.TryComplete();
    }

    public static JsonElement BuildInitializeParams(bool experimentalApi = true) =>
        JsonSerializer.SerializeToElement(new
        {
            clientInfo = new
            {
                name = "suprachat",
                title = "SupraChat",
                version = "0.1.0"
            },
            capabilities = new
            {
                experimentalApi
            }
        });

    public static JsonElement BuildThreadStartParams(string model, string workspace) =>
        JsonSerializer.SerializeToElement(new
        {
            model,
            modelProvider = "openai_chatgpt_plan",
            cwd = workspace,
            approvalPolicy = "never",
            sandbox = "read-only",
            ephemeral = true,
            developerInstructions =
                "This is an actor-qualification interview. Do not invoke tools, commands, files, network resources, MCP servers, apps, plugins, or external agents. Answer only from the supplied user input."
        });

    public static JsonElement BuildTurnStartParams(string threadId, string text) =>
        JsonSerializer.SerializeToElement(new
        {
            threadId,
            input = new[]
            {
                new
                {
                    type = "text",
                    text,
                    textElements = Array.Empty<object>()
                }
            }
        });

    public static Task<CodexAppServerClient> StartAsync(
        string accessToken,
        CancellationToken cancellationToken = default,
        OwnedTransportTrace? trace = null,
        LocalOwnedStreamControls? controls = null) =>
        StartAsync(accessToken, useNativeSubscription: false, cancellationToken, trace, controls);

    public static async Task<CodexAppServerClient> StartNativeAsync(string workspace,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = new CodexAppServerClient(CodexAppServer.StartNative(workspace));
        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public static async Task<CodexAppServerClient> StartAsync(
        string accessToken,
        bool useNativeSubscription,
        CancellationToken cancellationToken = default,
        OwnedTransportTrace? trace = null,
        LocalOwnedStreamControls? controls = null)
    {
        var process = CodexAppServer.Start(accessToken, useNativeSubscription);
        var client = new CodexAppServerClient(process, trace, controls);
        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        var initialized = await RequestAsync("initialize", BuildInitializeParams(experimentalApi: true), cancellationToken)
            .ConfigureAwait(false);
        ServerUserAgent = TryString(initialized, "userAgent");
        await NotifyAsync("initialized", null, cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    public async Task<JsonElement> RequestAsync(
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfExited();

        if (_pending.Count >= 64) throw new CodexProtocolException("CODEX_PENDING_REQUEST_LIMIT");

        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, new PendingRequest(method, completion,
            method == "turn/start" && parameters is { } p ? TryString(p, "threadId") : null)))
            throw new InvalidOperationException("Could not allocate Codex request id.");

        try
        {
            var message = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["method"] = method
            };
            if (parameters is not null)
                message["params"] = parameters.Value;

            await WriteAsync(message, cancellationToken).ConfigureAwait(false);

            using var registration = cancellationToken.Register(
                () => completion.TrySetCanceled(cancellationToken));
            var result = await completion.Task.ConfigureAwait(false);
            return result;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task NotifyAsync(
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfExited();

        var message = new Dictionary<string, object?>
        {
            ["method"] = method
        };
        if (parameters is not null)
            message["params"] = parameters.Value;

        await WriteAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public async Task RespondAsync(
        string requestId,
        JsonElement result,
        CancellationToken cancellationToken = default)
    {
        var wireId = TakeServerRequestId(requestId);
        await WriteAsync(
            new Dictionary<string, object?>
            {
                ["id"] = wireId,
                ["result"] = result
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RespondErrorAsync(
        string requestId,
        int code,
        string message,
        CancellationToken cancellationToken = default)
    {
        var wireId = TakeServerRequestId(requestId);
        await WriteAsync(
            new Dictionary<string, object?>
            {
                ["id"] = wireId,
                ["error"] = new { code, message }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private JsonElement TakeServerRequestId(string requestId) =>
        _serverRequests.TryRemove(requestId, out var id) ? id
        : throw new InvalidOperationException("CODEX_SERVER_REQUEST_STALE");

    public async Task<CodexInterviewResult> RunTextInterviewAsync(
        string model,
        string prompt,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        if (!_initialized)
            await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var subscription = SubscribeEvents();

        var workspace = Path.Combine(
            AppState.DirectoryPath,
            "codex-interviews",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);

        var threadResponse = await RequestAsync(
            "thread/start",
            BuildThreadStartParams(model, workspace),
            cancellationToken).ConfigureAwait(false);

        var thread = RequireProperty(threadResponse, "thread");
        var threadId = RequireString(thread, "id");
        var actualModel = TryString(threadResponse, "model") ?? model;
        var modelProvider = TryString(threadResponse, "modelProvider") ?? "openai_chatgpt_plan";

        var turnResponse = await RequestAsync(
            "turn/start",
            BuildTurnStartParams(threadId, prompt),
            cancellationToken).ConfigureAwait(false);

        var turn = RequireProperty(turnResponse, "turn");
        var turnId = RequireString(turn, "id");

        var output = new StringBuilder();
        var completedItems = new StringBuilder();
        string status = "unknown";

        while (true)
        {
            var evt = await subscription.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (evt.Kind != "notification" || evt.Method is null)
                continue;

            var p = evt.Payload;
            var eventThreadId = TryString(p, "threadId");
            var eventTurnId = TryString(p, "turnId");

            if (evt.Method == "item/agentMessage/delta" &&
                eventThreadId == threadId &&
                eventTurnId == turnId)
            {
                var delta = TryString(p, "delta");
                if (!string.IsNullOrEmpty(delta))
                {
                    output.Append(delta);
                    onDelta?.Invoke(delta);
                }
                continue;
            }

            if (evt.Method == "item/completed" &&
                eventThreadId == threadId &&
                eventTurnId == turnId &&
                p.TryGetProperty("item", out var item) &&
                TryString(item, "type") == "agentMessage")
            {
                var completedText = TryString(item, "text");
                if (!string.IsNullOrEmpty(completedText))
                    completedItems.Append(completedText);
                continue;
            }

            if (evt.Method == "turn/completed" &&
                eventThreadId == threadId &&
                p.TryGetProperty("turn", out var completedTurn) &&
                TryString(completedTurn, "id") == turnId)
            {
                status = TryString(completedTurn, "status") ?? "unknown";
                break;
            }
        }

        var finalText = output.Length > 0 ? output.ToString() : completedItems.ToString();
        return new(
            Completed: string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase),
            Status: status,
            Text: finalText,
            ThreadId: threadId,
            TurnId: turnId,
            Model: actualModel,
            ModelProvider: modelProvider);
    }

    private async Task ReadLoopAsync()
    {
        Exception? terminal = null;
        var lines = new BoundedLineReader(_stdout, MaximumFrameCharacters);
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var line = await lines.ReadAsync(_lifetime.Token).ConfigureAwait(false);
                if (line is not null)
                    _trace?.RecordJson(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Ingress, _traceId, line);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement.Clone();
                if (root.ValueKind != JsonValueKind.Object)
                    throw new CodexProtocolException("CODEX_INVALID_FRAME");

                var id = TryId(root);
                var method = TryString(root, "method");
                if (method == "turn/completed" && root.TryGetProperty("params", out var completedParams) &&
                    TryString(completedParams, "threadId") is { } completedThread && completedParams.TryGetProperty("turn", out var completedTurn) &&
                    TryString(completedTurn, "id") is { } completedTurnId)
                    await CloseOwnedTurnAsync(completedThread, completedTurnId).ConfigureAwait(false);

                if (id is not null && method is not null)
                {
                    if (_serverRequests.Count >= 64 || !_serverRequests.TryAdd(id, root.GetProperty("id").Clone()))
                        throw new CodexProtocolException("CODEX_SERVER_REQUEST_COLLISION_OR_LIMIT");
                    var payload = root.TryGetProperty("params", out var serverParams)
                        ? serverParams.Clone()
                        : JsonSerializer.SerializeToElement(new { });
                    await PublishAsync(
                        new CodexProtocolEvent("server-request", id, method, payload),
                        _lifetime.Token).ConfigureAwait(false);
                    continue;
                }

                if (method is not null)
                {
                    var payload = root.TryGetProperty("params", out var notificationParams)
                        ? notificationParams.Clone()
                        : JsonSerializer.SerializeToElement(new { });
                    if (method == "serverRequest/resolved" && TryId(payload, "requestId") is { } resolved)
                        _serverRequests.TryRemove(resolved, out _);
                    await PublishAsync(
                        new CodexProtocolEvent("notification", null, method, payload),
                        _lifetime.Token).ConfigureAwait(false);
                    continue;
                }

                if (id is not null && _pending.TryGetValue(id, out var pending))
                {
                    if (root.TryGetProperty("error", out var error))
                    {
                        var code = error.TryGetProperty("code", out var codeValue) && codeValue.TryGetInt32(out var parsed)
                            ? parsed
                            : (int?)null;
                        var message = TryString(error, "message") ?? "Codex app-server request failed.";
                        pending.Completion.TrySetException(new CodexRpcException(pending.Method, code, message));
                    }
                    else
                    {
                        var result = root.TryGetProperty("result", out var resultValue)
                            ? resultValue.Clone()
                            : JsonSerializer.SerializeToElement(new { });
                        // Track before publishing the response: a completion notification can be
                        // the very next stdout frame, ahead of the caller's async continuation.
                        if (pending.Method == "turn/start" && pending.ThreadId is { } threadId && result.ValueKind == JsonValueKind.Object &&
                            result.TryGetProperty("turn", out var turn) && TryString(turn, "id") is { } turnId)
                            TrackOwnedTurn(threadId, turnId);
                        pending.Completion.TrySetResult(result);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            terminal = ex;
        }
        finally
        {
            Interlocked.Exchange(ref _terminated, 1);
            // stdout termination invalidates known-turn control targets even if the caller
            // has not disposed the transport yet. Never present abandoned turns as active.
            foreach (var key in _controlledTurns.Keys)
                await CloseOwnedTurnAsync(key.Thread, key.Turn).ConfigureAwait(false);
            _trace?.Record(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Local,
                _lifetime.IsCancellationRequested ? TraceEventKind.Cancelled :
                    terminal is null ? TraceEventKind.CaptureGap : TraceEventKind.Error, _traceId);
            _failureCode = _lifetime.IsCancellationRequested ? null : terminal switch
            {
                CodexProtocolException protocol => protocol.Code,
                JsonException => "CODEX_INVALID_JSON",
                null => "CODEX_TRANSPORT_CLOSED",
                _ => "CODEX_TRANSPORT_FAILURE"
            };
            var exception = new CodexProtocolException(_failureCode ?? "CODEX_TRANSPORT_DISPOSED");
            foreach (var item in _pending.Values)
                item.Completion.TrySetException(exception);
            _serverRequests.Clear();
            _events.Writer.TryComplete(exception);
            foreach (var subscriber in _subscribers.Values)
                subscriber.Writer.TryComplete(exception);
            // Once framing or delivery is lost, continuing execution would leave
            // approvals/completion unknowable. Terminate this owned transport.
            TryKillProcess();
        }
    }

    private void TrackOwnedTurn(string threadId, string turnId)
    {
        if (_controls is null) return;
        try
        {
            var lease = _controls.Register(TraceSurface.CodexJsonRpc);
            var registration = lease.Token.Register(() => { _ = InterruptOwnedTurnAsync(threadId, turnId); });
            if (!_controlledTurns.TryAdd((threadId, turnId), new ControlledTurn(lease, registration)))
            {
                registration.Dispose();
                _ = lease.DisposeAsync();
            }
            else _trace?.Record(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Local, TraceEventKind.Request,
                lease.StreamId.ToString("N"));
        }
        catch
        {
            _trace?.Record(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Local, TraceEventKind.CaptureGap, _traceId);
        }
    }

    private async Task InterruptOwnedTurnAsync(string threadId, string turnId)
    {
        try
        {
            if (_lifetime.IsCancellationRequested) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await RequestAsync("turn/interrupt", JsonSerializer.SerializeToElement(new { threadId, turnId }), deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            _trace?.Record(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Local, TraceEventKind.Error, _traceId);
        }
    }

    private async Task CloseOwnedTurnAsync(string threadId, string turnId)
    {
        if (_controlledTurns.TryRemove((threadId, turnId), out var controlled))
        {
            controlled.Registration.Dispose();
            await controlled.Lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task PublishAsync(CodexProtocolEvent evt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _events.Writer.TryWrite(evt);
        foreach (var (id, subscriber) in _subscribers)
            if (!subscriber.Writer.TryWrite(evt) && _subscribers.ContainsKey(id))
                throw new CodexProtocolException("CODEX_SUBSCRIBER_OVERFLOW");
        return Task.CompletedTask;
    }

    private async Task DrainStderrAsync()
    {
        var lines = new BoundedLineReader(_process.StandardError, 16384);
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var line = await lines.ReadAsync(_lifetime.Token).ConfigureAwait(false);
                if (line is null)
                    break;

                lock (_stderr)
                {
                    _stderr.AppendLine(line);
                    if (_stderr.Length > 16000)
                        _stderr.Remove(0, _stderr.Length - 12000);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception) { TryKillProcess(); }
    }

    private async Task WriteAsync(object payload, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload);
        if (json.Length > MaximumFrameCharacters) throw new CodexProtocolException("CODEX_FRAME_TOO_LARGE");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfExited();
            await _stdin.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
            _trace?.RecordJson(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Egress, _traceId, json);
        }
        catch
        {
            _trace?.Record(TraceSurface.CodexJsonRpc, TraceAdapter.Stdio, TraceDirection.Local,
                cancellationToken.IsCancellationRequested ? TraceEventKind.Cancelled : TraceEventKind.Error, _traceId);
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void ThrowIfExited()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _terminated) != 0)
            throw new CodexProtocolException(_failureCode ?? "CODEX_TRANSPORT_CLOSED");
        if (_process.HasExited)
            throw new InvalidOperationException(
                $"Codex app-server exited with code {_process.ExitCode}. stderr={StderrTail()}");
    }

    private string StderrTail()
    {
        lock (_stderr)
        {
            var value = _stderr.ToString();
            return value.Length <= 2000 ? value : value[^2000..];
        }
    }

    private static JsonElement RequireProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value
            : throw new InvalidOperationException($"Codex response omitted {name}.");

    private static string RequireString(JsonElement element, string name) =>
        TryString(element, name)
        ?? throw new InvalidOperationException($"Codex response omitted {name}.");

    private static string? TryString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? TryId(JsonElement element, string property = "id")
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var id))
            return null;

        return id.ValueKind switch
        {
            JsonValueKind.String => id.GetString(),
            JsonValueKind.Number => id.GetRawText(),
            _ => null
        };
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _lifetime.Cancel();
        foreach (var key in _controlledTurns.Keys) await CloseOwnedTurnAsync(key.Thread, key.Turn).ConfigureAwait(false);
        try
        {
            _stdin.Close();
        }
        catch
        {
        }

        TryKillProcess();

        try
        {
            await Task.WhenAll(_readerTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
        }
        catch
        {
        }

        foreach (var id in _subscribers.Keys)
            RemoveSubscriber(id);

        _process.Dispose();
        // Requests may be unwinding cancellation concurrently. These managed
        // synchronization objects are left for GC rather than disposed underneath
        // a writer's finally block or cancellation registration.
    }

    private void TryKillProcess()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private sealed class BoundedLineReader(TextReader reader, int maximum)
    {
        private readonly char[] _buffer = new char[4096];
        private int _position;
        private int _count;

        internal async Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_position == _count)
                {
                    _count = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    _position = 0;
                    if (_count == 0) return line.Length == 0 ? null : line.ToString().TrimEnd('\r');
                }
                var end = Array.IndexOf(_buffer, '\n', _position, _count - _position);
                var length = (end < 0 ? _count : end) - _position;
                if (line.Length + length > maximum) throw new CodexProtocolException("CODEX_FRAME_TOO_LARGE");
                line.Append(_buffer, _position, length);
                _position += length;
                if (end < 0) continue;
                _position++;
                return line.ToString().TrimEnd('\r');
            }
        }
    }
}
