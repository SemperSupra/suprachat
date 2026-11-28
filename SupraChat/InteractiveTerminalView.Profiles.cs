using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SupraChat.Core;

namespace SupraChat;

public partial class InteractiveTerminalView
{
    private TerminalProfileCatalog? _profiles;
    private string? _settingsPath;
    private string? _preferredProfileId;
    private bool _profilesLoaded;
    private bool _profilesLoading;
    private bool _updatingProfileChoice;
    private int _profileGeneration;
    private Window? _profileDetails;

    // Return a user-facing error on persistence failure. A null result means the
    // exact workspace has saved the choice, before the local control adopts it.
    internal Func<string?, string?, string?>? SaveProfileSelection { get; set; }

    private void InitializeProfiles()
    {
        ChooseSettingsMenu.IsVisible = DefaultSettingsMenu.IsVisible = OperatingSystem.IsWindows();
        ElevatedShellMenu.Header = OperatingSystem.IsWindows()
            ? "Open elevated shell in a separate window" : "Start elevated shell";
        ShellChoice.SelectionChanged += ProfileSelectionChanged;
        TerminalView.Loaded += (_, _) =>
        {
            if (!_profilesLoaded && !_profilesLoading && !_closing)
                _ = ReloadProfilesAsync(_settingsPath, _preferredProfileId, persist: false);
        };
    }

    internal void ApplyProfileSettings(string? path, string? profileId)
    {
        if (_settingsPath == path && _preferredProfileId == profileId) return;
        _settingsPath = path;
        _preferredProfileId = profileId;
        if (_profilesLoaded || _profilesLoading)
            _ = ReloadProfilesAsync(path, profileId, persist: false);
    }

    private void UpdateStartAvailability()
    {
        var idle = !_closing && !_starting && _shell is null && !_profilesLoading;
        StartShell.IsEnabled = idle && _ready && ShellChoice.SelectedItem is TerminalLaunchProfile { Available: true };
        ShellChoice.IsEnabled = idle;
        ReloadProfilesMenu.IsEnabled = idle;
        ChooseSettingsMenu.IsEnabled = idle;
        DefaultSettingsMenu.IsEnabled = idle;
        RunProgramMenu.IsEnabled = idle && _ready;
        ElevatedShellMenu.IsEnabled = idle && ShellChoice.SelectedItem is TerminalLaunchProfile;
    }

    private void ShowProfileStatus()
    {
        if (_closing || _starting || _shell is not null) return;
        if (_profilesLoading) { InteractiveStatus.Text = "Reading terminal profiles…"; return; }
        if (!_ready) return;
        if (ShellChoice.SelectedItem is not TerminalLaunchProfile profile)
        {
            InteractiveStatus.Text = "The saved terminal profile is unavailable. Choose a profile before starting a shell.";
            return;
        }
        if (!profile.Available)
        {
            InteractiveStatus.Text = profile.UnavailableReason ?? "This terminal profile cannot be started here.";
            return;
        }
        var source = profile.Imported ? "Windows Terminal profile" : "Installed shell";
        var notices = profile.Notices.Count + (_profiles?.Notices.Count ?? 0);
        InteractiveStatus.Text = $"{source}: {profile.Name}. Select Start shell." +
            (notices > 0 ? " Compatibility notes are in Terminal profile details." : " History and completion use your shell settings.");
    }

    private async Task ReloadProfilesAsync(string? path, string? preferred, bool persist)
    {
        if (_closing || _starting || _shell is not null) return;
        var generation = ++_profileGeneration;
        _profilesLoading = true;
        UpdateStartAvailability();
        ShowProfileStatus();
        try
        {
            var catalog = await Task.Run(() => TerminalProfileCatalog.Discover(path));
            if (generation != _profileGeneration || _closing) return;
            var selectedId = preferred ?? catalog.DefaultProfileId;
            var selected = catalog.Profiles.FirstOrDefault(profile => profile.Id == selectedId);
            // A removed saved profile stays unselected. Do not launch a different
            // shell just because the previous choice is no longer discoverable.
            if (preferred is null && selected is null && !catalog.DefaultProfileConfigured)
                selected = catalog.Profiles.FirstOrDefault(profile => profile.Available);
            if (persist)
            {
                if (catalog.Notices.Any(notice => notice.Code is "SETTINGS_UNREADABLE" or "SETTINGS_INVALID"))
                {
                    InteractiveStatus.Text = "This Windows Terminal settings file could not be loaded. Your previous selection is retained.";
                    return;
                }
                if (SaveProfileSelection?.Invoke(path, selected?.Id) is { } error)
                {
                    InteractiveStatus.Text = error;
                    return;
                }
            }
            _settingsPath = path;
            _preferredProfileId = preferred ?? selected?.Id;
            _profiles = catalog;
            _profilesLoaded = true;
            _updatingProfileChoice = true;
            try
            {
                ShellChoice.ItemsSource = catalog.Profiles;
                ShellChoice.SelectedItem = selected;
            }
            finally { _updatingProfileChoice = false; }
            _profilesLoading = false;
            ShowProfileStatus();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (generation == _profileGeneration && !_closing)
                InteractiveStatus.Text = "Terminal profiles could not be read. Select Reload terminal profiles to try again.";
        }
        finally
        {
            if (generation == _profileGeneration && !_closing)
            {
                _profilesLoading = false;
                UpdateStartAvailability();
            }
        }
    }

    private void ProfileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingProfileChoice || _profilesLoading || _closing || _starting || _shell is not null ||
            ShellChoice.SelectedItem is not TerminalLaunchProfile profile) return;
        ++_profileGeneration;
        if (SaveProfileSelection?.Invoke(_settingsPath, profile.Id) is { } error)
        {
            _updatingProfileChoice = true;
            try { ShellChoice.SelectedItem = _profiles?.Profiles.FirstOrDefault(item => item.Id == _preferredProfileId); }
            finally { _updatingProfileChoice = false; }
            InteractiveStatus.Text = error;
        }
        else
        {
            _preferredProfileId = profile.Id;
            ShowProfileStatus();
        }
        UpdateStartAvailability();
    }

    private async void ReloadProfiles_Click(object? sender, RoutedEventArgs e) =>
        await ReloadProfilesAsync(_settingsPath, _preferredProfileId, persist: false);

    private async void DefaultSettings_Click(object? sender, RoutedEventArgs e) =>
        await ReloadProfilesAsync(null, null, persist: true);

    private async void ChooseSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _starting || _shell is not null || _profilesLoading) return;
        var owner = TopLevel.GetTopLevel(this);
        if (owner?.StorageProvider.CanOpen != true)
        {
            InteractiveStatus.Text = "A file picker is unavailable. Use the default Windows Terminal settings location, then reload profiles.";
            return;
        }
        var generation = _profileGeneration;
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Read Windows Terminal settings", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Windows Terminal settings") { Patterns = ["*.json", "*.jsonc"] }]
            });
            if (_closing || _starting || _shell is not null || generation != _profileGeneration) return;
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
                await ReloadProfilesAsync(path, null, persist: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closing) InteractiveStatus.Text = "Could not open the settings file picker. Your current profile selection is retained.";
        }
    }

    private async void ProfileDetails_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (_profileDetails is { } existing) { existing.Activate(); return; }
        var profile = ShellChoice.SelectedItem as TerminalLaunchProfile;
        var notes = (profile?.Notices ?? []).Concat(_profiles?.Notices ?? []);
        var details = $"Profile: {profile?.Name ?? "None selected"}\n" +
            $"Executable: {profile?.Executable ?? "Unavailable"}\n" +
            $"Settings: {_profiles?.SettingsSource ?? "Not loaded"}\n" +
            (_settingsPath is null ? string.Empty : $"Selected settings file: {_settingsPath}\n") +
            $"Availability: {(profile?.Available == true ? "Available for the next shell" : profile?.UnavailableReason ?? "Choose a profile")}\n\n" +
            "Ordinary sessions run as SupraChat's user and elevation. They inherit its environment, then apply profile and workspace overrides. Explicit elevated launches use normal Windows UAC in a separate window, or sudo inside the POSIX terminal; OS policy controls authorization and environment. Shell startup files, history and completion remain shell-owned.\n\n" +
            "An explicit workspace directory overrides the profile's starting directory. Existing shells keep their current settings. Windows Terminal appearance, actions, pane layouts and extension settings are not imported.\n\n" +
            string.Join("\n", notes.Select(notice => notice.Message));
        var text = new TextBox { Text = details, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(text, "Terminal profile compatibility details");
        AutomationProperties.SetAutomationId(text, "Terminal.ProfileDetails.Text");
        AutomationProperties.SetHelpText(text, "Read-only launch compatibility information. No shell is started or changed by this dialog.");
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(close, "Terminal.ProfileDetails.Close");
        var grid = new Grid { Margin = new Thickness(20), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 12 };
        grid.Children.Add(text);
        Grid.SetRow(close, 1);
        grid.Children.Add(close);
        var dialog = new Window
        {
            Title = "Terminal profile details", Width = Math.Min(680 * _preferences.InterfaceScale, Math.Max(360, owner.Bounds.Width)),
            Height = Math.Min(520 * _preferences.InterfaceScale, Math.Max(280, owner.Bounds.Height)),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = grid,
            FontSize = 14 * _preferences.InterfaceScale
        };
        _profileDetails = dialog;
        AutomationProperties.SetAutomationId(dialog, "Terminal.ProfileDetails.Window");
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => text.Focus();
        try { await dialog.ShowDialog(owner); }
        finally { _profileDetails = null; if (!_closing) TerminalActionsButton.Focus(); }
    }
}
