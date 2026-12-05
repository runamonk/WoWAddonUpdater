using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace WoWAddonUpdater;

public partial class SettingsDialog : Window
{
    internal sealed record Result(string? WowFolder, string? Flavor, string? SiteUrl, int CheckHours, bool StartWithWindows, bool CollapseGroups, bool StartMinimized, bool AutoUpdateApp, int AppCheckHours, bool ShowToasts);

    private List<WowFlavor> _flavors = [];

    // Avalonia's runtime XAML loader needs a public parameterless constructor.
    public SettingsDialog()
    {
        InitializeComponent();
    }

    internal SettingsDialog(AppSettings settings, bool startWithWindows) : this()
    {
        StartWithWindowsBox.IsChecked = startWithWindows;
        CollapseGroupsBox.IsChecked = settings.CollapseGroups;
        StartMinimizedBox.IsChecked = settings.StartMinimized;
        ShowToastsBox.IsChecked = settings.ShowToasts;
        AutoUpdateAppBox.IsChecked = settings.AutoUpdateApp;
        AutoUpdateAppHint.Text = $"Installs new releases from GitHub by itself, never in the middle of an addon update. You have version {MainWindow.AppVersion}.";
        AppCheckHours.Value = settings.AppCheckHours;
        AppCheckRow.IsEnabled = settings.AutoUpdateApp;
        AutoUpdateAppBox.IsCheckedChanged += (_, _) => AppCheckRow.IsEnabled = AutoUpdateAppBox.IsChecked == true;
        WowFolderBox.Text = settings.WowFolder;
        SiteBox.Text = settings.Site;
        CheckHours.Value = settings.CheckHours;
        LoadFlavors(settings.Flavor);
        WowFolderBox.LostFocus += (_, _) => LoadFlavors(SelectedFlavor);
        FlavorBox.SelectionChanged += (_, _) => ShowFlavorHint();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
    }

    private string? SelectedFlavor => FlavorBox.SelectedIndex >= 0 && FlavorBox.SelectedIndex < _flavors.Count ? _flavors[FlavorBox.SelectedIndex].Folder : null;

    // Keeps the chosen one when it's still there.
    private void LoadFlavors(string? keep)
    {
        var folder = WowFolderBox.Text?.Trim() ?? "";
        _flavors = WowInstall.Flavors(folder);
        FlavorBox.ItemsSource = _flavors.Select(f => $"{f.Label}  ({f.Folder})").ToList();
        var index = _flavors.FindIndex(f => f.Folder == keep);
        if (index < 0 && MainWindow.DefaultFlavor(folder) is { } guess) index = _flavors.FindIndex(f => f.Folder == guess);
        FlavorBox.SelectedIndex = index;
        ShowError(folder.Length > 0 && _flavors.Count == 0 ? "No game versions in that folder. Pick the World of Warcraft folder itself." : null);
        ShowFlavorHint();
    }

    private void ShowFlavorHint()
    {
        var flavor = FlavorBox.SelectedIndex >= 0 && FlavorBox.SelectedIndex < _flavors.Count ? _flavors[FlavorBox.SelectedIndex] : null;
        FlavorHint.Text = flavor == null ? "Which game's addons to keep up to date."
            : flavor.GameVersion is { } v ? $"Game version {v}. Addon files made for it are preferred; otherwise the newest release is used."
            : "The launcher doesn't say which game version this is, so the newest release of each addon is used.";
    }

    private void ShowError(string? text)
    {
        WowError.Text = text;
        WowError.IsVisible = text != null;
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose your World of Warcraft folder" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Picking _retail_ itself is an easy mistake.
        if (Path.GetFileName(path).StartsWith('_') && Path.GetDirectoryName(path) is { } parent) path = parent;
        WowFolderBox.Text = path;
        LoadFlavors(SelectedFlavor);
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var folder = WowFolderBox.Text?.Trim() is { Length: > 0 } f ? Path.TrimEndingDirectorySeparator(f) : null;
        var site = SiteBox.Text?.Trim().TrimEnd('/') ?? "";
        SiteError.IsVisible = site.Length > 0 && !(Uri.TryCreate(site, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
        if (SiteError.IsVisible)
        {
            Tabs.SelectedIndex = 2;
            return;
        }
        // Saved as null while it's the default, so a changed default still applies.
        Close(new Result(folder, SelectedFlavor, site.Length == 0 || site == AppSettings.DefaultSite ? null : site,
            (int)(CheckHours.Value ?? 12), StartWithWindowsBox.IsChecked == true, CollapseGroupsBox.IsChecked == true, StartMinimizedBox.IsChecked == true, AutoUpdateAppBox.IsChecked == true, (int)(AppCheckHours.Value ?? 24), ShowToastsBox.IsChecked == true));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
