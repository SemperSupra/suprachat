namespace SupraChat.Core;

public static class AccessibilityContract
{
    public const string Schema = "suprachat-accessibility/v1";

    public static string PrimaryModifierName =>
        OperatingSystem.IsMacOS() ? "Command" : "Control";

    public static AccessibilityDescriptor Describe() => new(
        Schema,
        "SupraChat",
        PlatformName(),
        new AccessibilityHuman(
            KeyboardOnly: true,
            ScreenReaderSemantics: true,
            StableAutomationIds: true,
            SemanticHeadings: true,
            LabeledInputs: true,
            LiveStatusRegions: true,
            StateNeverColorOnly: true,
            SystemTheme: true,
            HighContrastFollowsPlatform: true,
            DpiRenderScaling: true,
            UserAdjustableInterfaceScale: true,
            InterfaceScaleMinimum: AccessibilityPreferencesStore.MinimumScale,
            InterfaceScaleMaximum: AccessibilityPreferencesStore.MaximumScale,
            ReducedMotionPreference: true,
            RequiredPointerGestures: false,
            RequiredCustomMotion: false,
            BrowserAccessibilityFallback: true,
            Shortcuts: new[]
            {
                $"{PrimaryModifierName}+1",
                $"{PrimaryModifierName}+2",
                $"{PrimaryModifierName}+3",
                $"{PrimaryModifierName}+4",
                $"{PrimaryModifierName}+5",
                $"{PrimaryModifierName}+Comma",
                $"{PrimaryModifierName}+T",
                $"{PrimaryModifierName}+Plus",
                $"{PrimaryModifierName}+Minus",
                $"{PrimaryModifierName}+0",
                "F6",
                "Shift+F6"
            }),
        new AccessibilityAutomation(
            ScreenScrapingRequired: false,
            DeterministicJson: true,
            StableExitCodes: true,
            SemanticCommands: true),
        new AccessibilityAgent(
            ScreenScrapingRequired: false,
            Protocol: "json-rpc-2.0-stdio",
            SemanticMethods: true,
            HumanConsentBoundariesPreserved: true),
        new AccessibilityConsequentialInteraction(
            TranscriptForSpokenOutputRequired: true,
            TextEquivalentForAudioOnlyStateRequired: true,
            TextEquivalentForVisualOnlyStateRequired: true,
            StructuredPermissionStateRequired: true,
            KeyboardReachableStopCancelRequired: true,
            MachineReadableOperationalStateRequired: true),
        new AccessibilityQualification(
            ContractDocument: "ACCESSIBILITY.md",
            AccessibilityRegressionIsFailure: true));

    private static string PlatformName() =>
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsMacOS() ? "macos" :
        OperatingSystem.IsLinux() ? "linux" :
        "unknown";
}

public sealed record AccessibilityDescriptor(
    string Schema,
    string Product,
    string Platform,
    AccessibilityHuman Human,
    AccessibilityAutomation Automation,
    AccessibilityAgent Agent,
    AccessibilityConsequentialInteraction ConsequentialInteraction,
    AccessibilityQualification Qualification);

public sealed record AccessibilityHuman(
    bool KeyboardOnly,
    bool ScreenReaderSemantics,
    bool StableAutomationIds,
    bool SemanticHeadings,
    bool LabeledInputs,
    bool LiveStatusRegions,
    bool StateNeverColorOnly,
    bool SystemTheme,
    bool HighContrastFollowsPlatform,
    bool DpiRenderScaling,
    bool UserAdjustableInterfaceScale,
    double InterfaceScaleMinimum,
    double InterfaceScaleMaximum,
    bool ReducedMotionPreference,
    bool RequiredPointerGestures,
    bool RequiredCustomMotion,
    bool BrowserAccessibilityFallback,
    string[] Shortcuts);

public sealed record AccessibilityAutomation(
    bool ScreenScrapingRequired,
    bool DeterministicJson,
    bool StableExitCodes,
    bool SemanticCommands);

public sealed record AccessibilityAgent(
    bool ScreenScrapingRequired,
    string Protocol,
    bool SemanticMethods,
    bool HumanConsentBoundariesPreserved);

public sealed record AccessibilityConsequentialInteraction(
    bool TranscriptForSpokenOutputRequired,
    bool TextEquivalentForAudioOnlyStateRequired,
    bool TextEquivalentForVisualOnlyStateRequired,
    bool StructuredPermissionStateRequired,
    bool KeyboardReachableStopCancelRequired,
    bool MachineReadableOperationalStateRequired);

public sealed record AccessibilityQualification(
    string ContractDocument,
    bool AccessibilityRegressionIsFailure)
{
    // The v1 Human flags declare product requirements. They do not certify a
    // particular OS, compositor, browser engine, assistive technology or build.
    public string Status { get; init; } = "DECLARED_NOT_NATIVE_VERIFIED";
    public bool NativeAssistiveTechnologyVerified { get; init; } = false;
    public string Scope { get; init; } =
        "Declared implementation requirements; not a runtime accessibility result.";
    public string[] RequiredEvidence { get; init; } =
    [
        "Exact application build, operating system, desktop backend and assistive-technology versions.",
        "Keyboard-only task completion, visible focus and focus restoration after dialogs.",
        "Native accessibility-tree names, roles, states and changing-status announcements.",
        "Screen-reader traversal and input across native and embedded WebView boundaries.",
        "Text scaling, narrow-window layout, contrast and motion settings on the target system."
    ];
    public string[] Limitations { get; init; } =
    [
        "Source metadata and automated contract checks do not establish native assistive-technology acceptance.",
        "Embedded ChatGPT and terminal accessibility depend on the actual WebView engine and platform bridge.",
        "Linux X11/XWayland and native Wayland require separate qualification; framework support is version-specific.",
        "English is the current product UI language; German and Thai UI localization and input/layout qualification remain outstanding.",
        "A saved preference or declared high-contrast requirement does not prove the active desktop has applied it."
    ];
}
