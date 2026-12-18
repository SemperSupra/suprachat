using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace SupraChat.WebViewProbe;

internal sealed class FixtureServer : IAsyncDisposable
{
    public const string Sentinel = "synthetic-private-sentinel-51";
    private const string PairedRequestBody = "paired-action/v1";
    private readonly WebApplication _app;
    private readonly PairedProtocolCapture? _pairedProtocol;
    private readonly ConcurrentDictionary<string, int> _requests = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _firstChunkAcks = new();
    private readonly Guid _pairedAttempt = Guid.NewGuid();
    private int _pairedActionAccepted;
    public Uri Origin { get; }
    public string Nonce { get; } = Guid.NewGuid().ToString("N");
    public Uri? ForeignRedirectTarget { get; set; }

    public FixtureServer(PairedProtocolCapture? pairedProtocol = null)
    {
        _pairedProtocol = pairedProtocol;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(ServeAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        Origin = new Uri(_app.Urls.Single().TrimEnd('/') + "/");
    }

    public Uri Page(string session, string phase, bool retain = false) => new(Origin, $"{Nonce}/{session}/{phase}/page?private={Sentinel}&retain={(retain ? 1 : 0)}");
    public Uri ManualPage(string session) => new(Origin, $"{Nonce}/{session}/observed/page?manual=1");
    public Uri PairedPage() => new(Origin, $"{Nonce}/a/observed/paired-page");
    public Uri ComposerPage() => new(Origin, $"{Nonce}/a/observed/composer-page");
    public Guid? AcceptedPairedAttempt => Volatile.Read(ref _pairedActionAccepted) == 1 ? _pairedAttempt : null;
    public int Count(string session, string phase, string route) => _requests.GetValueOrDefault($"{session}/{phase}/{route}");

    private async Task ServeAsync(HttpContext context)
    {
        try
        {
            var parts = context.Request.Path.Value!.Trim('/').Split('/');
            if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || parts.Length != 4 ||
                parts[0] != Nonce || parts[1] is not ("a" or "b") || parts[2] is not ("observed" or "detached"))
            {
                context.Response.StatusCode = 404;
                return;
            }
            var route = parts[3];
            _requests.AddOrUpdate(string.Join('/', parts.Skip(1)), 1, (_, count) => count + 1);
            context.Response.Headers["Cache-Control"] = "no-store";
            switch (route)
            {
                case "paired-page" when parts[1] == "a" && parts[2] == "observed":
                    context.Response.ContentType = "text/html";
                    context.Response.Headers["Content-Security-Policy"] =
                        "default-src 'none'; script-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'";
                    await WriteAsync(context, PairedHtml);
                    break;
                case "composer-page" when parts[1] == "a" && parts[2] == "observed":
                    context.Response.ContentType = "text/html";
                    context.Response.Headers["Content-Security-Policy"] =
                        "default-src 'none'; script-src 'none'; base-uri 'none'; form-action 'none'";
                    await WriteAsync(context, """
                        <!doctype html><title>composer-ready</title>
                        <article data-message-author-role="assistant">Older reply</article>
                        <article data-message-author-role="assistant">Latest visible reply</article>
                        <article data-message-author-role="assistant" hidden>Hidden reply</article>
                        <article data-message-author-role="user">A newer user message</article>
                        <form><div id="prompt-textarea" contenteditable="true"
                          aria-label="Synthetic prompt"><p><br></p></div><button>Send</button></form>
                        """);
                    break;
                case "paired-action" when parts[1] == "a" && parts[2] == "observed":
                    await ServePairedActionAsync(context);
                    break;
                case "redirect-page":
                    context.Response.ContentType = "text/html";
                    context.Response.Headers["Content-Security-Policy"] =
                        $"default-src 'none'; script-src 'unsafe-inline'; connect-src 'self' {ForeignRedirectTarget?.GetLeftPart(UriPartial.Authority)}";
                    await WriteAsync(context, "<!doctype html><title>redirect-pending</title><script>fetch('redirect').then(async r=>{await r.text();document.title=r.status===201?'redirect-complete':'fixture-failed'}).catch(()=>document.title='fixture-failed')</script>");
                    break;
                case "redirect":
                    if (ForeignRedirectTarget is null) { context.Response.StatusCode = 404; break; }
                    context.Response.Redirect(ForeignRedirectTarget.AbsoluteUri);
                    break;
                case "foreign":
                    context.Response.Headers["Access-Control-Allow-Origin"] = "*";
                    context.Response.StatusCode = 201;
                    await WriteAsync(context, "synthetic-foreign-origin");
                    break;
                case "page":
                    context.Response.ContentType = "text/html";
                    context.Response.Headers["Content-Security-Policy"] =
                        $"default-src 'none'; script-src 'unsafe-inline'; connect-src 'self' ws://127.0.0.1:{Origin.Port}; base-uri 'none'; form-action 'none'";
                    await WriteAsync(context, PageHtml);
                    break;
                case "stream":
                case "events":
                    var ack = route == "stream" ? _firstChunkAcks.GetOrAdd(parts[1] + "/" + parts[2], _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)) : null;
                    context.Response.ContentType = "text/event-stream";
                    if (route == "stream")
                        context.Response.ContentLength = Encoding.UTF8.GetByteCount($"data: {Sentinel}-one\n\ndata: {Sentinel}-two\n\n");
                    await WriteAsync(context, $"data: {Sentinel}-one\n\n");
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    if (ack is not null) await ack.Task.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted);
                    else await Task.Delay(80, context.RequestAborted);
                    await WriteAsync(context, $"data: {Sentinel}-two\n\n");
                    break;
                case "ack":
                    if (context.Request.Method != "POST" || !_firstChunkAcks.TryGetValue(parts[1] + "/" + parts[2], out var firstChunk))
                        context.Response.StatusCode = 404;
                    else { firstChunk.TrySetResult(); context.Response.StatusCode = 204; }
                    break;
                case "cancel":
                    await WriteAsync(context, "ready");
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await Task.Delay(1000, context.RequestAborted);
                    await WriteAsync(context, Sentinel);
                    break;
                case "socket":
                    using (var socket = await context.WebSockets.AcceptWebSocketAsync())
                    {
                        var data = new byte[256];
                        var result = await socket.ReceiveAsync(new ArraySegment<byte>(data), context.RequestAborted);
                        await socket.SendAsync(new ArraySegment<byte>(data, 0, result.Count), WebSocketMessageType.Text, true, context.RequestAborted);
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "fixture-complete", context.RequestAborted);
                    }
                    break;
                default:
                    context.Response.StatusCode = 404;
                    break;
            }
        }
        catch (Exception) { /* Fixture disconnect/cancellation has no raw error output. */ }
    }

    private async Task ServePairedActionAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = 405;
            return;
        }
        var buffer = new byte[PairedRequestBody.Length];
        if (context.Request.ContentLength != buffer.Length)
        {
            context.Response.StatusCode = 400;
            return;
        }
        await context.Request.Body.ReadExactlyAsync(buffer, context.RequestAborted);
        var body = Encoding.UTF8.GetString(buffer);
        if (!string.Equals(body, PairedRequestBody, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 400;
            return;
        }
        // The recorded route intentionally omits the private fixture nonce.
        var transaction = Guid.NewGuid();
        _pairedProtocol?.Record("webui", "http.request", new { transaction, method = "POST", route = "paired-action", body });
        var accepted = Interlocked.CompareExchange(ref _pairedActionAccepted, 1, 0) == 0;
        context.Response.StatusCode = accepted ? 200 : 409;
        var reply = accepted ? _pairedAttempt.ToString("N") : string.Empty;
        _pairedProtocol?.Record("webui", "http.response.issued", new { transaction, status = context.Response.StatusCode, body = reply });
        if (!accepted) return;
        context.Response.ContentType = "text/plain";
        await WriteAsync(context, reply);
    }

    private Task WriteAsync(HttpContext context, string text) =>
        context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), context.RequestAborted).AsTask();

    private const string PairedHtml = """
        <!doctype html><title>paired-ready</title>
        <button id="paired-action" type="button">Record fixture action</button>
        <output id="paired-result" aria-live="polite"></output>
        <script>
        document.querySelector('#paired-action').addEventListener('click', async () => {
          try {
            const response = await fetch('paired-action', {method:'POST', body:'paired-action/v1'});
            const result = await response.text();
            document.querySelector('#paired-result').textContent = response.ok ? result : '';
            document.title = response.ok ? 'paired-accepted' : 'paired-refused';
          } catch { document.title = 'fixture-failed'; }
        });
        </script>
        """;

    private const string PageHtml = """
        <!doctype html><html><head><title>SupraChat synthetic WebView probe</title></head>
        <body><h1>Synthetic fixture only</h1><p>No ChatGPT sign-in or real traffic.</p><script>
        window.runFixture = async () => {
          try {
            const stream = fetch('stream?private=synthetic-private-sentinel-51', {
              headers: {'X-Synthetic-Private': 'synthetic-private-sentinel-51'}
            }).then(async r => { const reader = r.body.getReader(); let body = '';
              if (new URLSearchParams(location.search).get('retain') === '1') globalThis.__fixtureRetained = {r, reader};
              const decoder = new TextDecoder();
              let acknowledged = false;
              for (;;) { const v = await reader.read(); if (v.done) break; body += decoder.decode(v.value, {stream:true});
                if (!acknowledged) { const ack = await fetch('ack', {method:'POST'}); if (!ack.ok) throw Error('fixture'); acknowledged = true; } }
              body += decoder.decode();
              if (body !== 'data: synthetic-private-sentinel-51-one\n\ndata: synthetic-private-sentinel-51-two\n\n') throw Error('fixture'); });
            const events = new Promise((resolve, reject) => { const s = new EventSource('events');
              let count = 0; s.onmessage = () => { if (++count === 2) { s.close(); resolve(); } };
              s.onerror = () => { s.close(); reject(Error('fixture')); }; });
            const ws = new Promise((resolve, reject) => { const u = new URL('socket', location.href); u.protocol = 'ws:';
              const s = new WebSocket(u); s.onopen = () => s.send('synthetic-private-sentinel-51');
              s.onmessage = e => { if (e.data !== 'synthetic-private-sentinel-51') reject(Error('fixture')); else { s.close(); resolve(); } };
              s.onerror = reject; });
            const cancel = (async () => { const c = new AbortController();
              const r = await fetch('cancel', {signal:c.signal}); const reader = r.body.getReader();
              await reader.read(); c.abort(); try { await reader.read(); } catch {} })();
            await Promise.all([stream, events, ws, cancel]);
            document.title = 'fixture-complete-' + location.pathname.split('/')[3];
          } catch { document.title = 'fixture-failed'; }
        };
        if (new URLSearchParams(location.search).get('manual') !== '1') window.runFixture();
        else document.title = 'fixture-ready';
        </script></body></html>
        """;

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
