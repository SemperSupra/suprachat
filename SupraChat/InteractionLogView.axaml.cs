using Avalonia.Controls;
using Avalonia.Interactivity;
using SupraChat.Core;

namespace SupraChat;

public sealed partial class InteractionLogView : UserControl
{
    private static readonly string[] PurposeLabels =
        Enum.GetValues<InteractionPurpose>().Select(SavedInteraction.PurposeLabel).ToArray();
    private readonly LocalInteractionLog _log = new(Path.Combine(AppState.DirectoryPath, "interaction-log"));
    private readonly SessionLedgerState? _session;
    private readonly SavedInteraction? _terminal;
    private SavedInteraction? _draft;
    private SavedInteractionList _entries = new([], 0);

    internal event Action? CloseRequested;

    public InteractionLogView() : this(null, null)
    {
    }

    internal InteractionLogView(SessionLedgerState? session, SavedInteraction? terminal)
    {
        InitializeComponent();
        _session = session;
        _terminal = terminal;
        ShowEditor.IsEnabled = session is not null;
        LoadTerminal.IsEnabled = terminal is not null;
        NewPurpose.ItemsSource = PurposeLabels;
        NewPurpose.SelectedIndex = (int)InteractionPurpose.Unclassified;
        SavedPurpose.ItemsSource = PurposeLabels;
        EntrySession.Text = session?.Title;
        PurposeFilter.SelectionChanged += (_, _) => ApplyFilters();
        LogSearch.TextChanged += (_, _) => ApplyFilters();
        SavedExchanges.SelectionChanged += SelectSaved;
        SelectSaved(null, null);
        StartWebEntry_Click(null, null);
        Loaded += async (_, _) => await GuardAsync(() => RefreshAsync());
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e) =>
        await GuardAsync(() => RefreshAsync());

    private void ShowLibrary_Click(object? sender, RoutedEventArgs e) => ShowEntryEditor(false);

    private void ShowEditor_Click(object? sender, RoutedEventArgs e) => ShowEntryEditor(true);

    private void ShowEntryEditor(bool show)
    {
        Library.IsVisible = !show;
        Editor.IsVisible = show;
    }

    private async Task RefreshAsync(Guid? selected = null)
    {
        _entries = await _log.ListAsync();
        ApplyFilters(selected);
        LogStatus.Text = _entries.Unreadable == 0 ? "" : $"Could not read {_entries.Unreadable} saved exchanges.";
    }

    private void ApplyFilters(Guid? selected = null)
    {
        selected ??= (SavedExchanges.SelectedItem as SavedInteraction)?.Id;
        var purpose = PurposeFilter.SelectedIndex switch
        {
            1 => InteractionPurpose.Cowork,
            2 => InteractionPurpose.Other,
            3 => InteractionPurpose.Unclassified,
            _ => (InteractionPurpose?)null
        };
        var term = LogSearch.Text?.Trim() ?? "";
        var visible = _entries.Items.Where(item => (purpose is null || item.Purpose == purpose) &&
            (item.SessionTitle.Contains(term, StringComparison.OrdinalIgnoreCase) ||
             (item.WorkItem?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))).ToArray();
        SavedExchanges.ItemsSource = visible;
        SavedExchanges.SelectedItem = visible.FirstOrDefault(item => item.Id == selected);
    }

    private void SelectSaved(object? sender, SelectionChangedEventArgs? e)
    {
        var item = SavedExchanges.SelectedItem as SavedInteraction;
        SavedPrompt.Text = item?.Prompt;
        SavedResponse.Text = item?.Response;
        SavedDetails.Text = item is null ? "" : Describe(item);
        SavedPurpose.SelectedIndex = item is null ? -1 : (int)item.Purpose;
        SavedWorkItem.Text = item?.WorkItem;
        SavedPurpose.IsEnabled = SavedWorkItem.IsEnabled = UpdateClassification.IsEnabled = item is not null;
    }

    private async void UpdateClassification_Click(object? sender, RoutedEventArgs e)
    {
        if (SavedExchanges.SelectedItem is not SavedInteraction item || SavedPurpose.SelectedIndex < 0) return;
        var purpose = (InteractionPurpose)SavedPurpose.SelectedIndex;
        var workItem = SavedWorkItem.Text;
        await GuardAsync(async () =>
        {
            await _log.SetPurposeAsync(item.Id, purpose, workItem);
            await RefreshAsync(item.Id);
            LogStatus.Text = "Grouping updated.";
        });
    }

    private void StartWebEntry_Click(object? sender, RoutedEventArgs? e)
    {
        if (_session is null) return;
        LoadDraft(new(Guid.NewGuid(), default, _session.Id, _session.Title, InteractionSurface.WebUi,
            InteractionPurpose.Unclassified, null, "", ""));
    }

    private void LoadTerminal_Click(object? sender, RoutedEventArgs e)
    {
        if (_terminal is not null) LoadDraft(_terminal);
    }

    private void LoadDraft(SavedInteraction draft)
    {
        _draft = draft;
        var surface = draft.Surface == InteractionSurface.WebUi ? "WebUI" : "Terminal";
        EntrySession.Text = $"{draft.SessionTitle} · {surface}";
        NewPrompt.Text = draft.Prompt;
        NewResponse.Text = draft.Response;
        NewDetails.Text = draft.Surface == InteractionSurface.WebUi
            ? "Paste the prompt and response you want to keep."
            : Describe(draft) + " Review and edit the command and output before saving.";
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (_draft is not { } draft || NewPurpose.SelectedIndex < 0) return;
        var response = NewResponse.Text ?? "";
        var entry = draft with
        {
            SavedAt = DateTimeOffset.UtcNow,
            Purpose = (InteractionPurpose)NewPurpose.SelectedIndex,
            WorkItem = NewWorkItem.Text,
            Prompt = NewPrompt.Text ?? "",
            Response = response,
            ResponsePartial = draft.ResponsePartial ||
                draft.Surface == InteractionSurface.Terminal && response != draft.Response
        };
        await GuardAsync(async () =>
        {
            var added = await _log.AddAsync(entry);
            PurposeFilter.SelectedIndex = 0;
            LogSearch.Text = "";
            await RefreshAsync(entry.Id);
            ShowEntryEditor(false);
            LogStatus.Text = added ? "Exchange saved on this device." : "This terminal exchange is already saved.";
            StartWebEntry_Click(null, null);
        });
    }

    private static string Describe(SavedInteraction item)
    {
        if (item.Surface != InteractionSurface.Terminal) return "";
        var detail = item.TerminalExitCode is { } code ? $"{item.TerminalPhase} · Shell exit code {code}." : $"{item.TerminalPhase}.";
        return item.ResponsePartial ? detail + " Saved output is partial." : detail;
    }

    private async Task GuardAsync(Func<Task> action)
    {
        LogContent.IsEnabled = false;
        try { await action(); }
        catch (ArgumentException) { LogStatus.Text = "Enter a prompt and a WebUI response. Check text length and work item format."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LogStatus.Text = "The local log could not be read or saved.";
        }
        finally { LogContent.IsEnabled = true; }
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
