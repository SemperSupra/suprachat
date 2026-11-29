using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.Automation;

internal static partial class Program
{
    private static object LocalDriftWatchContract(string[]? args = null)
    {
        if (args is { Length: > 0 }) throw InvalidLocalWatchInput();
        return LocalDriftWatchService.DescribeContract();
    }

    private static object RpcLocalDriftWatchContract(JsonElement? parameters)
    {
        ValidateLocalWatchParameters(parameters, "contract");
        return LocalDriftWatchContract();
    }

    private static async Task<object> LocalDriftWatchCliAsync(string operation, string[] args) =>
        await LocalDriftWatchRpcAsync(operation, ParseLocalWatchArguments(operation, args));

    private static async Task<object> LocalDriftWatchRpcAsync(string operation, JsonElement? parameters)
    {
        var options = ValidateLocalWatchParameters(parameters, operation);
        try
        {
            await using var watch = new LocalDriftWatchService(options.StateDirectory);
            return operation switch
            {
                "status" => await watch.ReadStatusAsync(),
                "configure" => await watch.UpdateSettingsAsync(options.Enabled, options.CadenceMinutes),
                "check" => await watch.CheckNowAsync(),
                _ => throw InvalidLocalWatchInput()
            };
        }
        catch (MachineException) { throw; }
        catch (ArgumentException) { throw InvalidLocalWatchInput(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or JsonException or OperationCanceledException)
        {
            throw new MachineException(4, "LOCAL_WATCH_UNAVAILABLE",
                "The local watch could not complete this operation. Inspect local watch status and storage access; no model or source adaptation was invoked.");
        }
    }

    private static async Task<int> RunLocalDriftWatchAsync(string[] args)
    {
        var options = ValidateLocalWatchParameters(ParseLocalWatchArguments("run", args), "run");
        await using var watch = new LocalDriftWatchService(options.StateDirectory);
        using var lifetime = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, signal) => { signal.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var terminate = OperatingSystem.IsWindows() ? null :
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
            {
                signal.Cancel = true;
                lifetime.Cancel();
            });
        try
        {
            WriteSuccess(new
            {
                schema = "suprachat-local-drift-watch-foreground/v1",
                state = "STARTING",
                settings_changed = false,
                notice = "This process observes saved local settings. Configure enabled=true to schedule checks; enabled=false pauses them. Ctrl+C or termination stops this process.",
                status = await watch.ReadStatusAsync(lifetime.Token)
            });
            try { await watch.RunAsync(lifetime.Token); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            return WriteSuccess(new
            {
                schema = "suprachat-local-drift-watch-foreground/v1",
                state = "STOPPED",
                settings_changed = false,
                model_calls = 0,
                adaptations_activated = false
            });
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static JsonElement ParseLocalWatchArguments(string operation, string[] args)
    {
        var values = new Dictionary<string, object?>();
        for (var index = 0; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length) throw InvalidLocalWatchInput();
            var key = args[index] switch
            {
                "--state-dir" => "state_directory",
                "--enabled" when operation == "configure" => "enabled",
                "--cadence-minutes" when operation == "configure" => "cadence_minutes",
                _ => throw InvalidLocalWatchInput()
            };
            if (values.ContainsKey(key)) throw InvalidLocalWatchInput();
            var value = args[index + 1];
            values[key] = key switch
            {
                "enabled" when value == "true" => true,
                "enabled" when value == "false" => false,
                "enabled" => throw InvalidLocalWatchInput(),
                "cadence_minutes" when int.TryParse(value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var minutes) => minutes,
                "cadence_minutes" => throw InvalidLocalWatchInput(),
                _ => value
            };
        }
        return JsonSerializer.SerializeToElement(values);
    }

    private sealed record LocalWatchOptions(string? StateDirectory, bool? Enabled, int? CadenceMinutes);

    private static LocalWatchOptions ValidateLocalWatchParameters(JsonElement? parameters, string operation)
    {
        var p = parameters ?? JsonSerializer.SerializeToElement(new { });
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > 16384)
            throw InvalidLocalWatchInput();
        var allowed = operation switch
        {
            "contract" => Array.Empty<string>(),
            "configure" => new[] { "state_directory", "enabled", "cadence_minutes" },
            "status" or "check" or "run" => new[] { "state_directory" },
            _ => throw InvalidLocalWatchInput()
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in p.EnumerateObject())
            if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw InvalidLocalWatchInput();
        string? directory = null;
        if (p.TryGetProperty("state_directory", out var state))
        {
            if (state.ValueKind != JsonValueKind.String || state.GetString() is not { Length: > 0 and <= 4096 } value ||
                value.Contains('\0') || !Path.IsPathFullyQualified(value)) throw InvalidLocalWatchInput();
            try
            {
                directory = Path.GetFullPath(value);
                if (Path.GetPathRoot(directory) == directory) throw InvalidLocalWatchInput();
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            { throw InvalidLocalWatchInput(); }
        }
        bool? enabled = null;
        if (p.TryGetProperty("enabled", out var enable))
        {
            if (enable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidLocalWatchInput();
            enabled = enable.GetBoolean();
        }
        int? cadence = null;
        if (p.TryGetProperty("cadence_minutes", out var interval))
        {
            if (interval.ValueKind != JsonValueKind.Number || !interval.TryGetInt32(out var minutes) || minutes is < LocalDriftWatchService.MinimumCadenceMinutes or > LocalDriftWatchService.MaximumCadenceMinutes) throw InvalidLocalWatchInput();
            cadence = minutes;
        }
        if (operation == "configure" && enabled is null && cadence is null) throw InvalidLocalWatchInput();
        return new(directory, enabled, cadence);
    }

    private static MachineException InvalidLocalWatchInput() => new(2, "INVALID_PARAMS",
        "Use the documented local watch command and unique named parameters. State directory must be absolute; enabled is true or false; cadence is 15 to 1440 minutes. No supplied command or URL is executed.");
}
