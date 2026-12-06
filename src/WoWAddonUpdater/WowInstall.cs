using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WoWAddonUpdater;

// One _flavor_ folder inside the WoW folder. GameVersion comes from the launcher's .build.info, such as 1.60.1.
internal sealed record WowFlavor(string Folder, string? GameVersion)
{
    // _classic_era_ -> Classic Era
    public string Label => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Folder.Trim('_').Replace('_', ' '));

    // 1.60.1 -> 16001, the number .toc files use.
    public int? Interface => GameVersion?.Split('.') is [var a, var b, var c, ..] && int.TryParse(a, out var major)
        && int.TryParse(b, out var minor) && int.TryParse(c, out var patch) ? major * 10000 + minor * 100 + patch : null;
}

// What a CurseForge search found for an unlinked folder, for the user to pick from or turn down.
internal sealed record LinkMatch(string Folder, string Title, string? Version, string? Author, List<LinkCandidate> Candidates);

// One addon of that name on CurseForge. HasVersion is whether the installed version is among its files.
internal sealed record LinkCandidate(string Slug, string Name, string Page, long ProjectId, string? Authors, string? Latest, bool HasVersion);

// One folder in Interface\AddOns, read from its .toc. Added is when the folder was made; Slug is its
// CurseForge page name, which a few addons give.
internal sealed record InstalledFolder(string Name, string Title, string? Version, long? ProjectId, string[] Dependencies, DateTime? Added = null,
    string? Slug = null, string? Author = null);

internal static partial class WowInstall
{
    public static string AddOnsPath(string wowFolder, string flavor) => Path.Combine(wowFolder, flavor, "Interface", "AddOns");

    // Where the launcher usually puts it. The registry points at _retail_, or the WoW folder on older installs.
    public static string? Guess()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Blizzard Entertainment\World of Warcraft");
            if (key?.GetValue("InstallPath") is string path && path.Length > 0)
            {
                path = Path.TrimEndingDirectorySeparator(path);
                if (Path.GetFileName(path).StartsWith('_')) path = Path.GetDirectoryName(path)!;
                if (Directory.Exists(path)) return path;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "World of Warcraft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "World of Warcraft")
        };
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            candidates.Add(Path.Combine(drive.Name, "World of Warcraft"));
            candidates.Add(Path.Combine(drive.Name, "Games", "World of Warcraft"));
        }
        return candidates.FirstOrDefault(Directory.Exists);
    }

    public static List<WowFlavor> Flavors(string wowFolder)
    {
        if (!Directory.Exists(wowFolder)) return [];
        var versions = BuildVersions(wowFolder);
        var flavors = new List<WowFlavor>();
        foreach (var dir in Directory.GetDirectories(wowFolder))
        {
            var name = Path.GetFileName(dir);
            if (name.Length < 3 || !name.StartsWith('_') || !name.EndsWith('_')) continue;
            var product = ReadProduct(dir);
            flavors.Add(new WowFlavor(name, product != null ? versions.GetValueOrDefault(product) : null));
        }
        return flavors;
    }

    // .flavor.info holds a header line, then the product code such as wow or wowf.
    private static string? ReadProduct(string flavorFolder)
    {
        try { return File.ReadLines(Path.Combine(flavorFolder, ".flavor.info")).Skip(1).FirstOrDefault()?.Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // .build.info is a | separated table; its header names the columns, such as Version!STRING:0.
    private static Dictionary<string, string> BuildVersions(string wowFolder)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var lines = File.ReadAllLines(Path.Combine(wowFolder, ".build.info"));
            if (lines.Length == 0) return result;
            var header = lines[0].Split('|').Select(h => h.Split('!')[0]).ToList();
            int version = header.IndexOf("Version"), product = header.IndexOf("Product");
            if (version < 0 || product < 0) return result;
            foreach (var line in lines.Skip(1))
            {
                var cells = line.Split('|');
                if (cells.Length > Math.Max(version, product)) result[cells[product]] = cells[version];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return result;
    }

    public static List<InstalledFolder> Scan(string addOnsPath, int? gameInterface)
    {
        var result = new List<InstalledFolder>();
        if (!Directory.Exists(addOnsPath)) return result;
        foreach (var dir in Directory.GetDirectories(addOnsPath))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;
            var toc = PickToc(dir, gameInterface);
            if (toc == null) continue;
            result.Add(ReadToc(name, toc) with { Added = Directory.GetCreationTime(dir) });
        }
        return result;
    }

    // Addons often ship one .toc per game version. The one whose Interface matches the game is the one it loads.
    private static string? PickToc(string dir, int? gameInterface)
    {
        var tocs = Directory.GetFiles(dir, "*.toc");
        if (tocs.Length <= 1) return tocs.FirstOrDefault();
        if (gameInterface is { } wanted)
        {
            var match = tocs.FirstOrDefault(t => Header(t, "Interface")?.Split(',').Any(v => v.Trim() == wanted.ToString(CultureInfo.InvariantCulture)) == true);
            if (match != null) return match;
        }
        var plain = Path.Combine(dir, Path.GetFileName(dir) + ".toc");
        return tocs.FirstOrDefault(t => string.Equals(t, plain, StringComparison.OrdinalIgnoreCase)) ?? tocs[0];
    }

    private static InstalledFolder ReadToc(string folder, string toc)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var line in File.ReadLines(toc))
            {
                if (!line.StartsWith("##")) continue;
                var colon = line.IndexOf(':');
                if (colon < 0) continue;
                headers.TryAdd(line[2..colon].Trim(), line[(colon + 1)..].Trim());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var title = headers.TryGetValue("Title", out var t) ? Colors().Replace(t, "").Trim() : "";
        long? project = headers.TryGetValue("X-Curse-Project-ID", out var id) && long.TryParse(id, out var pid) ? pid : null;
        // Optional ones too: Questie only names QuestieDB as optional, though they ship together.
        var deps = new[] { "Dependencies", "RequiredDeps", "OptionalDeps" }
            .SelectMany(h => (headers.GetValueOrDefault(h) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        return new InstalledFolder(folder, title.Length > 0 ? title : folder, headers.GetValueOrDefault("Version"), project, deps,
            Slug: headers.GetValueOrDefault("X-Slug"),
            Author: headers.TryGetValue("Author", out var a) ? Colors().Replace(a, "").Trim() : null);
    }

    private static string? Header(string toc, string name)
    {
        try
        {
            return File.ReadLines(toc).Where(l => l.StartsWith("##"))
                .Select(l => l[2..].Split(':', 2))
                .FirstOrDefault(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))?[1].Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // |cffRRGGBB, |r and |T...|t textures in titles.
    [GeneratedRegex(@"\|c[0-9a-fA-F]{8}|\|r|\|T[^|]*\|t")]
    private static partial Regex Colors();
}
