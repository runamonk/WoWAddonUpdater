using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace WoWAddonUpdater;

// Updates the app itself from its GitHub releases. Tag v1.2.3 and the build workflow publishes it;
// tags with a dash, such as v1.2.3-test, are pre-releases, which are never offered.
public partial class MainWindow
{
    internal static readonly string AppVersion =
        (typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev").Split('+')[0];
    private const string LatestReleaseUrl = "https://api.github.com/repos/runamonk/WoWAddonUpdater/releases/latest";
    private const string UpdaterName = "WoWAddonUpdater.Updater.exe";
    private static readonly string UpdateFolder = Path.Combine(Path.GetTempPath(), "WoWAddonUpdater-update");
    private readonly DispatcherTimer _appUpdateTimer = new() { Interval = TimeSpan.FromMinutes(10) };
    private bool _checkingApp;

    private void InitializeAppUpdates()
    {
        Title = "WoW Addon Updater " + AppVersion;
        ToolTip.SetTip(AppUpdateButton, $"Update this app to its newest release (you have {AppVersion})");
        // Left over from the last update. The updater may still be exiting, so this is best effort.
        try { if (Directory.Exists(UpdateFolder)) Directory.Delete(UpdateFolder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // It lives in the tray for weeks, so it looks at the clock every 10 minutes; GitHub is only asked
        // once AppCheckHours have passed since the last time.
        _appUpdateTimer.Tick += async (_, _) => await AutoUpdateApp();
        _appUpdateTimer.Start();
        DispatcherTimer.RunOnce(async () => await AutoUpdateApp(), TimeSpan.FromSeconds(30));
        // The first start after an update says so.
        if (Version.TryParse(_settings.LastVersion, out var last) && Version.TryParse(AppVersion, out var now) && now > last)
            DispatcherTimer.RunOnce(() => (Application.Current as App)?.ShowToast("Updated WoW Addon Updater", $"Now on {AppVersion}"), TimeSpan.FromSeconds(2));
        if (_settings.LastVersion != AppVersion) Save(_settings with { LastVersion = AppVersion });
    }

    private async void AppUpdate_Click(object? sender, RoutedEventArgs e) => await Run(() => CheckForAppUpdate(automatic: false));

    // Quiet: it only speaks up in the log. Dev builds never check.
    private async Task AutoUpdateApp()
    {
        if (!_settings.AutoUpdateApp || !Version.TryParse(AppVersion, out _) || _quitting) return;
        var every = TimeSpan.FromHours(Math.Max(1, _settings.AppCheckHours));
        if (_settings.AppCheckUtc is { } last && DateTime.UtcNow - last < every && last <= DateTime.UtcNow) return;
        try { await CheckForAppUpdate(automatic: true); }
        catch (Exception e) { _updates.Write("", "Couldn't update WoW Addon Updater itself: " + e.Message); }
    }

    private async Task CheckForAppUpdate(bool automatic)
    {
        if (!Version.TryParse(AppVersion, out var current))
        {
            ShowNotice($"This is a development build ({AppVersion}), so it doesn't update itself. Builds from a tagged release do.");
            return;
        }
        if (_checkingApp) return;
        _checkingApp = true;
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WoWAddonUpdater/" + AppVersion);
            if (!automatic) ShowNotice("Checking for a newer version…");
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var release = JsonDocument.Parse(await http.GetStringAsync(LatestReleaseUrl, check.Token));
            Save(_settings with { AppCheckUtc = DateTime.UtcNow });
            var tag = release.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out var latest))
                throw new IOException($"The latest release has an unexpected version ({tag}).");
            if (latest <= current)
            {
                if (!automatic) ShowNotice($"You're on the latest version ({AppVersion}).");
                return;
            }
            var asset = release.RootElement.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString()?.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase) == true);
            if (asset.ValueKind == JsonValueKind.Undefined) throw new IOException($"Version {latest} has no Windows download.");
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
                throw new IOException($"Version {latest} has no checksum, so it can't be verified.");
            var updater = Path.Combine(AppContext.BaseDirectory, UpdaterName);
            if (!File.Exists(updater))
                throw new IOException($"{UpdaterName} is missing, so this copy can't update itself. Download version {latest} from GitHub instead.");

            // Not halfway through swapping someone's addon folders.
            while (_updates.Busy) await Task.Delay(TimeSpan.FromSeconds(5));
            _updates.Write("", $"Downloading WoW Addon Updater {latest} (you have {AppVersion})");
            (Application.Current as App)?.ShowToast("Updating WoW Addon Updater", $"to {latest}, back in a moment…");
            Directory.CreateDirectory(UpdateFolder);
            var zip = Path.Combine(UpdateFolder, $"WoWAddonUpdater-{latest}.zip");
            await Download(http, asset.GetProperty("browser_download_url").GetString()!, zip, digest["sha256:".Length..], latest);
            // The updater runs from temp so nothing in the app folder is in use while it installs.
            var copy = Path.Combine(UpdateFolder, UpdaterName);
            File.Copy(updater, copy, true);
            _updates.Write("", $"Restarting to install version {latest}");
            Process.Start(new ProcessStartInfo(copy)
            {
                ArgumentList = { "--pid", Environment.ProcessId.ToString(), "--zip", zip,
                    "--app", Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), "--from", AppVersion, "--tray", IsVisible ? "0" : "1" }
            });
            (Application.Current as App)?.Quit();
        }
        catch (OperationCanceledException) { throw new IOException("GitHub didn't answer in time. Try again later."); }
        finally { _checkingApp = false; }
    }

    private async Task Download(HttpClient http, string url, string zip, string sha256, Version version)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = File.Create(zip))
            {
                var buffer = new byte[81920];
                long received = 0;
                var shown = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    var percent = total > 0 ? (int)(received * 100 / total) : 0;
                    if (percent == shown) continue;
                    shown = percent;
                    StatusText.Text = $"Downloading version {version}… {percent}%";
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The download didn't match its checksum, so it was thrown away. Try again later.");
        }
        catch
        {
            try { File.Delete(zip); } catch (IOException) { }
            throw;
        }
    }
}
