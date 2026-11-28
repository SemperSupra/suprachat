using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using SupraChat.Core;

namespace SupraChat;

public partial class InteractiveTerminalView
{
    private Window? _programDialog;

    private async void ElevatedShell_Click(object? sender, RoutedEventArgs e)
    {
        TerminalActionsButton.Flyout?.Hide();
        await StartSelectedProfileAsync(elevated: true);
    }

    private async void RunProgram_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _starting || _shell is not null || TopLevel.GetTopLevel(this) is not Window owner) return;
        TerminalActionsButton.Flyout?.Hide();
        if (_programDialog is { } existing) { existing.Activate(); return; }
        var executable = new TextBox { PlaceholderText = "Program name or absolute executable path" };
        var arguments = new TextBox
        {
            AcceptsReturn = true, MinHeight = 90, TextWrapping = TextWrapping.Wrap,
            PlaceholderText = "One argument per line; quotes are literal"
        };
        var directory = new TextBox { PlaceholderText = "Use the workspace's starting directory" };
        var elevated = new CheckBox
        {
            Content = OperatingSystem.IsWindows()
                ? "Open elevated in a separate Windows window" : "Request elevation through sudo in this terminal"
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var check = new Button { Content = "Check launch" };
        var start = new Button { Content = "Start program", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = _programDialog = new Window
        {
            Title = "Run a program", Width = Math.Min(660 * _preferences.InterfaceScale, Math.Max(340, owner.Bounds.Width - 32)),
            Height = Math.Min(560 * _preferences.InterfaceScale, Math.Max(360, owner.Bounds.Height - 32)),
            MinWidth = 320, MinHeight = 320, CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontSize = 14 * _preferences.InterfaceScale
        };
        var controls = new (Control Control, string Id, string Name)[]
        {
            (dialog, "Terminal.ProgramDialog", "Run a program"),
            (executable, "Terminal.ProgramExecutable", "Executable"),
            (arguments, "Terminal.ProgramArguments", "Arguments, one per line"),
            (directory, "Terminal.ProgramDirectory", "Starting directory"),
            (elevated, "Terminal.ProgramElevated", "Request operating system elevation"),
            (status, "Terminal.ProgramStatus", "Launch status"),
            (check, "Terminal.ProgramCheck", "Check launch"),
            (start, "Terminal.ProgramStart", "Start program"),
            (cancel, "Terminal.ProgramCancel", "Cancel")
        };
        foreach (var (control, id, name) in controls)
        { AutomationProperties.SetAutomationId(control, id); AutomationProperties.SetName(control, name); }
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var fields = new StackPanel { Spacing = 8, Margin = new Thickness(18) };
        fields.Children.Add(new TextBlock
        {
            Text = "Run any executable supported by this runtime. For pipelines or shell expressions, start a shell and type the command there.",
            TextWrapping = TextWrapping.Wrap
        });
        fields.Children.Add(new TextBlock { Text = "Executable" }); fields.Children.Add(executable);
        fields.Children.Add(new TextBlock { Text = "Arguments — one per line" }); fields.Children.Add(arguments);
        fields.Children.Add(new TextBlock { Text = "Starting directory" }); fields.Children.Add(directory);
        fields.Children.Add(elevated); fields.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(check); buttons.Children.Add(cancel); buttons.Children.Add(start); fields.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var generation = 0;
        var closed = false;
        (string Executable, string[] Arguments, string? Directory, Dictionary<string, string?>? Environment, bool Elevated) Capture()
        {
            var (workspaceDirectory, environment) = GetSettings?.Invoke() ?? (null, null);
            var args = string.IsNullOrEmpty(arguments.Text) ? [] : arguments.Text.Replace("\r\n", "\n").Split('\n');
            return (executable.Text?.Trim() ?? string.Empty, args,
                string.IsNullOrWhiteSpace(directory.Text) ? workspaceDirectory : directory.Text.Trim(),
                environment?.ToDictionary(pair => pair.Key, pair => (string?)pair.Value,
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal), elevated.IsChecked == true);
        }
        void Invalidate() { generation++; status.Text = string.Empty; }
        executable.TextChanged += (_, _) => Invalidate();
        arguments.TextChanged += (_, _) => Invalidate();
        directory.TextChanged += (_, _) => Invalidate();
        elevated.IsCheckedChanged += (_, _) => Invalidate();
        check.Click += async (_, _) =>
        {
            var captured = Capture(); var current = ++generation; check.IsEnabled = false;
            try
            {
                var plan = await Task.Run(() => TerminalLaunchPlanner.PlanProgram(captured.Executable, captured.Arguments,
                    captured.Directory, captured.Environment, captured.Elevated));
                if (!closed && current == generation)
                    status.Text = plan.CanStartEmbedded ? "Ready to start in this terminal. The program has not been launched."
                        : plan.CanHandoffElevated ? "Ready to request an elevated native window. Windows will handle consent."
                        : plan.BlockingReason ?? "This program cannot be started here.";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
            { if (!closed && current == generation) status.Text = "Could not validate this launch. Check the executable and directory."; }
            finally { if (!closed) check.IsEnabled = true; }
        };
        start.Click += async (_, _) =>
        {
            var captured = Capture();
            if (string.IsNullOrWhiteSpace(captured.Executable)) { status.Text = "Enter an executable."; executable.Focus(); return; }
            if (_closing || _starting || _shell is not null) { dialog.Close(); return; }
            dialog.Close();
            await StartLaunchAsync(() => TerminalLaunchPlanner.PlanProgram(captured.Executable, captured.Arguments,
                captured.Directory, captured.Environment, captured.Elevated), captured.Executable);
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => { closed = true; generation++; if (ReferenceEquals(_programDialog, dialog)) _programDialog = null; };
        dialog.Opened += (_, _) => executable.Focus();
        await dialog.ShowDialog(owner);
    }
}
