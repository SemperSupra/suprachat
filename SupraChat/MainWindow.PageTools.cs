using Avalonia.Interactivity;

namespace SupraChat;

public partial class MainWindow
{
    private readonly Dictionary<Guid, BrowserPageInspector> _pageInspectors = new();

    private void PageInspector_Click(object? sender, RoutedEventArgs e)
    {
        if (_previewMode || _activeChatSession is not { } session || _applicationShutdownRequested) return;
        if (_pageInspectors.TryGetValue(session.Settings.Id, out var existing)) { existing.Activate(); return; }
        var inspector = new BrowserPageInspector(session.Settings.Id, session.Settings.Name, session.WebView,
            this, _accessibilityPreferences.InterfaceScale,
            () => !_applicationShutdownRequested && _pairedChatSessions.Contains(session) && !_closingWorkspaces.Contains(session.Settings.Id),
            () => ReferenceEquals(_activeChatSession, session),
            session.Workbench.ReviewObservedPageTextAsync, session.Workbench.ReadPagePromptDraft);
        _pageInspectors.Add(session.Settings.Id, inspector);
        inspector.Closed += (_, _) => _pageInspectors.Remove(session.Settings.Id);
        inspector.Show(this);
    }

    private void InitializePageObservation(PairedChatSession session)
    {
        session.WebView.NavigationStarted += (_, _) =>
        { if (_pageInspectors.TryGetValue(session.Settings.Id, out var inspector)) inspector.NavigationChanged(); };
        session.WebView.NavigationCompleted += (_, args) =>
        { if (args.IsSuccess && _pageInspectors.TryGetValue(session.Settings.Id, out var inspector)) inspector.NavigationCompleted(); };
        session.WebView.AdapterDestroyed += (_, _) =>
        { if (_pageInspectors.TryGetValue(session.Settings.Id, out var inspector)) inspector.NavigationChanged(); };
    }

    private void ClosePageInspector(PairedChatSession session)
    { if (_pageInspectors.TryGetValue(session.Settings.Id, out var inspector)) inspector.Close(); }
}
