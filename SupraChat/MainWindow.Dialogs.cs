using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SupraChat.Core;

namespace SupraChat;

public partial class MainWindow
{
    private readonly HashSet<Guid> _closingWorkspaces = new();

    private void RestoreWorkspaceActionFocus(PairedChatSession session, Control action, int generation)
    {
        if (generation == _paneFocusRequest && ReferenceEquals(_activeChatSession, session) &&
            ReferenceEquals(RootTabs.SelectedItem, WorkspaceTab)) action.Focus();
    }

    private Window CreateWorkspaceDialog(string title, Control content, Control buttons)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(20) };
        var scroll = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        grid.Children.Add(scroll);
        Grid.SetRow(buttons, 1);
        buttons.Margin = new Thickness(0, 16, 0, 0);
        grid.Children.Add(buttons);
        return new Window
        {
            Title = title, Width = Math.Min(640, Math.Max(320, Bounds.Width - 48)),
            Height = Math.Min(620, Math.Max(300, Bounds.Height - 48)),
            MinWidth = 320, MinHeight = 240, CanResize = true, FontSize = FontSize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = grid
        };
    }

    private static WrapPanel DialogButtons(Button primary, Button cancel) => new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 6,
        // macOS and GNOME place the affirmative action at the trailing edge.
        Children = { OperatingSystem.IsWindows() ? primary : cancel, OperatingSystem.IsWindows() ? cancel : primary }
    };

    private async void CloseWorkspace_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeChatSession is not { } closing || _pairedChatSessions.Count < 2) return;
        if (_closingWorkspaces.Contains(closing.Settings.Id)) return;
        var focusGeneration = _paneFocusRequest;
        var confirm = new Button { Content = "Close workspace" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        // No destructive default: Enter in the dialog does not close a running workspace.
        var content = new TextBlock
        {
            Text = $"Close “{closing.Settings.Name}”? Its terminal will stop, and this workspace's local drafts and scrollback will be cleared. Your ChatGPT conversations remain in ChatGPT.",
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateWorkspaceDialog($"Close {closing.Settings.Name}?", content, DialogButtons(confirm, cancel));
        dialog.Height = Math.Min(dialog.Height, 300 * Math.Min(_accessibilityPreferences.InterfaceScale, 1.5));
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        if (!await dialog.ShowDialog<bool>(this))
        {
            RestoreWorkspaceActionFocus(closing, CloseWorkspaceButton, focusGeneration);
            return;
        }
        if (!_closingWorkspaces.Add(closing.Settings.Id)) return;
        var workbenchEnabled = closing.Workbench.IsEnabled;
        var terminalEnabled = closing.TerminalDock.IsEnabled;
        var webViewEnabled = closing.WebView.IsEnabled;
        var removed = false;
        // The close confirmation covers the current drafts. Freeze only that
        // target so text cannot change while its asynchronous stop is pending.
        closing.Workbench.IsEnabled = false;
        closing.TerminalDock.IsEnabled = false;
        closing.WebView.IsEnabled = false;
        CloseWorkspaceButton.IsEnabled = false;
        WorkspaceStatus.Text = $"Stopping the terminal for {closing.Settings.Name}…";
        try
        {
            try
            {
                await closing.Workbench.StopForApplicationCloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception)
            {
                if (!_windowClosed)
                    WorkspaceStatus.Text = $"Could not confirm that the terminal for {closing.Settings.Name} stopped. The workspace and its drafts remain open. Retry Close workspace when ready.";
                return;
            }
            if (_windowClosed) return;
            var index = _pairedChatSessions.IndexOf(closing);
            if (index < 0 || _pairedChatSessions.Count < 2) return;
            var next = _pairedChatSessions[index == _pairedChatSessions.Count - 1 ? index - 1 : index + 1];
            if (ReferenceEquals(_activeChatSession, closing))
            {
                ChatSessionTabs.SelectedItem = next.Tab;
                SelectChatSession(next);
            }
            closing.Workbench.DraftReviewRequested -= closing.DraftReviewHandler;
            closing.Workbench.FocusRegionRequested -= closing.FocusRegionHandler;
            closing.Workbench.CloseWorkspace();
            ClosePageInspector(closing);
            closing.WebView.NavigationCompleted -= ChatView_NavigationCompleted;
            closing.WebView.EnvironmentRequested -= ChatView_EnvironmentRequested;
            ChatWebViews.Children.Remove(closing.WebView);
            ChatTerminalHost.Children.Remove(closing.TerminalDock);
            _pairedChatSessions.Remove(closing);
            removed = true;
            ChatSessionTabs.Items.Remove(closing.Tab);
            SaveWorkspaceLayout();
            if (ReferenceEquals(_activeChatSession, next) && ReferenceEquals(RootTabs.SelectedItem, WorkspaceTab)) next.Tab.Focus();
        }
        finally
        {
            if (!removed && !_windowClosed && _pairedChatSessions.Contains(closing))
            {
                closing.Workbench.IsEnabled = workbenchEnabled;
                closing.TerminalDock.IsEnabled = terminalEnabled;
                closing.WebView.IsEnabled = webViewEnabled;
            }
            _closingWorkspaces.Remove(closing.Settings.Id);
            if (!_windowClosed) CloseWorkspaceButton.IsEnabled = _pairedChatSessions.Count > 1;
        }
    }

    private async void WorkspaceSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeChatSession is not { } session) return;
        if (_closingWorkspaces.Contains(session.Settings.Id))
        {
            WorkspaceStatus.Text = $"{session.Settings.Name} is closing. Wait for its terminal to stop, or choose another workspace before opening settings.";
            return;
        }
        var focusGeneration = _paneFocusRequest;
        var name = new TextBox { Text = session.Settings.Name, MaxLength = 80 };
        var project = new TextBox { Text = session.Settings.ProjectUrl };
        var issue = new TextBox { Text = session.Settings.DurableIssue, MaxLength = 250 };
        var directory = new TextBox { Text = session.Settings.StartupDirectory };
        var environment = new TextBox
        {
            AcceptsReturn = true, MinHeight = 90, TextWrapping = TextWrapping.Wrap,
            Text = string.Join(Environment.NewLine, session.Settings.EnvironmentOverrides?.Select(pair => $"{pair.Key}={pair.Value}") ?? [])
        };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        feedback.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.TextProperty)
                feedback.IsVisible = !string.IsNullOrWhiteSpace(feedback.Text);
        };
        AutomationProperties.SetAutomationId(feedback, "Workspace.SettingsFeedback");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var save = new Button { Content = "Save", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var form = new StackPanel { Spacing = 8 };
        foreach (var (label, input) in new[]
        {
            ("Workspace name", name), ("ChatGPT project link (optional)", project),
            ("Durable issue link or owner/repo#number (optional)", issue),
            ("Terminal startup directory (optional)", directory),
            ("Environment overrides, one NAME=value per line (no secrets)", environment)
        })
        {
            var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(input, label);
            AutomationProperties.SetLabeledBy(input, text);
            form.Children.Add(text);
            form.Children.Add(input);
        }
        var browse = new Button { Content = "Choose directory…", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(browse, "Choose terminal startup directory");
        form.Children.Insert(form.Children.IndexOf(directory) + 1, browse);
        form.Children.Add(new TextBlock { Text = "Terminal changes apply to the next shell you start. Do not save passwords or tokens here.", TextWrapping = TextWrapping.Wrap });
        var footer = new StackPanel { Spacing = 8, Children = { feedback, DialogButtons(save, cancel) } };
        var dialog = CreateWorkspaceDialog($"Settings for {session.Settings.Name}", form, footer);
        dialog.Opened += (_, _) => name.Focus();
        cancel.Click += (_, _) => dialog.Close();
        browse.Click += async (_, _) =>
        {
            if (!dialog.StorageProvider.CanPickFolder)
            {
                feedback.Text = "A folder picker is unavailable. Enter an absolute directory path.";
                directory.Focus();
                return;
            }
            browse.IsEnabled = false;
            try
            {
                var folders = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Terminal startup directory", AllowMultiple = false
                });
                if (dialog.IsVisible && folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                    directory.Text = path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { feedback.Text = "Could not open the folder picker. Enter the directory path instead."; }
            finally { browse.IsEnabled = true; if (dialog.IsVisible) directory.Focus(); }
        };
        void Invalid(TextBox input, string message)
        {
            feedback.Text = message;
            AutomationProperties.SetHelpText(input, message);
            input.Focus();
        }
        save.Click += (_, _) =>
        {
            var title = name.Text?.Trim();
            var projectText = project.Text?.Trim();
            var projectAddress = PairedWorkspaceLayout.ProjectAddress(projectText);
            var issueLocator = PairedWorkspaceLayout.IssueLocator(issue.Text);
            var startup = directory.Text?.Trim();
            if (string.IsNullOrWhiteSpace(title)) { Invalid(name, "Enter a workspace name."); return; }
            if (!string.IsNullOrEmpty(projectText) && projectAddress is null)
            { Invalid(project, "Paste the project homepage link from ChatGPT, with no query or fragment."); return; }
            if (!string.IsNullOrWhiteSpace(issue.Text) && issueLocator is null)
            { Invalid(issue, "Enter a GitHub issue link or owner/repo#number."); return; }
            if (!string.IsNullOrEmpty(startup) && (!Path.IsPathFullyQualified(startup) || !Directory.Exists(startup)))
            { Invalid(directory, "Choose an existing directory, or enter its absolute path."); return; }
            var variables = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var line in (environment.Text ?? string.Empty).Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var separator = line.IndexOf('=');
                var key = separator > 0 ? line[..separator].Trim() : string.Empty;
                if (!System.Text.RegularExpressions.Regex.IsMatch(key, @"^[A-Za-z_][A-Za-z0-9_]*$") ||
                    !variables.TryAdd(key, line[(separator + 1)..].TrimEnd('\r')))
                { Invalid(environment, "Use one NAME=value per line, with unique variable names."); return; }
                if (TerminalTransferBridge.ContainsSensitiveTokens(line))
                { Invalid(environment, "Remove credential-like values before saving. This check cannot detect every secret."); return; }
            }
            if (!_pairedChatSessions.Contains(session))
            { feedback.Text = "This workspace has closed. Cancel this dialog and choose an existing workspace."; return; }
            var updated = session.Settings with
            {
                Name = title, ProjectUrl = projectAddress?.AbsoluteUri,
                StartupDirectory = string.IsNullOrEmpty(startup) ? null : startup,
                EnvironmentOverrides = variables, DurableIssue = issueLocator
            };
            try
            {
                // Persist the exact reviewed target before updating its visible or runtime settings.
                new PairedWorkspaceLayout(_activeChatSession?.Settings.Id,
                    _pairedChatSessions.Select(item => ReferenceEquals(item, session) ? updated : item.Settings).ToList()).Save();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                feedback.Text = "Could not save workspace settings. Your edits are still here. Check storage access, then try Save again.";
                return;
            }
            session.Settings = updated;
            session.Tab.Content = title;
            session.Workbench.ApplyTerminalSettings(updated);
            if (ReferenceEquals(_activeChatSession, session)) PinnedProjectButton.IsVisible = projectAddress is not null;
            dialog.Close();
        };
        await dialog.ShowDialog(this);
        RestoreWorkspaceActionFocus(session, WorkspaceMoreButton, focusGeneration);
    }

    private async void ResumeFromDle_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeChatSession is not { } session) return;
        var focusGeneration = _paneFocusRequest;
        var locator = PairedWorkspaceLayout.IssueLocator(session.Settings.DurableIssue);
        if (locator is null)
        {
            WorkspaceStatus.Text = "Set a durable issue in Workspace settings first.";
            WorkspaceMoreButton.Focus();
            return;
        }
        var prompt = $"Resume {locator}.";
        var copy = new Button { Content = "Copy prompt", IsDefault = true };
        var close = new Button { Content = "Close", IsCancel = true };
        var preview = new TextBox { Text = prompt, IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(preview, "Resume prompt");
        var feedback = new TextBlock { Text = "Copy, then paste into the intended actor. Copying does not send the prompt.", TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var dialog = CreateWorkspaceDialog($"Copy resume prompt for {session.Settings.Name}",
            new StackPanel { Spacing = 12, Children = { preview, feedback } }, DialogButtons(copy, close));
        dialog.Height = Math.Min(dialog.Height, 320);
        dialog.Opened += (_, _) => preview.Focus();
        close.Click += (_, _) => dialog.Close();
        copy.Click += async (_, _) =>
        {
            copy.IsEnabled = false;
            try
            {
                if (dialog.Clipboard is not { } clipboard)
                { feedback.Text = "Clipboard unavailable. Select and copy the prompt manually."; return; }
                await clipboard.SetTextAsync(prompt);
                if (!dialog.IsVisible) return;
                feedback.Text = "Prompt copied. Paste it into the intended actor.";
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            { feedback.Text = "Could not copy. Select the prompt and use your system's Copy command."; }
            finally { copy.IsEnabled = true; }
        };
        await dialog.ShowDialog(this);
        RestoreWorkspaceActionFocus(session, WorkspaceMoreButton, focusGeneration);
    }
}
