using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

public sealed record LocalSessionsRequest(string Operation, string? Session = null, string? Pane = null,
    string? Revision = null, string? Text = null, string? CommandId = null, long? Cursor = null);

public sealed record LocalSessionsState(string Session, string Pane, bool WebUiReady, bool WebUiVisible,
    bool TerminalVisible, string TerminalPhase, int? TerminalExitCode, bool TextAccess = false,
    string? TerminalCommandId = null, LocalTerminalObservation? TerminalObservation = null);

public sealed record LocalTerminalObservation(bool ProcessExitObserved, bool StdoutEofObserved, bool StderrEofObserved)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ScopeEmptyObserved { get; init; }
}

public sealed record LocalPaneText(string Text, bool Truncated);

public sealed record LocalPaneDraft(string Revision, LocalPaneText Content, bool CanStage);

public sealed record LocalWebUiText(LocalPaneDraft? Draft, LocalPaneText? LatestVisibleReply);

public sealed record LocalWebUiDiagnostic(string Adapter, string Layout, string Composer,
    int DesktopCandidates, int CompactCandidates, int OtherEditableTextboxes, bool ModalOpen);

public sealed record LocalTerminalText(LocalPaneDraft Draft, LocalPaneText? LastOutput);

public sealed record LocalTerminalOutput(long FromCursor, long NextCursor, bool Gap, bool More, string Text);

public sealed record LocalSessionsResponse(string Status, LocalSessionsState? State = null,
    LocalWebUiText? WebUi = null, LocalTerminalText? Terminal = null, LocalWebUiDiagnostic? WebUiDiagnostic = null,
    string? WebUiStatus = null, LocalTerminalOutput? TerminalOutput = null)
{
    public string Schema => "suprachat-local-sessions-control/v1";
}

public static class LocalSessionsControl
{
    internal const string Prefix = "suprachat-sessions-";
    public const int DraftLimit = 4096;
    internal const int OutputLimit = 8192;
    private const int FrameLimit = 128 * 1024;
    private const int RequestFrameLimit = 32 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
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
        string? unconfirmedEffect = null;
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            unconfirmedEffect = request.Operation switch
            {
                "webui/stage" or "terminal/stage" => "DRAFT_STATE_UNKNOWN",
                "show" => "PANE_STATE_UNKNOWN",
                _ => null
            };
            await WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            var response = await ReadAsync<LocalSessionsResponse>(pipe, deadline.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response.Status)) throw new JsonException();
            return response;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return new(unconfirmedEffect ?? "ENDPOINT_UNAVAILABLE");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return new(unconfirmedEffect ?? "INVALID_REPLY");
        }
    }

    internal static bool IsDraftText(string? text, bool multiline) =>
        text is { Length: > 0 and <= DraftLimit } && !string.IsNullOrWhiteSpace(text) &&
        text.All(character => !char.IsControl(character) ||
            multiline && character is '\r' or '\n' or '\t');

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        var maximum = typeof(T) == typeof(LocalSessionsRequest) ? RequestFrameLimit : FrameLimit;
        if (length < 1 || length > maximum) throw new InvalidDataException("CONTROL_FRAME_REFUSED");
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
