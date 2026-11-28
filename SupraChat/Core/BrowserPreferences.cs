using System.Text.Json;

namespace SupraChat.Core;

public sealed record BrowserPreferences(bool ExtensionsEnabled = false, bool DevToolsEnabled = false,
    string? ViolentmonkeyExtensionId = null)
{
    public const string Schema = "suprachat-browser-preferences/v1";
    private static string FilePath => Path.Combine(AppState.DirectoryPath, "browser-preferences.json");

    public static BrowserPreferences Load()
    {
        try
        {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length <= 4096)
                return JsonSerializer.Deserialize<BrowserPreferences>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppState.DirectoryPath);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            AppState.TryRestrict(temporary);
            File.Move(temporary, FilePath, overwrite: true);
            AppState.TryRestrict(FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
