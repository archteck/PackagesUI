using System.Text.Json;
using System.Text.Json.Serialization;

namespace PackagesUI.Services;

/// <summary>What the app remembers between runs.</summary>
public sealed class AppSettings
{
    /// <summary>Folder scanned for projects (a repository or a folder of repositories).</summary>
    public string? ProjectRoot { get; set; }

    /// <summary>Offer prerelease versions as updates.</summary>
    public bool IncludePrerelease { get; set; }

    /// <summary>How far "Update all" goes: 0 patch, 1 minor, 2 major.</summary>
    public int BulkLevel { get; set; } = 1;
}

[JsonSerializable(typeof(AppSettings))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

/// <summary>Small JSON settings file in the user's app data folder.</summary>
public sealed class SettingsStore(string? filePath = null)
{
    private readonly string _filePath = filePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PackagesUI", "settings.json");

    public AppSettings Load()
    {
        try
        {
            return File.Exists(_filePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_filePath), SettingsJsonContext.Default.AppSettings) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience: never fail the app over them.
        }
    }
}
