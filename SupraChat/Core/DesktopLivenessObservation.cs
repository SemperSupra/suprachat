using System.Diagnostics;
using System.Text;
using Avalonia.Threading;

namespace SupraChat.Core;

internal enum DesktopRendererObservation
{
    Unobserved, Navigating, NavigationSucceeded, NavigationFailed,
    BrowserExited, RendererExited, RendererUnresponsive
}

internal readonly record struct DesktopRendererEvent(DesktopRendererObservation Kind, long ObservedAt)
{
    internal static DesktopRendererEvent Capture(DesktopRendererObservation kind) =>
        new(kind, Stopwatch.GetTimestamp());
}

// The dispatcher updates a memory snapshot. Only the background writer touches the diagnostic file.
internal sealed class DesktopLivenessObservation : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
    private const int SampleLimit = 240;
    private sealed record UiSample(int Sequence, long ObservedAt, DesktopRendererEvent Renderer);

    private readonly DispatcherTimer _timer;
    private UiSample _ui = new(0, 0, default);
    private volatile bool _stopped;

    internal static DesktopLivenessObservation? TryStart(string? path, Dispatcher dispatcher,
        Func<DesktopRendererEvent> readRenderer)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        return new(path, dispatcher, readRenderer);
    }

    private DesktopLivenessObservation(string path, Dispatcher dispatcher,
        Func<DesktopRendererEvent> readRenderer)
    {
        _timer = new(DispatcherPriority.Background, dispatcher) { Interval = Interval };
        _timer.Tick += (_, _) =>
            Volatile.Write(ref _ui, new(_ui.Sequence + 1, Stopwatch.GetTimestamp(), readRenderer()));
        _timer.Start();
        _ = Task.Run(() => WriteSamplesAsync(path, dispatcher));
    }

    private async Task WriteSamplesAsync(string path, Dispatcher dispatcher)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file, new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync(FormattableString.Invariant(
                $"suprachat-desktop-liveness/v2 {process.Id} {process.StartTime.ToUniversalTime().Ticks}"));
            using var clock = new PeriodicTimer(Interval);
            for (var seq = 1; seq <= SampleLimit && await clock.WaitForNextTickAsync(); seq++)
            {
                if (_stopped) break;
                var sample = Volatile.Read(ref _ui);
                await writer.WriteLineAsync(FormattableString.Invariant(
                    $"{seq} {sample.Sequence} {sample.ObservedAt} {sample.Renderer.ObservedAt} {sample.Renderer.Kind}"));
            }
        }
        catch { /* Optional evidence must never make desktop operation depend on the sink. */ }
        finally { dispatcher.Post(_timer.Stop); }
    }

    public void Dispose()
    {
        _stopped = true;
        _timer.Stop();
    }
}
