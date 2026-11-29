using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SupraChat.Core;

namespace SupraChat.Automation;

internal static partial class Program
{
    private const int MaximumDriftInputBytes = 262144;
    private static readonly JsonSerializerOptions DriftInputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 24
    };

    private static object RuntimeDriftContract(string[]? args = null)
    {
        if (args is { Length: > 0 })
            throw new MachineException(2, "INVALID_PARAMS", "runtime-drift-contract does not accept arguments.");
        return new
        {
            schema = "suprachat-runtime-drift-machine/v1",
            input = new[] { "requirements", "baseline (object or null)", "observation" },
            fixtures = "oracles/runtime-drift",
            maximum_input_bytes = MaximumDriftInputBytes,
            time_source = "current host UTC; callers cannot supply an assessment clock",
            evidence_source = "caller-supplied metadata; this endpoint does not inspect a running GUI, harness or model",
            match_means = "comparable metadata matches its candidate reference; no acceptance or behavioral qualification is granted",
            automatic_actions = new[] { "classify", "construct a metadata-only adaptation request" },
            executes_programs = false,
            submits_prompts = false,
            modifies_baselines = false,
            activates_adaptations = false,
            grants_authority = false
        };
    }

    private static object RpcRuntimeDriftContract(JsonElement? parameters)
    {
        if (parameters is not null) StrictProperties(RequireObject(parameters));
        return RuntimeDriftContract();
    }

    private static async Task<object> RuntimeDriftAssessCliAsync(string[] args)
    {
        if (args is ["--stdin"])
        {
            // A bounded read is important here: observations can originate in a
            // browser or another process, and are data rather than instructions.
            var input = new StringBuilder();
            var buffer = new char[4096];
            while (true)
            {
                var count = await Console.In.ReadAsync(buffer);
                if (count == 0) break;
                if (input.Length + count > MaximumDriftInputBytes)
                    throw InvalidDriftInput();
                input.Append(buffer, 0, count);
            }
            return RuntimeDriftAssess(ParseDriftInput(input.ToString()));
        }
        if (args is ["--params", var json])
            return RuntimeDriftAssess(ParseDriftInput(json));
        throw new MachineException(2, "INVALID_PARAMS", "Use runtime-drift-assess --stdin or --params <JSON>.");
    }

    private static JsonElement ParseDriftInput(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaximumDriftInputBytes) throw InvalidDriftInput();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            return RequireObject(document.RootElement).Clone();
        }
        catch (JsonException) { throw InvalidDriftInput(); }
    }

    private static void ValidateDriftJson(JsonElement value, int depth = 0)
    {
        if (depth > 24) throw InvalidDriftInput();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw InvalidDriftInput();
                ValidateDriftJson(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 512) throw InvalidDriftInput();
            foreach (var child in value.EnumerateArray()) ValidateDriftJson(child, depth + 1);
        }
    }

    private static T DriftValue<T>(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            throw InvalidDriftInput();
        try { return value.Deserialize<T>(DriftInputOptions) ?? throw InvalidDriftInput(); }
        catch (JsonException) { throw InvalidDriftInput(); }
        catch (NotSupportedException) { throw InvalidDriftInput(); }
    }

    private static object RuntimeDriftAssess(JsonElement parameters)
    {
        var p = RequireObject(parameters);
        if (Encoding.UTF8.GetByteCount(p.GetRawText()) > MaximumDriftInputBytes) throw InvalidDriftInput();
        ValidateDriftJson(p);
        StrictProperties(p, "requirements", "baseline", "observation");
        var requirements = DriftValue<RuntimeDriftRequirements>(p, "requirements");
        var observation = DriftValue<RuntimeDriftObservation>(p, "observation");
        RuntimeDriftBaseline? baseline = null;
        if (p.TryGetProperty("baseline", out var reference) && reference.ValueKind != JsonValueKind.Null)
            baseline = DriftValue<RuntimeDriftBaseline>(p, "baseline");
        var assessment = RuntimeDrift.Assess(requirements, baseline, observation, DateTimeOffset.UtcNow);
        return new
        {
            schema = "suprachat-runtime-drift-machine/v1",
            evidence_source = "caller-supplied metadata; not independently authenticated by this endpoint",
            running_gui_inspected = false,
            harness_or_model_invoked = false,
            requirements_digest = RuntimeDrift.RequirementsDigest(requirements),
            assessment,
            adaptation_request = RuntimeDrift.CreateAdaptationRequest(assessment)
        };
    }

    private static MachineException InvalidDriftInput() => new(2, "INVALID_PARAMS",
        "Use a bounded drift metadata object with the documented fields, unique names and valid values. No input data was executed.");
}
