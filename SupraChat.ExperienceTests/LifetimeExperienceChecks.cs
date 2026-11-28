using System.Diagnostics;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SupraChat;

internal static class LifetimeExperienceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        // Use the real window coordinator with a preview-only owner and synthetic
        // resources. No processes, credentials, providers, browser or files are used.
        var window = new MainWindow(previewMode: true);
        window.Show();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        void Flush() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Complete(Task task)
        {
            var deadline = Stopwatch.StartNew();
            while (!task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                Flush();
                Thread.Sleep(1);
            }
            Flush();
            if (!task.IsCompleted) throw new InvalidOperationException("Synthetic lifetime operation did not complete.");
        }
        Task<T> Invoke<T>(string method) => (Task<T>)type.GetMethod(method, flags)!.Invoke(window, null)!;
        void Closing(bool value) => type.GetField("_applicationShutdownRequested", flags)!.SetValue(window, value);
        Task<Resource> Start(string name, Func<Task<Resource>> factory, Action<Resource> adopt, Func<Resource, ValueTask> dispose) =>
            (Task<Resource>)type.GetMethod("TrackOwnedServiceStartAsync", flags)!.MakeGenericMethod(typeof(Resource))
                .Invoke(window, [name, factory, adopt, dispose])!;
        bool Dirty() => (bool)type.GetProperty("HasTransientApplicationWork", flags)!.GetValue(window)!;
        try
        {
            Flush();
            check(!Dirty(), "idle_application_has_no_discard_confirmation_reason");
            var input = window.FindControl<TextBox>("PromptBox")!;
            var original = input.Text;
            input.Text = "Synthetic unsaved lab prompt";
            check(Dirty(), "changed_lab_input_requires_close_confirmation");
            var focus = window.FindControl<Button>("ChatPaneFocusButton")!;
            focus.Focus();
            var closeAttempt = (Task)type.GetMethod("RequestApplicationCloseAsync", flags)!.Invoke(window, null)!;
            Flush();
            var confirmation = window.OwnedWindows.Single(item => item.IsVisible);
            var cancel = confirmation.GetVisualDescendants().OfType<Button>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "Application.CancelClose");
            check(ReferenceEquals(confirmation.FocusManager?.GetFocusedElement(), cancel),
                "application_close_initial_focus_is_cancel");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Complete(closeAttempt);
            check(window.IsVisible && input.Text == "Synthetic unsaved lab prompt" &&
                ReferenceEquals(window.FocusManager?.GetFocusedElement(), focus),
                "cancel_application_close_retains_input_and_restores_focus");
            input.Text = original;

            var factory = new TaskCompletionSource<Resource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var adopted = false;
            var disposed = false;
            var first = Start("synthetic connection", () => factory.Task, _ => adopted = true,
                _ => { disposed = true; return new ValueTask(disposal.Task); });
            var duplicateStarted = false;
            var duplicate = Start("synthetic connection", () =>
                { duplicateStarted = true; return Task.FromResult(new Resource()); }, _ => { }, _ => ValueTask.CompletedTask);
            Complete(duplicate);
            check(duplicate.IsFaulted && !duplicateStarted, "same_kind_start_is_refused_before_creating_second_resource");
            _ = duplicate.Exception;
            Closing(true);
            factory.SetResult(new Resource());
            Complete(first);
            check(first.IsFaulted && !adopted, "resource_arriving_after_close_consent_is_not_adopted");
            _ = first.Exception;

            var cleanup = Invoke<IReadOnlyList<string>>("StopOwnedApplicationWorkAsync");
            Flush();
            var dispatcherProgressed = false;
            Dispatcher.UIThread.Post(() => dispatcherProgressed = true);
            Flush();
            check(disposed && !cleanup.IsCompleted && dispatcherProgressed,
                "shutdown_awaits_exact_resource_completion_without_blocking_dispatcher");
            disposal.SetResult();
            Complete(cleanup);
            check(cleanup.Result.Count == 0, "late_resource_cleanup_is_observed_before_success");

            Closing(false);
            var secondFactory = new TaskCompletionSource<Resource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failCleanup = true;
            var second = Start("retryable synthetic connection", () => secondFactory.Task, _ => { },
                _ => failCleanup ? ValueTask.FromException(new IOException("Synthetic cleanup refusal")) : ValueTask.CompletedTask);
            Closing(true);
            secondFactory.SetResult(new Resource());
            Complete(second);
            _ = second.Exception;
            var refused = Invoke<IReadOnlyList<string>>("StopOwnedApplicationWorkAsync");
            Complete(refused);
            check(refused.Result.Count == 1, "failed_cleanup_remains_an_observed_close_blocker");
            failCleanup = false;
            var retried = Invoke<IReadOnlyList<string>>("StopOwnedApplicationWorkAsync");
            Complete(retried);
            check(retried.Result.Count == 0, "cleanup_retry_uses_retained_resource_instead_of_losing_ownership");

            Closing(false);
            var failedStart = Start("failed startup", () => Task.FromException<Resource>(new IOException("Synthetic pre-adoption failure")),
                _ => { }, _ => ValueTask.CompletedTask);
            Complete(failedStart);
            _ = failedStart.Exception;
            Closing(true);
            var afterFailure = Invoke<IReadOnlyList<string>>("StopOwnedApplicationWorkAsync");
            Complete(afterFailure);
            check(afterFailure.Result.Count == 0, "historical_factory_refusal_does_not_invent_owned_shutdown_work");
        }
        finally
        {
            window.Close(); // Preview lifetime has no external services and closes synchronously.
        }
        check(!window.IsVisible, "preview_window_close_needs_no_external_cleanup_or_dialog");
    }

    private sealed class Resource { }
}
