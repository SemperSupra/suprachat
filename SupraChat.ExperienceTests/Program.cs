using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat;
using SupraChat.Core;

internal static class Program
{
    private static readonly List<object> Checks = new();
    private static readonly List<string> Failures = new();
    private static void Check(bool ok, string name)
    {
        Checks.Add(new { name, status = ok ? "PASS" : "FAIL" });
        if (!ok) Failures.Add(name);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var output = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/experience");
        Directory.CreateDirectory(output);
        var testFont = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter");
        AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .With(new FontManagerOptions
            {
                FontFamilyMappings = new Dictionary<string, FontFamily>
                {
                    ["Consolas"] = testFont, ["Cascadia Code"] = testFont, ["monospace"] = testFont
                }
            })
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        try { Verify(output); }
        catch (Exception error) { Failures.Add(error.ToString()); }
        var receipt = new
        {
            schema = "suprachat-owned-ui-experience-checks/v1",
            status = Failures.Count == 0 ? "PASS" : "FAIL",
            scope = "Owned Avalonia layout, semantics and simulated input. Provider WebViews and native screen readers are excluded.",
            native_assistive_technology_verified = false,
            provider_requests = false,
            source_sha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            framework = Environment.Version.ToString(),
            font_fixture = "Bundled Inter; system-specific fonts and native WebViews require platform verification",
            checks = Checks, failures = Failures
        };
        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(output, "receipt.json"), json);
        Console.WriteLine(json);
        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Verify(string output)
    {
        var window = new MainWindow(previewMode: true);
        window.Show();
        void Flush() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        T Named<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new InvalidOperationException($"Missing {name}");
        var root = Named<TabControl>("RootTabs");
        var workspaces = Named<TabStrip>("ChatSessionTabs");
        var review = Named<Button>("SessionReviewButton");
        var terminal = Named<Button>("TerminalPaneFocusButton");
        var chat = Named<Button>("ChatPaneFocusButton");
        var pane = Named<Grid>("ChatTerminalGrid");
        var navigation = Named<ToggleButton>("NavigationRailToggle");
        Flush();
        WorkbenchExperienceChecks.Run(Check);
        AgentWorkbenchExperienceChecks.Run(Check, output);
        DriftWatchExperienceChecks.Run(Check, output);
        LifetimeExperienceChecks.Run(Check);
        BrowserInspectorExperienceChecks.Run(Check, output);
        BrowserPageInspectorDriftExperienceChecks.Run(Check);
        Check(root.ItemCount == 5 && root.Items.Cast<TabItem>().All(item => AutomationProperties.GetAutomationId(item) != "Tab.Sessions"), "session_review_belongs_to_workspace");
        Check(root.Items.Cast<TabItem>().Any(item => AutomationProperties.GetAutomationId(item) == "Tab.Settings"), "settings_is_a_primary_destination");

        foreach (var scale in new[] { 1.0, 1.2, 1.5, 2.0 })
        foreach (var (width, height) in new[] { (900, 480), (1024, 768), (1280, 720), (1440, 900), (1920, 1080) })
        {
            window.Width = width;
            window.Height = height;
            window.ApplyPreviewPreferences(new AccessibilityPreferences(AccessibilityPreferencesStore.Schema, scale, true, "Light"));
            root.SelectedIndex = 0;
            Flush();
            var tag = $"{width}x{height}-text{scale * 100:0}";
            bool Fits(Control control)
            {
                var point = control.TranslatePoint(default, window);
                return point is { } p && p.X >= -1 && p.Y >= -1 &&
                    p.X + control.Bounds.Width <= window.Bounds.Width + 1 && p.Y + control.Bounds.Height <= window.Bounds.Height + 1;
            }
            Check(Fits(review) && Fits(terminal) && Fits(chat) && Fits(pane), $"owned_controls_fit_{tag}");
            Check(pane.Bounds.Width > 0 && pane.Bounds.Height >= 100, $"viewport_remains_usable_{tag}");
            foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(item => item.IsEffectivelyVisible && item.Content is PathIcon))
                Check(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)), $"icon_named_{tag}_{AutomationProperties.GetAutomationId(button)}");
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(output, $"workspace-{tag}.png"), PngBitmapEncoderOptions.Default);
        }

        window.Width = 1440; window.Height = 900;
        window.ApplyPreviewPreferences(AccessibilityPreferences.Default);
        root.SelectedIndex = 0;
        Flush();
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        Check(Named<ContentControl>("SessionWorkbenchHost").IsVisible && root.SelectedIndex == 0, "review_does_not_change_global_destination");
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        Check(pane.IsVisible && !Named<ContentControl>("SessionWorkbenchHost").IsVisible, "back_restores_workspace_view");

        var primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        chat.Focus();
        window.KeyPress(Key.D2, primary | RawInputModifiers.Alt, PhysicalKey.Digit2, "2");
        Flush();
        Check(root.SelectedIndex == 0, "altgr_or_extra_modifier_does_not_switch_area");
        window.KeyPress(Key.OemComma, primary, PhysicalKey.Comma, ",");
        Flush();
        Check(ReferenceEquals(root.SelectedItem, Named<TabItem>("SettingsTab")), "platform_settings_shortcut");
        window.ApplyPreviewPreferences(new AccessibilityPreferences(AccessibilityPreferencesStore.Schema, 2, true, "Dark"));
        Flush();
        Check(Named<ComboBox>("AppearanceBox").SelectedIndex == 2 && window.FontSize == 28, "appearance_and_text_preferences_apply");
        using (var frame = window.CaptureRenderedFrame()) frame?.Save(Path.Combine(output, "settings-text200-dark.png"), PngBitmapEncoderOptions.Default);

        // Every secondary area must remain vertically navigable at the supported minimum.
        window.Width = 900; window.Height = 480;
        foreach (var index in new[] { 1, 2, 3, 4 })
        {
            root.SelectedIndex = index;
            Flush();
            var scroll = root.GetVisualDescendants().OfType<ScrollViewer>()
                .Where(item => item.IsEffectivelyVisible && item.Bounds.Height > 100).LastOrDefault();
            Check(scroll is not null && scroll.Viewport.Height > 0, $"area_{index}_has_scrollable_large_text_viewport");
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(output, $"area-{index}-900x480-text200.png"), PngBitmapEncoderOptions.Default);
        }

        root.SelectedIndex = 0;
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        var reviewView = Named<ContentControl>("SessionWorkbenchHost").Content as WorkbenchView;
        Check(reviewView is not null && reviewView.Bounds.Width > 700, "draft_review_uses_full_compact_workspace_width");
        using (var frame = window.CaptureRenderedFrame()) frame?.Save(Path.Combine(output, "session-drafts-900x480-text200.png"), PngBitmapEncoderOptions.Default);
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();

        // Exercise the actual modal error/focus/Escape behavior without a filesystem mutation.
        var menu = (MenuFlyout)Named<Button>("WorkspaceMoreButton").Flyout!;
        var settingsAction = menu.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == "ChatGPT.WorkspaceSettings");
        settingsAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Flush();
        var dialog = window.OwnedWindows.Single(item => item.IsVisible);
        var title = dialog.GetVisualDescendants().OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Workspace name");
        Check(ReferenceEquals(dialog.FocusManager?.GetFocusedElement(), title), "settings_dialog_initial_focus");
        title.Text = "";
        dialog.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, "Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        Check(dialog.IsVisible && ReferenceEquals(dialog.FocusManager?.GetFocusedElement(), title), "invalid_settings_preserve_dialog_and_focus_error");
        var errorText = dialog.GetVisualDescendants().OfType<TextBlock>().First(item => item.Text == "Enter a workspace name.");
        Check(ControlAutomationPeer.CreatePeerForElement(errorText).GetName().Contains("Enter a workspace name", StringComparison.Ordinal), "validation_announcement_contains_actual_error");
        var errorPosition = errorText.TranslatePoint(default, dialog);
        var saveAction = dialog.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, "Save"));
        var savePosition = saveAction.TranslatePoint(default, dialog);
        Check(errorText.IsEffectivelyVisible && errorPosition is { } errorPoint && savePosition is { } savePoint &&
            errorPoint.X >= 0 && errorPoint.Y >= 0 && errorPoint.X + errorText.Bounds.Width <= dialog.Bounds.Width &&
            errorPoint.Y + errorText.Bounds.Height <= savePoint.Y &&
            savePoint.Y + saveAction.Bounds.Height <= dialog.Bounds.Height &&
            !errorText.GetVisualAncestors().OfType<ScrollViewer>().Any(),
            "large_text_validation_feedback_is_visible_above_fixed_actions");
        using (var frame = dialog.CaptureRenderedFrame()) frame?.Save(Path.Combine(output, "workspace-settings-validation-text200.png"), PngBitmapEncoderOptions.Default);
        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Flush();
        Check(!dialog.IsVisible, "settings_dialog_escape_closes");
        Check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), Named<Button>("WorkspaceMoreButton")), "settings_dialog_restores_invoking_action");

        window.ApplyPreviewPreferences(AccessibilityPreferences.Default);
        window.Width = 1440; window.Height = 900;
        window.KeyPress(Key.D1, primary, PhysicalKey.Digit1, "1");
        Flush();
        navigation.Focus();
        window.KeyPress(Key.F6, RawInputModifiers.None, PhysicalKey.F6, null);
        Flush();
        Check(window.FocusManager?.GetFocusedElement() is TabStripItem, "f6_enters_workspace_region");
        window.KeyPress(Key.F6, RawInputModifiers.Shift, PhysicalKey.F6, null);
        Flush();
        Check(ReferenceEquals(window.FocusManager?.GetFocusedElement(), navigation), "shift_f6_reverses_region_cycle");
        var status = Named<TextBlock>("WorkspaceStatus");
        status.Text = "Could not save workspace settings.";
        Check(ControlAutomationPeer.CreatePeerForElement(status).GetName().Contains("Could not save", StringComparison.Ordinal), "live_status_exposes_changed_message");
        status.Text = "";

        var splitter = Named<AccessibleWorkspaceSplitter>("ChatTerminalDivider");
        var peer = ControlAutomationPeer.CreatePeerForElement(splitter);
        var range = peer.GetProvider<IRangeValueProvider>();
        Check(range is not null && range.Minimum <= range.Value && range.Value <= range.Maximum, "splitter_exposes_bounded_range_value");
        if (range is not null && splitter.IsVisible)
        {
            var requested = (range.Minimum + range.Maximum) / 2;
            range.SetValue(requested);
            Flush();
            Check(Math.Abs(range.Value - requested) < 1.5, "assistive_resize_changes_actual_split");
        }

        // Expanded user content stays in the tab strip's own scrolling surface.
        ((TabStripItem)workspaces.Items[0]!).Content = "Arbeitsbereich für mehrsprachige Zusammenarbeit · พื้นที่ทำงาน";
        window.Width = 900; window.Height = 480;
        Flush();
        Check(Named<Button>("WorkspaceMoreButton").Bounds.Width >= 32, "long_unicode_workspace_name_preserves_actions");
        window.Close();

        Check(WorkspacePaneSizing.Choose(500, 1200, 36, true, true, false) == WorkspacePaneLayout.ChatOnly, "stack_requires_usable_width");
        Check(WorkspacePaneSizing.Choose(0, 0, 36, true, false, false) == WorkspacePaneLayout.ChatOnly, "unmeasured_bounds_do_not_open_split");
        Check(WorkspacePaneSizing.Choose(double.NaN, 900, 36, true, false, true) == WorkspacePaneLayout.TerminalOnly, "nonfinite_bounds_use_requested_compact_pane");
        Check(AccessibilityPreferencesStore.Normalize(new("invalid", double.NaN, false, "unknown")).InterfaceScale == 1, "damaged_scale_recovers_to_default");
    }
}
