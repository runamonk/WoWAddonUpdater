using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace WoWAddonUpdater;

internal static partial class BrowserPageLookup
{
    // Called on the UI thread. This profile is separate from the user's browser.
    public static async Task<string?> FindAsync(string projectUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var project = new Uri(projectUrl);
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2Controller? controller = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var cancellation = timeout.Token.Register(() => result.TrySetCanceled(timeout.Token));
        try
        {
            controller = await OpenAsync(project, timeout.Token);
            controller.CoreWebView2.NavigationStarting += (_, e) =>
            {
                // Only accept the project's redirect, never an unrelated clicked link.
                if (!e.Cancel && e.IsRedirected && Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) &&
                    uri.AbsolutePath.StartsWith("/wow/addons/", StringComparison.OrdinalIgnoreCase) &&
                    CurseForge.SlugFrom(uri.AbsolutePath) is { } slug)
                {
                    e.Cancel = true;
                    result.TrySetResult(slug);
                }
            };
            controller.CoreWebView2.Navigate(projectUrl);
            return await result.Task;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is COMException or WebView2RuntimeNotFoundException or InvalidOperationException)
        {
            throw new IOException("Could not open the CurseForge browser. " + e.Message, e);
        }
        finally
        {
            controller?.Close();
        }
    }

    // Searches CurseForge for an addon by its .toc title. Gives each result whose name or page name has the title or
    // folder name in it, with its Project ID and authors, for the user to pick from; Seen is how many addon links
    // the search page had, to tell a real miss from a page that never drew. Timing out throws, so the caller can
    // stop searching for the rest.
    public static async Task<(List<(string Slug, string Name, long ProjectId, string? Authors)> Matches, int Seen)> SearchAsync(
        string site, string title, string folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreWebView2Controller? controller = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            controller = await OpenAsync(new Uri(site), timeout.Token);
            var browser = controller.CoreWebView2;
            var name = Plain(title);
            var page = Plain(folder);
            bool Matches((string? Slug, string Text) l) =>
                l.Slug != null && (Plain(l.Text).Contains(name) || Plain(l.Slug).Contains(name) || Plain(l.Slug).Contains(page));

            // GrimoireKeeper may be listed as Grimoire Keeper, which a search for the one word can miss.
            var spaced = CamelWords().Replace(title, " ");
            List<IGrouping<string, (string? Slug, string Text)>> matches = [];
            var seen = 0;
            foreach (var query in spaced == title ? [title] : new[] { title, spaced })
            {
                await LoadAsync(browser, $"{site}/wow/search?search={Uri.EscapeDataString(query)}", timeout.Token);
                // The results draw in after the page, and the site's own header has addon links that are there first:
                // wait until something matches and stays put, or 10 seconds.
                List<(string? Slug, string Text)> found = [];
                for (int tries = 0, last = 0; tries < 20; tries++, await Task.Delay(500, timeout.Token))
                {
                    var links = await LinksAsync(browser, "/wow/addons/", timeout.Token, wait: false);
                    seen = links.Count;
                    found = [.. links.Select(l => (CurseForge.SlugFrom(l.Path), l.Text)).Where(Matches)];
                    if (found.Count > 0 && found.Count == last) break;
                    last = found.Count;
                }
                matches = [.. found.GroupBy(l => l.Slug!).Take(5)];
                if (matches.Count > 0) break;
            }

            var result = new List<(string, string, long, string?)>();
            foreach (var match in matches)
            {
                // A link whose text is just the name says it best; a card's text can carry more.
                var shown = match.Select(l => l.Text).FirstOrDefault(t => Plain(t) == name)
                    ?? match.Select(l => l.Text).Where(t => t.Length > 0).MinBy(t => t.Length) ?? match.Key;
                // The Project ID and authors are on the addon's own page. One that won't say is left out.
                await LoadAsync(browser, $"{site}/wow/addons/{match.Key}", timeout.Token);
                if (await ReadProjectIdAsync(browser, timeout.Token) is not { } id) continue;
                // Only links named for the member: the page also has a "View all" one.
                var authors = (await LinksAsync(browser, "/members/", timeout.Token))
                    .Where(l => Plain(l.Text).Length > 0 && Plain(l.Text) == Plain(l.Path["/members/".Length..]))
                    .Select(l => l.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                result.Add((match.Key, shown.Length > 120 ? shown[..120] + "…" : shown, id, authors.Count > 0 ? string.Join(", ", authors) : null));
            }
            return (result, seen);
        }
        catch (Exception e) when (e is COMException or WebView2RuntimeNotFoundException or InvalidOperationException)
        {
            throw new IOException("Could not open the CurseForge browser. " + e.Message, e);
        }
        finally
        {
            controller?.Close();
        }
    }

    // The Project ID on an addon's page, by its page name, such as daylightui. Null when the page doesn't have one,
    // as when there's no such addon.
    public static async Task<long?> ProjectIdAsync(string site, string slug, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreWebView2Controller? controller = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            controller = await OpenAsync(new Uri(site), timeout.Token);
            await LoadAsync(controller.CoreWebView2, $"{site}/wow/addons/{slug}", timeout.Token);
            return await ReadProjectIdAsync(controller.CoreWebView2, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("CurseForge took too long to answer. Try again, or paste the Project ID instead.");
        }
        catch (Exception e) when (e is COMException or WebView2RuntimeNotFoundException or InvalidOperationException)
        {
            throw new IOException("Could not open the CurseForge browser. " + e.Message, e);
        }
        finally
        {
            controller?.Close();
        }
    }

    // Waits up to 10 seconds for the loaded page to show its Project ID.
    private static async Task<long?> ReadProjectIdAsync(CoreWebView2 browser, CancellationToken ct)
    {
        for (var tries = 0; tries < 20; tries++)
        {
            if (CurseForge.ProjectIdFrom(JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync("document.documentElement.outerHTML"))!) is { } id)
                return id;
            await Task.Delay(500, ct);
        }
        return null;
    }

    // An invisible browser that stays on CurseForge.
    private static async Task<CoreWebView2Controller> OpenAsync(Uri site, CancellationToken ct)
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppSettings.Folder, "BrowserProfile"));
        ct.ThrowIfCancellationRequested();
        // HWND_MESSAGE creates an invisible browser with no desktop window or focus.
        var controller = await environment.CreateCoreWebView2ControllerAsync(new IntPtr(-3));
        if (ct.IsCancellationRequested)
        {
            controller.Close();
            ct.ThrowIfCancellationRequested();
        }
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 900, 650);
        controller.IsVisible = false;
        var browser = controller.CoreWebView2;
        browser.IsMuted = true;
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.NewWindowRequested += (_, e) => e.Handled = true;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, e) => e.Cancel = true;
        browser.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != site.Scheme ||
                !uri.Host.Equals(site.Host, StringComparison.OrdinalIgnoreCase))
                e.Cancel = true;
        };
        return controller;
    }

    // The page's links under a path, as path and text. Waits until they stop changing, unless told not to; empty if
    // none turn up.
    private static async Task<List<(string Path, string Text)>> LinksAsync(CoreWebView2 browser, string under, CancellationToken ct, bool wait = true)
    {
        var script = $"JSON.stringify(Array.from(document.querySelectorAll('a[href*=\"{under}\"]'), a => [a.pathname, a.textContent.trim()]))";
        string[][] links = [];
        for (int tries = 0, last = -1; tries < 12; tries++, await Task.Delay(500, ct))
        {
            links = JsonSerializer.Deserialize<string[][]>(JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync(script))!)!;
            if (!wait || links.Length > 0 && links.Length == last) break;
            last = links.Length;
        }
        return [.. links.Where(l => l.Length == 2 && l[0].StartsWith(under, StringComparison.OrdinalIgnoreCase)).Select(l => (l[0], l[1]))];
    }

    private static async Task LoadAsync(CoreWebView2 browser, string url, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult();
        browser.NavigationCompleted += Completed;
        try
        {
            browser.Navigate(url);
            await done.Task.WaitAsync(ct);
        }
        finally { browser.NavigationCompleted -= Completed; }
    }

    // "Grimoire Keeper", "GrimoireKeeper" and "grimoire-keeper" all count as the same name.
    private static string Plain(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // Between a lower-case letter and a capital: GrimoireKeeper -> Grimoire Keeper.
    [System.Text.RegularExpressions.GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial System.Text.RegularExpressions.Regex CamelWords();
}
