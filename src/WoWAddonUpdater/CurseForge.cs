using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WoWAddonUpdater;

// ReleaseType is CurseForge's: 1 release, 2 beta, 3 alpha.
internal sealed record CurseFile(long Id, string DisplayName, string FileName, DateTime Date, int ReleaseType, string[] GameVersions);

// Reads the same JSON the CurseForge website reads in your browser. No API key, no sign-in.
internal sealed partial class CurseForge(HttpClient http, string site)
{
    public string ProjectUrl(long projectId) => $"{site}/projects/{projectId}";

    public async Task<List<CurseFile>> FilesAsync(long projectId, CancellationToken ct)
    {
        var url = $"{site}/api/v1/mods/{projectId}/files?pageIndex=0&pageSize=50&sort=dateCreated&sortDescending=true&removeAlphas=true";
        using var response = await http.GetAsync(url, ct);
        Check(response);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root : Get(root, "data") ?? default;
        if (items.ValueKind != JsonValueKind.Array) throw new IOException("CurseForge answered, but not with a list of files. Its site may have changed.");
        var files = new List<CurseFile>();
        foreach (var item in items.EnumerateArray())
        {
            if (Get(item, "id") is not { ValueKind: JsonValueKind.Number } id) continue;
            var versions = Get(item, "gameVersions") is { ValueKind: JsonValueKind.Array } v
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
            files.Add(new CurseFile(id.GetInt64(),
                Get(item, "displayName")?.GetString() ?? "", Get(item, "fileName")?.GetString() ?? "",
                Get(item, "dateCreated")?.TryGetDateTime(out var date) == true ? date : DateTime.MinValue,
                Get(item, "releaseType") is { ValueKind: JsonValueKind.Number } r ? r.GetInt32() : 1, versions));
        }
        return files;
    }

    // Newest release made for this game version; newest release at all when none says so; betas only when there are no releases.
    public static CurseFile? Pick(IEnumerable<CurseFile> all, string? gameVersion)
    {
        var files = all.Where(f => f.ReleaseType != 3).OrderByDescending(f => f.Date).ToList();
        var releases = files.Where(f => f.ReleaseType == 1).ToList();
        if (releases.Count > 0) files = releases;
        if (gameVersion != null && MajorMinor(gameVersion) is { } wanted &&
            files.FirstOrDefault(f => f.GameVersions.Any(v => MajorMinor(v) == wanted)) is { } match) return match;
        return files.FirstOrDefault();
    }

    // 1.60.1 -> 1.60. Flavor names such as "Classic" aren't versions and give null.
    private static string? MajorMinor(string version) =>
        version.Split('.') is [var a, var b, ..] && int.TryParse(a, out _) && int.TryParse(b, out _) ? a + "." + b : null;

    public async Task DownloadAsync(long projectId, long fileId, string toFile, CancellationToken ct)
    {
        using var response = await http.GetAsync($"{site}/api/v1/mods/{projectId}/files/{fileId}/download", HttpCompletionOption.ResponseHeadersRead, ct);
        Check(response);
        await using var file = File.Create(toFile);
        await response.Content.CopyToAsync(file, ct);
    }

    // Without the page name, use the main page; /projects/123/files/456 is a 404.
    public string FilePage(long projectId, long fileId, string? slug) =>
        slug != null ? $"{site}/wow/addons/{slug}/files/{fileId}" : ProjectUrl(projectId);

    public string AddonPage(string slug) => $"{site}/wow/addons/{slug}";

    // A /projects/123 link names no page, only the project.
    public static bool IsProjectLink(string input) =>
        Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) && ProjectLink().IsMatch(uri.AbsolutePath);

    // daylightui from https://www.curseforge.com/wow/addons/daylightui/files/all, or from daylightui itself.
    public static string? SlugFrom(string input)
    {
        input = input.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri)) input = uri.AbsolutePath;
        var match = AddonSlug().Match(input);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    // A project ID, a /projects/123 link, or an addon page link, which is read for its ID.
    public async Task<long> ResolveAsync(string input, CancellationToken ct)
    {
        input = input.Trim();
        if (long.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return id;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new IOException("Paste the addon's CurseForge link, the name at the end of it (such as daylightui), or its Project ID.");
        if (ProjectLink().Match(uri.AbsolutePath) is { Success: true } link) return long.Parse(link.Groups[1].Value, CultureInfo.InvariantCulture);
        using var response = await http.GetAsync(uri, ct);
        Check(response);
        var html = await response.Content.ReadAsStringAsync(ct);
        if (PageId().Match(html) is { Success: true } found)
            return long.Parse(found.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value, CultureInfo.InvariantCulture);
        throw new IOException("Couldn't find the Project ID on that page. Copy the Project ID number from the addon's page and paste that instead.");
    }

    // The Project ID on an addon's page, when it's there.
    public static long? ProjectIdFrom(string html) =>
        PageId().Match(html) is { Success: true } found
            ? long.Parse(found.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value, CultureInfo.InvariantCulture) : null;

    private static void Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new IOException(response.StatusCode switch
        {
            HttpStatusCode.Forbidden => "CurseForge refused the request (403). Its site may be blocking apps for now.",
            HttpStatusCode.NotFound => "CurseForge doesn't know that addon (404).",
            HttpStatusCode.TooManyRequests => "CurseForge says to slow down (429). It will try again later.",
            var code => $"CurseForge answered {(int)code} {response.ReasonPhrase}."
        });
    }

    private static JsonElement? Get(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in element.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    [GeneratedRegex(@"^(?:/wow/addons/)?([a-z0-9][a-z0-9-]*)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AddonSlug();


    [GeneratedRegex(@"^/projects/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectLink();

    [GeneratedRegex(@"""projectId""\s*:\s*(\d+)|Project ID\s*(?:<[^>]+>\s*)*(\d+)|data-project-id=""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PageId();
}
