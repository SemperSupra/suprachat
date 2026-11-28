using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.ContractTests;

public static class BrowserCapabilityContractTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        using var contract = JsonDocument.Parse(JsonSerializer.Serialize(BrowserCapabilityContract.Describe()));
        var root = contract.RootElement;
        Require(root.GetProperty("schema").GetString() == BrowserCapabilityContract.Schema, "Schema missing");
        Require(root.GetProperty("state").GetString() == "CONTRACT_ONLY_NOT_CONNECTED", "Connection boundary missing");
        Require(!root.GetProperty("live_provider_adapter_connected").GetBoolean(), "No provider is connected");
        Require(!root.GetProperty("live_dom_observed").GetBoolean(), "No DOM has been observed");
        Require(root.GetProperty("audiences").EnumerateArray().Select(x => x.GetString()).SequenceEqual(
            new[] { "human", "automation", "agent" }), "Three audience contract missing");

        var registry = BrowserCapabilityRegistry.CreateDefault();
        var sensors = registry.GetSensors();
        var actuators = registry.GetActuators();
        Require(sensors.Select(x => x.SensorId).Order().SequenceEqual(new[]
            { "aria-snapshot", "experience-mode-detector", "network-metadata", "page-metadata" }), "Sensor catalog mismatch");
        Require(actuators.Select(x => x.ActuatorId).Order().SequenceEqual(new[]
            { "dom-interaction", "page-navigation" }), "Actuator catalog mismatch");
        Require(sensors.All(x => !x.Active && x.EngineVersion == "NOT_CONNECTED"), "Disconnected sensors cannot report active or a running engine");
        Require(actuators.All(x => !x.Enabled && !x.RollbackSupported), "Disconnected actions cannot report enabled or rollback support");

        foreach (var sensor in sensors)
        {
            var observation = await registry.ObserveSensorAsync(sensor.SensorId);
            Require(observation.Schema == BrowserCapabilityContract.ObservationSchema, "Observation schema mismatch");
            Require(observation.Completeness == "NOT_CONNECTED", $"{sensor.SensorId} must not claim a complete observation");
            Require(observation.Data["adapter"] as string == "NOT_CONNECTED", "Adapter state missing");
            Require(observation.Data["live_observation"] is false, "No default sensor has observed a page");
        }
        var page = await registry.ObserveSensorAsync("page-metadata");
        Require(page.Data["page_state"] as string == "UNKNOWN" && page.Data["has_active_session"] is null,
            "Disconnected page state and session presence are unknown");
        Require(!page.Data.ContainsKey("title") && !page.Data.ContainsKey("sanitized_origin"), "No unobserved page title or origin");
        var aria = await registry.ObserveSensorAsync("aria-snapshot");
        Require(aria.Data["role_count"] is null, "No invented ARIA role count");
        var network = await registry.ObserveSensorAsync("network-metadata");
        Require(network.Data["cdp_attached"] is false && network.Data["evidence"] as string == "NONE",
            "Default network port is not a CDP attachment or a fixture capture");
        Require(!network.Data.ContainsKey("observed_http_requests") && !network.Data.ContainsKey("synthetic_events_count"),
            "Default network port must not invent an observed zero or start a fixture");
        foreach (var key in new[] { "contains_authorization_header", "contains_cookie_header", "contains_body_payload" })
            Require(network.Data[key] is false, $"Network port must not contain {key}");
        Require((await registry.ObserveSensorAsync("missing")).Completeness == "NOT_FOUND", "Unknown sensor must remain distinguishable");

        // A caller can supply plausible request data and an arbitrary lease string.
        // Neither authorizes an effect nor connects a native WebView.
        foreach (var id in new[] { "page-navigation", "dom-interaction" })
        {
            foreach (var lease in new[] { null, "", " ", "lease-valid-001", "owner-claimed-token" })
            {
                var result = await registry.ExecuteActuatorAsync(Request(id, lease));
                Require(!result.Success && !result.EffectVerified, "An unbound port cannot report an executed/verified effect");
                Require(result.Outcome == (string.IsNullOrWhiteSpace(lease)
                    ? "REFUSED_LEASE_REQUIRED" : "REFUSED_ADAPTER_NOT_CONNECTED"), "Precise refusal boundary missing");
            }
        }
        var missingAction = await registry.ExecuteActuatorAsync(Request("missing", "lease"));
        Require(!missingAction.Success && !missingAction.EffectVerified && missingAction.Outcome == "REFUSED_NOT_FOUND",
            "Unknown actuator must remain distinguishable");

        // Calling the implementations directly cannot bypass the disconnected state.
        var navigation = new PageNavigationActuator();
        var directNavigation = await navigation.ExecuteAsync(Request("page-navigation", "lease"));
        Require(!directNavigation.Success && !directNavigation.EffectVerified &&
            directNavigation.Outcome == "REFUSED_ADAPTER_NOT_CONNECTED", "Direct navigation cannot invent an effect");
        var directDom = await new DomInteractionActuator().ExecuteAsync(Request("dom-interaction", "lease"));
        Require(!directDom.Success && !directDom.EffectVerified &&
            directDom.Outcome == "REFUSED_ADAPTER_NOT_CONNECTED", "Direct DOM call cannot invent an effect");

        foreach (var url in new[] { "https://other.example/", "https://openai.com/", "https://chatgpt.com.example/",
                     "https://chatgpt.com:444/", "https://user@chatgpt.com/", "http://chatgpt.com/" })
        {
            var result = await navigation.ExecuteAsync(Request("page-navigation", "lease") with
                { Parameters = new Dictionary<string, object?> { ["url"] = url } });
            Require(!result.Success && !result.EffectVerified && result.Outcome == "REFUSED_ORIGIN_OUT_OF_SCOPE",
                "Navigation contract scope must match its exact HTTPS origin");
        }
        var missingParameter = await navigation.ExecuteAsync(Request("page-navigation", "lease") with
            { Parameters = new Dictionary<string, object?>() });
        Require(!missingParameter.Success && !missingParameter.EffectVerified &&
            missingParameter.Outcome == "REFUSED_MISSING_PARAMETER", "Direct contract retains parameter diagnosis");
    }

    private static BrowserActuationRequest Request(string id, string? lease) => new(
        "request-1", id, lease, DateTimeOffset.UtcNow,
        new Dictionary<string, object?>
        {
            ["url"] = "https://chatgpt.com/c/synthetic",
            ["target_selector"] = "button[data-testid='send-button']",
            ["action"] = "CLICK"
        });
}
