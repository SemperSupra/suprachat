using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

internal static class Program
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr handle);

    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || System.Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            return 4;
        if (args.Length != 2 || args[0] is not ("keep" or "destroy" or "destroy-ready"))
            return 4;

        string arm = args[0], output = Path.GetFullPath(args[1]);
        var profile = Path.Combine(Path.GetTempPath(), "sc-r97-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(profile);
        ApplicationConfiguration.Initialize();
        using var form = new Form { Width = 480, Height = 320, Text = "SupraChat native parent lifetime fixture" };
        using var panel = new Panel { Dock = DockStyle.Fill };
        form.Controls.Add(panel);
        int exitCode = 3;
        form.Shown += async (_, _) =>
        {
            string stage = "environment", result = "INCONCLUSIVE";
            bool pendingBeforeDecision = false, windowBefore = false, windowAfter = false;
            bool decisionApplied = false, completed = false, controllerAvailable = false;
            bool cleanupOk = true, completionBeforeDecision = false;
            string? runtime = null, hresult = null, exceptionCategory = null;
            CoreWebView2Controller? controller = null;
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, profile).WaitAsync(TimeSpan.FromSeconds(30));
                runtime = env.BrowserVersionString;
                var parent = panel.Handle;
                windowBefore = IsWindow(parent);
                if (!windowBefore) throw new InvalidOperationException("PARENT_PRECONDITION");
                stage = "controller_request";
                var creation = env.CreateCoreWebView2ControllerAsync(parent);
                pendingBeforeDecision = !creation.IsCompleted;
                if (arm == "destroy-ready")
                {
                    stage = "await_ready";
                    controller = await creation.WaitAsync(TimeSpan.FromSeconds(30));
                    controllerAvailable = controller.CoreWebView2 is not null;
                    completed = true;
                    completionBeforeDecision = controllerAvailable;
                }
                stage = "parent_decision";
                if (arm is "destroy" or "destroy-ready") panel.Dispose();
                windowAfter = IsWindow(parent);
                decisionApplied = true;
                stage = "controller_completion";
                controller ??= await creation.WaitAsync(TimeSpan.FromSeconds(30));
                completed = true;
                if (arm != "destroy-ready")
                    controllerAvailable = controller.CoreWebView2 is not null;
                result = (arm, windowAfter, controllerAvailable, completionBeforeDecision) switch
                {
                    ("keep", true, true, false) => "CONTROLLER_CREATED",
                    ("destroy-ready", false, true, true) => "CREATED_BEFORE_PARENT_DESTRUCTION",
                    _ => "OTHER_COMPLETION"
                };
            }
            catch (Exception ex)
            {
                hresult = unchecked((uint)ex.HResult).ToString("X8");
                exceptionCategory = ex is COMException ? "COM" :
                    ex is TimeoutException ? "TIMEOUT" :
                    ex is OperationCanceledException ? "CANCELLED" :
                    ex is InvalidOperationException ? "INVALID_OPERATION" : "OTHER";
                result = stage == "controller_completion" && decisionApplied && pendingBeforeDecision &&
                    arm == "destroy" && windowBefore && !windowAfter && hresult == "80004004"
                    ? "E_ABORT_AFTER_PARENT_DESTRUCTION" : "OTHER_FAILURE";
            }
            finally
            {
                try { controller?.Close(); }
                catch { cleanupOk = false; }
                bool evidenceComplete = decisionApplied && pendingBeforeDecision && windowBefore &&
                    (arm == "keep" ? windowAfter : !windowAfter);
                bool expected = evidenceComplete && cleanupOk && (arm switch
                {
                    "destroy" => result == "E_ABORT_AFTER_PARENT_DESTRUCTION",
                    "destroy-ready" => result == "CREATED_BEFORE_PARENT_DESTRUCTION",
                    _ => result == "CONTROLLER_CREATED"
                });
                var receipt = new
                {
                    schema = "suprachat-native-parent-lifetime/v1",
                    arm, stage, result, runtime, hresult, exceptionCategory,
                    pendingBeforeDecision, windowBefore, windowAfter, decisionApplied,
                    completed, controllerAvailable, completionBeforeDecision, cleanupOk, evidenceComplete, expected,
                    account_auth = false, provider_navigation = false
                };
                File.WriteAllText(Path.Combine(output, "receipt.json"),
                    JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine(JsonSerializer.Serialize(receipt));
                exitCode = expected ? 0 : evidenceComplete ? 1 : 2;
                form.Close();
            }
        };
        Application.Run(form);
        return exitCode;
    }
}
