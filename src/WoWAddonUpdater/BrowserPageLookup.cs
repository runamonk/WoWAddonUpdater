using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace WoWAddonUpdater;

internal static class BrowserPageLookup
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
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppSettings.Folder, "BrowserProfile"));
            if (result.Task.IsCompleted) return await result.Task;
            // HWND_MESSAGE creates an invisible browser with no desktop window or focus.
            controller = await environment.CreateCoreWebView2ControllerAsync(new IntPtr(-3));
            if (result.Task.IsCompleted) return await result.Task;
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
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != project.Scheme ||
                    !uri.Host.Equals(project.Host, StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    return;
                }
                // Only accept the project's redirect, never an unrelated clicked link.
                if (e.IsRedirected && uri.AbsolutePath.StartsWith("/wow/addons/", StringComparison.OrdinalIgnoreCase) &&
                    CurseForge.SlugFrom(uri.AbsolutePath) is { } slug)
                {
                    e.Cancel = true;
                    result.TrySetResult(slug);
                }
            };
            browser.Navigate(projectUrl);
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
}
