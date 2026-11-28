using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SupraChat.WebViewIntegrationProbe;

internal sealed class LoopbackFixtureDiagnostics
{
    public int AcceptedClients { get; init; }
    public int CompletedRequests { get; init; }
    public int FixtureDocumentsServed { get; init; }
    public int RejectedAtCapacity { get; init; }
    public int RequestDeadlineExpirations { get; init; }
    public int HeaderLimitRejections { get; init; }
    public int InvalidRequestRejections { get; init; }
    public int ActiveClients { get; init; }
    public int PeakActiveClients { get; init; }
    public bool AcceptLoopStopped { get; init; }
    public bool OwnedClientsDrained { get; init; }
}

// A real browser can open speculative idle connections before its navigation request.
// Keep accepting independently, while bounding both live clients and each request's
// complete header/read/write lifetime. No request text or URLs leave this fixture.
internal sealed class LoopbackFixture : IAsyncDisposable
{
    internal const int ClientLimit = 8;
    internal const int HeaderLimit = 8192;
    internal const int RequestLineLimit = 4096;
    private static readonly byte[] Body = Encoding.UTF8.GetBytes(
        "<!doctype html><html><head><title>SupraChat synthetic native fixture</title></head><body>Owned loopback fixture</body></html>");
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _handlers = new();
    private readonly TimeSpan _requestDeadline;
    private readonly Task _acceptLoop;
    private int _accepted, _completed, _documents, _capacity, _timeouts, _headers, _invalid, _active, _peak;
    private bool _stopped, _drained;
    private Task? _disposeTask;
    private readonly object _disposeGate = new();

    internal int Port { get; }
    internal Uri Uri(string path) => new($"http://127.0.0.1:{Port}{path}");

    internal LoopbackFixture(TimeSpan? requestDeadline = null)
    {
        _requestDeadline = requestDeadline ?? TimeSpan.FromSeconds(2);
        if (_requestDeadline < TimeSpan.FromMilliseconds(50) || _requestDeadline > TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(requestDeadline));
        _listener.Start(ClientLimit * 2);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptAsync();
    }

    internal LoopbackFixtureDiagnostics Observe() => new()
    {
        AcceptedClients = Volatile.Read(ref _accepted), CompletedRequests = Volatile.Read(ref _completed),
        FixtureDocumentsServed = Volatile.Read(ref _documents),
        RejectedAtCapacity = Volatile.Read(ref _capacity), RequestDeadlineExpirations = Volatile.Read(ref _timeouts),
        HeaderLimitRejections = Volatile.Read(ref _headers), InvalidRequestRejections = Volatile.Read(ref _invalid),
        ActiveClients = Volatile.Read(ref _active), PeakActiveClients = Volatile.Read(ref _peak),
        AcceptLoopStopped = _stopped, OwnedClientsDrained = _drained
    };

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_closed.Token).ConfigureAwait(false);
                var id = Interlocked.Increment(ref _accepted);
                if (Volatile.Read(ref _active) >= ClientLimit)
                {
                    Interlocked.Increment(ref _capacity);
                    client.Dispose();
                    continue;
                }
                _clients[id] = client;
                var active = Interlocked.Increment(ref _active);
                // Only this accept loop increments active, so peak needs no CAS loop.
                if (active > Volatile.Read(ref _peak)) Volatile.Write(ref _peak, active);
                var task = ServeClientAsync(client);
                _handlers[id] = task;
                _ = task.ContinueWith(_ =>
                {
                    _handlers.TryRemove(id, out var ignoredTask);
                    _clients.TryRemove(id, out var ignoredClient);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_closed.IsCancellationRequested) { }
        catch (SocketException) when (_closed.IsCancellationRequested) { }
        finally { _stopped = true; }
    }

    private async Task ServeClientAsync(TcpClient client)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token))
        {
            deadline.CancelAfter(_requestDeadline);
            try
            {
                var stream = client.GetStream();
                var request = await ReadHeaderAsync(stream, deadline.Token).ConfigureAwait(false);
                if (request is null) return;
                var lines = request.Split("\r\n", StringSplitOptions.None);
                var first = lines[0].Split(' ');
                var host = $"Host: 127.0.0.1:{Port}";
                if (first.Length != 3 || first[0] is not ("GET" or "HEAD") ||
                    first[2] != "HTTP/1.1" || lines.Count(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) != 1 ||
                    !lines.Any(line => string.Equals(line, host, StringComparison.OrdinalIgnoreCase)) ||
                    lines.Any(line => line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) ||
                                      line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)))
                {
                    Interlocked.Increment(ref _invalid);
                    return;
                }
                var found = first[1].StartsWith("/suprachat-vm-fixture/", StringComparison.Ordinal) || first[1] == "/unmatched";
                var body = found ? Body : Array.Empty<byte>();
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
                if (first[0] == "GET") await stream.WriteAsync(body, deadline.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _completed);
                if (found && first[0] == "GET") Interlocked.Increment(ref _documents);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (!_closed.IsCancellationRequested) Interlocked.Increment(ref _timeouts);
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException) { }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        var bytes = new byte[HeaderLimit];
        var count = 0;
        var firstLineEnded = false;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count, 1), token).ConfigureAwait(false);
            if (read == 0) return null;
            if (bytes[count] > 127 || bytes[count] == 0)
            {
                Interlocked.Increment(ref _invalid);
                return null;
            }
            count++;
            if (!firstLineEnded && count >= 2 && bytes[count - 2] == 13 && bytes[count - 1] == 10)
                firstLineEnded = true;
            if (!firstLineEnded && count >= RequestLineLimit) break;
            if (count >= 4 && bytes[count - 4] == 13 && bytes[count - 3] == 10 && bytes[count - 2] == 13 && bytes[count - 1] == 10)
                return Encoding.ASCII.GetString(bytes, 0, count);
        }
        Interlocked.Increment(ref _headers);
        return null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_disposeTask ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        _closed.Cancel();
        _listener.Stop();
        await _acceptLoop.ConfigureAwait(false);
        foreach (var client in _clients.Values) client.Dispose();
        await Task.WhenAll(_handlers.Values).ConfigureAwait(false);
        _drained = Volatile.Read(ref _active) == 0;
        _closed.Dispose();
    }
}
