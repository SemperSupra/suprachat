using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SupraChat.Core;

public static class CodexAppServer
{
    // The workspace Agent uses Codex's own account/configuration. The older Lab
    // adapter below remains separate; browser cookies and host tokens never enter
    // this native launch path.
    public static ProcessStartInfo BuildNativeStartInfo(string workspace, string? executable = null)
    {
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
            throw new ArgumentException("AGENT_WORKSPACE_UNAVAILABLE", nameof(workspace));
        var start = new ProcessStartInfo(executable ?? ResolveExecutable())
        {
            WorkingDirectory = Path.GetFullPath(workspace),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add("stdio://");
        return start;
    }

    public static Process StartNative(string workspace) =>
        Process.Start(BuildNativeStartInfo(workspace))
        ?? throw new InvalidOperationException("AGENT_PROCESS_START_FAILED");

    public static IReadOnlyList<string> Arguments { get; } = new[]
    {
        "app-server",
        "--listen", "stdio://",
        "-c", "model_provider=\"openai_chatgpt_plan\"",
        "-c", "model_providers.openai_chatgpt_plan.name=\"ChatGPT plan\"",
        "-c", "model_providers.openai_chatgpt_plan.base_url=\"https://api.openai.com/v1\"",
        "-c", "model_providers.openai_chatgpt_plan.env_key=\"ACCESS_TOKEN\"",
        "-c", "model_providers.openai_chatgpt_plan.wire_api=\"responses\"",
        "-c", "model_providers.openai_chatgpt_plan.requires_openai_auth=false",
        "-c", "model_providers.openai_chatgpt_plan.supports_websockets=false"
    };

    public static string ResolveExecutable(string? baseDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        var name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "codex.exe" : "codex";

        var candidates = new[]
        {
            Path.Combine(baseDirectory, "runtime", "codex", name),
            Path.Combine(baseDirectory, "codex", name),
            Path.Combine(baseDirectory, name)
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        // Development fallback. Packaged builds are expected to carry a pinned runtime.
        return name;
    }

    public static Process Start(string accessToken, bool useNativeSubscription = false)
    {
        var psi = new ProcessStartInfo(ResolveExecutable())
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (useNativeSubscription)
        {
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--listen");
            psi.ArgumentList.Add("stdio://");
        }
        else
        {
            foreach (var arg in Arguments)
                psi.ArgumentList.Add(arg);
            psi.Environment["ACCESS_TOKEN"] = accessToken;
        }

        return Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start codex app-server.");
    }
}
