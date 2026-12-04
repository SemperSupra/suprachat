using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

internal static class Program
{
    internal static string Arm { get; private set; } = "";
    private static string _receipt = "";

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            args.Length != 2 || args[0] is not ("keep" or "early" or "ready"))
            return 4;

        Arm = args[0];
        _receipt = Path.GetFullPath(args[1]);
        try
        {
            return AppBuilder.Configure<FixtureApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception exception)
        {
            var abort = false;
            for (Exception? current = exception; current is not null; current = current.InnerException)
                abort |= unchecked((uint)current.HResult) == 0x80004004;
            Mark(abort ? "FatalAbort" : "FatalOther");
            return 70;
        }
    }

    internal static void Mark(string value) => File.AppendAllLines(_receipt, [value]);
}

internal sealed class FixtureApp : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            throw new InvalidOperationException();

        var web = new NativeWebView { Source = new Uri("about:blank") };
        var panel = new Panel();
        var window = new Window { Width = 480, Height = 320, Content = panel };
        var treatmentApplied = false;
        var navigationSeen = false;
        void Detach()
        {
            if (treatmentApplied)
                return;
            treatmentApplied = true;
            Program.Mark(navigationSeen ? "DetachAfterNavigation" : "DetachBeforeNavigation");
            panel.Children.Remove(web);
        }

        web.DetachedFromVisualTree += (_, _) => Program.Mark("VisualDetached");
        web.EnvironmentRequested += (_, _) =>
        {
            Program.Mark("EnvironmentRequested");
            if (Program.Arm == "early")
                Dispatcher.UIThread.Post(Detach);
        };
        web.NavigationCompleted += (_, arguments) =>
        {
            Program.Mark(arguments.IsSuccess ? "NavigationSucceeded" : "NavigationFailed");
            if (!arguments.IsSuccess)
                return;
            navigationSeen = true;
            if (Program.Arm == "ready")
                Dispatcher.UIThread.Post(Detach);
        };
        window.Opened += (_, _) =>
        {
            DispatcherTimer.RunOnce(() =>
            {
                Program.Mark("ObservationComplete");
                desktop.Shutdown();
            }, TimeSpan.FromSeconds(8));
        };
        panel.Children.Add(web);
        desktop.MainWindow = window;
        base.OnFrameworkInitializationCompleted();
    }
}
