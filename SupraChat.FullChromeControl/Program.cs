using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using OpenQA.Selenium;
#if SUPRACHAT_EDGE158_EXPERIMENT
using OpenQA.Selenium.Edge;
using BrowserDriver = OpenQA.Selenium.Edge.EdgeDriver;
using BrowserDriverService = OpenQA.Selenium.Edge.EdgeDriverService;
using BrowserOptions = OpenQA.Selenium.Edge.EdgeOptions;
#else
using OpenQA.Selenium.Chrome;
using BrowserDriver = OpenQA.Selenium.Chrome.ChromeDriver;
using BrowserDriverService = OpenQA.Selenium.Chrome.ChromeDriverService;
using BrowserOptions = OpenQA.Selenium.Chrome.ChromeOptions;
#endif
using SupraChat.Core;
using SupraChat.WebViewIntegrationProbe;

namespace SupraChat.FullChromeControl;

internal static class Program
{
#if SUPRACHAT_EDGE158_EXPERIMENT
    private const string BrowserBinaryName = "msedge.exe";
    private const string DriverBinaryName = "msedgedriver.exe";
    private const string VersionPage = "edge://version/";
#else
    private const string BrowserBinaryName = "chrome.exe";
    private const string DriverBinaryName = "chromedriver.exe";
    private const string VersionPage = "chrome://version/";
#endif
    private static readonly string[] SecurityDefaultsToExclude =
        ["disable-popup-blocking", "disable-client-side-phishing-detection", "password-store", "use-mock-keychain", "test-type"];
    private static readonly string[] ForbiddenSwitches =
        ["no-sandbox", "disable-web-security", "ignore-certificate-errors", "ignore-certificate-errors-spki-list",
         "allow-running-insecure-content", "disable-site-isolation-trials", "enable-unsafe-extension-debugging",
         "load-extension", "disable-extensions-except", "disable-extensions", "disable-component-extensions-with-background-pages",
         "remote-debugging-port", "disable-popup-blocking", "disable-client-side-phishing-detection", "password-store", "use-mock-keychain", "test-type"];

    [STAThread]
    public static int Main(string[] args)
    {
        // This fixture is deliberately not an owner-profile launcher.
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            args is not ["--archive", var archive, "--chrome", var chrome, "--driver", var driverPath, "--receipt", var receiptPath] ||
            new[] { archive, chrome, driverPath, receiptPath }.Any(value => !Path.IsPathFullyQualified(value)) ||
            !File.Exists(archive) || !File.Exists(chrome) || !File.Exists(driverPath) || File.Exists(receiptPath) ||
            File.Exists(receiptPath + ".writing") || !Path.GetFileName(chrome).Equals(BrowserBinaryName, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(driverPath).Equals(DriverBinaryName, StringComparison.OrdinalIgnoreCase)) return 64;
        return RunAsync(archive, chrome, driverPath, receiptPath).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(string archive, string chrome, string driverPath, string receiptPath)
    {
        var receipt = new ControlReceipt();
        var root = Path.Combine(Path.GetTempPath(), "SupraChat-FullChrome-Control-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "profile");
        var extensions = Path.Combine(root, "extensions");
        BrowserDriverService? service = null;
        BrowserDriver? browser = null;
        OwnedProcesses? processes = null;
        LoopbackFixture? fixture = null;
        PreparedBrowserExtension? prepared = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        using var processMonitorLifetime = new CancellationTokenSource();
        Task? processMonitor = null;
        var ownershipFault = 0;
        var lifecycleComplete = false;

        void Phase(string value)
        {
            receipt.Phase = value;
            receipt.Write(receiptPath);
            File.WriteAllText(Path.ChangeExtension(receiptPath, ".phase.txt"), value);
            Console.WriteLine("FULL_CHROME_PHASE " + value);
        }

        try
        {
            Phase("verify-owned-inputs");
            if (Directory.Exists(root)) throw new ControlFailure("OWNED_ROOT_NOT_FRESH");
            Directory.CreateDirectory(root);
            if (Directory.Exists(profile)) throw new ControlFailure("PROFILE_NOT_FRESH");
            prepared = await WindowsBrowserExtensions.PreparePinnedAsync(archive, extensions, deadline.Token);
            receipt.ArchiveVerified = true;
            fixture = new LoopbackFixture();

            Phase("start-owned-chromedriver");
            service = BrowserDriverService.CreateDefaultService(Path.GetDirectoryName(driverPath)!, Path.GetFileName(driverPath));
            service.HostName = "127.0.0.1";
            service.SuppressInitialDiagnosticInformation = true;
            service.HideCommandPromptWindow = true;
            // The pinned public StartAsync launches an explicit-path driver
            // before its readiness await. Observe that PID before any Chrome
            // new-session request, including when readiness later fails.
            var serviceStart = service.StartAsync(deadline.Token);
            string? startupFailure = null;
            try
            {
                var driverId = service.ProcessId;
                if (driverId > 0)
                {
                    var owned = new OwnedProcesses(driverId);
                    processes = owned;
                    processMonitor = Task.Run(async () =>
                    {
                        while (!processMonitorLifetime.IsCancellationRequested)
                        {
                            try { owned.Refresh(); }
                            catch (Exception error) when (error is not OutOfMemoryException)
                            { Interlocked.Exchange(ref ownershipFault, 1); }
                            try { await Task.Delay(50, processMonitorLifetime.Token); }
                            catch (OperationCanceledException) when (processMonitorLifetime.IsCancellationRequested) { break; }
                        }
                    });
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                startupFailure = FailureCode(error);
                Interlocked.Exchange(ref ownershipFault, 1);
            }
            // Always settle startup before service disposal; preserve an
            // earlier ownership failure if readiness fails independently.
            try { await serviceStart; }
            catch (Exception error) when (error is not OutOfMemoryException) { startupFailure ??= FailureCode(error); }
            if (startupFailure is not null) throw new ControlFailure(startupFailure);
            if (processes is null) throw new ControlFailure("DRIVER_PROCESS_UNOBSERVED");
            var options = new BrowserOptions
            {
                BinaryLocation = chrome,
                AcceptInsecureCertificates = false,
                PageLoadStrategy = PageLoadStrategy.Normal
            };
            options.AddArguments("--user-data-dir=" + profile, "--lang=en-US", "--remote-debugging-pipe");
            options.AddExcludedArguments(SecurityDefaultsToExclude);
            // The driver target-filter capability is not Selenium's
            // enable-webextensions convenience switch or an install shortcut.
#if SUPRACHAT_EDGE158_EXPERIMENT
            options.AddAdditionalEdgeOption("enableExtensionTargets", true);
#else
            options.AddAdditionalChromeOption("enableExtensionTargets", true);
#endif
            browser = new BrowserDriver(service, options, TimeSpan.FromSeconds(20));
            browser.Manage().Timeouts().ImplicitWait = TimeSpan.Zero;
            browser.Manage().Timeouts().PageLoad = TimeSpan.FromSeconds(15);
            browser.Manage().Timeouts().AsynchronousJavaScript = TimeSpan.FromSeconds(3);
            processes.Refresh();

            Phase("audit-actual-browser-launch");
            receipt.BrowserVersion = Version(browser.Capabilities.GetCapability("browserVersion"));
#if SUPRACHAT_EDGE158_EXPERIMENT
            if (browser.Capabilities.GetCapability("msedge") is not IReadOnlyDictionary<string, object> edgeCapabilities ||
                !edgeCapabilities.TryGetValue("msedgedriverVersion", out var version)) throw new ControlFailure("DRIVER_VERSION_UNOBSERVED");
#else
            if (browser.Capabilities.GetCapability("chrome") is not IReadOnlyDictionary<string, object> chromeCapabilities ||
                !chromeCapabilities.TryGetValue("chromedriverVersion", out var version)) throw new ControlFailure("DRIVER_VERSION_UNOBSERVED");
#endif
            receipt.DriverVersion = Version(version);
#if SUPRACHAT_EDGE158_EXPERIMENT
            if (!receipt.BrowserVersion.StartsWith("158.", StringComparison.Ordinal)) throw new ControlFailure("BROWSER_OUTSIDE_SELECTOR_BASELINE");
#elif SUPRACHAT_CFT157_EXPERIMENT
            if (!receipt.BrowserVersion.StartsWith("157.", StringComparison.Ordinal)) throw new ControlFailure("BROWSER_OUTSIDE_SELECTOR_BASELINE");
#else
            if (!receipt.BrowserVersion.StartsWith("158.", StringComparison.Ordinal)) throw new ControlFailure("BROWSER_OUTSIDE_SELECTOR_BASELINE");
#endif
            if (!receipt.BrowserVersion.Split('.').Take(3).SequenceEqual(receipt.DriverVersion.Split('.').Take(3)))
                throw new ControlFailure("BROWSER_DRIVER_VERSION_MISMATCH");
            AuditLaunch(browser, profile, chrome);
            receipt.FreshProfileObserved = receipt.LaunchArgumentsAudited = true;
            if (Volatile.Read(ref ownershipFault) != 0) throw new ControlFailure("PROCESS_OWNERSHIP_UNAVAILABLE");
            await new ChromeCanary(browser, processes, fixture, receipt, Phase, deadline.Token).RunAsync(prepared.DirectoryPath);
            lifecycleComplete = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            receipt.Fail(FailureCode(error));
        }
        finally
        {
            // The first failed phase stays in FailurePhase. Cleanup failures do
            // not rewrite a permission/control/GM failure as successful.
            try { Phase("close-owned-browser"); }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail("RECEIPT_CHECKPOINT_FAILED", cleanup: true); }
            try { processes?.Refresh(); }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail(FailureCode(error), cleanup: true); }
            try { browser?.Quit(); }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail("BROWSER_QUIT_UNCONFIRMED", cleanup: true); }
            try { browser?.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail("BROWSER_DISPOSE_UNCONFIRMED", cleanup: true); }
            try { service?.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail("DRIVER_DISPOSE_UNCONFIRMED", cleanup: true); }
            try
            {
                if (processes is not null)
                {
                    receipt.ForcedProcessCleanupUsed = await processes.StopRemainingAsync();
                    receipt.BrowserProcessObserved = processes.BrowserSeen;
                    receipt.BrowserProcessesExited = processes.DescendantsExited;
                    receipt.DriverProcessExited = processes.DriverExited;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail(FailureCode(error), cleanup: true); }
            receipt.ForcedProcessCleanupUsed |= processes?.ForcedCleanupUsed == true;
            processMonitorLifetime.Cancel();
            if (processMonitor is not null) await processMonitor;
            receipt.ProcessOwnershipReliable = processes is not null && Volatile.Read(ref ownershipFault) == 0;
            try
            {
                if (prepared is not null)
                {
                    // Reuses the same exact archive/directory integrity checks.
                    await WindowsBrowserExtensions.PreparePinnedAsync(archive, extensions);
                    receipt.PackageUnchangedAfterRun = true;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail(FailureCode(error), cleanup: true); }
            try
            {
                if (fixture is not null)
                {
                    await fixture.DisposeAsync();
                    receipt.LoopbackFixture = fixture.Observe();
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail(FailureCode(error), cleanup: true); }
            try
            {
                if (Directory.Exists(root))
                {
                    if (processes is not null && (!receipt.BrowserProcessesExited || !receipt.DriverProcessExited))
                        throw new ControlFailure("PROFILE_DELETE_BEFORE_PROCESS_EXIT_REFUSED");
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(root, recursive: true);
                }
                receipt.OwnedFilesRemoved = !Directory.Exists(root);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { receipt.Fail(FailureCode(error), cleanup: true); }
            receipt.CompletionObserved = true;
            receipt.Passed = lifecycleComplete && receipt.FailureCode is null && receipt.CleanupFailureCode is null &&
                receipt.ReloadSuccessToastInitiallyAbsent && receipt.ReloadSuccessToastObserved &&
                receipt.AfterReloadDocument.Sampled && receipt.AfterReloadDocument.ExpectedUrlMatches &&
                receipt.AfterReloadDocument.OwnedRuntimeMatches && receipt.AfterReloadDocument.I18nAvailable &&
                receipt.AfterReloadDocument.DashboardMarkerPresent && receipt.AfterReloadDocument.DiagnosticErrorCode is null &&
                receipt.BrowserProcessObserved && receipt.ProcessOwnershipReliable && receipt.BrowserProcessesExited &&
                receipt.DriverProcessExited && !receipt.ForcedProcessCleanupUsed && receipt.PackageUnchangedAfterRun && receipt.OwnedFilesRemoved &&
                receipt.FirstMarkerSampled && receipt.FirstMarkerPresent && receipt.FirstMarkerDiagnosticCode is null &&
                receipt.LoopbackFixture.AcceptLoopStopped && receipt.LoopbackFixture.OwnedClientsDrained &&
                receipt.LoopbackFixture.ActiveClients == 0 && receipt.LoopbackFixture.PeakActiveClients <= LoopbackFixture.ClientLimit;
            if (receipt.Passed)
            {
#if SUPRACHAT_EDGE158_EXPERIMENT
                receipt.Classification = "QUALIFIED_DISPOSABLE_FULL_EDGE158_CANARY";
#else
                receipt.Classification = "QUALIFIED_DISPOSABLE_FULL_CHROME_CANARY";
#endif
                receipt.Phase = "verified";
            }
            else if (receipt.FailureCode is null && receipt.CleanupFailureCode is null) receipt.Fail("COMPLETION_GATE_UNCONFIRMED");
            receipt.Write(receiptPath);
            Console.WriteLine(receipt.Passed ? "FULL_CHROME_CANARY_PASS" : "FULL_CHROME_CANARY_FAILED");
        }
        return receipt.Passed ? 0 : 1;
    }

    private static string Version(object? value)
    {
        var text = value?.ToString();
        if (text is null || text.Length > 256) throw new ControlFailure("VERSION_UNOBSERVED");
        var match = Regex.Match(text, "\\A[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+(?= |$)");
        return match.Success ? match.Value : throw new ControlFailure("VERSION_UNOBSERVED");
    }

    private static void AuditLaunch(BrowserDriver browser, string profile, string expectedExecutable)
    {
#if SUPRACHAT_EDGE158_EXPERIMENT
        // EdgeDriver on the tested hosted image does not expose edge://version
        // through a WebDriver-owned page. Instead use the standard read-only CDP
        // Browser.getBrowserCommandLine response, supported by Selenium 4.54.0
        // via ExecuteCdpCommand. It requires the browser's normal
        // --enable-automation, and must not be simulated or set by us.
        // Keep paths and actual switches process-local, not in receipt/logs.
        if (browser.Capabilities.GetCapability("browserName")?.ToString() != "MicrosoftEdge")
            throw new ControlFailure("EDGE_BROWSER_IDENTITY_UNCONFIRMED");
        object? observed;
        try
        {
            observed = browser.ExecuteCdpCommand("Browser.getBrowserCommandLine", new Dictionary<string, object?>());
        }
        catch (WebDriverException)
        {
            throw new ControlFailure("EDGE_CDP_COMMANDLINE_UNAVAILABLE");
        }
        if (observed is null) throw new ControlFailure("EDGE_CDP_COMMANDLINE_UNAVAILABLE");
        var serialized = JsonSerializer.Serialize(observed);
        if (serialized.Length is < 10 or > 32768) throw new ControlFailure("EDGE_CDP_COMMANDLINE_INVALID");
        using var document = JsonDocument.Parse(serialized, new JsonDocumentOptions { MaxDepth = 16 });
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("arguments", out var observedArguments) ||
            observedArguments.ValueKind != JsonValueKind.Array ||
            observedArguments.GetArrayLength() is < 2 or > 128)
            throw new ControlFailure("EDGE_CDP_COMMANDLINE_INVALID");
        var arguments = observedArguments.EnumerateArray().Select(value =>
        {
            if (value.ValueKind != JsonValueKind.String) throw new ControlFailure("EDGE_CDP_COMMANDLINE_INVALID");
            var argument = value.GetString();
            if (argument is null || argument.Length is < 1 or > 4096)
                throw new ControlFailure("EDGE_CDP_COMMANDLINE_INVALID");
            return argument;
        }).ToArray();
        if (!Path.IsPathFullyQualified(arguments[0]) ||
            !Path.GetFullPath(arguments[0]).Equals(Path.GetFullPath(expectedExecutable), StringComparison.OrdinalIgnoreCase))
            throw new ControlFailure("EDGE_ACTUAL_EXECUTABLE_MISMATCH");
#else
        browser.Navigate().GoToUrl(VersionPage);
        if (browser.Url != VersionPage) throw new ControlFailure("BROWSER_PROVENANCE_PAGE_UNAVAILABLE");
        var command = browser.ExecuteScript("return document.querySelector('#command_line')?.textContent;") as string;
        var actualProfile = browser.ExecuteScript("return document.querySelector('#profile_path')?.textContent;") as string;
        if (command is null || command.Length is < 1 or > 32768 || actualProfile is null || actualProfile.Length > 4096)
            throw new ControlFailure("BROWSER_PROVENANCE_UNAVAILABLE");
        var arguments = SplitCommandLine(command);
#endif
        var switches = arguments.Where(value => value.StartsWith("--", StringComparison.Ordinal)).ToArray();
        foreach (var value in switches)
        {
            var name = value[2..].Split('=', 2)[0];
            if (ForbiddenSwitches.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                name.Equals("disable-features", StringComparison.OrdinalIgnoreCase) &&
                new[] { "SiteIsolation", "OriginIsolation", "WebSecurity", "UserScripts", "Extension" }
                    .Any(feature => value.Contains(feature, StringComparison.OrdinalIgnoreCase)))
                throw new ControlFailure("FORBIDDEN_BROWSER_LAUNCH_OVERRIDE");
        }
        if (!switches.Contains("--remote-debugging-pipe", StringComparer.Ordinal) ||
            switches.Count(value => value.StartsWith("--user-data-dir=", StringComparison.Ordinal)) != 1 ||
            !switches.Contains("--user-data-dir=" + profile, StringComparer.OrdinalIgnoreCase))
            throw new ControlFailure("OWNED_PROFILE_OR_PIPE_UNCONFIRMED");
#if !SUPRACHAT_EDGE158_EXPERIMENT
        if (!Path.GetFullPath(actualProfile.Trim()).StartsWith(
                Path.GetFullPath(profile) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ControlFailure("OWNED_PROFILE_OR_PIPE_UNCONFIRMED");
#endif
    }

    private static string[] SplitCommandLine(string text)
    {
        var pointer = CommandLineToArgvW(text, out var count);
        if (pointer == IntPtr.Zero || count is < 1 or > 128) throw new ControlFailure("COMMAND_LINE_PARSE_FAILED");
        try
        {
            return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size))
                ?? throw new ControlFailure("COMMAND_LINE_PARSE_FAILED")).ToArray();
        }
        finally { LocalFree(pointer); }
    }

    private static string FailureCode(Exception error) => error switch
    {
        ControlFailure failure => failure.Code,
        OperationCanceledException => "OVERALL_DEADLINE",
        WebDriverTimeoutException => "WEBDRIVER_DEADLINE",
        // Match the pinned client's public exception types. Never export a
        // vendor message, stack trace, DOM fragment, target or profile path.
        ElementClickInterceptedException => "WEBDRIVER_CLICK_INTERCEPTED",
        ElementNotInteractableException => "WEBDRIVER_NOT_INTERACTABLE",
        InvalidElementStateException => "WEBDRIVER_INVALID_ELEMENT_STATE",
        StaleElementReferenceException => "WEBDRIVER_STALE_ELEMENT",
        DetachedShadowRootException => "WEBDRIVER_DETACHED_SHADOW_ROOT",
        NoSuchShadowRootException => "WEBDRIVER_NO_SHADOW_ROOT",
        NoSuchElementException => "WEBDRIVER_NO_ELEMENT",
        NoSuchWindowException => "WEBDRIVER_NO_WINDOW",
        NoSuchFrameException => "WEBDRIVER_NO_FRAME",
        UnhandledAlertException => "WEBDRIVER_UNEXPECTED_ALERT",
        NoAlertPresentException => "WEBDRIVER_NO_ALERT",
        InvalidSelectorException => "WEBDRIVER_INVALID_SELECTOR",
        JavaScriptException => "WEBDRIVER_JAVASCRIPT_ERROR",
        WebDriverArgumentException => "WEBDRIVER_INVALID_ARGUMENT",
        MoveTargetOutOfBoundsException => "WEBDRIVER_TARGET_OUT_OF_BOUNDS",
        InsecureCertificateException => "WEBDRIVER_INSECURE_CERTIFICATE",
        UnknownErrorException => "WEBDRIVER_REMOTE_UNKNOWN_ERROR",
        UnknownMethodException => "WEBDRIVER_UNKNOWN_METHOD",
        UnsupportedOperationException => "WEBDRIVER_UNSUPPORTED_OPERATION",
        WebDriverException => "WEBDRIVER_OPERATION_FAILED",
        UnauthorizedAccessException => "OWNED_FILE_ACCESS_REFUSED",
        IOException => "OWNED_IO_FAILED",
        System.Windows.Automation.ElementNotAvailableException => "NATIVE_CONTROL_RETIRED",
        System.Runtime.InteropServices.COMException => "NATIVE_CONTROL_CALL_FAILED",
        _ => "HOST_OPERATION_FAILED"
    };
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
