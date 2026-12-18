using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

public sealed record LocalSessionsRequest(string Operation, string? Session = null, string? Pane = null);

public sealed record LocalSessionsState(string Session, string Pane, bool WebUiReady, bool WebUiVisible,
    bool TerminalVisible, string TerminalPhase, int? TerminalExitCode);

public sealed record LocalSessionsResponse(string Status, LocalSessionsState? State = null)
{
    public string Schema => "suprachat-local-sessions-control/v1";
}

public static class LocalSessionsControl
{
    internal const string Prefix = "suprachat-sessions-";
    private const int FrameLimit = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };

    public static async Task<LocalSessionsResponse> RequestAsync(string endpoint, LocalSessionsRequest request)
    {
        if (!OperatingSystem.IsWindows()) return new("WINDOWS_REQUIRED");
        if (endpoint.Length != Prefix.Length + 32 || !endpoint.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(endpoint.AsSpan(Prefix.Length), "N", out _))
            return new("INVALID_ENDPOINT");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            return await ReadAsync<LocalSessionsResponse>(pipe, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return new("ENDPOINT_UNAVAILABLE");
        }
        catch (JsonException)
        {
            return new("INVALID_REPLY");
        }
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > FrameLimit) throw new InvalidDataException("CONTROL_FRAME_REFUSED");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, JsonOptions) ?? throw new JsonException();
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (body.Length > FrameLimit) throw new InvalidDataException("CONTROL_FRAME_REFUSED");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }
}
