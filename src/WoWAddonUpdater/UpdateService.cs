using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WoWAddonUpdater;

internal sealed record LogLine(DateTime Time, string Addon, string Text)
{
    public override string ToString() => Addon.Length == 0 ? $"{Time:HH:mm:ss}  {Text}" : $"{Time:HH:mm:ss}  {Addon}  {Text}";
}

// Folders are the ones this addon's download put in AddOns, so an update may remove them. Before its
// first update that's just the folder whose .toc named the project.
// TocVersion is what the .toc said when FileId was last known to be right; a different one means the
// folder was changed by something else since. UpdatedUtc is when this app last installed it. Slug is the
// name in its CurseForge page's address, when it's been given one.
internal sealed record TrackedAddon(long ProjectId, string[] Folders, long? FileId = null, string? FileName = null, bool Paused = false,
    string? TocVersion = null, DateTime? UpdatedUtc = null, string? Slug = null);

// Finds the addons, checks CurseForge and swaps folders. Everything runs on the UI thread except the
// disk work, which goes to the thread pool.
internal sealed class UpdateService : IDisposable
{
    private const int KeptLines = 500;
    private static readonly string StorePath = Path.Combine(AppSettings.Folder, "addons.json");
    private readonly string _logFile = Path.Combine(AppSettings.Folder, "activity.log");
    private readonly Lock _logLock = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromMinutes(2) };
    private readonly Dictionary<string, List<TrackedAddon>> _store = ReadStore();
    // Unlinked folders already searched for on CurseForge, as flavor/folder, with what was found that's still for
    // the user to choose from; empty when nothing was, or they said none of it. Each is only searched once.
    private static readonly string SearchedPath = Path.Combine(AppSettings.Folder, "searched.json");
    private readonly Dictionary<string, List<LinkCandidate>> _searched = ReadSearched();
    private readonly Dictionary<string, AddonRow> _rows = [];
    private AppSettings _settings = new();
    private CurseForge _curse = null!;
    private bool _skipPageLookup;
    private CancellationTokenSource _cts = new();
    private List<InstalledFolder> _installed = [];

    public UpdateService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WoWAddonUpdater/1.0");
    }

    public ObservableCollection<AddonRow> Rows { get; } = [];
    public List<LogLine> Log { get; } = [];
    public WowFlavor? Flavor { get; private set; }
    // Why it can't run at all, such as no WoW folder yet.
    public string? SetupProblem { get; private set; }
    public bool Busy { get; private set; }
    public string? Progress { get; private set; }
    // Kept on disk, so restarting the computer doesn't count as time for another check.
    public DateTime? LastCheck { get; private set; } = ReadLastCheck();
    public int Updated { get; private set; }

    private static readonly string LastCheckPath = Path.Combine(AppSettings.Folder, "last-check.txt");

    public event Action? Changed;
    public event Action<LogLine>? Logged;
    // A heading and a line for the pop-up, when an addon starts and finishes updating.
    public event Action<string, string>? Toast;

    private List<TrackedAddon> Tracked
    {
        get
        {
            var key = _settings.Flavor ?? "";
            if (!_store.TryGetValue(key, out var list)) _store[key] = list = [];
            return list;
        }
    }

    private string AddOns => WowInstall.AddOnsPath(_settings.WowFolder ?? "", _settings.Flavor ?? "");

    // Settings changed or the app started. Paused only stops the timer; Check now still works.
    public async Task StartAsync(AppSettings settings)
    {
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var flavorChanged = settings.Flavor != _settings.Flavor || settings.WowFolder != _settings.WowFolder;
        _settings = settings;
        _curse = new CurseForge(_http, settings.Site);
        if (flavorChanged)
        {
            _rows.Clear();
            Rows.Clear();
            // A different game's addons haven't been checked yet.
            if (_settings.Flavor != null) SetLastCheck(null);
        }
        await RefreshAsync();
        if (!settings.Paused) _ = LoopAsync(_cts.Token);
    }

    public void Stop() => _cts.Cancel();

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            // A moment's grace so starting at sign-in doesn't fight everything else that starts then.
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            // Looks at the clock every 10 minutes rather than sleeping for hours, so a computer that
            // slept or restarted still checks on time. Looking costs nothing; only a due check asks CurseForge.
            while (true)
            {
                var every = TimeSpan.FromHours(Math.Max(1, _settings.CheckHours));
                if (LastCheck is not { } last || DateTime.Now - last >= every || last > DateTime.Now) await RunAsync();
                await Task.Delay(TimeSpan.FromMinutes(10), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // Checks every addon that isn't paused, or just the one given, paused or not. A full check also searches
    // CurseForge for unlinked addons it hasn't before.
    public async Task RunAsync(long? only = null)
    {
        if (Busy) return;
        Busy = true;
        _skipPageLookup = false;
        Updated = 0;
        Changed?.Invoke();
        var ct = _cts.Token;
        try
        {
            if (!await RefreshAsync()) return;
            if (only == null) await FindUnlinkedAsync(ct);
            var todo = Tracked.Where(t => only == null ? !t.Paused : t.ProjectId == only).ToList();
            var installed = new List<long>();
            for (var i = 0; i < todo.Count; i++)
            {
                Progress = $"Checking {i + 1} of {todo.Count}";
                Changed?.Invoke();
                if (!_rows.TryGetValue(Key(todo[i].ProjectId), out var row)) continue;
                try
                {
                    if (await CheckAsync(todo[i], row, ct)) installed.Add(todo[i].ProjectId);
                    row.IsError = false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    row.Status = "Stopped";
                    throw;
                }
                catch (Exception e) when (e is IOException or HttpRequestException or JsonException or InvalidDataException
                    or UnauthorizedAccessException or OperationCanceledException)
                {
                    // A timeout comes as a cancel that nobody asked for.
                    var text = e is OperationCanceledException ? "CurseForge took too long to answer." : e.Message;
                    row.Status = text;
                    row.IsError = true;
                    Write(row.Name, "Failed: " + text);
                }
                SaveStore();
                // Be polite to the website.
                await Task.Delay(300, ct);
            }
            // Updating one addon by hand doesn't count as checking them all.
            if (only == null) SetLastCheck(DateTime.Now);
            if (installed.Count > 0)
            {
                await RefreshAsync();
                // What the new .toc says, so a later change by something else can be told apart.
                foreach (var id in installed)
                    if (_rows.TryGetValue(Key(id), out var row) && Tracked.FirstOrDefault(t => t.ProjectId == id) is { } addon)
                        Replace(addon with { TocVersion = row.Installed });
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Busy = false;
            Progress = null;
            SaveStore();
            Changed?.Invoke();
        }
    }

    // Addons whose .toc names no CurseForge project are searched for by title, each only once. What's found is kept
    // for the user to choose from by clicking the row's status; nothing is linked without them. Just the one folder
    // when given, searched or not.
    private async Task FindUnlinkedAsync(CancellationToken ct, string? only = null)
    {
        foreach (var row in Rows.Where(r => r.ProjectId == null && !r.IsPart &&
            (only == null ? !_searched.ContainsKey(SearchedKey(r.FirstFolder)) : r.FirstFolder == only)).ToList())
        {
            if (_skipPageLookup) break;
            if (_installed.FirstOrDefault(f => f.Name.Equals(row.FirstFolder, StringComparison.OrdinalIgnoreCase)) is not { } folder) continue;
            Progress = $"Looking for {row.Name} on CurseForge";
            row.Status = "Looking on CurseForge…";
            row.IsError = false;
            Changed?.Invoke();
            try
            {
                var candidates = new List<LinkCandidate>();
                var installed = folder.Version ?? "";
                var (matches, seen) = await BrowserPageLookup.SearchAsync(_settings.Site, folder.Title, folder.Name, ct);
                foreach (var (found, name, projectId, authors) in matches)
                {
                    var files = await _curse.FilesAsync(projectId, ct);
                    candidates.Add(new LinkCandidate(found, name, _curse.AddonPage(found), projectId, authors,
                        CurseForge.Pick(files, Flavor?.GameVersion)?.DisplayName,
                        installed.Length > 0 && files.Any(f => SameVersion(installed, f.DisplayName, f.FileName))));
                }
                // Searched: it isn't searched for again unless asked. A failed search is tried next check.
                _searched[SearchedKey(folder.Name)] = candidates;
                SaveSearched();
                ShowSearch(row);
                Write(row.Name, candidates.Count == 0
                    ? $"Not found on CurseForge by its name (the search page had {seen} addon links); link it by hand if it's there"
                    : $"Found {candidates.Count} on CurseForge with its name: {string.Join(", ", candidates.Select(c => c.Page))}. Click its status to choose.");
            }
            catch (Exception e) when (e is IOException or HttpRequestException or JsonException ||
                e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                _skipPageLookup = true;
                row.Status = "CurseForge search failed";
                row.IsError = true;
                Write(row.Name, "CurseForge search failed; skipping searches for this check. " + e.Message);
            }
        }
    }

    // From the row's menu: search CurseForge for this unlinked addon again, even if it has been before.
    public async Task SearchAgainAsync(AddonRow row)
    {
        if (Busy || row.ProjectId != null) return;
        Busy = true;
        _skipPageLookup = false;
        Changed?.Invoke();
        try { await FindUnlinkedAsync(_cts.Token, row.FirstFolder); }
        catch (OperationCanceledException) { }
        finally
        {
            Busy = false;
            Progress = null;
            Changed?.Invoke();
        }
    }

    // What the search found for an unlinked row, for the user to choose from. Null when there's nothing to choose.
    public LinkMatch? Matches(AddonRow row) =>
        _searched.GetValueOrDefault(SearchedKey(row.FirstFolder)) is { Count: > 0 } candidates &&
        _installed.FirstOrDefault(f => f.Name.Equals(row.FirstFolder, StringComparison.OrdinalIgnoreCase)) is { } folder
            ? new LinkMatch(folder.Name, folder.Title, folder.Version, folder.Author, candidates) : null;

    // The user picked one of the search's results.
    public async Task LinkMatchAsync(AddonRow row, LinkCandidate chosen)
    {
        var list = Tracked;
        var existing = list.FindIndex(t => t.ProjectId == chosen.ProjectId);
        if (existing >= 0) list[existing] = list[existing] with { Folders = [.. list[existing].Folders, row.FirstFolder], Slug = list[existing].Slug ?? chosen.Slug };
        else list.Add(new TrackedAddon(chosen.ProjectId, [row.FirstFolder], Slug: chosen.Slug));
        SaveStore();
        _searched.Remove(SearchedKey(row.FirstFolder));
        SaveSearched();
        Write(row.Name, $"Linked to CurseForge: {chosen.Page} (project {chosen.ProjectId})");
        await RefreshAsync();
        await RunAsync(chosen.ProjectId);
    }

    // The user said none of the search's results is it.
    public void DismissMatches(AddonRow row)
    {
        _searched[SearchedKey(row.FirstFolder)] = [];
        SaveSearched();
        ShowSearch(row);
        Write(row.Name, "None of the CurseForge matches is it, as asked; link it by hand if it's there");
    }

    // An unlinked row's status says what the search made of it.
    private void ShowSearch(AddonRow row)
    {
        var found = _searched.GetValueOrDefault(SearchedKey(row.FirstFolder));
        row.HasMatches = found is { Count: > 0 };
        row.Status = found == null ? "Not linked to CurseForge"
            : found.Count == 0 ? "No CurseForge match; link it by hand"
            : $"{found.Count} {(found.Count == 1 ? "match" : "matches")} on CurseForge, click to choose";
    }

    private string SearchedKey(string folder) => (_settings.Flavor ?? "") + "/" + folder;

    private static Dictionary<string, List<LinkCandidate>> ReadSearched()
    {
        try
        {
            return File.Exists(SearchedPath)
                ? JsonSerializer.Deserialize<Dictionary<string, List<LinkCandidate>>>(File.ReadAllText(SearchedPath)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void SaveSearched()
    {
        try { AtomicFile.WriteAllText(SearchedPath, JsonSerializer.Serialize(_searched, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Write("", "Could not save the search results: " + e.Message); }
    }

    // True when it installed something.
    private async Task<bool> CheckAsync(TrackedAddon addon, AddonRow row, CancellationToken ct)
    {
        row.Status = "Checking…";
        if (Slug(addon) == null && !_skipPageLookup)
        {
            try
            {
                if (await BrowserPageLookup.FindAsync(_curse.ProjectUrl(addon.ProjectId), ct) is { } slug)
                {
                    addon = addon with { Slug = slug };
                    Replace(addon);
                    SaveStore();
                    row.HasPage = addon.FileId != null;
                    Write(row.Name, $"Found CurseForge page: {_curse.AddonPage(slug)}");
                }
                else
                {
                    _skipPageLookup = true;
                    Write(row.Name, "Background page lookup timed out; skipping page lookups for this check.");
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException ||
                e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                _skipPageLookup = true;
                Write(row.Name, "Page lookup failed; continuing the update check. " + e.Message);
            }
        }
        var files = await _curse.FilesAsync(addon.ProjectId, ct);
        var pick = CurseForge.Pick(files, Flavor?.GameVersion);
        if (pick == null)
        {
            row.Status = "No files on CurseForge";
            return false;
        }
        row.Latest = pick.DisplayName;

        // The folder was changed by something else since, such as an older copy put back: the file it
        // remembers no longer says what's there, so go by the .toc instead. Older records have no
        // TocVersion; for those the file's name has to carry the .toc's version.
        var fileId = addon.FileId;
        if (fileId != null && (addon.TocVersion != null ? addon.TocVersion != row.Installed : !SameVersion(row.Installed, addon.FileName ?? "", "")))
        {
            fileId = null;
            addon = addon with { FileId = null, FileName = null, TocVersion = null };
            Replace(addon);
            Write(row.Name, $"Version {(row.Installed.Length > 0 ? row.Installed : "on disk")} isn't the one it installed, so checking it afresh");
        }

        if (fileId == pick.Id || fileId == null && SameVersion(row.Installed, pick.DisplayName, pick.FileName))
        {
            // The first check only learns which file is installed; nothing to download.
            if (fileId == null || addon.TocVersion == null)
                Replace(addon with { FileId = pick.Id, FileName = pick.DisplayName, TocVersion = row.Installed });
            row.HasPage = Slug(addon) != null;
            row.Status = "Up to date";
            return false;
        }

        row.Status = $"Updating to {pick.DisplayName}…";
        Toast?.Invoke($"Updating {row.Name}", $"to {pick.DisplayName}…");
        var done = false;
        // Next to AddOns, so moving folders in is a rename on the same drive. WoW only loads from AddOns.
        var work = Path.Combine(Path.GetDirectoryName(AddOns)!, ".WoWAddonUpdater");
        try
        {
            await Task.Run(() =>
            {
                if (Directory.Exists(work)) Directory.Delete(work, true);
                Directory.CreateDirectory(work);
            }, ct);
            var zip = Path.Combine(work, "download.zip");
            await _curse.DownloadAsync(addon.ProjectId, pick.Id, zip, ct);
            var folders = await Task.Run(() => Swap(AddOns, work, zip, addon.Folders), ct);
            // TocVersion is filled in once the new folders have been read.
            Replace(addon with { FileId = pick.Id, FileName = pick.DisplayName, Folders = folders, TocVersion = null, UpdatedUtc = DateTime.UtcNow });
            done = true;
        }
        finally
        {
            if (!done && !ct.IsCancellationRequested) Toast?.Invoke($"Couldn't update {row.Name}", "The old version is still there.");
            try { if (Directory.Exists(work)) Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning(e.Message); }
        }
        row.Status = $"Updated at {DateTime.Now:t}";
        Updated++;
        Write(row.Name, $"Updated to {pick.DisplayName}");
        Toast?.Invoke($"Updated {row.Name}", $"Now on {pick.DisplayName}");
        return true;
    }

    // Unpacks the download and swaps its folders into AddOns, plus removes folders the old version had and this
    // one doesn't. If anything fails, what was there goes back.
    private static string[] Swap(string addOns, string work, string zip, string[] previous)
    {
        var unpacked = Path.Combine(work, "new");
        // Throws on entries that try to escape the folder.
        ZipFile.ExtractToDirectory(zip, unpacked);
        var folders = Directory.GetDirectories(unpacked).Select(d => Path.GetFileName(d))
            .Where(n => !n.StartsWith('.') && !n.StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!folders.Any(f => Directory.GetFiles(Path.Combine(unpacked, f), "*.toc").Length > 0))
            throw new InvalidDataException("The download has no addon folders in it.");

        var old = Path.Combine(work, "old");
        Directory.CreateDirectory(old);
        var stale = previous.Where(p => !folders.Contains(p, StringComparer.OrdinalIgnoreCase));
        List<string> moved = [], placed = [];
        try
        {
            foreach (var name in folders.Concat(stale))
            {
                var dest = Path.Combine(addOns, name);
                if (!Directory.Exists(dest)) continue;
                Directory.Move(dest, Path.Combine(old, name));
                moved.Add(name);
            }
            foreach (var name in folders)
            {
                Directory.Move(Path.Combine(unpacked, name), Path.Combine(addOns, name));
                placed.Add(name);
            }
        }
        catch
        {
            foreach (var name in placed)
            {
                try { Directory.Delete(Path.Combine(addOns, name), true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning(e.Message); }
            }
            foreach (var name in moved)
            {
                try { Directory.Move(Path.Combine(old, name), Path.Combine(addOns, name)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning(e.Message); }
            }
            throw;
        }
        return folders;
    }

    // The .toc's Version as a whole number inside the file's name, so 1.0 doesn't match 1.0.5 or 11.0.
    private static bool SameVersion(string installed, string displayName, string fileName)
    {
        if (installed.Length == 0 || installed.StartsWith('@')) return false;
        var pattern = $@"(?<![\d.]){Regex.Escape(installed)}(?![\d.]*\d)";
        return Regex.IsMatch(displayName, pattern, RegexOptions.IgnoreCase) || Regex.IsMatch(fileName, pattern, RegexOptions.IgnoreCase);
    }

    // Reads AddOns and rebuilds the rows. False when there's nothing to read.
    private async Task<bool> RefreshAsync()
    {
        SetupProblem = Problem();
        if (SetupProblem != null)
        {
            Flavor = null;
            _rows.Clear();
            Rows.Clear();
            Changed?.Invoke();
            return false;
        }
        Flavor = WowInstall.Flavors(_settings.WowFolder!).First(f => f.Folder == _settings.Flavor);
        var gameInterface = Flavor.Interface;
        var path = AddOns;
        _installed = await Task.Run(() => WowInstall.Scan(path, gameInterface));
        Reconcile();
        BuildRows();
        Changed?.Invoke();
        return true;
    }

    private string? Problem()
    {
        if (string.IsNullOrWhiteSpace(_settings.WowFolder)) return "Pick your World of Warcraft folder in Settings.";
        if (!Directory.Exists(_settings.WowFolder)) return $"{_settings.WowFolder} isn't there anymore. Pick your World of Warcraft folder in Settings.";
        if (string.IsNullOrWhiteSpace(_settings.Flavor)) return "Pick which game version to update in Settings.";
        if (!WowInstall.Flavors(_settings.WowFolder).Any(f => f.Folder == _settings.Flavor))
            return $"There's no {_settings.Flavor} folder in {_settings.WowFolder}. Pick another game version in Settings.";
        return null;
    }

    // New addons whose .toc names a CurseForge project start being tracked; removed ones stop.
    private void Reconcile()
    {
        var names = _installed.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = Tracked;
        // No AddOns folder at all is more likely a missing drive than every addon removed.
        var canForget = Directory.Exists(AddOns);
        foreach (var gone in list.Where(t => canForget && !t.Folders.Any(names.Contains)).ToList())
        {
            list.Remove(gone);
            Write(gone.Folders.FirstOrDefault() ?? "", "No longer installed, so no longer updated");
        }
        var owned = list.SelectMany(t => t.Folders).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in _installed.Where(f => f.ProjectId != null && !owned.Contains(f.Name)))
        {
            var existing = list.FindIndex(t => t.ProjectId == folder.ProjectId);
            if (existing >= 0) list[existing] = list[existing] with { Folders = [.. list[existing].Folders, folder.Name] };
            else list.Add(new TrackedAddon(folder.ProjectId!.Value, [folder.Name]));
            owned.Add(folder.Name);
        }
        SaveStore();
    }

    private void BuildRows()
    {
        var byName = _installed.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var owned = Tracked.SelectMany(t => t.Folders).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Folders without a project of their own that plainly belong to one are listed under it. Named after it,
        // and either the parent lists it (Questie lists QuestieDB) or it needs the parent and has the same
        // version (DaylightUI_Bags 2.6.2 needs DaylightUI 2.6.2). Someone's own plugin for it usually doesn't
        // share the version, so it stays on its own. They aren't touched until the parent's next update.
        var loose = _installed.Where(f => !owned.Contains(f.Name)).ToList();
        var extras = new Dictionary<long, List<string>>();
        // Ones with nothing on disk get no row, so they aren't checked, which would reinstall them.
        var present = Tracked.Where(t => t.Folders.Any(byName.ContainsKey)).ToList();
        foreach (var addon in present)
        {
            var mine = loose.Where(f => f.ProjectId == null && addon.Folders.Any(o =>
                byName.GetValueOrDefault(o) is { } parent && f.Name.StartsWith(o, StringComparison.OrdinalIgnoreCase) &&
                (parent.Dependencies.Contains(f.Name, StringComparer.OrdinalIgnoreCase) ||
                 f.Dependencies.Contains(o, StringComparer.OrdinalIgnoreCase) && f.Version != null && f.Version == parent.Version))).ToList();
            extras[addon.ProjectId] = [.. mine.Select(f => f.Name)];
            loose.RemoveAll(mine.Contains);
        }

        // Each addon by name, its other folders straight under it, then the ones that aren't linked.
        var wanted = new List<AddonRow>();
        var parents = new List<(AddonRow Row, List<AddonRow> Parts)>();
        foreach (var addon in present)
        {
            var row = Row(Key(addon.ProjectId), addon.ProjectId);
            var main = addon.Folders.Select(byName.GetValueOrDefault).OfType<InstalledFolder>()
                .OrderByDescending(f => f.ProjectId == addon.ProjectId).FirstOrDefault();
            var all = addon.Folders.Where(byName.ContainsKey).Concat(extras[addon.ProjectId]).ToList();
            row.Name = main?.Title ?? addon.Folders.FirstOrDefault() ?? addon.ProjectId.ToString();
            row.FirstFolder = main?.Name ?? all.FirstOrDefault() ?? "";
            row.Installed = main?.Version ?? "";
            row.Folders = string.Join(Environment.NewLine, all);
            // Before this app has installed it, when the folder turned up is the best guess.
            row.UpdatedAt = addon.UpdatedUtc?.ToLocalTime() ?? main?.Added;
            row.LoadUpdates(!addon.Paused);
            row.HasPage = addon.FileId != null && Slug(addon) != null;
            if (row.Latest.Length == 0 && addon.FileName != null) row.Latest = addon.FileName;
            if (addon.Paused && !row.IsError) row.Status = "Paused";
            else if (row.Status.Length == 0 || row.Status == "Paused") row.Status = "Not checked yet";

            var parts = new List<AddonRow>();
            foreach (var folder in all.Where(n => n != row.FirstFolder).Select(n => byName[n]))
            {
                var part = Row("c:" + folder.Name, null);
                part.IsPart = true;
                part.Name = folder.Title;
                part.FirstFolder = folder.Name;
                part.Installed = folder.Version ?? "";
                part.Folders = folder.Name;
                part.UpdatedAt = row.UpdatedAt;
                part.Status = (addon.Paused ? "Paused with " : "Updated with ") + row.Name;
                part.LoadUpdates(!addon.Paused);
                parts.Add(part);
            }
            parents.Add((row, [.. parts.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)]));
        }
        foreach (var (row, parts) in parents.OrderBy(p => p.Row.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            row.PartCount = parts.Count;
            wanted.Add(row);
            if (row.Expanded) wanted.AddRange(parts);
        }
        var unlinked = new List<AddonRow>();
        foreach (var folder in loose.Where(f => f.ProjectId == null))
        {
            var row = Row("f:" + folder.Name, null);
            row.Name = folder.Title;
            row.FirstFolder = folder.Name;
            row.Installed = folder.Version ?? "";
            row.Folders = folder.Name;
            row.UpdatedAt = folder.Added;
            ShowSearch(row);
            row.LoadUpdates(false);
            unlinked.Add(row);
        }
        wanted.AddRange(unlinked.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase));

        // Collapsed parts keep their row, so they remember their status for when they're shown again.
        var keep = wanted.Select(r => r.Key).Concat(parents.SelectMany(p => p.Parts).Select(r => r.Key)).ToHashSet();
        foreach (var key in _rows.Keys.Where(k => !keep.Contains(k)).ToList()) _rows.Remove(key);

        // Patched rather than refilled, so expanding a group doesn't jump the list back to the top.
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Rows[i])) Rows.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Rows.Count && Rows[i] == wanted[i]) continue;
            var at = Rows.IndexOf(wanted[i]);
            if (at >= 0) Rows.Move(at, i);
            else Rows.Insert(i, wanted[i]);
        }
    }

    private AddonRow Row(string key, long? projectId)
    {
        if (_rows.TryGetValue(key, out var row)) return row;
        row = new AddonRow(key, projectId) { UpdatesChanged = (r, on) => SetPaused(r, !on), Expanded = !_settings.CollapseGroups };
        _rows[key] = row;
        return row;
    }

    public void ToggleExpanded(AddonRow row)
    {
        row.Expanded = !row.Expanded;
        BuildRows();
    }

    // The setting changed: every group follows it.
    public void SetCollapsed(bool collapse)
    {
        _settings = _settings with { CollapseGroups = collapse };
        foreach (var row in _rows.Values) row.Expanded = !collapse;
        if (SetupProblem == null && Flavor != null) BuildRows();
    }

    private static string Key(long projectId) => "p:" + projectId;

    private void SetPaused(AddonRow row, bool paused)
    {
        if (row.ProjectId is not { } id || Tracked.FirstOrDefault(t => t.ProjectId == id) is not { } addon) return;
        Replace(addon with { Paused = paused });
        SaveStore();
        row.Status = paused ? "Paused" : "Not checked yet";
        Write(row.Name, paused ? "Updates paused" : "Updates resumed");
        Changed?.Invoke();
    }

    // For a folder whose .toc doesn't say which project it is.
    public async Task LinkAsync(AddonRow row, string input)
    {
        // A page link, or just the page's name, is read for its Project ID in the hidden browser, since the site
        // turns plain requests for its pages away. A Project ID or /projects/ link names no page; the check that
        // follows looks that up.
        input = input.Trim();
        string? slug = null;
        if (!long.TryParse(input, out _) && !CurseForge.IsProjectLink(input) &&
            (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.AbsolutePath.StartsWith("/wow/addons/", StringComparison.OrdinalIgnoreCase)))
            slug = CurseForge.SlugFrom(input);
        var id = slug != null
            ? await BrowserPageLookup.ProjectIdAsync(_settings.Site, slug, _cts.Token)
                ?? throw new IOException($"Couldn't find an addon called {slug} on CurseForge. Check the name, or paste its Project ID.")
            : await _curse.ResolveAsync(input, _cts.Token);
        var list = Tracked;
        var existing = list.FindIndex(t => t.ProjectId == id);
        if (existing >= 0) list[existing] = list[existing] with { Folders = [.. list[existing].Folders, row.FirstFolder], Slug = list[existing].Slug ?? slug };
        else list.Add(new TrackedAddon(id, [row.FirstFolder], Slug: slug));
        SaveStore();
        Write(row.Name, slug != null ? $"Linked to CurseForge: {_curse.AddonPage(slug)} (project {id})" : $"Linked to CurseForge project {id}");
        await RefreshAsync();
        await RunAsync(id);
    }

    // The CurseForge page of the file this app knows is installed. Null when it doesn't know yet.
    public string? FilePage(AddonRow row) =>
        row.ProjectId is { } id && Tracked.FirstOrDefault(t => t.ProjectId == id) is { FileId: { } fileId } addon
            ? _curse.FilePage(id, fileId, Slug(addon)) : null;

    public bool HasSlug(AddonRow row) => PageUrl(row) != null;

    // The addon's CurseForge page when its name is known.
    public string? PageUrl(AddonRow row) =>
        row.ProjectId is { } id && Tracked.FirstOrDefault(t => t.ProjectId == id) is { } addon && Slug(addon) is { } slug ? _curse.AddonPage(slug) : null;

    // Given by hand, or by the addon's own .toc.
    private string? Slug(TrackedAddon addon) =>
        addon.Slug ?? _installed.FirstOrDefault(f => f.ProjectId == addon.ProjectId && f.Slug != null)?.Slug;

    // Empty, or a /projects/123 link, forgets the one given by hand, so the .toc's, if any, is used again.
    public void SetSlug(AddonRow row, string input)
    {
        var slug = input.Trim().Length == 0 || CurseForge.IsProjectLink(input) ? null : CurseForge.SlugFrom(input)
            ?? throw new IOException("That isn't an addon's CurseForge page. Paste one such as https://www.curseforge.com/wow/addons/daylightui.");
        if (row.ProjectId is not { } id || Tracked.FirstOrDefault(t => t.ProjectId == id) is not { } addon) return;
        Replace(addon with { Slug = slug });
        SaveStore();
        BuildRows();
        Write(row.Name, slug != null ? $"CurseForge page set to {slug}" : "CurseForge page cleared");
    }

    public string ProjectUrl(AddonRow row) => PageUrl(row) ?? (row.ProjectId is { } id ? _curse.ProjectUrl(id) : _settings.Site);

    public string FolderPath(AddonRow row) => Path.Combine(AddOns, row.FirstFolder);

    private void Replace(TrackedAddon addon)
    {
        var list = Tracked;
        var i = list.FindIndex(t => t.ProjectId == addon.ProjectId);
        if (i >= 0) list[i] = addon;
    }

    private static DateTime? ReadLastCheck()
    {
        try { return DateTime.Parse(File.ReadAllText(LastCheckPath).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime(); }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { return null; }
    }

    private void SetLastCheck(DateTime? when)
    {
        LastCheck = when;
        try
        {
            if (when is { } time) AtomicFile.WriteAllText(LastCheckPath, time.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            else File.Delete(LastCheckPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning(e.Message); }
    }

    private static Dictionary<string, List<TrackedAddon>> ReadStore()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, List<TrackedAddon>>>(File.ReadAllText(StorePath)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private void SaveStore()
    {
        try { AtomicFile.WriteAllText(StorePath, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Write("", "Could not save the addon list: " + e.Message); }
    }

    internal void Write(string addon, string text)
    {
        var line = new LogLine(DateTime.Now, addon, text);
        lock (_logLock)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Folder);
                // Rolls over at 5 MB, keeping one older file.
                if (File.Exists(_logFile) && new FileInfo(_logFile).Length > 5 * 1024 * 1024)
                    File.Move(_logFile, Path.ChangeExtension(_logFile, ".old.log"), true);
                File.AppendAllText(_logFile, $"{line.Time:yyyy-MM-dd} {line}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Could not write the log: " + e.Message); }
        }
        Log.Add(line);
        if (Log.Count > KeptLines) Log.RemoveRange(0, Log.Count - KeptLines);
        Logged?.Invoke(line);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _http.Dispose();
    }
}
