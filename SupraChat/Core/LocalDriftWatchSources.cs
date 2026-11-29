using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace SupraChat.Core;

internal static class LocalDriftWatchSources
{
    // This is the small supported sensor surface, not a duplicate package-version catalog.
    private static readonly string[] PackageIds =
        ["Avalonia", "Avalonia.Controls.WebView", "Microsoft.Web.WebView2", "Microsoft.Playwright", "MiniPty"];
    internal const int MaximumVersions = 4096;
    internal static IReadOnlyList<LocalDriftWatchSource> Load()
    {
        byte[]? project = Resource("SupraChat.LocalDriftWatch.Project.xml");
        byte[]? catalog = Resource("SupraChat.LocalDriftWatch.CodexCatalog.json");
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (project is not null)
        {
            try
            {
                using var reader = XmlReader.Create(new MemoryStream(project), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = LocalDriftWatchService.MaximumResponseBytes
                });
                var document = XDocument.Load(reader);
                foreach (var id in PackageIds)
                {
                    var matches = document.Descendants("PackageReference")
                        .Where(node => (string?)node.Attribute("Include") == id).ToArray();
                    string? version = matches.Length == 1 ? (string?)matches[0].Attribute("Version") : null;
                    if (TryStableVersion(version, out _, out _)) pins[id] = version!;
                }
            }
            catch (Exception error) when (error is XmlException or InvalidOperationException) { }
        }
        string? codexVersion = null;
        if (catalog is not null)
        {
            try
            {
                using var document = ParseJson(catalog);
                if (document.RootElement.GetProperty("schema").GetString() == "suprachat-codex-capability-catalog/v1")
                {
                    var value = document.RootElement.GetProperty("packaged_runtime").GetProperty("version").GetString();
                    if (TryStableVersion(value, out _, out _)) codexVersion = value;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        var result = PackageIds.Select(id => new LocalDriftWatchSource("nuget:" + id.ToLowerInvariant(),
            "https://api.nuget.org/v3-flatcontainer/" + id.ToLowerInvariant() + "/index.json",
            pins.GetValueOrDefault(id), "EMBEDDED_PROJECT_PACKAGE_REFERENCE", project is null ? null : Digest(project))).ToList();
        result.Add(new("github:openai/codex", "https://api.github.com/repos/openai/codex/releases/latest",
            codexVersion, "EMBEDDED_CODEX_CAPABILITY_CATALOG", catalog is null ? null : Digest(catalog)));
        return result.AsReadOnly();
    }

    internal static HttpClient CreateClient(HttpMessageHandler? handler = null)
    {
        handler ??= new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            Credentials = null, UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SupraChat-LocalDriftWatch/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    internal static async Task<LocalDriftWatchObservation> ObserveAsync(
        HttpClient client, LocalDriftWatchSource source, LocalDriftWatchObservation? previous,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!TryStableVersion(source.PinnedVersion, out var pin, out _)) return Unknown(source, previous, "PIN_UNAVAILABLE");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(LocalDriftWatchService.RequestTimeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.SourceUri);
            // No request body, account/profile data, credentials, caller URLs, or response-body execution.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400) return Unknown(source, previous, "REDIRECT_REFUSED");
            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden)
                return Unknown(source, previous, "HTTP_RATE_OR_ACCESS_LIMIT");
            if (response.StatusCode != HttpStatusCode.OK) return Unknown(source, previous, "HTTP_FAILURE");
            if (response.RequestMessage?.RequestUri is { } actual && actual.AbsoluteUri != source.SourceUri)
                return Unknown(source, previous, "RESPONSE_SOURCE_MISMATCH");
            if (response.Content.Headers.ContentLength > LocalDriftWatchService.MaximumResponseBytes)
                return Unknown(source, previous, "RESPONSE_LIMIT");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, LocalDriftWatchService.MaximumResponseBytes, timeout.Token).ConfigureAwait(false);
            if (bytes is null) return Unknown(source, previous, "RESPONSE_LIMIT");
            string? observed = ParseVersion(source.SourceId, bytes);
            if (!TryStableVersion(observed, out var version, out var normalized))
                return Unknown(source, previous, "INVALID_OR_INCOMPLETE_RESPONSE");
            bool equal = pin!.CompareTo(version) == 0;
            return new(source.SourceId, source.SourceUri, source.PinnedVersion, source.PinSource, source.PinEvidenceDigest,
                equal ? LocalDriftWatchObservationState.PinMatch : LocalDriftWatchObservationState.VersionDifference,
                normalized, clock.GetUtcNow(), Digest(bytes), true,
                equal ? "AVAILABLE_VERSION_EQUALS_PIN" : "AVAILABLE_VERSION_DIFFERS_FROM_PIN");
        }
        catch (OperationCanceledException)
        { return Unknown(source, previous, cancellationToken.IsCancellationRequested ? "CANCELLED" : "REQUEST_TIMEOUT"); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        { return Unknown(source, previous, "NETWORK_FAILURE"); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return Unknown(source, previous, "INVALID_OR_INCOMPLETE_RESPONSE"); }
    }

    internal static LocalDriftWatchObservation Unknown(LocalDriftWatchSource source, LocalDriftWatchObservation? previous, string reason)
    {
        // Old evidence is retained as old evidence, never stamped with a failed request's time.
        if (previous?.SourceId != source.SourceId || previous.SourceUri != source.SourceUri) previous = null;
        return new(source.SourceId, source.SourceUri, source.PinnedVersion, source.PinSource, source.PinEvidenceDigest,
            LocalDriftWatchObservationState.Unknown, previous?.LastObservedVersion, previous?.ObservedAtUtc,
            previous?.EvidenceDigest, false, reason);
    }

    internal static string? ParseVersion(string sourceId, byte[] bytes)
    {
        using var document = ParseJson(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (sourceId == "github:openai/codex")
        {
            if (!root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("published_at", out var published) || published.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(published.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out _)) return null;
            var tag = root.GetProperty("tag_name").GetString();
            return tag is { Length: <= 80 } && tag.StartsWith("rust-v", StringComparison.Ordinal) &&
                TryStableVersion(tag[6..], out _, out var version) ? version : null;
        }
        if (!sourceId.StartsWith("nuget:", StringComparison.Ordinal)) return null;
        var versions = root.GetProperty("versions");
        if (versions.ValueKind != JsonValueKind.Array || versions.GetArrayLength() is < 1 or > MaximumVersions) return null;
        Version? latest = null;
        string? selected = null;
        foreach (var element in versions.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String) return null;
            var value = element.GetString();
            if (value is not { Length: > 0 and <= 96 } || !char.IsAsciiDigit(value[0]) ||
                value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+'))) return null;
            // NuGet's index includes prereleases; their availability cannot replace a stable pin.
            if (value.Contains('-')) continue;
            var numeric = value.Split('+', 2)[0];
            if (!TryStableVersion(numeric, out var candidate, out var normalized)) return null;
            if (latest is null || candidate!.CompareTo(latest) > 0) { latest = candidate; selected = normalized; }
        }
        return selected;
    }

    internal static bool TryStableVersion(string? value, out Version? version, out string? normalized)
    {
        version = null; normalized = null;
        if (value is not { Length: > 0 and <= 64 }) return false;
        var parts = value.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        var numbers = new int[4];
        for (int i = 0; i < parts.Length; i++)
            if (parts[i].Length == 0 || parts[i].Any(c => !char.IsAsciiDigit(c)) ||
                parts[i].Length > 1 && parts[i][0] == '0' ||
                !int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                return false;
        version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
        normalized = string.Join('.', numbers.Take(numbers[3] == 0 ? 3 : 4).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return true;
    }

    internal static JsonDocument ParseJson(byte[] bytes)
    {
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        try { ValidateUnique(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
    }

    private static void ValidateUnique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("DUPLICATE_FIELD");
                ValidateUnique(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateUnique(item);
    }

    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (count == 0) return buffer.ToArray();
            if (buffer.Length + count > maximum) return null;
            buffer.Write(chunk, 0, count);
        }
    }

    internal static string Digest(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));

    private static byte[]? Resource(string name)
    {
        using var stream = typeof(LocalDriftWatchSources).Assembly.GetManifestResourceStream(name);
        if (stream is null || stream.Length > LocalDriftWatchService.MaximumResponseBytes) return null;
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }
}
