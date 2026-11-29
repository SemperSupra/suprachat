using System.Text.Json;
using SupraChat.Core;
using SupraChat.WebViewIntegrationProbe;

namespace SupraChat.FullChromeControl;

internal sealed class ApiObservation
{
    public bool Sampled { get; set; }
    public string NamespaceType { get; set; } = "unobserved";
    public bool MethodAvailable { get; set; }
    public bool MethodCompleted { get; set; }
    public bool MethodSucceeded { get; set; }
    public int? BootstrapRegistrationCount { get; set; }
    public string ErrorKind { get; set; } = "none";
}

internal sealed class AfterReloadDocumentObservation
{
    public bool Sampled { get; set; }
    public string ReadyState { get; set; } = "unobserved";
    public bool ExpectedUrlMatches { get; set; }
    public bool OwnedRuntimeMatches { get; set; }
    public bool I18nAvailable { get; set; }
    public bool DashboardMarkerPresent { get; set; }
    public string? DiagnosticErrorCode { get; set; }
}

internal sealed class ControlReceipt
{
#if SUPRACHAT_EDGE158_EXPERIMENT
    public string Schema { get; } = "suprachat-full-edge158-userscript-control/v1";
#else
    public string Schema { get; } = "suprachat-full-chrome-userscript-control/v2";
#endif
#if SUPRACHAT_CFT157_EXPERIMENT
    public string Evidence { get; } = "DISPOSABLE_CFT157_EXPERIMENT_AND_LOOPBACK_ONLY";
#else
#if SUPRACHAT_EDGE158_EXPERIMENT
    public string Evidence { get; } = "DISPOSABLE_FULL_EDGE158_AND_LOOPBACK_ONLY";
#else
    public string Evidence { get; } = "DISPOSABLE_FULL_CHROME_AND_LOOPBACK_ONLY";
#endif
#endif
#if SUPRACHAT_EDGE158_EXPERIMENT
    public string Browser { get; } = "MICROSOFT_EDGE";
#else
    public string Browser { get; } = "GOOGLE_CHROME";
#endif
#if SUPRACHAT_EDGE158_EXPERIMENT
    public string Protocol { get; } = "W3C_WEBDRIVER_LOCAL_MSEDGEDRIVER_PIPE_TO_EDGE";
#else
    public string Protocol { get; } = "W3C_WEBDRIVER_LOCAL_CHROMEDRIVER_PIPE_TO_CHROME";
#endif
    public string ClientVersion { get; } = "Selenium.WebDriver/4.54.0";
#if SUPRACHAT_CFT157_EXPERIMENT
    public string SelectorBaseline { get; } = "CHROME_157_EXPERIMENTAL_PUBLIC_CONTROLS";
#else
#if SUPRACHAT_EDGE158_EXPERIMENT
    public string SelectorBaseline { get; } = "EDGE_158_EXPERIMENTAL_PUBLIC_CONTROLS";
#else
    public string SelectorBaseline { get; } = "CHROME_158_PUBLIC_EXTENSION_CONTROLS";
#endif
#endif
    public string BrowserVersion { get; set; } = "unobserved";
    public string DriverVersion { get; set; } = "unobserved";
    public string ExtensionVersion { get; } = WindowsBrowserExtensions.Version;
    public string ExtensionArchiveSha256 { get; } = WindowsBrowserExtensions.ArchiveSha256;
    public string Phase { get; set; } = "startup";
    public string Classification { get; set; } = "UNQUALIFIED";
    public string? FailurePhase { get; set; }
    public string? FailureCode { get; set; }
    public string? CleanupFailureCode { get; set; }
    public bool Passed { get; set; }
    public bool CompletionObserved { get; set; }
    public bool ArchiveVerified { get; set; }
    public bool PackageUnchangedAfterRun { get; set; }
    public bool FreshProfileObserved { get; set; }
    public bool LaunchArgumentsAudited { get; set; }
    public bool DeveloperModeControlObserved { get; set; }
    public bool DeveloperModeEnabled { get; set; }
    public bool LoadUnpackedControlObserved { get; set; }
    public bool NativeFolderDialogObserved { get; set; }
    public bool NativeFolderFieldObserved { get; set; }
    public bool NativeFolderSelected { get; set; }
    public string? NativePickerDiagnosticCode { get; set; }
    public bool ExtensionInventoryVerified { get; set; }
    public bool AllowUserScriptsControlObserved { get; set; }
    public bool? AllowUserScriptsInitiallyEnabled { get; set; }
    public bool AllowUserScriptsEnabled { get; set; }
    public bool ExtensionReloadControlObserved { get; set; }
    public bool ReloadSuccessToastInitiallyAbsent { get; set; }
    public bool ReloadSuccessToastObserved { get; set; }
    public bool ExtensionContextReloaded { get; set; }
    public ApiObservation ApiBeforePermission { get; set; } = new();
    public ApiObservation ApiAfterPermission { get; set; } = new();
    public AfterReloadDocumentObservation AfterReloadDocument { get; set; } = new();
    public bool DashboardObserved { get; set; }
    public bool CanaryCreatedThroughUpstreamUi { get; set; }
    public bool FirstNavigationObserved { get; set; }
    public bool FirstMarkerSampled { get; set; }
    public bool FirstMarkerPresent { get; set; }
    public string? FirstMarkerDiagnosticCode { get; set; }
    public bool GmStorageReadback { get; set; }
    public bool GmPersistenceObserved { get; set; }
    public bool NonmatchingRouteExcluded { get; set; }
    public bool DisabledScriptExcluded { get; set; }
    public bool ReenabledScriptObserved { get; set; }
    public bool ScriptDeletedThroughUpstreamUi { get; set; }
    public bool DeletedScriptExcluded { get; set; }
    public bool BrowserProcessObserved { get; set; }
    public bool ProcessOwnershipReliable { get; set; }
    public bool ForcedProcessCleanupUsed { get; set; }
    public bool BrowserProcessesExited { get; set; }
    public bool DriverProcessExited { get; set; }
    public bool OwnedFilesRemoved { get; set; }
    public LoopbackFixtureDiagnostics LoopbackFixture { get; set; } = new();
    public bool OwnerProfileUsed { get; } = false;
    public bool AuthenticatedProviderUsed { get; } = false;
    public bool ModelInvoked { get; } = false;
    public bool ExtensionPatched { get; } = false;
    public bool InternalPermissionMutation { get; } = false;
    public bool RawPayloadExported { get; } = false;
    public bool Webview2Qualified { get; } = false;
    public bool HostOnlyCauseEstablished { get; } = false;
    public bool McpQualified { get; } = false;
    public bool ProductionAdmitted { get; } = false;

    internal void Fail(string code, bool cleanup = false)
    {
        Passed = false;
        Classification = "FAILED_OR_ENVIRONMENT_UNQUALIFIED";
        if (FailureCode is null && !cleanup) { FailureCode = code; FailurePhase = Phase; }
        else CleanupFailureCode ??= code;
    }

    internal void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".writing";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(file, this, new JsonSerializerOptions
            { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed class ControlFailure(string code) : Exception(code)
{
    internal string Code { get; } = code;
}
