using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SupraChat.WebViewIntegrationProbe;

var checks = new List<string>();
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    checks.Add(name);
}

async Task WaitAsync(Func<bool> predicate)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (!predicate()) await Task.Delay(10, deadline.Token);
}

async Task<TcpClient> ConnectAsync(int port)
{
    var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(2));
    return client;
}

async Task<string> RequestAsync(LoopbackFixture fixture, string request)
{
    using var client = await ConnectAsync(fixture.Port);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var stream = client.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
    using var reader = new StreamReader(stream, Encoding.UTF8);
    try { return await reader.ReadToEndAsync(deadline.Token); }
    catch (IOException) { return ""; } // A rejected complete request may be reset while unread bytes remain.
}

string Request(LoopbackFixture fixture, string path = "/suprachat-vm-fixture/first", string method = "GET") =>
    $"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{fixture.Port}\r\n\r\n";

try
{
    // Regress the actual failure mechanism: open an accepted idle TCP socket before
    // making a real request. A serial read loop cannot answer until the idle socket
    // closes or its (previously absent) deadline expires.
    await using (var fixture = new LoopbackFixture(TimeSpan.FromSeconds(2)))
    {
        using var speculative = await ConnectAsync(fixture.Port);
        await WaitAsync(() => fixture.Observe().ActiveClients == 1);
        var watch = Stopwatch.StartNew();
        var response = await RequestAsync(fixture, Request(fixture));
        Check(response.StartsWith("HTTP/1.1 200 OK\r\n") && response.Contains("Owned loopback fixture"), "navigation_answers_with_prior_idle_client");
        Check(watch.Elapsed < TimeSpan.FromSeconds(1) && fixture.Observe().RequestDeadlineExpirations == 0,
            "navigation_does_not_wait_for_idle_deadline");
        Check(fixture.Observe().PeakActiveClients == 2, "real_concurrent_clients_observed");
        Check((await RequestAsync(fixture, Request(fixture, "/unmatched"))).Contains("Owned loopback fixture"), "negative_canary_route_remains_reachable");
        Check((await RequestAsync(fixture, Request(fixture, "/favicon.ico"))).StartsWith("HTTP/1.1 404"), "unowned_route_not_served_as_fixture");
        Check(!(await RequestAsync(fixture, Request(fixture, method: "HEAD"))).Contains("Owned loopback fixture"), "head_does_not_send_body");
        Check(await RequestAsync(fixture, "GET /suprachat-vm-fixture/first HTTP/1.1\r\nHost: example.invalid\r\n\r\n") == "", "wrong_host_refused");
        Check(await RequestAsync(fixture, Request(fixture, method: "POST")) == "", "body_bearing_method_refused");
        await fixture.DisposeAsync();
        var closed = fixture.Observe();
        Check(closed.AcceptLoopStopped && closed.OwnedClientsDrained && closed.ActiveClients == 0, "dispose_drains_idle_clients");
        await fixture.DisposeAsync();
        Check(fixture.Observe().OwnedClientsDrained, "dispose_is_idempotent");
    }
    await using (var fixture = new LoopbackFixture(TimeSpan.FromMilliseconds(250)))
    {
        using var idle = await ConnectAsync(fixture.Port);
        await WaitAsync(() => fixture.Observe().RequestDeadlineExpirations == 1);
        Check(fixture.Observe().ActiveClients == 0, "idle_read_has_absolute_deadline");
        Check((await RequestAsync(fixture, Request(fixture))).StartsWith("HTTP/1.1 200"), "timeout_does_not_stop_accept_loop");
        using var partial = await ConnectAsync(fixture.Port);
        await partial.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /suprachat-vm-fixture/slow HTTP/1.1\r\nHost:"));
        await WaitAsync(() => fixture.Observe().RequestDeadlineExpirations == 2);
        Check(fixture.Observe().ActiveClients == 0, "partial_header_has_absolute_deadline");
        Check(await RequestAsync(fixture, "GET /" + new string('a', LoopbackFixture.RequestLineLimit) + " HTTP/1.1\r\n\r\n") == "", "oversized_request_line_refused");
        Check(await RequestAsync(fixture, $"GET /unmatched HTTP/1.1\r\nHost: 127.0.0.1:{fixture.Port}\r\nX-Bounded: " + new string('a', LoopbackFixture.HeaderLimit) + "\r\n\r\n") == "", "oversized_header_refused");
        Check(fixture.Observe().HeaderLimitRejections == 2, "bounded_header_rejections_observed");
    }
    await using (var fixture = new LoopbackFixture(TimeSpan.FromSeconds(2)))
    {
        var clients = new List<TcpClient>();
        try
        {
            for (var index = 0; index < LoopbackFixture.ClientLimit; index++)
            {
                clients.Add(await ConnectAsync(fixture.Port));
                var count = index + 1;
                await WaitAsync(() => fixture.Observe().ActiveClients == count);
            }
            using var extra = await ConnectAsync(fixture.Port);
            await WaitAsync(() => fixture.Observe().RejectedAtCapacity == 1);
            Check(fixture.Observe().PeakActiveClients == LoopbackFixture.ClientLimit, "active_client_budget_enforced");
            clients[0].Dispose();
            await WaitAsync(() => fixture.Observe().ActiveClients < LoopbackFixture.ClientLimit);
            Check((await RequestAsync(fixture, Request(fixture))).StartsWith("HTTP/1.1 200"), "capacity_returns_after_client_close");
        }
        finally { foreach (var client in clients) client.Dispose(); }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { schema = "suprachat-loopback-fixture-checks/v1", passed = true, checks,
        evidence = "ACTUAL_LOOPBACK_TCP", native_browser_qualified = false, production_admitted = false }));
    return 0;
}
catch (Exception error)
{
    Console.WriteLine(JsonSerializer.Serialize(new { schema = "suprachat-loopback-fixture-checks/v1", passed = false,
        completed_checks = checks, failure_type = error.GetType().Name,
        evidence = "ACTUAL_LOOPBACK_TCP", native_browser_qualified = false, production_admitted = false }));
    return 1;
}
