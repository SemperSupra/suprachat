using System.Diagnostics;
using System.Text.Json;

namespace SupraChat.WebViewProbe;

// All three fixture boundaries use this receipt clock. Engine events keep
// their own IDs and observed order.
internal sealed class PairedProtocolCapture(Guid session)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Observation> _events = [];

    internal void Record(string plane, string kind, object data)
    {
        lock (_events)
        {
            if (_events.Count >= 384) throw new InvalidOperationException("PROTOCOL_CAPTURE_LIMIT");
            _events.Add(new(_events.Count + 1, _clock.ElapsedTicks, plane, kind, JsonSerializer.SerializeToElement(data)));
        }
    }

    internal void Write(string path)
    {
        lock (_events)
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new
            {
                schema = "suprachat-paired-plaintext-protocol/v1",
                scope = "SYNTHETIC_LOOPBACK_ONLY",
                session,
                clock = "receiver_monotonic",
                tick_frequency = Stopwatch.Frequency,
                events = _events
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true });
        }
    }

    private sealed record Observation(int Sequence, long Ticks, string Plane, string Kind, JsonElement Data);
}
