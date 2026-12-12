using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SupraChat.Core;

public sealed class FixtureApp : Application
{
    internal static string? DirectoryPath { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length != 1 || !Directory.Exists(args[0])) return 2;
        DirectoryPath = args[0];
        return AppBuilder.Configure<FixtureApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && DirectoryPath is { } root)
        {
            var window = new Window { Width = 260, Height = 140, Title = "SupraChat disposable liveness fixture" };
            desktop.MainWindow = window;
            var renderer = DesktopRendererEvent.Observe(DesktopRendererObservation.NavigationSucceeded);
            var observer = DesktopLivenessObservation.TryStart(
                Path.Combine(root, "samples.txt"), window.Dispatcher, () => renderer);
            var controls = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(100) };
            var blocked = false;
            long? rendererLossRequestedAt = null;
            controls.Tick += (_, _) =>
            {
                if (!blocked && File.Exists(Path.Combine(root, "stall")))
                {
                    blocked = true;
                    File.WriteAllText(Path.Combine(root, "stall-entered"), "");
                    // Fixture only. Deliberately stop the real dispatcher while leaving the worker alive.
                    Task.Run(async () =>
                    {
                        var wait = Stopwatch.StartNew();
                        while (wait.Elapsed < TimeSpan.FromSeconds(12) &&
                            !File.Exists(Path.Combine(root, "leave-stall")))
                            await Task.Delay(25);
                    }).GetAwaiter().GetResult();
                }
                if (renderer.Kind != DesktopRendererObservation.RendererExited &&
                    File.Exists(Path.Combine(root, "renderer-loss")))
                {
                    rendererLossRequestedAt ??= Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(rendererLossRequestedAt.Value) >= TimeSpan.FromMilliseconds(750))
                        renderer = DesktopRendererEvent.Observe(DesktopRendererObservation.RendererExited);
                }
                if (File.Exists(Path.Combine(root, "exit")))
                    desktop.Shutdown();
            };
            window.Closed += (_, _) => { controls.Stop(); observer?.Dispose(); };
            controls.Start();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
