using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SupraChat.Core;

internal static class WorkspaceAgentChecks
{
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private static Process StartFixture()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "../../.."));
        var start = new ProcessStartInfo(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--synthetic-workspace-agent-fixture");
        return Process.Start(start)!;
    }

    private static WorkspaceAgentSession CreateSession(string cwd, Action<CodexAppServerClient>? capture = null,
        Func<CancellationToken, Task>? waitForNextModelPoll = null) =>
        new(new("synthetic-workspace", "synthetic-local-session", cwd), async token =>
        {
            var client = new CodexAppServerClient(StartFixture());
            capture?.Invoke(client);
            try { await client.InitializeAsync(token); return client; }
            catch { await client.DisposeAsync(); throw; }
        }, waitForNextModelPoll);

    private static async Task Until(Func<bool> predicate, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { while (!predicate()) await Task.Delay(10, deadline.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException(message); }
    }

    private static async Task Refused(Func<Task> action, string message)
    {
        var refused = false;
        try { await action(); } catch (Exception error) when (error is InvalidOperationException or ArgumentException or OperationCanceledException) { refused = true; }
        Check(refused, message);
    }

    public static async Task RunAsync()
    {
        var cwd = Path.GetFullPath(Path.GetTempPath());
        var native = CodexAppServer.BuildNativeStartInfo(cwd, "synthetic-codex");
        Check(native.WorkingDirectory == cwd && native.ArgumentList.SequenceEqual(new[] { "app-server", "--listen", "stdio://" }),
            "Native Agent launch used a custom provider, host token injection, shell wrapper, or wrong directory.");
        var launched = false;
        CodexAppServerClient? transport = null;
        await using var session = new WorkspaceAgentSession(new("synthetic-workspace", "synthetic-local-session", cwd), async token =>
        {
            launched = true;
            transport = new CodexAppServerClient(StartFixture());
            await transport.InitializeAsync(token);
            return transport;
        });
        Check(!launched && session.Snapshot.Phase == "disconnected", "Constructing the Agent launched an app-server.");
        await session.ConnectAsync(session.BindingEpoch);
        Check(launched && session.Snapshot.Phase == "ready" && session.Snapshot.ThreadId == "fixture-thread" &&
            session.Snapshot.Model == "fixture-model" && session.Snapshot.ObservedModelIds.SequenceEqual(new[] { "fixture-model" }) &&
            session.Snapshot.ServerUserAgent == "codex/0.159.3 synthetic", "Native initialize/account/model/thread flow not observed.");
        var observedAt = session.Snapshot.ModelInventoryObservedAt;
        Check(session.Snapshot.ModelInventoryCurrent && observedAt is not null, "Model inventory omitted actual observation time/completeness.");
        await transport!.RequestAsync("fixture/models-drift");
        await session.RefreshModelInventoryAsync(session.BindingEpoch);
        Check(session.Snapshot.ObservedModelIds.SequenceEqual(new[] { "fixture-model", "fixture-model-new" }) &&
            session.Snapshot.ModelInventoryObservedAt >= observedAt, "Explicit metadata refresh did not observe changed native model availability.");
        var stableInventory = session.Snapshot;
        await Refused(() => session.RefreshModelInventoryAsync(Guid.NewGuid()), "Foreign binding refreshed model metadata.");
        Check(session.Snapshot.ModelInventoryCurrent && session.Snapshot.ModelInventoryObservedAt == stableInventory.ModelInventoryObservedAt,
            "Stale model observation mutated the active workspace.");
        await Refused(() => session.SendAsync(Guid.NewGuid(), "stale binding"), "Foreign workspace binding admitted a turn.");
        Check(session.Snapshot.Phase == "ready", "Stale binding refusal damaged the current session.");

        await session.SendAsync(session.BindingEpoch, "approval");
        await Until(() => session.Snapshot.PendingRequests.Count == 1, "Command approval not projected.");
        var approval = session.Snapshot.PendingRequests.Single();
        Check(session.Snapshot.Phase == "waiting" && approval.CanAccept && approval.Kind == "command" &&
            approval.Detail.Contains("echo synthetic"), "Typed command approval lost context or action preview.");
        await Refused(() => session.RespondAsync(Guid.NewGuid(), approval.Token, "accept"), "Foreign binding accepted an approval.");
        await Refused(() => session.RespondAsync(session.BindingEpoch, approval.Token, "acceptForSession"), "Persistent authority expansion admitted.");
        await session.RespondAsync(session.BindingEpoch, approval.Token, "accept");
        await Until(() => session.Snapshot.Phase == "completed", "Numeric-id approval response did not complete the fixture turn.");
        Check(session.Snapshot.Messages.Any(x => x.Text == "approval accepted"), "Approval response id type or decision payload changed on wire.");
        await Refused(() => session.RespondAsync(session.BindingEpoch, approval.Token, "accept"), "Consumed approval token replayed.");

        await session.SendAsync(session.BindingEpoch, "questions");
        await Until(() => session.Snapshot.PendingRequests.Count == 1, "Input request not projected.");
        var question = session.Snapshot.PendingRequests.Single();
        Check(question.Kind == "userInput" && question.Questions.Single().Options.Count == 2, "Input request options not typed.");
        await Refused(() => session.RespondAsync(session.BindingEpoch, question.Token, "answer", new Dictionary<string, string> { ["scope"] = "invented" }),
            "Unknown answer accepted for a fixed-choice question.");
        await session.RespondAsync(session.BindingEpoch, question.Token, "answer", new Dictionary<string, string> { ["scope"] = "Tests" });
        await Until(() => session.Snapshot.Phase == "completed", "Question response failed round trip.");
        Check(session.Snapshot.Messages.Any(x => x.Text == "answer:Tests"), "Question response mapping incorrect.");

        await session.SendAsync(session.BindingEpoch, "file");
        await Until(() => session.Snapshot.PendingRequests.Count == 1, "File approval not projected.");
        var file = session.Snapshot.PendingRequests.Single();
        Check(file.Kind == "fileChange" && file.CanAccept && file.Detail.Contains("synthetic.txt"), "File approval missing complete typed preview.");
        await session.RespondAsync(session.BindingEpoch, file.Token, "decline");
        await Until(() => session.Snapshot.Phase == "completed", "File rejection failed round trip.");
        Check(session.Snapshot.Messages.Any(x => x.Text == "file declined"), "File rejection decision not transmitted.");

        await session.SendAsync(session.BindingEpoch, "reject-unknown");
        await Until(() => session.Snapshot.Phase == "completed", "Unsupported native request was left hanging.");
        Check(session.Snapshot.Messages.Any(x => x.Text == "unsupported refused") && session.Snapshot.ProtocolFaults.Contains("AGENT_REQUEST_UNSUPPORTED"),
            "Unknown request was not denied and exposed as drift evidence.");

        await session.SendAsync(session.BindingEpoch, "stale-request");
        await Until(() => session.Snapshot.PendingRequests.Count == 1, "Stale fixture approval missing.");
        var stale = session.Snapshot.PendingRequests.Single();
        await transport!.RequestAsync("fixture/resolve");
        await Until(() => session.Snapshot.Phase == "completed", "Native cleanup did not complete.");
        await Refused(() => session.RespondAsync(session.BindingEpoch, stale.Token, "accept"), "Resolved native request accepted a delayed click.");

        await session.SendAsync(session.BindingEpoch, "hold");
        Check(session.Snapshot.HasActiveTurn && session.Snapshot.Phase == "running", "turn/start acknowledgment was mistaken for completion.");
        var heldTurn = session.Snapshot.TurnId;
        await session.SendAsync(session.BindingEpoch, "steer toward tests", steer: true);
        Check(session.Snapshot.TurnId == heldTurn && session.Snapshot.HasActiveTurn, "Steering started another turn or invented completion.");
        await Until(() => session.Snapshot.Messages.Any(x => x.Text == "steered"), "Expected-turn steering did not reach the native server.");
        await session.InterruptAsync(session.BindingEpoch);
        await Until(() => session.Snapshot.Phase == "interrupted", "Supported turn/interrupt failed.");
        Check(!session.Snapshot.HasActiveTurn, "Interrupted turn retained active controls.");

        await session.SendAsync(session.BindingEpoch, "early");
        await Until(() => session.Snapshot.Phase == "completed", "Completion before start response was lost.");
        Check(session.Snapshot.Messages.Any(x => x.Text == "early completed"), "Early streamed message was lost.");
        await session.SendAsync(session.BindingEpoch, "bounded");
        // Preserve the existing completion deadline and all memory/overflow assertions.
        // A transport or monitor fault is evidence, not a reason to wait for a generic timeout.
        var boundedStart = Stopwatch.StartNew();
        try
        {
            await Until(() => session.Snapshot.Phase is "completed" or "faulted", "Bounded output fixture did not complete.");
            Check(session.Snapshot.Phase == "completed", "Bounded output fixture faulted before completion.");
        }
        catch (InvalidOperationException)
        {
            var s = session.Snapshot;
            var health = s.ProtocolHealth;
            var phase = s.Phase switch
            {
                "running" => "RUNNING", "faulted" => "FAULTED", "completed" => "COMPLETED",
                "waiting" => "WAITING", "ready" => "READY", _ => "OTHER"
            };
            // Fixed vocabulary only: never emit transcript, server strings, paths or request data.
            var failure = health?.FailureCode switch
            {
                "CODEX_SUBSCRIBER_OVERFLOW" => "SUBSCRIBER_OVERFLOW",
                "CODEX_TRANSPORT_CLOSED" => "TRANSPORT_CLOSED",
                "CODEX_INVALID_JSON" => "INVALID_JSON",
                "CODEX_FRAME_TOO_LARGE" => "FRAME_TOO_LARGE",
                null => "NONE", _ => "OTHER"
            };
            Console.WriteLine($"Bounded agent fixture failure: phase={phase}; transport={failure}; connected={s.Connected}; active={s.HasActiveTurn}; observed={s.ObservedEventCount}; trimmed={s.TrimmedMessageCharacters}; legacyDropped={health?.LegacyEventsDropped ?? -1}; elapsedMs={boundedStart.ElapsedMilliseconds}");
            throw;
        }
        Check(session.Snapshot.Messages.Sum(x => x.Text.Length) <= WorkspaceAgentSession.MaximumTranscriptCharacters &&
            session.Snapshot.Messages.All(x => x.Text.Length <= WorkspaceAgentSession.MaximumMessageCharacters) &&
            session.Snapshot.Activity.Count <= WorkspaceAgentSession.MaximumActivities && session.Snapshot.TrimmedMessageCharacters > 0,
            "Message/activity memory exceeded declared capacity or silently hid truncation.");
        await session.CloseAsync();
        Check(session.Snapshot.Phase == "closed" && !session.Snapshot.Connected, "Workspace close retained an owned app-server.");
        await Refused(() => session.SendAsync(session.BindingEpoch, "after close"), "Closed workspace accepted a turn.");

        foreach (var (failure, expectedCode) in new[]
        {
            ("malformed", "CODEX_INVALID_JSON"),
            ("exit", "CODEX_TRANSPORT_CLOSED"),
            ("oversize", "CODEX_FRAME_TOO_LARGE")
        })
        {
            await using var broken = CreateSession(cwd);
            await broken.ConnectAsync(broken.BindingEpoch);
            bool ExpectedFault(WorkspaceAgentSnapshot snapshot) => snapshot.Phase == "faulted" &&
                snapshot.ProtocolHealth?.FailureCode == expectedCode && snapshot.ProtocolFaults.Contains(expectedCode);
            // The valid turn acknowledgement precedes the deliberate stream failure. Its
            // continuation may run after the event monitor has faulted and cancelled the
            // session lifetime. Only that evidenced cancellation is an expected outcome.
            try { await broken.SendAsync(broken.BindingEpoch, failure); }
            catch (IOException) { }
            catch (OperationCanceledException) when (ExpectedFault(broken.Snapshot)) { }
            await Until(() => broken.Snapshot.Phase == "faulted", "Transport failure was reported as active/completed: " + failure);
            var failed = broken.Snapshot;
            Check(ExpectedFault(failed),
                $"Transport failure lost its exact native cause: input={failure}; expected={expectedCode}; " +
                $"phase={failed.Phase}; actual={failed.ProtocolHealth?.FailureCode}; faults={string.Join(',', failed.ProtocolFaults)}");
            Check(!failed.HasActiveTurn && failed.PendingRequests.Count == 0 && !failed.Connected &&
                failed.ProtocolHealth is { Connected: false, PendingRequests: 0, PendingServerRequests: 0 },
                "Failed transport retained live controls or pending native requests: " + failure);
        }
        await using (var overflow = new CodexAppServerClient(StartFixture()))
        {
            await overflow.InitializeAsync();
            await using var stalled = overflow.SubscribeEvents();
            await overflow.RequestAsync("fixture/flood");
            await Until(() => !overflow.IsRunning, "Unconsumed subscriber grew without bounds.");
            Check(overflow.ProtocolHealth.FailureCode == "CODEX_SUBSCRIBER_OVERFLOW", "Event loss was not a typed fail-closed protocol fault.");
        }
        await CheckAvailabilityWatchAsync(cwd);
        Console.WriteLine("Workspace Agent checks PASS (native launch isolation, real stdio, approvals/input, stale binding/request, steer/interrupt, early completion, bounded output, protocol failure, teardown)");
    }

    private static async Task CheckAvailabilityWatchAsync(string cwd)
    {
        using var ticks = new ModelPollTicks();
        CodexAppServerClient? transport = null;
        await using var session = CreateSession(cwd, value => transport = value, ticks.WaitAsync);
        Check(!session.Snapshot.ModelAvailabilityPollingEnabled && ticks.Waiters == 0,
            "Native availability watch started on session construction.");
        await session.ConnectAsync(session.BindingEpoch);
        var initial = session.Snapshot;
        Check(!initial.ModelAvailabilityPollingEnabled && initial.ModelAvailabilityNextCheckAt is null && ticks.Waiters == 0,
            "Connect silently enabled periodic model polling.");
        await session.SendAsync(session.BindingEpoch, "hold");
        var turn = session.Snapshot.TurnId;
        await using var events = transport!.SubscribeEvents();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Event(string method)
        {
            while ((await events.Reader.ReadAsync(deadline.Token)).Method != method) { }
        }
        await transport.RequestAsync("fixture/hold-models", cancellationToken: deadline.Token);
        await session.SetModelAvailabilityPollingAsync(session.BindingEpoch, true);
        await Until(() => ticks.Waiters == 1 && session.Snapshot.ModelAvailabilityNextCheckAt is not null, "Enabled watch did not schedule a check.");
        ticks.Tick();
        await Event("fixture/modelListHeld");
        Check(session.Snapshot.ModelAvailabilityPollInFlight, "In-flight metadata observation not exposed.");
        // The fixture withholds model/list while answering steering, so this
        // detects starvation caused by sharing the agent mutation gate.
        await session.SendAsync(session.BindingEpoch, "steer toward tests", steer: true).WaitAsync(TimeSpan.FromSeconds(5));
        await session.SetModelAvailabilityPollingAsync(session.BindingEpoch, false).WaitAsync(TimeSpan.FromSeconds(5));
        Check(!session.Snapshot.ModelAvailabilityPollingEnabled && !session.Snapshot.ModelAvailabilityPollInFlight &&
            session.Snapshot.ModelAvailabilityNextCheckAt is null && session.Snapshot.TurnId == turn && session.Snapshot.HasActiveTurn,
            "Pausing availability checks interrupted or replaced the active native turn.");
        await transport.RequestAsync("fixture/models-drift", cancellationToken: deadline.Token);
        await transport.RequestAsync("fixture/release-models", cancellationToken: deadline.Token);
        await Event("fixture/modelListReleased");
        Check(session.Snapshot.ModelInventoryObservedAt == initial.ModelInventoryObservedAt &&
            session.Snapshot.ObservedModelIds.SequenceEqual(initial.ObservedModelIds) && session.Snapshot.ModelInventoryCurrent,
            "Late response from a paused polling generation updated the current observation.");
        await session.RefreshModelInventoryAsync(session.BindingEpoch);
        var manual = session.Snapshot;
        Check(!manual.ModelAvailabilityPollingEnabled && manual.ObservedModelIds.Contains("fixture-model-new") &&
            manual.ModelInventoryObservedAt >= initial.ModelInventoryObservedAt && manual.TurnId == turn && manual.HasActiveTurn,
            "Manual Refresh while paused failed or changed native execution.");
        await session.SetModelAvailabilityPollingAsync(session.BindingEpoch, true);
        await Until(() => ticks.Waiters == 1, "Resume did not recreate the local poll wait.");
        ticks.Tick();
        await Until(() => session.Snapshot.ModelInventoryObservedAt > manual.ModelInventoryObservedAt,
            "Resumed watch did not collect an actual fresh observation.");
        await Refused(() => session.SetModelAvailabilityPollingAsync(Guid.NewGuid(), false), "Stale workspace paused a current watch.");
        Check(session.Snapshot.ModelAvailabilityPollingEnabled, "Stale pause changed the current preference.");
        await Until(() => ticks.Waiters == 1, "Resumed watch did not schedule its next check.");
        await transport.RequestAsync("fixture/hold-models", cancellationToken: deadline.Token);
        ticks.Tick();
        await Event("fixture/modelListHeld");
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(session.Snapshot.Phase == "closed" && !session.Snapshot.ModelAvailabilityPollInFlight && ticks.Waiters == 0,
            "Closing a workspace left an availability poll or process pending.");
        Console.WriteLine("Native availability watch checks PASS (default off, pause fences held read, steer independent, manual refresh, resume, stale epoch, close)");
    }

    private sealed class ModelPollTicks : IDisposable
    {
        private readonly SemaphoreSlim _ticks = new(0);
        private int _waiters;
        internal int Waiters => Volatile.Read(ref _waiters);
        internal async Task WaitAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _waiters);
            try { await _ticks.WaitAsync(token); }
            finally { Interlocked.Decrement(ref _waiters); }
        }
        internal void Tick() => _ticks.Release();
        public void Dispose() => _ticks.Dispose();
    }

    public static async Task RunFixtureAsync()
    {
        var turn = "";
        var count = 0;
        var cwd = "";
        var awaiting = "";
        var modelDrift = false;
        var holdModels = false;
        JsonElement? heldModelsId = null;
        async Task Write(object value) { await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value)); await Console.Out.FlushAsync(); }
        Task Reply(JsonElement id, object value) => Write(new { id = id.Clone(), result = value });
        Task Notify(string method, object value) => Write(new { method, @params = value });
        async Task Finish(string text, string status = "completed")
        {
            if (text.Length > 0) await Notify("item/completed", new { threadId = "fixture-thread", turnId = turn,
                item = new { type = "agentMessage", id = "message-" + turn, text } });
            await Notify("turn/completed", new { threadId = "fixture-thread", turn = new { id = turn, status } });
        }
        async Task Approval(string id, bool numeric = false)
        {
            object wire = numeric ? 41 : id;
            await Write(new { id = wire, method = "item/commandExecution/requestApproval", @params = new
            { threadId = "fixture-thread", turnId = turn, itemId = "command-" + turn, kind = "command", startedAtMs = 1L,
                command = "echo synthetic", cwd, environmentId = (string?)null } });
        }
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var id)) continue;
            if (!root.TryGetProperty("method", out var methodNode))
            {
                switch (awaiting)
                {
                    case "approval":
                        Check(id.ValueKind == JsonValueKind.Number && id.GetInt32() == 41 && root.GetProperty("result").GetProperty("decision").GetString() == "accept",
                            "Approval wire identity/decision wrong.");
                        await Finish("approval accepted"); break;
                    case "questions":
                        var answer = root.GetProperty("result").GetProperty("answers").GetProperty("scope").GetProperty("answers")[0].GetString();
                        await Finish("answer:" + answer); break;
                    case "file":
                        Check(root.GetProperty("result").GetProperty("decision").GetString() == "decline", "File decline missing.");
                        await Finish("file declined"); break;
                    case "unknown":
                        Check(root.GetProperty("error").GetProperty("code").GetInt32() == -32601, "Unknown request was accepted.");
                        await Finish("unsupported refused"); break;
                    default: throw new InvalidOperationException("Unexpected server-request response.");
                }
                awaiting = "";
                continue;
            }
            var method = methodNode.GetString();
            var p = root.TryGetProperty("params", out var parameters) ? parameters : default;
            switch (method)
            {
                case "initialize": await Reply(id, new { userAgent = "codex/0.159.3 synthetic" }); break;
                case "account/read":
                    Check(!p.GetProperty("refreshToken").GetBoolean(), "Fixture attempted forced account refresh.");
                    await Reply(id, new { account = new { type = "chatgpt" }, requiresOpenaiAuth = true }); break;
                case "model/list":
                    if (holdModels)
                    {
                        holdModels = false; heldModelsId = id.Clone();
                        await Notify("fixture/modelListHeld", new { });
                    }
                    else await Reply(id, new { data = (modelDrift ? new[] { "fixture-model", "fixture-model-new" } : new[] { "fixture-model" })
                        .Select(value => new { id = value }).ToArray(), nextCursor = (string?)null });
                    break;
                case "fixture/models-drift": modelDrift = true; await Reply(id, new { }); break;
                case "fixture/hold-models": holdModels = true; await Reply(id, new { }); break;
                case "fixture/release-models":
                    Check(heldModelsId is not null, "No held availability request.");
                    await Reply(heldModelsId!.Value, new { data = new[] { new { id = "fixture-model-new" } }, nextCursor = (string?)null });
                    heldModelsId = null;
                    await Notify("fixture/modelListReleased", new { });
                    await Reply(id, new { }); break;
                case "thread/start":
                    cwd = p.GetProperty("cwd").GetString()!;
                    Check(!p.TryGetProperty("modelProvider", out _) && !p.TryGetProperty("baseInstructions", out _) &&
                        p.GetProperty("sandbox").GetString() == "workspace-write", "Native thread request changed provider, instruction owner or sandbox.");
                    await Reply(id, new { thread = new { id = "fixture-thread" }, model = "fixture-model", modelProvider = "openai",
                        cwd, approvalPolicy = "on-request", approvalsReviewer = "user", sandbox = new { type = "workspaceWrite" } }); break;
                case "turn/start":
                    Check(p.GetProperty("threadId").GetString() == "fixture-thread", "Turn bound to wrong thread.");
                    turn = "fixture-turn-" + ++count;
                    var text = p.GetProperty("input")[0].GetProperty("text").GetString();
                    if (text == "early")
                    {
                        await Finish("early completed");
                        await Reply(id, new { turn = new { id = turn, status = "inProgress" } });
                        break;
                    }
                    await Reply(id, new { turn = new { id = turn, status = "inProgress" } });
                    if (text == "exit") return;
                    if (text == "malformed") { await Console.Out.WriteLineAsync("{malformed"); await Console.Out.FlushAsync(); break; }
                    if (text == "oversize") { await Console.Out.WriteLineAsync(new string('x', CodexAppServerClient.MaximumFrameCharacters + 1)); await Console.Out.FlushAsync(); break; }
                    await Notify("turn/started", new { threadId = "fixture-thread", turn = new { id = turn, status = "inProgress" } });
                    switch (text)
                    {
                        case "approval": awaiting = "approval"; await Approval("41", numeric: true); break;
                        case "stale-request": awaiting = "stale"; await Approval("stale-id"); break;
                        case "questions":
                            awaiting = "questions";
                            await Write(new { id = "question-id", method = "item/tool/requestUserInput", @params = new
                            { threadId = "fixture-thread", turnId = turn, itemId = "question-item", isBlocking = true,
                                questions = new[] { new { id = "scope", header = "Scope", question = "Which work?", isOther = false, isSecret = false,
                                    options = new[] { new { label = "Tests", description = "Run tests" }, new { label = "Docs", description = "Write docs" } } } } } });
                            break;
                        case "file":
                            awaiting = "file";
                            await Notify("item/started", new { threadId = "fixture-thread", turnId = turn,
                                item = new { type = "fileChange", id = "file-item", changes = new[] { new { path = "synthetic.txt", diff = "+fixture" } } } });
                            await Write(new { id = "file-id", method = "item/fileChange/requestApproval", @params = new
                            { threadId = "fixture-thread", turnId = turn, itemId = "file-item", startedAtMs = 1L } }); break;
                        case "reject-unknown":
                            awaiting = "unknown";
                            await Write(new { id = "unknown-id", method = "item/newCapability/requestApproval", @params = new
                            { threadId = "fixture-thread", turnId = turn, itemId = "unknown-item" } }); break;
                        case "bounded":
                            for (var n = 0; n < 100; n++) await Notify("item/agentMessage/delta", new
                            { threadId = "fixture-thread", turnId = turn, itemId = "bounded-message", delta = new string('x', 1024) });
                            for (var n = 0; n < 110; n++) await Notify("item/commandExecution/outputDelta", new
                            { threadId = "fixture-thread", turnId = turn, itemId = "bounded-command", delta = "activity" });
                            await Finish(""); break;
                    }
                    break;
                case "turn/steer":
                    Check(p.GetProperty("threadId").GetString() == "fixture-thread" && p.GetProperty("expectedTurnId").GetString() == turn,
                        "Steer omitted native turn compare-and-swap.");
                    await Reply(id, new { turnId = turn });
                    await Notify("item/completed", new { threadId = "fixture-thread", turnId = turn,
                        item = new { type = "agentMessage", id = "steer-item", text = "steered" } }); break;
                case "turn/interrupt":
                    Check(p.GetProperty("threadId").GetString() == "fixture-thread" && p.GetProperty("turnId").GetString() == turn,
                        "Interrupt targeted wrong native turn.");
                    await Reply(id, new { }); await Finish("", "interrupted"); break;
                case "fixture/resolve":
                    await Notify("serverRequest/resolved", new { threadId = "fixture-thread", requestId = "stale-id" });
                    awaiting = ""; await Finish("request cleared"); await Reply(id, new { }); break;
                case "fixture/flood":
                    await Reply(id, new { });
                    for (var n = 0; n < CodexAppServerClient.EventCapacity + 20; n++)
                        await Notify("fixture/event", new { number = n });
                    break;
                default: throw new InvalidOperationException("Unexpected client request: " + method);
            }
        }
    }
}
