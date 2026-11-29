using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SupraChat;
using SupraChat.Core;

internal static class AgentWorkbenchExperienceChecks
{
    public static void Run(Action<bool, string> check, string output)
    {
        var workbench = new WorkbenchView(enableNativeTerminal: false);
        var window = new Window { Content = workbench, Width = 1120, Height = 850 };
        window.Show();
        void Flush() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        T Named<T>(string name) where T : Control => workbench.FindControl<T>(name) ?? throw new InvalidOperationException("Missing " + name);
        Flush();
        workbench.ApplyTerminalSettings(new(Guid.Parse("10000000-0000-0000-0000-000000000001"), "Synthetic Agent", StartupDirectory: Path.GetFullPath(Path.GetTempPath())));
        var shellDraft = Named<TextBox>("TerminalCommandInput");
        shellDraft.Text = "human shell draft";
        var mode = Named<Button>("AgentModeButton");
        mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        var host = Named<ContentControl>("AgentWorkbenchHost");
        var agent = (AgentWorkbenchView)host.Content!;
        var epoch = agent.Snapshot!.BindingEpoch;
        var prompt = agent.FindControl<TextBox>("AgentPromptInput")!;
        prompt.Text = "human agent draft";
        var availability = agent.FindControl<CheckBox>("AgentAvailabilityPolling")!;
        check(availability.IsChecked == false && !agent.Snapshot!.ModelAvailabilityPollingEnabled,
            "agent_availability_polling_defaults_off_locally");
        availability.IsChecked = true;
        availability.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        check(agent.Snapshot is { Connected: false, ModelAvailabilityPollingEnabled: true } && prompt.Text == "human agent draft",
            "agent_availability_checkbox_preserves_draft_without_starting_connection");
        check(AutomationProperties.GetAutomationId(availability) == "Agent.AvailabilityPolling" &&
            !string.IsNullOrWhiteSpace(AutomationProperties.GetName(availability)), "agent_availability_control_has_accessible_semantics");
        check(host.IsVisible && agent.Snapshot is { Connected: false, Phase: "disconnected" }, "agent_mode_creates_no_process_or_model_turn");
        check(AutomationProperties.GetAutomationId(prompt) == "Agent.Prompt" &&
            !string.IsNullOrWhiteSpace(AutomationProperties.GetName(prompt)), "agent_prompt_has_native_accessibility_semantics");
        mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        check(!host.IsVisible && shellDraft.Text == "human shell draft", "agent_mode_preserves_real_terminal_draft");
        mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        check(ReferenceEquals(host.Content, agent) && agent.Snapshot!.BindingEpoch == epoch && prompt.Text == "human agent draft",
            "terminal_agent_mode_switch_preserves_thread_owner_and_human_draft");
        check(availability.IsChecked == true && agent.Snapshot!.ModelAvailabilityPollingEnabled,
            "agent_polling_preference_survives_mode_switch_without_new_owner");
        using (var image = window.CaptureRenderedFrame())
            image?.Save(Path.Combine(output, "agent-workbench-disconnected.png"));

        var original = agent.Snapshot!;
        var next = new WorkspaceAgentBinding(original.WorkspaceId, "other-synthetic-session", original.WorkingDirectory);
        agent.Bind(next);
        Flush();
        check(agent.Snapshot!.BindingEpoch != epoch && prompt.Text == "", "agent_selection_rebinds_epoch_without_cross_workspace_draft");
        prompt.Text = "second human draft";
        agent.Bind(new(original.WorkspaceId, original.SessionId, original.WorkingDirectory));
        Flush();
        check(prompt.Text == "human agent draft", "agent_restores_original_workspace_draft_without_overwrite");
        check(availability.IsChecked == true && agent.Snapshot!.ModelAvailabilityPollingEnabled && !agent.Snapshot.Connected,
            "agent_perview_polling_preference_survives_rebind_without_connecting");
        availability.IsChecked = false;
        availability.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        check(!agent.Snapshot!.ModelAvailabilityPollingEnabled && prompt.Text == "human agent draft",
            "agent_local_pause_keeps_human_draft");
        agent.SuspendBinding();
        Flush();
        check(!agent.FindControl<Button>("AgentConnectButton")!.IsEnabled && !agent.FindControl<Button>("AgentSendButton")!.IsEnabled &&
            prompt.Text == "human agent draft", "pending_workspace_selection_blocks_actions_preserves_draft");
        agent.Bind(new(original.WorkspaceId, original.SessionId, original.WorkingDirectory));
        Flush();
        var stalePrepared = agent.FindControl<TextBox>("AgentDriftReview")!;
        check(stalePrepared.IsReadOnly, "agent_drift_packet_is_reviewed_before_prompt_staging");
        window.Width = 900; window.Height = 480; window.FontSize = 28;
        Flush();
        var scroll = agent.FindControl<ScrollViewer>("AgentRootScroll")!;
        check(scroll.Viewport.Height > 0 && scroll.Extent.Height >= scroll.Viewport.Height,
            "agent_large_text_compact_pane_remains_vertically_navigable");
        using (var image = window.CaptureRenderedFrame())
            image?.Save(Path.Combine(output, "agent-workbench-compact.png"));
        workbench.CloseWorkspace();
        Flush();
        check(!agent.FindControl<Button>("AgentSendButton")!.IsEffectivelyEnabled, "closed_workspace_has_no_live_agent_actions");
        window.Close();
    }
}
