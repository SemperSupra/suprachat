using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat.Core;

namespace SupraChat;

public partial class MainWindow
{
    private readonly bool _previewMode;
    private bool _draftReviewVisible;
    private bool _navigationLabelsPreferred = true;
    private bool _applyingPreferences;
    private bool _experienceReady;
    private bool _syncPaneShare;
    private readonly SemaphoreSlim _preferenceGate = new(1, 1);
    private Window? _settingsWindow;

    private void InitializeExperience()
    {
        if (_previewMode)
        {
            ChatWebViews.Children.Clear();
            ChatWebViews.Children.Add(new TextBlock
            {
                Text = "ChatGPT provider surface\nNot loaded in the isolated layout preview.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(24),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });
        }
        WorkspaceStatus.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.TextProperty)
                WorkspaceStatus.IsVisible = !string.IsNullOrWhiteSpace(WorkspaceStatus.Text);
        };
        SizeChanged += (_, _) => UpdateNavigationLabels();
        ChatTerminalGrid.LayoutUpdated += (_, _) =>
        {
            if (_activeChatSession is { } session && !_draftReviewVisible && RootTabs.SelectedIndex == 0 &&
                _renderedPaneLayout != ChoosePaneLayout(session))
                UpdateChatTerminalDock();
            UpdatePaneShareSemantics();
        };
        ChatTerminalDivider.PercentageRequested += SetPaneShare;
        ChatTerminalDivider.PointerReleased += (_, _) => SaveWorkspaceLayout();
        ChatTerminalDivider.KeyUp += (_, _) => SaveWorkspaceLayout();

        // The application menu owns Settings on macOS; native window menus use normal OS gestures.
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        NativeMenuItem Item(string title, Key key, EventHandler action)
        {
            var item = new NativeMenuItem(title) { Gesture = new KeyGesture(key, modifier) };
            item.Click += (sender, args) =>
            {
                if (!_applicationShutdownRequested) action(sender, args);
            };
            return item;
        }
        var workspace = new NativeMenu();
        workspace.Items.Add(Item("New Workspace", Key.T, (_, _) => NewChatSession_Click(this, new RoutedEventArgs())));
        if (!OperatingSystem.IsMacOS())
            workspace.Items.Add(Item("Application Settings…", Key.OemComma, (_, _) => ShowSettings()));
        var view = new NativeMenu();
        view.Items.Add(Item("Workspace", Key.D1, (_, _) => FocusWorkspacePane(false)));
        view.Items.Add(Item("Session Drafts", Key.D5, (_, _) => OpenDraftReview()));
        NativeMenu.SetMenu(this, new NativeMenu
        {
            Items = { new NativeMenuItem("Workspace") { Menu = workspace }, new NativeMenuItem("View") { Menu = view } }
        });
        SettingsTab.IsVisible = !OperatingSystem.IsMacOS();
        CompanionShortcutBox.IsVisible = OperatingSystem.IsWindows();
        UpdateNavigationLabels();
        _experienceReady = true;
    }

    public void ShowSettings()
    {
        if (_applicationShutdownRequested) return;
        _paneFocusRequest++;
        if (OperatingSystem.IsMacOS())
        {
            if (_settingsWindow is { } existing) { existing.Activate(); return; }
            var body = SettingsTab.Content;
            SettingsTab.Content = null;
            var window = new Window
            {
                Title = "SupraChat Settings", Width = Math.Min(720, Math.Max(360, Bounds.Width - 48)),
                Height = Math.Min(720, Math.Max(300, Bounds.Height - 48)),
                CanResize = false, CanMinimize = false, CanMaximize = false,
                ShowInTaskbar = false, FontSize = FontSize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body
            };
            _settingsWindow = window;
            window.Opened += (_, _) => AppearanceBox.Focus();
            window.KeyDown += (_, e) =>
            {
                if ((e.Key == Key.W && e.KeyModifiers == KeyModifiers.Meta) ||
                    (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None))
                { window.Close(); e.Handled = true; }
            };
            window.Closed += (_, _) =>
            {
                window.Content = null;
                SettingsTab.Content = body;
                _settingsWindow = null;
            };
            window.Show(this);
            return;
        }
        RootTabs.SelectedItem = SettingsTab;
        AppearanceBox.Focus();
    }

    private void NavigationRail_Click(object? sender, RoutedEventArgs e) =>
        _navigationLabelsPreferred = NavigationRailToggle.IsChecked == true;

    private void UpdateNavigationLabels()
    {
        // Preserve the user's preference, while avoiding a wide rail at small usable sizes.
        NavigationRailToggle.IsChecked = _navigationLabelsPreferred &&
            Bounds.Width >= 1120 * Math.Min(_accessibilityPreferences.InterfaceScale, 1.5);
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F6 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            MoveFocusRegion(e.KeyModifiers == KeyModifiers.Shift);
            e.Handled = true;
            return;
        }
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        // Match an exact chord. AltGr, Control+Option (VoiceOver), and unrelated modified typing
        // must not be mistaken for application commands.
        if (e.KeyModifiers != primary && !(e.Key == Key.OemPlus && e.KeyModifiers == (primary | KeyModifiers.Shift)))
            return;
        switch (e.Key)
        {
            case Key.D1: FocusWorkspacePane(false); break;
            case Key.D2: RootTabs.SelectedIndex = 1; PromptBox.Focus(); break;
            case Key.D3: RootTabs.SelectedIndex = 2; break;
            case Key.D4: RootTabs.SelectedIndex = 3; break;
            case Key.D5: OpenDraftReview(); break;
            case Key.OemComma: ShowSettings(); break;
            case Key.T: NewChatSession_Click(sender, new RoutedEventArgs()); break;
            case Key.OemPlus:
            case Key.Add: _ = ChangeAccessibilityScaleAsync(AccessibilityPreferencesStore.ScaleStep); break;
            case Key.OemMinus:
            case Key.Subtract: _ = ChangeAccessibilityScaleAsync(-AccessibilityPreferencesStore.ScaleStep); break;
            case Key.D0:
            case Key.NumPad0: _ = UpdateAccessibilityPreferencesAsync(value => value with { InterfaceScale = 1.0 }); break;
            default: return;
        }
        e.Handled = true;
    }

    private void MoveFocusRegion(bool backwards, bool fromTerminal = false)
    {
        var session = _activeChatSession;
        if (session is null) return;
        var focused = FocusManager?.GetFocusedElement() as Visual;
        bool Inside(Visual container) => focused is not null &&
            (ReferenceEquals(focused, container) || container.IsVisualAncestorOf(focused));
        if (!ReferenceEquals(RootTabs.SelectedItem, WorkspaceTab))
        {
            if (Inside(NavigationRailToggle) || Inside(RootTabs) && focused is TabItem)
            {
                if (ReferenceEquals(RootTabs.SelectedItem, SettingsTab)) AppearanceBox.Focus();
                else if (RootTabs.SelectedIndex == 1) PromptBox.Focus();
                else if (RootTabs.SelectedIndex == 2) MachineExecutablePathBox.Focus();
                else RemoteClientIdBox.Focus();
            }
            else NavigationRailToggle.Focus();
            return;
        }

        // The embedded terminal explicitly reports its region because native WebView input
        // does not bubble to this window. Recheck the active workspace in the queued callback.
        var index = fromTerminal || Inside(ChatTerminalHost) || Inside(SessionWorkbenchHost) ? 3 :
            Inside(ChatPaneHost) ? 2 : Inside(ChatSessionTabs) ? 1 :
            Inside(NavigationRailToggle) || focused is TabItem ? 0 : 2;
        var next = (index + (backwards ? 3 : 1)) % 4;
        var request = ++_paneFocusRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _paneFocusRequest || !ReferenceEquals(_activeChatSession, session) ||
                !ReferenceEquals(RootTabs.SelectedItem, WorkspaceTab)) return;
            switch (next)
            {
                case 0: NavigationRailToggle.Focus(); break;
                case 1: session.Tab.Focus(); break;
                case 2: ChatPaneFocusButton.Focus(); break;
                case 3:
                    if (_draftReviewVisible) session.Workbench.FocusSessionList();
                    else if (ChatTerminalHost.IsVisible) session.Workbench.FocusCommandInput();
                    else session.WebView.Focus();
                    break;
            }
        });
    }

    private void UpdatePaneShareSemantics()
    {
        if (_syncPaneShare || !HasSplit || _activeChatSession is null) return;
        var stacked = _renderedPaneLayout == WorkspacePaneLayout.Stacked;
        var first = stacked ? ChatTerminalGrid.RowDefinitions[0].ActualHeight : ChatTerminalGrid.ColumnDefinitions[0].ActualWidth;
        var second = stacked ? ChatTerminalGrid.RowDefinitions[2].ActualHeight : ChatTerminalGrid.ColumnDefinitions[2].ActualWidth;
        var total = first + second;
        if (total <= 0) return;
        var minimum = Math.Clamp(100 * (stacked ? WorkspacePaneSizing.ChatHeight(_chatNavigationHeight) : WorkspacePaneSizing.ChatWidth) / total, 0, 100);
        var maximum = Math.Clamp(100 * (1 - (stacked ? _activeChatSession.Workbench.MinimumTerminalHeight : _activeChatSession.Workbench.MinimumTerminalWidth) / total), minimum, 100);
        _syncPaneShare = true;
        try
        {
            PaneShareSlider.Minimum = ChatTerminalDivider.MinimumPercentage = minimum;
            PaneShareSlider.Maximum = ChatTerminalDivider.MaximumPercentage = maximum;
            PaneShareSlider.Value = ChatTerminalDivider.Percentage = Math.Clamp(first / total * 100, minimum, maximum);
        }
        finally { _syncPaneShare = false; }
    }

    private void PaneShareSlider_ValueChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_syncPaneShare) SetPaneShare(e.NewValue);
    }

    private void SetPaneShare(double percentage)
    {
        if (_activeChatSession is not { } session || !HasSplit || !double.IsFinite(percentage)) return;
        var fraction = Math.Clamp(percentage, ChatTerminalDivider.MinimumPercentage, ChatTerminalDivider.MaximumPercentage) / 100;
        session.Settings = _renderedPaneLayout == WorkspacePaneLayout.Stacked
            ? session.Settings with { StackedChatFraction = fraction }
            : session.Settings with { ChatFraction = fraction };
        UpdateChatTerminalDock(captureBeforeChanging: false);
        SaveWorkspaceLayout();
    }

    private async Task LoadAccessibilityPreferencesAsync()
    {
        await _preferenceGate.WaitAsync();
        try
        {
            _accessibilityPreferences = await AccessibilityPreferencesStore.LoadAsync();
            ApplyAccessibilityPreferences();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ApplyAccessibilityPreferences();
            AccessibilityPreferencesStatus.Text = "Could not read saved preferences. Default settings are in use.";
        }
        finally { _preferenceGate.Release(); }
    }

    private async Task UpdateAccessibilityPreferencesAsync(Func<AccessibilityPreferences, AccessibilityPreferences> change)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            var desired = AccessibilityPreferencesStore.Normalize(change(_accessibilityPreferences));
            _accessibilityPreferences = await AccessibilityPreferencesStore.SaveAsync(desired.InterfaceScale, desired.ReducedMotion, desired.Appearance, desired.CompanionShortcut);
            ApplyAccessibilityPreferences();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ApplyAccessibilityPreferences();
            AccessibilityPreferencesStatus.Text = "Could not save preferences. Your previous settings are still active. Check storage access and try again.";
        }
        finally { _preferenceGate.Release(); }
    }

    private void ApplyAccessibilityPreferences()
    {
        _applyingPreferences = true;
        try
        {
            var scale = _accessibilityPreferences.InterfaceScale;
            FontSize = 14 * scale;
            if (_settingsWindow is not null) _settingsWindow.FontSize = FontSize;
            if (Application.Current is { } app)
            {
                app.Resources["TextBodySize"] = 14 * scale;
                foreach (var size in new[] { 10, 11, 12, 13, 14, 16, 18, 20, 22, 24 })
                    app.Resources[$"TextSize{size}"] = size * scale;
                app.RequestedThemeVariant = _accessibilityPreferences.Appearance switch
                {
                    "Light" => ThemeVariant.Light, "Dark" => ThemeVariant.Dark, _ => ThemeVariant.Default
                };
            }
            ReducedMotionBox.IsChecked = _accessibilityPreferences.ReducedMotion;
            CompanionShortcutBox.IsChecked = _accessibilityPreferences.CompanionShortcut;
            AppearanceBox.SelectedIndex = _accessibilityPreferences.Appearance switch { "Light" => 1, "Dark" => 2, _ => 0 };
            foreach (var workspace in _pairedChatSessions)
                workspace.Workbench.ApplyAccessibilityPreferences(_accessibilityPreferences);
            AccessibilityPreferencesStatus.Text =
                $"Native text size {scale * 100:0}% · appearance {_accessibilityPreferences.Appearance.ToLowerInvariant()} · terminal motion preference {(_accessibilityPreferences.ReducedMotion ? "reduced" : "standard")}.";
            InitializeDesktopIntegration();
            UpdateNavigationLabels();
            RefreshAccessibilityStatus();
        }
        finally { _applyingPreferences = false; }
    }

    internal void ApplyPreviewPreferences(AccessibilityPreferences preferences)
    {
        if (!_previewMode) throw new InvalidOperationException("Preview preferences require an isolated preview window.");
        _accessibilityPreferences = AccessibilityPreferencesStore.Normalize(preferences);
        ApplyAccessibilityPreferences();
    }

    private Task ChangeAccessibilityScaleAsync(double delta) =>
        UpdateAccessibilityPreferencesAsync(value => value with { InterfaceScale = value.InterfaceScale + delta });
    private async void AccessibilityScaleDown_Click(object? sender, RoutedEventArgs e) => await ChangeAccessibilityScaleAsync(-AccessibilityPreferencesStore.ScaleStep);
    private async void AccessibilityScaleUp_Click(object? sender, RoutedEventArgs e) => await ChangeAccessibilityScaleAsync(AccessibilityPreferencesStore.ScaleStep);
    private async void AccessibilityScaleReset_Click(object? sender, RoutedEventArgs e) =>
        await UpdateAccessibilityPreferencesAsync(value => value with { InterfaceScale = 1.0 });
    private async void ReducedMotionBox_Click(object? sender, RoutedEventArgs e)
    {
        var reduced = ReducedMotionBox.IsChecked == true;
        await UpdateAccessibilityPreferencesAsync(value => value with { ReducedMotion = reduced });
    }
    private async void CompanionShortcutBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = CompanionShortcutBox.IsChecked == true;
        await UpdateAccessibilityPreferencesAsync(value => value with { CompanionShortcut = enabled });
    }
    private async void Appearance_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_applyingPreferences || !_experienceReady || AppearanceBox is null) return;
        var appearance = AppearanceBox.SelectedIndex switch { 1 => "Light", 2 => "Dark", _ => "System" };
        await UpdateAccessibilityPreferencesAsync(value => value with { Appearance = appearance });
    }
}
