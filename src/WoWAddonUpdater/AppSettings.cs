using System.Text.Json;
using System.Text.Json.Serialization;

namespace WoWAddonUpdater;

// Flavor is the game's folder inside WowFolder, such as _retail_ or _forever_.
internal sealed record AppSettings(bool? DarkTheme = null, string? ColorTheme = null,
    int? WindowX = null, int? WindowY = null, double? WindowWidth = null, double? WindowHeight = null,
    string? WowFolder = null, string? Flavor = null, string? SiteUrl = null, int CheckHours = 12, bool Paused = false,
    bool CollapseGroups = true, bool StartMinimized = true, bool AutoUpdateApp = true, DateTime? AppCheckUtc = null, int AppCheckHours = 24,
    bool ShowToasts = true, double[]? Columns = null, string? LastVersion = null)
{
    public const string DefaultSite = "https://www.curseforge.com";

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WoWAddonUpdater");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    [JsonIgnore] public string Site =>string.IsNullOrWhiteSpace(SiteUrl) ? DefaultSite : SiteUrl.Trim().TrimEnd('/');

    public static AppSettings Read()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save() => AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}
