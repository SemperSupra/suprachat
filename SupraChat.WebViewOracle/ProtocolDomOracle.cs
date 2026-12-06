using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace SupraChat.WebViewOracle;

// Actual disposable Chromium plus an owned HTTP fixture. Never points at a
// provider or reuses a signed-in profile. The earlier R3 test owns TLS proof.
internal sealed class ProtocolDomOracle : IAsyncDisposable
{
    private const string Sentinel = "synthetic-r3-payload-only";
    // Fixed source-authored stage only; never include exception text or payload.
    public static string FailureStage { get; private set; } = "setup";
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, bool> _requests = new();
    private sealed class WireCounters
    {
        public int Expected;
        public int Submitted;
        public int Aborted;
        public string WriteDisposition = "pending";
    }
    private readonly ConcurrentDictionary<string, WireCounters> _wire = new();
    private WireCounters Counters(string turn) => _wire.GetOrAdd(turn, _ => new WireCounters());
    private static string FailureCategory(string? failure) => failure switch
    {
        "net::ERR_CONTENT_LENGTH_MISMATCH" => "length-mismatch",
        "net::ERR_INCOMPLETE_CHUNKED_ENCODING" => "incomplete-chunk",
        "net::ERR_CONNECTION_RESET" => "connection-reset",
        "net::ERR_CONNECTION_CLOSED" => "connection-closed",
        "net::ERR_ABORTED" => "aborted",
        "net::ERR_FAILED" => "failed",
        "net::ERR_TIMED_OUT" => "timed-out",
        "net::ERR_INVALID_HTTP_RESPONSE" => "invalid-http",
        null or "" => "unspecified",
        _ => "other"
    };
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _written = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _completed = new();
    private TaskCompletionSource Written(string turn) => _written.GetOrAdd(turn, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    private TaskCompletionSource Completed(string turn) => _completed.GetOrAdd(turn, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Uri _origin;
    private readonly bool _hold;
    private readonly bool _pair;
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivalCount;
    private ProtocolDomOracle(bool hold = false, bool pair = false)
    {
        _hold = hold;
        _pair = pair;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Run(ServeAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        _origin = new Uri(_app.Urls.Single().TrimEnd('/') + "/");
    }

    private static string Text(string turn) => turn + " Grüße ไทย " + Sentinel;
    private static string RequestText(string turn) => "{\"turn\":\"" + turn + "\"}";
    private static string First(string turn) => System.Text.Json.JsonSerializer.Serialize(new
        { turn, seq = 1, kind = "delta", text = Text(turn) }) + "\n\n";
    private static string Last(string turn) => System.Text.Json.JsonSerializer.Serialize(new
        { turn, seq = 2, kind = "done" }) + "\n\n";
    private static string Body(string turn) => First(turn) + (turn == "C" ? "" : Last(turn));

    private async Task ServeAsync(HttpContext ctx)
    {
        var parts = ctx.Request.Path.Value!.Trim('/').Split('/');
        if (ctx.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
            parts.Length != 2 || parts[0] is not ("A" or "B" or "C" or "D" or "E"))
        { ctx.Response.StatusCode = 404; return; }
        var turn = parts[0];
        ctx.Response.Headers.CacheControl = "no-store";
        if (parts[1] == "page" && ctx.Request.Method == "GET")
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'";
            await ctx.Response.WriteAsync(Html, ctx.RequestAborted);
            return;
        }
        if (parts[1] != "stream" || ctx.Request.Method != "POST" ||
            ctx.Request.ContentLength is not (>= 1 and <= 128))
        { ctx.Response.StatusCode = 400; return; }
        using var input = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        var request = await input.ReadToEndAsync(ctx.RequestAborted);
        if (request != RequestText(turn) || !_requests.TryAdd(turn, true))
        { ctx.Response.StatusCode = 400; return; }

        var wire = Counters(turn);
        using var onAbort = ctx.RequestAborted.Register(() => Interlocked.Exchange(ref wire.Aborted, 1));
        ctx.Response.OnCompleted(() => { Completed(turn).TrySetResult(); return Task.CompletedTask; });
        ctx.Response.ContentType = "application/x-synthetic-framed-json; charset=utf-8";
        wire.Expected = Encoding.UTF8.GetByteCount(Body(turn));
        ctx.Response.ContentLength = wire.Expected;
        async Task Write(string chunk)
        {
            await ctx.Response.WriteAsync(chunk, ctx.RequestAborted);
            Interlocked.Add(ref wire.Submitted, Encoding.UTF8.GetByteCount(chunk));
        }
        try
        {
            if (_pair && turn is ("A" or "B"))
            {
                if (Interlocked.Increment(ref _arrivalCount) == 2) _arrived.TrySetResult();
                await _arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ctx.RequestAborted);
            }
            await Write(First(turn));
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            if (turn == "E")
            {
                // Known negative: declare a full response, deliver only the
                // first record, then abort. Never claim transport delivery.
                wire.WriteDisposition = "intentional-short-abort";
                ctx.Abort();
                return;
            }
            if (turn != "C")
            {
                if (_hold && turn is ("A" or "B"))
                    await _release.Task.WaitAsync(TimeSpan.FromSeconds(15), ctx.RequestAborted);
                await Write(Last(turn));
            }
            wire.WriteDisposition = "writes-returned";
            Written(turn).TrySetResult();
        }
        catch (OperationCanceledException) { wire.WriteDisposition = "cancelled"; throw; }
        catch (TimeoutException) { wire.WriteDisposition = "release-timeout"; throw; }
        catch (Exception) { wire.WriteDisposition = "fault"; throw; }
    }

    private const string Html = """
        <!doctype html><html lang="en"><title>Owned protocol fixture</title>
        <body><h1>Owned synthetic fixture</h1>
        <p id="first" role="status">waiting</p><p id="phase">waiting</p><p id="diagnostic">none</p>
        <button id="render" disabled>Render</button><output id="result"></output>
        <textarea id="composer" aria-label="Composer" disabled></textarea>
        <script>
        (async () => {
          const turn=location.pathname.split('/')[1];
          const first=document.getElementById('first'), phase=document.getElementById('phase');
          const render=document.getElementById('render'), result=document.getElementById('result');
          const composer=document.getElementById('composer');
          const diagnostic=document.getElementById('diagnostic');
          let pending='', text='', seq=0, done=false, step='fetch';
          function drain() {
            for (;;) {
              const i=pending.indexOf('\n\n'); if(i<0) return;
              const obj=JSON.parse(pending.slice(0,i)); pending=pending.slice(i+2);
              if(done||obj.turn!==turn||obj.seq!==seq+1) throw Error('fixture');
              seq=obj.seq;
              if(obj.kind==='delta'&&seq===1&&typeof obj.text==='string'){
                text=obj.text; first.textContent=text; phase.textContent='streaming';
              } else if(obj.kind==='done'&&seq===2) {done=true;phase.textContent='end-seen';}
              else throw Error('fixture');
            }
          }
          try {
            const response=await fetch('stream',{method:'POST',
              headers:{'content-type':'application/json'},body:JSON.stringify({turn})});
            if(!response.ok) throw Error('fixture');
            step='reader'; const reader=response.body.getReader(), decoder=new TextDecoder('utf-8',{fatal:true});
            for (;;) {
              step='read'; const item=await reader.read(); if(item.done) break;
              step='parse'; pending+=decoder.decode(item.value,{stream:true}); drain();
            }
            step='eof'; pending+=decoder.decode(); drain();
            if(pending||!done) throw Error('fixture');
            diagnostic.textContent='complete';
            phase.textContent='protocol-complete';render.disabled=false;
            render.addEventListener('click',()=>{result.textContent=text;composer.disabled=false;
              render.disabled=true;phase.textContent='ui-ready';},{once:true});
          } catch {diagnostic.textContent=step;phase.textContent='error';render.disabled=true;composer.disabled=true;}
        })();
        </script></body></html>
        """;

    private sealed class BrowserWitness
    {
        public required IPage Page { get; init; }
        public required string Turn { get; init; }
        public required Task<IResponse> Response { get; init; }
        public required TaskCompletionSource Finished { get; init; }
        public required TaskCompletionSource<string> Failed { get; init; }
        public required TaskCompletionSource ContextFinished { get; init; }
        public required TaskCompletionSource<bool> RequestBytes { get; init; }
        public string CdpFailure { get; set; } = "not-observed";
        public string CdpCancelled { get; set; } = "unknown";
    }

    private BrowserWitness Observe(IPage page, string turn)
    {
        var target = new Uri(_origin, turn + "/stream").AbsoluteUri;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestBytes = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contextFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Observe actual outbound bytes at the request event, not just later
        // response-associated metadata. Only retain an equality bit.
        page.Request += (_, request) =>
        {
            if (request.Url == target && request.Method == "POST")
                requestBytes.TrySetResult(request.PostDataBuffer is { } data &&
                    data.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(RequestText(turn))));
        };
        page.RequestFinished += (_, request) =>
        {
            if (request.Url == target && request.Method == "POST") finished.TrySetResult();
        };
        page.RequestFailed += (_, request) =>
        {
            if (request.Url == target && request.Method == "POST") failed.TrySetResult(FailureCategory(request.Failure));
        };
        page.Context.RequestFinished += (_, request) =>
        {
            if (request.Url == target && request.Method == "POST") contextFinished.TrySetResult();
        };
        var response = page.WaitForResponseAsync(r => r.Url == target && r.Request.Method == "POST",
            new() { Timeout = 15000 });
        return new() { Page = page, Turn = turn, Response = response, Finished = finished, Failed = failed, ContextFinished = contextFinished, RequestBytes = requestBytes };
    }

    private async Task AttachCdpAsync(BrowserWitness witness)
    {
        var target = new Uri(_origin, witness.Turn + "/stream").AbsoluteUri;
        var ids = new ConcurrentDictionary<string, bool>();
        var session = await witness.Page.Context.NewCDPSessionAsync(witness.Page);
        session.Event("Network.requestWillBeSent").OnEvent += (_, value) =>
        {
            if (value is { } e && e.TryGetProperty("request", out var request) &&
                request.TryGetProperty("url", out var url) && url.GetString() == target &&
                request.TryGetProperty("method", out var method) && method.GetString() == "POST" &&
                e.TryGetProperty("requestId", out var id) && id.GetString() is { } key)
                ids.TryAdd(key, true);
        };
        session.Event("Network.loadingFailed").OnEvent += (_, value) =>
        {
            if (value is { } e && e.TryGetProperty("requestId", out var id) &&
                id.GetString() is { } key && ids.ContainsKey(key))
            {
                witness.CdpFailure = e.TryGetProperty("errorText", out var error)
                    ? FailureCategory(error.GetString()) : "unspecified";
                witness.CdpCancelled = e.TryGetProperty("canceled", out var canceled)
                    ? (canceled.ValueKind == System.Text.Json.JsonValueKind.True ? "yes" :
                        canceled.ValueKind == System.Text.Json.JsonValueKind.False ? "no" : "unknown") : "unknown";
            }
        };
        await session.SendAsync("Network.enable");
    }

    private static async Task<string> ClientCategoryAsync(BrowserWitness witness)
    {
        try
        {
            var value = await witness.Page.Locator("#diagnostic").TextContentAsync(new() { Timeout = 1000 });
            return value is "none" or "fetch" or "reader" or "read" or "parse" or "eof" or "complete" ? value : "other";
        }
        catch { return "unobserved"; }
    }

    private static void Need(bool condition, string category)
    {
        if (!condition) throw new InvalidOperationException("protocol-dom:" + category);
    }

    // Independent bounded witnesses. A missing page event is not evidence that
    // the server or browser failed to finish. Still require all original checks
    // for a PASS; never replace the event with DOM readiness or a timeout.
    private static async Task<string> ProbeAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(10)); return "observed"; }
        catch (TimeoutException) { return "timeout"; }
        catch (OperationCanceledException) { return "cancelled"; }
        catch (Exception) { return "fault"; }
    }
    private static async Task<string> ProbeBodyAsync(IResponse response, string turn)
    {
        try
        {
            var bytes = await response.BodyAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Body(turn))) ? "equal" : "mismatch";
        }
        catch (TimeoutException) { return "timeout"; }
        catch (OperationCanceledException) { return "cancelled"; }
        catch (Exception) { return "fault"; }
    }

    private string WireEvidence(BrowserWitness witness)
    {
        var wire = Counters(witness.Turn);
        return $":expected={wire.Expected}:submitted={Volatile.Read(ref wire.Submitted)}" +
            $":aborted={Volatile.Read(ref wire.Aborted)}:write={wire.WriteDisposition}" +
            $":failure={(witness.Failed.Task.IsCompletedSuccessfully ? witness.Failed.Task.Result : "not-observed")}";
    }

    private async Task VerifyBytesAsync(BrowserWitness witness)
    {
        var stage = witness.Turn switch { "C" => "partial", "D" => "positive-control", _ => "paired-" + witness.Turn };
        FailureStage = stage + "-response-observed";
        var response = await witness.Response;
        Need(response.Status == 200, "status-mismatch");
        FailureStage = stage + "-outbound-bytes";
        Need(await witness.RequestBytes.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "browser-request-event-mismatch");
        FailureStage = stage + "-response-request-metadata";
        // Some browser adapters do not retain request data on response objects.
        // If present, independently compare; the request event must match above.
        if (response.Request.PostDataBuffer is { } later)
            Need(later.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(RequestText(witness.Turn))),
                "browser-request-metadata-mismatch");
        FailureStage = stage + "-server-request";
        Need(_requests.ContainsKey(witness.Turn), "server-request-witness-missing");
        FailureStage = stage + "-completion-witnesses";
        // Start all independent observations before awaiting any one. No raw
        // response text, URL, timing identifier or exception text is emitted.
        var serverWritten = ProbeAsync(Written(witness.Turn).Task);
        var serverCompleted = ProbeAsync(Completed(witness.Turn).Task);
        var pageFinished = ProbeAsync(witness.Finished.Task);
        var contextFinished = ProbeAsync(witness.ContextFinished.Task);
        var responseFinished = ProbeAsync(response.FinishedAsync());
        var bodyEqual = ProbeBodyAsync(response, witness.Turn);
        await Task.WhenAll(serverWritten, serverCompleted, pageFinished, contextFinished,
            responseFinished, bodyEqual);
        // The Windows comparison launcher starts a hidden process. Console
        // text was not observable in its failing CI receipt. Carry only the
        // fixed categories into the existing receipt's phase on any failure.
        var evidence = $":sw={serverWritten.Result}:sc={serverCompleted.Result}" +
            $":pf={pageFinished.Result}:cf={contextFinished.Result}" +
            $":rf={responseFinished.Result}:body={bodyEqual.Result}" +
            (witness.Failed.Task.IsCompletedSuccessfully ? ":request-failed=yes" : ":request-failed=no") + WireEvidence(witness) +
            ":cdp=" + witness.CdpFailure + ":cancelled=" + witness.CdpCancelled +
            ":client=" + await ClientCategoryAsync(witness);
        FailureStage = stage + "-transport-finished" + evidence;
        Need(pageFinished.Result == "observed" && !witness.Failed.Task.IsCompleted,
            "browser-request-finished-not-observed");
        FailureStage = stage + "-server-completion" + evidence;
        Need(serverWritten.Result == "observed" && serverCompleted.Result == "observed",
            "server-completion-not-observed");
        FailureStage = stage + "-response-body-equality" + evidence;
        Need(bodyEqual.Result == "equal", "browser-response-mismatch");
    }

    private async Task RunWireControlsAsync(IBrowserContext context)
    {
        // Identical endpoint and framing, no A/B release barrier. One correct
        // response and one intentional short/abort negative; both actual.
        var goodPage = await context.NewPageAsync();
        var badPage = await context.NewPageAsync();
        var good = Observe(goodPage, "D");
        var bad = Observe(badPage, "E");
        FailureStage = "wire-controls-navigation";
        await Task.WhenAll(goodPage.GotoAsync(new Uri(_origin, "D/page").AbsoluteUri),
            badPage.GotoAsync(new Uri(_origin, "E/page").AbsoluteUri));
        await VerifyBytesAsync(good);
        FailureStage = "wire-positive-state" + WireEvidence(good);
        await WaitTextAsync(goodPage.Locator("#phase"), "protocol-complete");
        Need(await goodPage.Locator("#composer").IsDisabledAsync(), "positive-control-premature-ready");
        var reason = await ProbeAsync(bad.Failed.Task);
        FailureStage = "wire-negative" + WireEvidence(bad) + ":negative-witness=" + reason;
        Need(reason == "observed" && !bad.Finished.Task.IsCompleted &&
            Counters("E").Submitted < Counters("E").Expected &&
            Counters("E").WriteDisposition == "intentional-short-abort", "negative-wire-control-not-failed");
        await WaitTextAsync(badPage.Locator("#phase"), "error");
        Need(await badPage.Locator("#composer").IsDisabledAsync(), "negative-control-ready");
        await goodPage.CloseAsync();
        await badPage.CloseAsync();
    }

    private static async Task WaitTextAsync(ILocator node, string expected)
    {
        // Match the existing oracle\'s host-side polling: no assertion eval/polling
        // in a CSP-constrained document, and never print observed text.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (await node.TextContentAsync(new() { Timeout = 1000 }) == expected) return;
            await Task.Delay(40);
        }
        Need(false, "dom-text-not-observed");
    }

    private static async Task<string> RunCellAsync(IBrowser browser, bool pair, bool hold)
    {
        var cell = (pair ? "paired" : "single") + "-" + (hold ? "held" : "immediate");
        FailureStage = "setup";
        try
        {
            await using var fixture = new ProtocolDomOracle(hold, pair);
            await using var context = await browser.NewContextAsync();
            var a = fixture.Observe(await context.NewPageAsync(), "A");
            var participants = pair
                ? new[] { a, fixture.Observe(await context.NewPageAsync(), "B") } : new[] { a };
            foreach (var w in participants) await fixture.AttachCdpAsync(w);
            try
            {
                FailureStage = "navigation";
                await Task.WhenAll(participants.Select(w =>
                    w.Page.GotoAsync(new Uri(fixture._origin, w.Turn + "/page").AbsoluteUri)));
                foreach (var w in participants)
                {
                    FailureStage = "first-visible-" + w.Turn;
                    await WaitTextAsync(w.Page.Locator("#first"), Text(w.Turn));
                    if (hold) Need(!w.Finished.Task.IsCompleted, "held-completed-before-release");
                    Need(await w.Page.Locator("#composer").IsDisabledAsync(), "premature-ready");
                }
            }
            finally { fixture._release.TrySetResult(); }

            // Preserve a separate verdict for each participant rather than
            // skipping B just because A failed. Same fixture for both arms.
            var outcomes = new List<string>();
            foreach (var w in participants)
            {
                try
                {
                    FailureStage = "wire-" + w.Turn;
                    await fixture.VerifyBytesAsync(w);
                    FailureStage = "protocol-state-" + w.Turn;
                    await WaitTextAsync(w.Page.Locator("#phase"), "protocol-complete");
                    Need(await w.Page.Locator("#composer").IsDisabledAsync(), "protocol-end-fabricated-ui-ready");
                    FailureStage = "render-" + w.Turn;
                    await w.Page.Locator("#render").ClickAsync(new() { Timeout = 3000 });
                    await WaitTextAsync(w.Page.Locator("#phase"), "ui-ready");
                    await WaitTextAsync(w.Page.Locator("#result"), Text(w.Turn));
                    Need(await w.Page.Locator("#composer").IsEnabledAsync(), "render-not-observed");
                    outcomes.Add(w.Turn + "=pass");
                }
                catch { outcomes.Add(w.Turn + "=fail:" + FailureStage); }
            }
            return cell + "[" + string.Join(";", outcomes) + "]";
        }
        catch { return cell + "[fail:" + FailureStage + "]"; }
    }

    public static async Task RunAsync(IBrowser browser)
    {
        // Fresh isolated server/context in each cell. Counterpart arrival is
        // required before either paired response starts; hold treatment is
        // the original first-visible release condition, not a fixed duration.
        FailureStage = "controls";
        await using (var fixture = new ProtocolDomOracle())
        await using (var context = await browser.NewContextAsync())
        {
            await fixture.RunWireControlsAsync(context);
            var pageC = await context.NewPageAsync();
            var c = fixture.Observe(pageC, "C");
            await fixture.AttachCdpAsync(c);
            FailureStage = "partial-navigation";
            await pageC.GotoAsync(new Uri(fixture._origin, "C/page").AbsoluteUri);
            await fixture.VerifyBytesAsync(c);
            FailureStage = "partial-state";
            await WaitTextAsync(pageC.Locator("#phase"), "error");
            Need(await pageC.Locator("#composer").IsDisabledAsync() &&
                 await pageC.Locator("#render").IsDisabledAsync(), "partial-stream-ready");
        }
        var cells = new List<string>();
        foreach (var (pair, hold) in new[] { (false, false), (true, true), (true, false), (false, true) })
            cells.Add(await RunCellAsync(browser, pair, hold));
        FailureStage = "factorial:" + string.Join("|", cells);
        Need(cells.All(cell => !cell.Contains("fail:", StringComparison.Ordinal)), "factorial-cell-failed");
        Console.WriteLine("R3_PROTOCOL_DOM_ORACLE_PASS owned_loopback_http=true actual_browser=true factorial_cells=4 " +
            "request_response_byte_pairs=8 short_abort_control=1 partial_ready_denied=1 raw_export=false native_host_attested=false");
    }

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
