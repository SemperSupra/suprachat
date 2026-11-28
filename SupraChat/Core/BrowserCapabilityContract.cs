namespace SupraChat.Core;

/// <summary>
/// Architectural capability ports for typed browser sensors and actuators (COA C / Package P1).
/// Describes disconnected browser ports and fail-closed 3-audience readback.
/// The default registry has no live provider adapter; synthetic evidence is never a live observation.
/// </summary>
public static class BrowserCapabilityContract
{
    public const string Schema = "suprachat-browser-capability/v1";
    public const string SensorSchema = "suprachat-browser-sensor/v1";
    public const string ActuatorSchema = "suprachat-browser-actuator/v1";
    public const string ObservationSchema = "suprachat-browser-observation/v1";
    public const string ActuationResultSchema = "suprachat-browser-actuation-result/v1";

    public static readonly IReadOnlyList<string> Invariants = new[]
    {
        "Sensors are strictly read-only and passive; observation never grants or implies actuation authority.",
        "Sensors must never export bearer tokens, cookies, passwords, URL query secrets, or raw prompt/response bodies.",
        "Actuators require an explicit, unexpired, authorized lease; unauthorized execution fails closed.",
        "Actuation scope must strictly match the target origin; cross-origin and wildcard execution are refused.",
        "All sensors and actuators must provide uniform representation across Human GUI, Automation CLI, and Agent JSON-RPC."
    };

    public static object Describe() => new
    {
        schema = Schema,
        source = "suprachat-p1-capability-contract",
        version = "1.1.0",
        state = "CONTRACT_ONLY_NOT_CONNECTED",
        live_provider_adapter_connected = false,
        live_dom_observed = false,
        audiences = new[] { "human", "automation", "agent" },
        invariants = Invariants,
        default_sensors = new[] { "page-metadata", "aria-snapshot", "network-metadata", "experience-mode-detector" },
        default_actuators = new[] { "page-navigation", "dom-interaction" }
    };
}

public sealed record BrowserSensorDescriptor(
    string SensorId,
    string Platform,
    string EngineVersion,
    string OriginScope,
    string ObservationKind,
    string AuthorityLevel,
    string PrivacyLevel,
    bool Active);

public sealed record BrowserSensorObservation(
    string Schema,
    string SensorId,
    DateTimeOffset ObservedAt,
    string Completeness,
    IReadOnlyDictionary<string, object?> Data,
    long LossIncidents);

public sealed record BrowserActuatorDescriptor(
    string ActuatorId,
    string Capability,
    string RequiredScope,
    string ApprovalMode,
    string RiskLevel,
    bool RollbackSupported,
    bool Enabled);

public sealed record BrowserActuationRequest(
    string RequestId,
    string ActuatorId,
    string? LeaseId,
    DateTimeOffset RequestedAt,
    IReadOnlyDictionary<string, object?> Parameters);

public sealed record BrowserActuatorResult(
    string Schema,
    string RequestId,
    string ActuatorId,
    bool Success,
    string Outcome,
    bool EffectVerified,
    DateTimeOffset ExecutedAt,
    string? ErrorMessage);

public interface IBrowserSensor
{
    BrowserSensorDescriptor Descriptor { get; }
    ValueTask<BrowserSensorObservation> ObserveAsync(CancellationToken cancellationToken = default);
}

public interface IBrowserActuator
{
    BrowserActuatorDescriptor Descriptor { get; }
    ValueTask<BrowserActuatorResult> ExecuteAsync(BrowserActuationRequest request, CancellationToken cancellationToken = default);
}

public sealed class BrowserCapabilityRegistry
{
    private readonly Dictionary<string, IBrowserSensor> _sensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IBrowserActuator> _actuators = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public static BrowserCapabilityRegistry Default { get; } = CreateDefault();

    public void RegisterSensor(IBrowserSensor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        lock (_lock)
        {
            _sensors[sensor.Descriptor.SensorId] = sensor;
        }
    }

    public void RegisterActuator(IBrowserActuator actuator)
    {
        ArgumentNullException.ThrowIfNull(actuator);
        lock (_lock)
        {
            _actuators[actuator.Descriptor.ActuatorId] = actuator;
        }
    }

    public IReadOnlyList<BrowserSensorDescriptor> GetSensors()
    {
        lock (_lock)
        {
            return _sensors.Values.Select(s => s.Descriptor).ToList();
        }
    }

    public IReadOnlyList<BrowserActuatorDescriptor> GetActuators()
    {
        lock (_lock)
        {
            return _actuators.Values.Select(a => a.Descriptor).ToList();
        }
    }

    public async ValueTask<BrowserSensorObservation> ObserveSensorAsync(string sensorId, CancellationToken cancellationToken = default)
    {
        IBrowserSensor? sensor;
        lock (_lock)
        {
            _sensors.TryGetValue(sensorId, out sensor);
        }

        if (sensor is null)
        {
            return new BrowserSensorObservation(
                BrowserCapabilityContract.ObservationSchema,
                sensorId,
                DateTimeOffset.UtcNow,
                "NOT_FOUND",
                new Dictionary<string, object?> { ["error"] = "SENSOR_NOT_FOUND" },
                0);
        }

        return await sensor.ObserveAsync(cancellationToken);
    }

    public async ValueTask<BrowserActuatorResult> ExecuteActuatorAsync(BrowserActuationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IBrowserActuator? actuator;
        lock (_lock)
        {
            _actuators.TryGetValue(request.ActuatorId, out actuator);
        }

        if (actuator is null)
        {
            return new BrowserActuatorResult(
                BrowserCapabilityContract.ActuationResultSchema,
                request.RequestId,
                request.ActuatorId,
                false,
                "REFUSED_NOT_FOUND",
                false,
                DateTimeOffset.UtcNow,
                "Actuator not registered.");
        }

        // Gate: enforce lease presence for non-read-only actuators
        if (string.IsNullOrWhiteSpace(request.LeaseId))
        {
            return new BrowserActuatorResult(
                BrowserCapabilityContract.ActuationResultSchema,
                request.RequestId,
                request.ActuatorId,
                false,
                "REFUSED_LEASE_REQUIRED",
                false,
                DateTimeOffset.UtcNow,
                "An authorized active lease is required for browser actuation.");
        }

        // A lease-shaped string does not connect a browser or authenticate authority.
        // Default ports remain disabled until an actual adapter is admitted.
        if (!actuator.Descriptor.Enabled)
        {
            return new BrowserActuatorResult(
                BrowserCapabilityContract.ActuationResultSchema,
                request.RequestId,
                request.ActuatorId,
                false,
                "REFUSED_ADAPTER_NOT_CONNECTED",
                false,
                DateTimeOffset.UtcNow,
                "No live browser adapter is connected; no browser action was performed.");
        }

        return await actuator.ExecuteAsync(request, cancellationToken);
    }

    public static BrowserCapabilityRegistry CreateDefault()
    {
        var registry = new BrowserCapabilityRegistry();
        registry.RegisterSensor(new PageMetadataSensor());
        registry.RegisterSensor(new AriaSnapshotSensor());
        registry.RegisterSensor(new NetworkMetadataSensor());
        registry.RegisterSensor(new BrowserExperienceModeSensor());
        registry.RegisterActuator(new PageNavigationActuator());
        registry.RegisterActuator(new DomInteractionActuator());
        return registry;
    }
}

public sealed class BrowserExperienceModeSensor : IBrowserSensor
{
    public BrowserSensorDescriptor Descriptor { get; } = new(
        "experience-mode-detector",
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        "NOT_CONNECTED",
        BrowserExperienceModePolicy.Origin,
        "EXPERIENCE_MODE_POLICY",
        "OBSERVER_READ_ONLY",
        "SYNTHETIC_MODE_POLICY_ONLY",
        false);

    public ValueTask<BrowserSensorObservation> ObserveAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object?>
        {
            ["schema"] = BrowserExperienceModePolicy.Schema,
            ["origin"] = BrowserExperienceModePolicy.Origin,
            ["supported_locales"] = new[] { "en", "de", "th" },
            ["default_mode"] = "CHAT",
            ["work_lease_required"] = true,
            ["evidence"] = "SYNTHETIC_ONLY",
            ["adapter"] = "NOT_CONNECTED",
            ["live_observation"] = false
        };

        return ValueTask.FromResult(new BrowserSensorObservation(
            BrowserCapabilityContract.ObservationSchema,
            Descriptor.SensorId,
            DateTimeOffset.UtcNow,
            "NOT_CONNECTED",
            data,
            0));
    }
}

public sealed class PageMetadataSensor : IBrowserSensor
{
    public BrowserSensorDescriptor Descriptor { get; } = new(
        "page-metadata",
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        "NOT_CONNECTED",
        "https://chatgpt.com",
        "PAGE_METADATA",
        "OBSERVER_READ_ONLY",
        "NO_LIVE_OBSERVATION",
        false);

    public ValueTask<BrowserSensorObservation> ObserveAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object?>
        {
            ["page_state"] = "UNKNOWN",
            ["scope_origin"] = Descriptor.OriginScope,
            ["has_active_session"] = null,
            ["evidence"] = "NONE",
            ["adapter"] = "NOT_CONNECTED",
            ["live_observation"] = false
        };

        return ValueTask.FromResult(new BrowserSensorObservation(
            BrowserCapabilityContract.ObservationSchema,
            Descriptor.SensorId,
            DateTimeOffset.UtcNow,
            "NOT_CONNECTED",
            data,
            0));
    }
}

public sealed class AriaSnapshotSensor : IBrowserSensor
{
    public BrowserSensorDescriptor Descriptor { get; } = new(
        "aria-snapshot",
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        "NOT_CONNECTED",
        "https://chatgpt.com",
        "ARIA_ACCESSIBILITY_SNAPSHOT",
        "OBSERVER_READ_ONLY",
        "NO_LIVE_OBSERVATION",
        false);

    public ValueTask<BrowserSensorObservation> ObserveAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object?>
        {
            ["snapshot_format"] = "yaml-aria",
            ["role_count"] = null,
            ["evidence"] = "NONE",
            ["adapter"] = "NOT_CONNECTED",
            ["live_observation"] = false
        };

        return ValueTask.FromResult(new BrowserSensorObservation(
            BrowserCapabilityContract.ObservationSchema,
            Descriptor.SensorId,
            DateTimeOffset.UtcNow,
            "NOT_CONNECTED",
            data,
            0));
    }
}

public sealed class NetworkMetadataSensor : IBrowserSensor
{
    private readonly SyntheticTraceShapeOracle? _oracle;
    private readonly TraceShapeSessionHandle? _session;

    public SyntheticTraceShapeOracle Oracle => _oracle ??
        throw new InvalidOperationException("Pass an explicit synthetic oracle to use the fixture port.");
    public TraceShapeSessionHandle SessionHandle => _session ??
        throw new InvalidOperationException("The disconnected production port has no synthetic session.");

    // Synthetic fixtures must opt in explicitly. The default production registry
    // neither starts capture nor fabricates an attached CDP connection.
    public NetworkMetadataSensor(SyntheticTraceShapeOracle? oracle = null)
    {
        _oracle = oracle;
        if (oracle is not null)
        {
            _session = oracle.Session();
            oracle.Enable(_session, true);
        }
    }

    public BrowserSensorDescriptor Descriptor { get; } = new(
        "network-metadata",
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        "NOT_CONNECTED",
        "https://chatgpt.com",
        "NETWORK_SHAPE_METADATA",
        "CONTRACT_ONLY",
        "NO_LIVE_OBSERVATION",
        false);

    public ValueTask<BrowserSensorObservation> ObserveAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _oracle is not null && _session is not null ? _oracle.Snapshot(_session) : null;
        var data = new Dictionary<string, object?>
        {
            ["cdp_attached"] = false,
            ["adapter"] = "NOT_CONNECTED",
            ["live_observation"] = false,
            ["evidence"] = snapshot is null ? "NONE" : "SYNTHETIC_ONLY",
            ["contains_authorization_header"] = false,
            ["contains_cookie_header"] = false,
            ["contains_body_payload"] = false,
            ["trace_shape_schema"] = SyntheticTraceShapeOracle.Schema
        };
        if (snapshot is not null)
        {
            data["synthetic_http_requests"] = snapshot.Events.Count(e => e.Kind is "requestWillBeSent" or "responseReceived");
            data["synthetic_sse_streams"] = snapshot.Events.Count(e => e.Kind == "eventSourceMessageReceived");
            data["synthetic_ws_frames"] = snapshot.Events.Count(e => e.Kind is "webSocketFrameSent" or "webSocketFrameReceived");
            data["synthetic_loss_incidents"] = snapshot.Gaps;
            data["synthetic_trace_grade"] = snapshot.Grade;
            data["synthetic_completeness"] = snapshot.Completeness;
            data["synthetic_events_count"] = snapshot.Events.Count;
        }

        return ValueTask.FromResult(new BrowserSensorObservation(
            BrowserCapabilityContract.ObservationSchema,
            Descriptor.SensorId,
            DateTimeOffset.UtcNow,
            snapshot?.Completeness ?? "NOT_CONNECTED",
            data,
            snapshot?.Gaps ?? 0));
    }
}

public sealed class PageNavigationActuator : IBrowserActuator
{

    public BrowserActuatorDescriptor Descriptor { get; } = new(
        "page-navigation",
        "NAVIGATE",
        "https://chatgpt.com",
        "LEASE_OR_HUMAN_CONFIRMED",
        "MEDIUM",
        false,
        false);

    public ValueTask<BrowserActuatorResult> ExecuteAsync(BrowserActuationRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Parameters.TryGetValue("url", out var urlObj) && urlObj is string targetUrl)
        {
            if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target) ||
                target.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(target.IdnHost, "chatgpt.com", StringComparison.OrdinalIgnoreCase) ||
                !target.IsDefaultPort || !string.IsNullOrEmpty(target.UserInfo))
            {
                return ValueTask.FromResult(new BrowserActuatorResult(
                    BrowserCapabilityContract.ActuationResultSchema,
                    request.RequestId,
                    Descriptor.ActuatorId,
                    false,
                    "REFUSED_ORIGIN_OUT_OF_SCOPE",
                    false,
                    DateTimeOffset.UtcNow,
                    "Target URL is outside the permitted origin scope."));
            }

            return ValueTask.FromResult(new BrowserActuatorResult(
                BrowserCapabilityContract.ActuationResultSchema,
                request.RequestId,
                Descriptor.ActuatorId,
                false,
                "REFUSED_ADAPTER_NOT_CONNECTED",
                false,
                DateTimeOffset.UtcNow,
                "No live browser adapter is connected; no navigation was performed."));
        }

        return ValueTask.FromResult(new BrowserActuatorResult(
            BrowserCapabilityContract.ActuationResultSchema,
            request.RequestId,
            Descriptor.ActuatorId,
            false,
            "REFUSED_MISSING_PARAMETER",
            false,
            DateTimeOffset.UtcNow,
            "Missing 'url' parameter."));
    }
}

public sealed class DomInteractionActuator : IBrowserActuator
{
    public BrowserActuatorDescriptor Descriptor { get; } = new(
        "dom-interaction",
        "CLICK_OR_INPUT",
        "https://chatgpt.com",
        "LEASE_OR_HUMAN_CONFIRMED",
        "HIGH",
        false,
        false);

    public ValueTask<BrowserActuatorResult> ExecuteAsync(BrowserActuationRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.Parameters.ContainsKey("target_selector") || !request.Parameters.ContainsKey("action"))
        {
            return ValueTask.FromResult(new BrowserActuatorResult(
                BrowserCapabilityContract.ActuationResultSchema,
                request.RequestId,
                Descriptor.ActuatorId,
                false,
                "REFUSED_MISSING_TARGET",
                false,
                DateTimeOffset.UtcNow,
                "Parameters 'target_selector' and 'action' are mandatory."));
        }

        return ValueTask.FromResult(new BrowserActuatorResult(
            BrowserCapabilityContract.ActuationResultSchema,
            request.RequestId,
            Descriptor.ActuatorId,
            false,
            "REFUSED_ADAPTER_NOT_CONNECTED",
            false,
            DateTimeOffset.UtcNow,
            "No live browser adapter is connected; no DOM action was performed."));
    }
}
