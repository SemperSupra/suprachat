using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

internal enum InteractionSurface { WebUi, Terminal }
internal enum InteractionPurpose { Unclassified, Cowork, Other }

internal sealed record SavedInteraction(Guid Id, DateTimeOffset SavedAt, string SessionId, string SessionTitle,
    InteractionSurface Surface, InteractionPurpose Purpose, string? WorkItem, string Prompt, string Response,
    bool ResponsePartial = false, string? TerminalPhase = null, int? TerminalExitCode = null)
{
    [JsonIgnore]
    public string Display => $"{SavedAt.ToLocalTime():yyyy-MM-dd HH:mm} · " +
        $"{(Surface == InteractionSurface.WebUi ? "WebUI" : "Terminal")} · {SessionTitle} · {PurposeLabel(Purpose)}" +
        (WorkItem is null ? "" : $" · {WorkItem}");

    internal static string PurposeLabel(InteractionPurpose purpose) => purpose == InteractionPurpose.Cowork
        ? "Coworking" : purpose.ToString();
}

internal sealed record SavedInteractionList(IReadOnlyList<SavedInteraction> Items, int Unreadable);

// Each approved exchange is a local content file. This store has no transport,
// browser, trace-export, or DLE dependency.
internal sealed class LocalInteractionLog(string directory)
{
    internal const int TextLimit = 256 * 1024;
    internal const int WorkItemLimit = 160;
    private const int FileLimit = 4 * 1024 * 1024;
    private const string Schema = "suprachat-local-interaction/v1";
    private static readonly SemaphoreSlim Writes = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<InteractionSurface>(), new JsonStringEnumConverter<InteractionPurpose>() }
    };

    private sealed record FileRecord(string Schema, SavedInteraction Exchange);

    internal async Task<bool> AddAsync(SavedInteraction exchange)
    {
        exchange = Validate(exchange);
        var path = EntryPath(exchange.Id);
        await Writes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var writeLock = OpenWriteLock();
            if (File.Exists(path)) return false;
            await WriteAsync(path, exchange, overwrite: false).ConfigureAwait(false);
            return true;
        }
        finally { Writes.Release(); }
    }

    internal async Task SetPurposeAsync(Guid id, InteractionPurpose purpose, string? workItem)
    {
        var path = EntryPath(id);
        await Writes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var writeLock = OpenWriteLock();
            var saved = await ReadAsync(path).ConfigureAwait(false);
            var updated = Validate(saved with { Purpose = purpose, WorkItem = workItem });
            await WriteAsync(path, updated, overwrite: true).ConfigureAwait(false);
        }
        finally { Writes.Release(); }
    }

    internal async Task<SavedInteractionList> ListAsync()
    {
        var items = new List<SavedInteraction>();
        var unreadable = 0;
        if (!Directory.Exists(directory)) return new(items, unreadable);
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            try
            {
                var exchange = await ReadAsync(path).ConfigureAwait(false);
                if (exchange.Id != id) throw new InvalidDataException("Mismatched exchange identifier.");
                items.Add(exchange);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or JsonException or ArgumentException)
            {
                unreadable++;
            }
        }
        return new(items.OrderByDescending(item => item.SavedAt).ThenBy(item => item.Id).ToArray(), unreadable);
    }

    private string EntryPath(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private FileStream OpenWriteLock()
    {
        Directory.CreateDirectory(directory);
        // The lock file remains available after process exit. Only its open handle owns the lock.
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(directory, ".write-lock"), options);
    }

    private static async Task<SavedInteraction> ReadAsync(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > FileLimit) throw new InvalidDataException("Exchange exceeds its file limit.");
        var file = await JsonSerializer.DeserializeAsync<FileRecord>(input, Json).ConfigureAwait(false);
        if (file is not { Schema: Schema, Exchange: { } exchange })
            throw new InvalidDataException("Unrecognized interaction log record.");
        return Validate(exchange);
    }

    private async Task WriteAsync(string path, SavedInteraction exchange, bool overwrite)
    {
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var output = new FileStream(temp, options))
                await JsonSerializer.SerializeAsync(output, new FileRecord(Schema, exchange), Json).ConfigureAwait(false);
            File.Move(temp, path, overwrite);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static SavedInteraction Validate(SavedInteraction item)
    {
        var workItem = string.IsNullOrWhiteSpace(item.WorkItem) ? null : item.WorkItem.Trim();
        if (item.Id == Guid.Empty || !Guid.TryParseExact(item.SessionId, "N", out _) ||
            string.IsNullOrWhiteSpace(item.SessionTitle) || item.SessionTitle.Length > 80 ||
            !Enum.IsDefined(item.Surface) || !Enum.IsDefined(item.Purpose) ||
            string.IsNullOrWhiteSpace(item.Prompt) || item.Prompt.Length > TextLimit ||
            item.Response is null || item.Response.Length > TextLimit ||
            item.Surface == InteractionSurface.WebUi && string.IsNullOrWhiteSpace(item.Response) ||
            workItem is not null && (workItem.Length > WorkItemLimit || workItem.Any(char.IsControl)))
            throw new ArgumentException("Exchange details are missing or exceed the local log limits.");
        return item with { WorkItem = workItem };
    }
}
