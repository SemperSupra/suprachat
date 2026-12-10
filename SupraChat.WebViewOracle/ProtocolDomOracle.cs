using System.Collections.Concurrent;
using System.Diagnostics;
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
    public static string? NegativeWitness { get; private set; }
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, bool> _requests = new();
    private sealed class WireCounters
    {
        public int Expected;
        public int Submitted;
        public int Aborted;
        public string WriteDisposition = "pending";
        public int HoldMilliseconds = -1;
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
    private sealed record ReleaseTreatment(string Name, int DelayMilliseconds, bool WaitForFirstVisible);
    private static readonly ReleaseTreatment Immediate = new("immediate", 0, false);
    private readonly TaskCompletionSource _firstVisible = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Uri _origin;
    private readonly ReleaseTreatment _treatment;

    private ProtocolDomOracle(ReleaseTreatment? treatment = null)
    {
        _treatment = treatment ?? Immediate;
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
            parts.Length != 2 || parts[0] is not ("A" or "B" or "C" or "D" or "E" or "F" or "G"))
        { ctx.Response.StatusCode = 404; return; }
        var turn = parts[0];
        ctx.Response.Headers.CacheControl = "no-store";
        if (parts[1] == "page" && ctx.Request.Method == "GET")
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'";
            var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(Body(turn)));
            await ctx.Response.WriteAsync(Html.Replace("__EXPECTED_BASE64__", expected, StringComparison.Ordinal),
                ctx.RequestAborted);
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
            await Write(First(turn));
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            var firstFlushed = Stopwatch.GetTimestamp();
            if (turn == "E")
            {
                // Known negative: declare a full response, deliver only the
                // first record, then abort. Never claim transport delivery.
                wire.WriteDisposition = "intentional-short-abort";
                ctx.Abort();
                return;
            }
            if (turn == "F")
            {
                // End the handler with an unsatisfied Content-Length. Kestrel
                // terminates the incomplete response without a fixture abort.
                wire.WriteDisposition = "intentional-truncation";
                return;
            }
            if (turn == "G")
            {
                // Hold after the first record until the page cancels its fetch.
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
                wire.WriteDisposition = "client-abort-not-observed";
                return;
            }
            if (turn != "C")
            {
                if (_treatment.WaitForFirstVisible)
                    await _firstVisible.Task.WaitAsync(TimeSpan.FromSeconds(12), ctx.RequestAborted);
                if (_treatment.DelayMilliseconds > 0)
                    await Task.Delay(_treatment.DelayMilliseconds, ctx.RequestAborted);
                wire.HoldMilliseconds = (int)Stopwatch.GetElapsedTime(firstFlushed).TotalMilliseconds;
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
        <p id="first" role="status">waiting</p><p id="phase">waiting</p>
        <p id="diagnostic" data-bytes="0" data-comparison="pending">none</p>
        <button id="render" disabled>Render</button><output id="result"></output>
        <textarea id="composer" aria-label="Composer" disabled></textarea>
        <script>
        (async () => {
          const turn=location.pathname.split('/')[1];
          const first=document.getElementById('first'), phase=document.getElementById('phase');
          const render=document.getElementById('render'), result=document.getElementById('result');
          const composer=document.getElementById('composer');
          const diagnostic=document.getElementById('diagnostic');
          const expected=atob('__EXPECTED_BASE64__');
          const cancellation=turn==='G'?new AbortController():null;
          let received=0, prefixEqual=true;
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
            const options={method:'POST',headers:{'content-type':'application/json'},body:JSON.stringify({turn})};
            if(cancellation) options.signal=cancellation.signal;
            const response=await fetch('stream',options);
            if(!response.ok) throw Error('fixture');
            step='reader'; const reader=response.body.getReader(), decoder=new TextDecoder('utf-8',{fatal:true});
            for (;;) {
              step='read'; const item=await reader.read(); if(item.done) break;
              for (const byte of item.value) {
                if (byte!==expected.charCodeAt(received)) prefixEqual=false;
                received++;
              }
              diagnostic.dataset.bytes=String(received);
              step='parse'; pending+=decoder.decode(item.value,{stream:true}); drain();
              if(cancellation&&seq===1&&!cancellation.signal.aborted){
                diagnostic.dataset.explicitAbort='yes'; cancellation.abort();
              }
            }
            step='eof';
            diagnostic.dataset.comparison=prefixEqual&&received===expected.length?'equal':'mismatch';
            pending+=decoder.decode(); drain();
            if(pending||!done) throw Error('fixture');
            diagnostic.textContent='complete';
            phase.textContent='protocol-complete';render.disabled=false;
            render.addEventListener('click',()=>{result.textContent=text;composer.disabled=false;
              render.disabled=true;phase.textContent='ui-ready';},{once:true});
          } catch {
            if(diagnostic.dataset.comparison==='pending') diagnostic.dataset.comparison='no-eof';
            diagnostic.textContent=step;phase.textContent='error';render.disabled=true;composer.disabled=true;
          }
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
        public string CdpFailure { get; set; } = "off";
        public string CdpCancelled { get; set; } = "unknown";
        public string CdpFinished { get; set; } = "off";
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
        witness.CdpFailure = "not-observed";
        witness.CdpFinished = "not-observed";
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
        session.Event("Network.loadingFinished").OnEvent += (_, value) =>
        {
            if (value is { } e && e.TryGetProperty("requestId", out var id) &&
                id.GetString() is { } key && ids.ContainsKey(key))
                witness.CdpFinished = "observed";
        };
        await session.SendAsync("Network.enable");
    }

    private static async Task<string> ClientEvidenceAsync(BrowserWitness witness)
    {
        try
        {
            var node = witness.Page.Locator("#diagnostic");
            var value = await node.TextContentAsync(new() { Timeout = 1000 });
            var category = value is "none" or "fetch" or "reader" or "read" or "parse" or "eof" or "complete"
                ? value : "other";
            var count = await node.GetAttributeAsync("data-bytes", new() { Timeout = 1000 });
            var bytes = int.TryParse(count, out var observed) && observed is >= 0 and <= 4096
                ? observed.ToString(System.Globalization.CultureInfo.InvariantCulture) : "invalid";
            var comparison = await node.GetAttributeAsync("data-comparison", new() { Timeout = 1000 });
            var body = comparison is "equal" or "mismatch" or "no-eof" or "pending" ? comparison : "invalid";
            return $"client={category}:client-bytes={bytes}:client-body={body}";
        }
        catch { return "client=unobserved:client-bytes=unobserved:client-body=unobserved"; }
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

    private async Task<string> VerifyBytesAsync(BrowserWitness witness)
    {
        var stage = witness.Turn switch { "C" => "partial", "D" => "positive-control", _ => "treatment-" + witness.Turn };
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
        var transport = $":sw={serverWritten.Result}:sc={serverCompleted.Result}" +
            $":pf={pageFinished.Result}:cf={contextFinished.Result}" +
            $":rf={responseFinished.Result}:body={bodyEqual.Result}" +
            (witness.Failed.Task.IsCompletedSuccessfully ? ":request-failed=yes" : ":request-failed=no") + WireEvidence(witness) +
            ":cdp=" + witness.CdpFailure + ":cancelled=" + witness.CdpCancelled;
        var evidence = transport + ":" + await ClientEvidenceAsync(witness);
        FailureStage = stage + "-transport-finished" + evidence;
        Need(pageFinished.Result == "observed" && !witness.Failed.Task.IsCompleted,
            "browser-request-finished-not-observed");
        FailureStage = stage + "-server-completion" + evidence;
        Need(serverWritten.Result == "observed" && serverCompleted.Result == "observed",
            "server-completion-not-observed");
        FailureStage = stage + "-response-body-equality" + evidence;
        Need(bodyEqual.Result == "equal", "browser-response-mismatch");
        return transport;
    }

    private async Task RunWireControlsAsync(IBrowserContext context, bool inspectR3f, bool allowFetchFinishDisagreement)
    {
        // Identical endpoint and framing, no A/B release barrier. One correct
        // response and one intentional short/abort negative; both actual.
        var goodPage = await context.NewPageAsync();
        var badPage = await context.NewPageAsync();
        var good = Observe(goodPage, "D");
        var bad = Observe(badPage, "E");
        if (inspectR3f) await AttachCdpAsync(bad);
        FailureStage = "wire-controls-navigation";
        await Task.WhenAll(goodPage.GotoAsync(new Uri(_origin, "D/page").AbsoluteUri),
            badPage.GotoAsync(new Uri(_origin, "E/page").AbsoluteUri));
        await VerifyBytesAsync(good);
        FailureStage = "wire-positive-state" + WireEvidence(good);
        await WaitTextAsync(goodPage.Locator("#phase"), "protocol-complete");
        Need(await goodPage.Locator("#composer").IsDisabledAsync(), "positive-control-premature-ready");
        Need(await ClientEvidenceAsync(good) ==
            $"client=complete:client-bytes={Counters("D").Expected}:client-body=equal", "client-positive-control-mismatch");
        var reason = await ProbeAsync(bad.Failed.Task);
        var badClient = await ClientEvidenceAsync(bad);
        string? rawPhase = null;
        try { rawPhase = await badPage.Locator("#phase").TextContentAsync(new() { Timeout = 1000 }); } catch { }
        var badPhase = rawPhase is "idle" or "reading" or "protocol-complete" or "ui-ready" or "error" ? rawPhase : "other";
        // Keep the ordinary comparator's failure-event gate. The R3f version
        // experiment alone may admit the specifically observed Fetch/network
        // disagreement, never an arbitrary missing or contradictory witness.
        var failedSeen = bad.Failed.Task.IsCompleted;
        var finishedSeen = bad.Finished.Task.IsCompletedSuccessfully;
        var cdpFailed = bad.CdpFailure;
        var cdpFinished = bad.CdpFinished;
        var wire = Counters("E");
        var submitted = Volatile.Read(ref wire.Submitted);
        var shortAbort = wire.Expected == Encoding.UTF8.GetByteCount(Body("E")) &&
            submitted == Encoding.UTF8.GetByteCount(First("E")) && submitted < wire.Expected &&
            wire.WriteDisposition == "intentional-short-abort";
        var transportFailureObserved = reason == "observed" &&
            bad.Failed.Task.IsCompletedSuccessfully && !finishedSeen &&
            (!inspectR3f || (cdpFailed != "off" && cdpFailed != "not-observed" &&
                             cdpFinished == "not-observed"));
        var fetchFinishDisagreement = inspectR3f && allowFetchFinishDisagreement &&
            reason == "timeout" && !failedSeen && finishedSeen &&
            cdpFailed == "not-observed" && cdpFinished == "observed" &&
            badPhase == "error" && badClient == "client=fetch:client-bytes=0:client-body=no-eof";
        var disposition = !shortAbort ? "UNQUALIFIED" : transportFailureObserved ? "TRANSPORT_FAILURE" :
            fetchFinishDisagreement ? "FETCH_FAILURE_TRANSPORT_FINISHED" : "UNQUALIFIED";
        NegativeWitness = $"turn=E{WireEvidence(bad)}:pw-failed={reason}:pw-finished={(finishedSeen ? "observed" : "not-observed")}:cdp-failed={cdpFailed}:cdp-cancelled={bad.CdpCancelled}:cdp-finished={cdpFinished}:phase={badPhase}:{badClient}:e-disposition={disposition}";
        FailureStage = "wire-negative:" + NegativeWitness;
        Need(shortAbort && (transportFailureObserved || fetchFinishDisagreement), "negative-wire-control-not-failed");
        await WaitTextAsync(badPage.Locator("#phase"), "error");
        Need(await badPage.Locator("#composer").IsDisabledAsync(), "negative-control-ready");
        Need((await ClientEvidenceAsync(bad)).EndsWith(":client-body=no-eof", StringComparison.Ordinal),
            "client-abort-control-did-not-observe-reader-failure");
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

    private static async Task<string> RunCellAsync(IBrowser browser, ReleaseTreatment treatment, bool cdp,
        bool inspectAfterTransportFailure = false)
    {
        var cell = treatment.Name + (cdp ? "-cdp" : "-no-extra-cdp");
        FailureStage = "setup";
        WireCounters? wire = null;
        try
        {
            await using var fixture = new ProtocolDomOracle(treatment);
            wire = fixture.Counters("A");
            await using var context = await browser.NewContextAsync();
            var witness = fixture.Observe(await context.NewPageAsync(), "A");
            if (cdp) await fixture.AttachCdpAsync(witness);
            FailureStage = "navigation";
            await witness.Page.GotoAsync(new Uri(fixture._origin, "A/page").AbsoluteUri,
                new() { Timeout = 15000 });
            FailureStage = "first-visible";
            await WaitTextAsync(witness.Page.Locator("#first"), Text("A"));
            if (treatment.WaitForFirstVisible)
                Need(!witness.Finished.Task.IsCompleted, "held-completed-before-release");
            Need(await witness.Page.Locator("#composer").IsDisabledAsync(), "premature-ready");
            fixture._firstVisible.TrySetResult();

            FailureStage = "wire";
            string? transportFailure = null;
            string transport;
            try
            {
                transport = await fixture.VerifyBytesAsync(witness);
            }
            catch (InvalidOperationException) when (inspectAfterTransportFailure &&
                FailureStage.StartsWith("treatment-A-transport-finished:", StringComparison.Ordinal))
            {
                transportFailure = FailureStage;
                transport = ":" + transportFailure;
            }
            FailureStage = "protocol-state" + transport;
            await WaitTextAsync(witness.Page.Locator("#phase"), "protocol-complete");
            Need(await witness.Page.Locator("#composer").IsDisabledAsync(), "protocol-end-fabricated-ui-ready");
            var client = await ClientEvidenceAsync(witness);
            FailureStage = "client-bytes" + transport + ":" + client;
            Need(client == $"client=complete:client-bytes={wire.Expected}:client-body=equal", "client-body-mismatch");
            FailureStage = "render" + transport + ":" + client;
            await witness.Page.Locator("#render").ClickAsync(new() { Timeout = 3000 });
            await WaitTextAsync(witness.Page.Locator("#phase"), "ui-ready");
            await WaitTextAsync(witness.Page.Locator("#result"), Text("A"));
            Need(await witness.Page.Locator("#composer").IsEnabledAsync(), "render-not-observed");
            if (transportFailure is not null)
                return cell + "[fail:" + transportFailure + ":parser-render=pass:hold-ms=" + wire.HoldMilliseconds + "]";
            return cell + "[pass:hold-ms=" + wire.HoldMilliseconds + transport + ":" + client + "]";
        }
        catch
        {
            return cell + "[fail:" + FailureStage + ":hold-ms=" + (wire?.HoldMilliseconds ?? -1) + "]";
        }
    }

    private static async Task RunControlsAsync(IBrowser browser, bool inspectR3f = false, bool allowFetchFinishDisagreement = false)
    {
        // The preceding screen found that a second request was unnecessary
        // for the failure. Keep one request and the same no-store policy in
        // each fresh server/context while varying release and extra CDP.
        FailureStage = "controls";
        await using (var fixture = new ProtocolDomOracle())
        await using (var context = await browser.NewContextAsync())
        {
            await fixture.RunWireControlsAsync(context, inspectR3f, allowFetchFinishDisagreement);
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
            Need(await ClientEvidenceAsync(c) ==
                $"client=eof:client-bytes={fixture.Counters("C").Expected}:client-body=equal", "partial-client-byte-mismatch");
        }
    }

    internal static async Task<(string Immediate, string Held)> RunVersionBlockAsync(IBrowser browser, bool reverse, bool allowFetchFinishDisagreement)
    {
        NegativeWitness = null;
        await RunControlsAsync(browser, inspectR3f: true, allowFetchFinishDisagreement: allowFetchFinishDisagreement);
        await using (var fixture = new ProtocolDomOracle())
        await using (var context = await browser.NewContextAsync())
        {
            foreach (var turn in new[] { "F", "G" })
            {
                var witness = fixture.Observe(await context.NewPageAsync(), turn);
                FailureStage = "r3f-negative-navigation-" + turn;
                await witness.Page.GotoAsync(new Uri(fixture._origin, turn + "/page").AbsoluteUri,
                    new() { Timeout = 15000 });
                FailureStage = "r3f-negative-observation-" + turn;
                var failed = await ProbeAsync(witness.Failed.Task);
                var completed = await ProbeAsync(fixture.Completed(turn).Task);
                FailureStage += fixture.WireEvidence(witness) + ":negative-witness=" + failed + ":sc=" + completed;
                await WaitTextAsync(witness.Page.Locator("#phase"), "error");
                var wire = fixture.Counters(turn);
                Need(failed == "observed" && completed == "observed" && !witness.Finished.Task.IsCompleted &&
                     wire.Submitted == Encoding.UTF8.GetByteCount(First(turn)) && wire.Submitted < wire.Expected &&
                     await witness.Page.Locator("#composer").IsDisabledAsync() &&
                     await witness.Page.Locator("#render").IsDisabledAsync() &&
                     (await ClientEvidenceAsync(witness)).EndsWith(":client-body=no-eof", StringComparison.Ordinal),
                    "incomplete-response-negative-not-observed");
                if (turn == "F")
                {
                    Need(wire.WriteDisposition == "intentional-truncation" &&
                         witness.Failed.Task.Result is "length-mismatch" or "connection-closed" or "connection-reset",
                        "declared-length-truncation-not-observed");
                }
                else
                {
                    Need(wire.WriteDisposition == "cancelled" && Volatile.Read(ref wire.Aborted) == 1 &&
                         witness.Failed.Task.Result == "aborted" &&
                         await witness.Page.Locator("#diagnostic").GetAttributeAsync("data-explicit-abort") == "yes" &&
                         (await ClientEvidenceAsync(witness)) == $"client=read:client-bytes={wire.Submitted}:client-body=no-eof",
                        "page-abort-not-observed");
                }
                await witness.Page.CloseAsync();
            }
        }
        var held = new ReleaseTreatment("first-write-250", 250, false);
        if (reverse)
        {
            var heldResult = await RunCellAsync(browser, held, cdp: true, inspectAfterTransportFailure: true);
            return (await RunCellAsync(browser, Immediate, cdp: true), heldResult);
        }

        var immediateResult = await RunCellAsync(browser, Immediate, cdp: true);
        return (immediateResult, await RunCellAsync(browser, held, cdp: true, inspectAfterTransportFailure: true));
    }

    // The pinned fixed-157 executable can report a failed page Fetch while
    // both PW and CDP finish the underlying transport. Use the existing R3f
    // dual-witness negative only for an explicitly SHA+version-bound caller.
    // Other browsers keep the original strict failure-event control.
    public static async Task RunAsync(IBrowser browser, bool qualifiedFixedVersion = false)
    {
        NegativeWitness = null;
        if (qualifiedFixedVersion && browser.Version != ChromiumVersionOracle.PinnedFixedVersion)
            throw new InvalidOperationException("UNQUALIFIED_FIXED_BROWSER_VERSION");
        await RunControlsAsync(browser, inspectR3f: qualifiedFixedVersion,
            allowFetchFinishDisagreement: qualifiedFixedVersion);
        ReleaseTreatment[] treatments =
        [
            Immediate,
            new("first-write-250", 250, false),
            new("first-visible-250", 250, true),
            new("first-write-750", 750, false)
        ];
        // Run each treatment with and without the extra Network observer.
        // Reverse the full sequence in the second block to balance order.
        var sequence = treatments.SelectMany((treatment, index) =>
            new[] { (treatment, cdp: index % 2 == 0), (treatment, cdp: index % 2 != 0) }).ToArray();
        var cells = new List<string>();
        foreach (var (treatment, cdp) in sequence.Concat(sequence.Reverse()))
            cells.Add(await RunCellAsync(browser, treatment, cdp));
        FailureStage = "release-observer:" + string.Join("|", cells);
        Need(cells.All(cell => !cell.Contains("fail:", StringComparison.Ordinal)), "release-observer-cell-failed");
        Console.WriteLine("R3_PROTOCOL_DOM_ORACLE_PASS owned_loopback_http=true actual_browser=true release_observer_cells=16 " +
            "request_response_byte_pairs=18 short_abort_control=1 partial_ready_denied=1 raw_export=false native_host_attested=false");
    }

    public async ValueTask DisposeAsync()
    {
        _firstVisible.TrySetResult();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
