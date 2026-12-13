using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace WoWAddonUpdater;

public partial class MainWindow : Window
{
    private const int KeptLines = 500;
    private readonly UpdateService _updates = null!;
    private readonly ThemeCatalog _themes = new(AppSettings.Folder);
    private AppSettings _settings = AppSettings.Read();
    private readonly ObservableCollection<string> _activity = [];
    private readonly bool _firstRun;
    private bool _quitting;
    private Func<Task>? _noticeAction;
    // Which notice is showing, so fixing the setup only clears the setup notice.
    private string? _noticeKind;
    // ADDON, INSTALLED, LATEST and UPDATED; STATUS takes what's left.
    private readonly double[] _columns = [220, 100, 180, 110];

    internal event Action? OverallChanged;
    internal bool Paused => _settings.Paused;
    internal bool StartMinimized => _settings.StartMinimized;
    internal bool ShowToasts => _settings.ShowToasts;
    internal string OverallStatus { get; private set; } = "Starting…";
    internal TrayMood Mood { get; private set; } = TrayMood.Idle;
    // Nothing to do from the tray yet, so the window opens on start.
    internal bool NeedsSetup => _firstRun || string.IsNullOrEmpty(_settings.WowFolder) || string.IsNullOrEmpty(_settings.Flavor);

    // Avalonia's runtime XAML loader needs a public parameterless constructor.
    public MainWindow()
    {
        InitializeComponent();
    }

    internal MainWindow(UpdateService updates) : this()
    {
        _updates = updates;
        ActivityList.ItemsSource = _activity;
        AddonList.ItemsSource = _updates.Rows;
        string? themeError = null;
        try { _themes.Reload(_settings.ColorTheme); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { themeError = "themes.json could not be read, so the built-in themes are used. " + e.Message; }
        ApplyTheme();
        Opened += (_, _) =>
        {
            AppThemes.ApplyTitleBar(this, _themes.Resolve(_settings));
            if (themeError != null) ShowNotice(themeError);
        };
        RestorePlacement();
        // Closing only hides; the tray's Quit really quits.
        Closing += (_, e) =>
        {
            if (_quitting) return;
            e.Cancel = true;
            SavePlacement();
            Hide();
        };
        // Minimizing goes to the tray too.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized) Hide();
        };
        _updates.Changed += RefreshStatus;
        _updates.Logged += line =>
        {
            _activity.Insert(0, line.ToString());
            if (_activity.Count > KeptLines) _activity.RemoveAt(_activity.Count - 1);
        };
        foreach (var line in _updates.Log) _activity.Insert(0, line.ToString());

        // First run: find WoW and pick a game version, so there's something to show straight away.
        if (string.IsNullOrEmpty(_settings.WowFolder) && WowInstall.Guess() is { } wow)
        {
            _firstRun = true;
            Save(_settings with { WowFolder = wow, Flavor = _settings.Flavor ?? DefaultFlavor(wow) });
        }
        UpdatePauseButton();
        if (_settings.Columns is { Length: 4 } saved) saved.CopyTo(_columns, 0);
        ApplyColumns();
        InitializeAppUpdates();
    }

    private void Column_DragDelta(object? sender, VectorEventArgs e)
    {
        if (sender is not Thumb { Tag: string tag }) return;
        var i = int.Parse(tag) - 1;
        _columns[i] = Math.Clamp(_columns[i] + e.Vector.X, 50, 800);
        ApplyColumns();
    }

    private void Column_DragCompleted(object? sender, VectorEventArgs e) => Save(_settings with { Columns = [.. _columns] });

    // A row that scrolls into view picks up the current widths.
    private void Row_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Grid row) SetWidths(row);
    }

    private void ApplyColumns()
    {
        SetWidths(HeaderGrid);
        foreach (var row in AddonList.GetVisualDescendants().OfType<Grid>().Where(g => g.Classes.Contains("row"))) SetWidths(row);
    }

    private void SetWidths(Grid grid)
    {
        for (var i = 0; i < _columns.Length; i++) grid.ColumnDefinitions[i + 1].Width = new GridLength(_columns[i]);
    }

    // _retail_ if it has addons, else whichever has the most.
    internal static string? DefaultFlavor(string wow)
    {
        var flavors = WowInstall.Flavors(wow);
        int Count(WowFlavor f)
        {
            var path = WowInstall.AddOnsPath(wow, f.Folder);
            return Directory.Exists(path) ? Directory.GetDirectories(path).Length : 0;
        }
        return flavors.FirstOrDefault(f => f.Folder == "_retail_" && Count(f) > 0)?.Folder
            ?? flavors.OrderByDescending(Count).FirstOrDefault()?.Folder;
    }

    internal async Task StartAsync()
    {
        try { StartWithWindows.Refresh(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Trace.TraceWarning(e.Message); }
        if (_firstRun) ShowNotice($"Found World of Warcraft in {_settings.WowFolder}. Check Settings to pick a different folder or game version.", "Settings", OpenSettings);
        await Run(() => _updates.StartAsync(_settings));
        RefreshStatus();
    }

    internal void Quit()
    {
        _quitting = true;
        SavePlacement();
        Close();
    }

    internal void CheckNow() => _ = Run(() => _updates.RunAsync());

    private void CheckNow_Click(object? sender, RoutedEventArgs e) => CheckNow();

    internal async Task TogglePauseAsync()
    {
        Save(_settings with { Paused = !_settings.Paused });
        UpdatePauseButton();
        await Run(() => _updates.StartAsync(_settings));
        RefreshStatus();
    }

    private async void Pause_Click(object? sender, RoutedEventArgs e) => await TogglePauseAsync();

    private void UpdatePauseButton()
    {
        var tip = _settings.Paused ? "Resume updates" : "Pause updates";
        ToolTip.SetTip(PauseButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(PauseButton, tip);
        PauseIcon.Data = Geometry.Parse(_settings.Paused ? "M 6,3 L 17,10 L 6,17 Z" : "M 7,4 L 7,16 M 13,4 L 13,16");
    }

    private void Save(AppSettings settings)
    {
        _settings = settings;
        try { _settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowNotice("Could not save settings: " + e.Message); }
    }

    private void Expand_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AddonRow row }) _updates.ToggleExpanded(row);
    }

    private void RowMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AddonRow row } button) return;
        var menu = new MenuFlyout();
        void Item(string header, Func<Task> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => await Run(action);
            menu.Items.Add(item);
        }
        if (row.Linked)
        {
            // Works on a paused one too: that's the point of asking.
            Item("Update now", () => _updates.RunAsync(row.ProjectId));
            // Only with the version's real page, which has the changelog.
            if (row.HasPage) Item($"What's new in {(row.Installed.Length > 0 ? row.Installed : "this version")}", () => ShowChangelog(row));
            Item("Open on CurseForge", () => Open(_updates.ProjectUrl(row)));
            Item("Edit link to CurseForge…", () => SetPage(row));
        }
        else
        {
            if (row.HasMatches) Item("Choose CurseForge match…", () => ChooseMatch(row));
            Item("Link to CurseForge…", () => Link(row));
            if (!row.IsPart) Item("Find on CurseForge", () => _updates.SearchAgainAsync(row));
        }
        menu.Items.Add(new Separator());
        Item("Open folder", () => Open(_updates.FolderPath(row)));
        button.Flyout = menu;
        menu.ShowAt(button);
    }

    private async void Changelog_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AddonRow row }) await Run(() => ShowChangelog(row));
    }

    private async Task ShowChangelog(AddonRow row)
    {
        if (_updates.FilePage(row) is not { } page)
        {
            ShowNotice($"It doesn't know which CurseForge file of {row.Name} is installed yet. It will after the next check.");
            return;
        }
        await Open(page);
        if (!_updates.HasSlug(row))
            ShowNotice($"That's {row.Name}'s main page. To go straight to the installed version, choose Edit link to CurseForge… in its ⋯ menu and paste its page link.");
    }

    // Manual fallback when the website blocks automatic page lookup.
    private async Task SetPage(AddonRow row)
    {
        var dialog = Dialog("Edit link to CurseForge");
        var current = _updates.ProjectUrl(row);
        var box = new TextBox { CornerRadius = new CornerRadius(6), PlaceholderText = "https://www.curseforge.com/wow/addons/…", Text = current };
        var accept = new Button { Content = "Save", Classes = { "action", "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "action", "quiet" } };
        // Empty is an answer too: it clears the page. Cancel gives null.
        accept.Click += (_, _) => dialog.Close(box.Text?.Trim() ?? "");
        cancel.Click += (_, _) => dialog.Close(null);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) dialog.Close(box.Text?.Trim() ?? ""); };
        dialog.Content = new StackPanel { Margin = new Thickness(26), Spacing = 14, Children =
        {
            new TextBlock { Text = "Edit link to CurseForge", FontSize = 23, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = $"{row.Name}'s CurseForge page. A /projects/ link only reaches its main page; paste the address from your " +
                "browser instead, such as …/wow/addons/daylightui, and clicking its version opens that version's page, changelog included.", TextWrapping = TextWrapping.Wrap },
            box,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } }
        }};
        dialog.Opened += (_, _) => box.Focus();
        var input = await ShowOwnedDialogAsync<string?>(dialog);
        if (input == null || input == current) return;
        _updates.SetSlug(row, input);
    }

    private async void Matches_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AddonRow row }) await Run(() => ChooseMatch(row));
    }

    private async Task ChooseMatch(AddonRow row)
    {
        if (_updates.Matches(row) is not { } match) return;
        var (answered, picked) = await AskMatch(match);
        if (!answered) return;
        if (picked == null) _updates.DismissMatches(row);
        else await _updates.LinkMatchAsync(row, picked);
    }

    // A CurseForge search found addons with the same name as an unlinked one. Linking lets this app replace the
    // folder with that project's files, so the user picks one or none, with everything known about each.
    // Closing it answers nothing, and it can be asked again.
    private async Task<(bool Answered, LinkCandidate? Picked)> AskMatch(LinkMatch match)
    {
        var dialog = Dialog("Link to CurseForge?");
        dialog.Width = 520;
        var version = match.Version ?? "(none given)";
        var link = new Button { Content = "Link it", Classes = { "action", "primary" } };
        // Not the cancel button: Escape should only close it, not turn them all down for good.
        var skip = new Button { Content = match.Candidates.Count == 1 ? "Not this one" : "None of these", Classes = { "action", "quiet" } };
        LinkCandidate? picked = null;
        var list = new StackPanel { Spacing = 12 };
        var choices = new List<RadioButton>();
        foreach (var candidate in match.Candidates)
        {
            var choice = new RadioButton { GroupName = "match", Content = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Text =
                $"{candidate.Name}\n{candidate.Page}\nBy: {candidate.Authors ?? "(couldn't tell)"}\nProject ID: {candidate.ProjectId}\n" +
                $"Latest file: {candidate.Latest ?? "(none)"}\n" +
                (candidate.HasVersion ? $"Version {version} is among its files." : $"Version {version} isn't among its files.") } };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (choice.IsChecked != true) return;
                picked = candidate;
                link.IsEnabled = true;
            };
            var open = new Button { Content = "Open page", Classes = { "action", "quiet" }, VerticalAlignment = VerticalAlignment.Top };
            open.Click += async (_, _) => await Open(candidate.Page);
            var line = new DockPanel { Children = { open, choice } };
            DockPanel.SetDock(open, Dock.Right);
            list.Children.Add(line);
            choices.Add(choice);
        }
        // The only one that has the installed version is almost certainly it.
        var likely = match.Candidates.Where(c => c.HasVersion).ToList();
        if (likely.Count == 1) choices[match.Candidates.IndexOf(likely[0])].IsChecked = true;
        link.IsEnabled = picked != null;
        link.Click += (_, _) => dialog.Close((true, picked));
        skip.Click += (_, _) => dialog.Close((true, (LinkCandidate?)null));
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Content = new StackPanel { Margin = new Thickness(26), Spacing = 14, Children =
        {
            new TextBlock { Text = "Link to CurseForge?", FontSize = 23, FontWeight = FontWeight.SemiBold },
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = (match.Candidates.Count == 1
                ? $"Searching CurseForge for {match.Title} found an addon by that name."
                : $"Searching CurseForge for {match.Title} found {match.Candidates.Count} addons by that name.") +
                " If you link one, this app keeps the folder updated from it, replacing what's there. One that doesn't have your version may be a different addon." },
            new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Text =
                $"Installed: {match.Title}\nFolder: {match.Folder}\nVersion: {version}\nBy: {match.Author ?? "(none given)"}" },
            new ScrollViewer { MaxHeight = 420, Content = list },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { skip, link } }
        }};
        // Closing it gives the default: not answered.
        return await ShowOwnedDialogAsync<(bool, LinkCandidate?)>(dialog);
    }

    private static Task Open(string target)
    {
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private async Task Link(AddonRow row)
    {
        var dialog = Dialog("Link to CurseForge");
        var box = new TextBox { CornerRadius = new CornerRadius(6), PlaceholderText = "https://www.curseforge.com/wow/addons/…, daylightui or 123456" };
        var accept = new Button { Content = "Link", Classes = { "action", "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "action", "quiet" } };
        accept.Click += (_, _) => dialog.Close(box.Text?.Trim());
        cancel.Click += (_, _) => dialog.Close(null);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) dialog.Close(box.Text?.Trim()); };
        dialog.Content = new StackPanel { Margin = new Thickness(26), Spacing = 14, Children =
        {
            new TextBlock { Text = "Link to CurseForge", FontSize = 23, FontWeight = FontWeight.SemiBold },
            new TextBlock { Text = $"{row.Name} doesn't say which CurseForge project it is. Paste its CurseForge page link, or just the name at the end of it " +
                "(daylightui in …/wow/addons/daylightui). Its Project ID works too. The next update replaces the folder with CurseForge's copy.", TextWrapping = TextWrapping.Wrap },
            box,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } }
        }};
        dialog.Opened += (_, _) => box.Focus();
        var input = await ShowOwnedDialogAsync<string?>(dialog);
        if (string.IsNullOrEmpty(input)) return;
        await _updates.LinkAsync(row, input);
    }

    private void RefreshStatus()
    {
        var flavor = _updates.Flavor;
        SubtitleText.Text = flavor == null ? "Nothing to show until World of Warcraft is set up in Settings."
            : $"From {WowInstall.AddOnsPath(_settings.WowFolder!, flavor.Folder)}. Untick an addon to leave it as it is.";
        FlavorText.Text = flavor == null ? "" : flavor.Label + (flavor.GameVersion is { } v ? " · " + v : "");

        var errors = _updates.Rows.Count(r => r.IsError);
        OverallStatus = _updates.SetupProblem != null ? "Needs setting up"
            : _updates.Busy ? (_updates.Progress ?? "Checking…")
            : errors > 0 ? $"Problem with {errors} {(errors == 1 ? "addon" : "addons")}"
            : _settings.Paused ? "Paused"
            : _updates.LastCheck is { } last ? (_updates.Updated > 0 ? $"Updated {_updates.Updated} · " : "Up to date · ") + $"checked {(last.Date == DateTime.Today ? last.ToString("t") : last.ToString("g"))}"
            : "Waiting to check";
        Mood = _updates.Busy ? TrayMood.Checking
            : _updates.SetupProblem != null || errors > 0 ? TrayMood.Error
            : _settings.Paused ? TrayMood.Paused
            : TrayMood.Idle;
        StatusText.Text = OverallStatus;
        CheckButton.IsEnabled = !_updates.Busy && _updates.SetupProblem == null;

        if (_updates.SetupProblem is { } problem) ShowNotice(problem, "Settings", OpenSettings, "setup");
        else if (_noticeKind == "setup") Notice.IsVisible = false;
        OverallChanged?.Invoke();
    }

    private async void Settings_Click(object? sender, RoutedEventArgs e) => await Run(OpenSettings);

    // From the tray menu. If a dialog is already open, that one comes to the front instead.
    internal Task OpenSettingsAsync()
    {
        if (OwnedWindows.FirstOrDefault() is { } open)
        {
            (Application.Current as App)?.ShowWindow();
            open.Activate();
            return Task.CompletedTask;
        }
        return Run(OpenSettings);
    }

    private async Task OpenSettings()
    {
        var dialog = new SettingsDialog(_settings, StartWithWindows.IsOn);
        var result = await ShowOwnedDialogAsync<SettingsDialog.Result?>(dialog);
        if (result == null) return;
        if (result.StartWithWindows != StartWithWindows.IsOn) StartWithWindows.Set(result.StartWithWindows);
        if (result.StartMinimized != _settings.StartMinimized) Save(_settings with { StartMinimized = result.StartMinimized });
        if (result.ShowToasts != _settings.ShowToasts) Save(_settings with { ShowToasts = result.ShowToasts });
        if (result.AutoUpdateApp != _settings.AutoUpdateApp || result.AppCheckHours != _settings.AppCheckHours)
            Save(_settings with { AutoUpdateApp = result.AutoUpdateApp, AppCheckHours = result.AppCheckHours });
        // Only how the list looks, so no need to start checking again.
        if (result.CollapseGroups != _settings.CollapseGroups)
        {
            Save(_settings with { CollapseGroups = result.CollapseGroups });
            _updates.SetCollapsed(result.CollapseGroups);
        }
        var changed = _settings with { WowFolder = result.WowFolder, Flavor = result.Flavor, SiteUrl = result.SiteUrl, CheckHours = result.CheckHours };
        if (changed == _settings) return;
        Save(changed);
        await _updates.StartAsync(_settings);
    }

    private void OpenLog_Click(object? sender, RoutedEventArgs e)
    {
        var log = Path.Combine(AppSettings.Folder, "activity.log");
        if (File.Exists(log)) Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
        else ShowNotice("Nothing has been logged yet.");
    }

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        var active = _themes.Resolve(_settings);
        var menu = new MenuFlyout { Placement = PlacementMode.Top };
        // Disabled so it can't be picked, but in the theme's text color rather than the dim disabled one.
        var heading = new TextBlock { Text = "APPEARANCE" };
        heading.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppTextBrush"));
        menu.Items.Add(new MenuItem { Header = heading, IsEnabled = false });
        foreach (var theme in _themes.Themes.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,24"), Width = 230 };
            row.Children.Add(new TextBlock { Text = theme.Name == active.Name ? "●" : "○", Foreground = new SolidColorBrush(Color.Parse(theme.Accent)) });
            var label = new TextBlock { Text = theme.Name };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var swatch = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.Parse(theme.Swatch ?? theme.Accent)) };
            swatch.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppLineBrush"));
            Grid.SetColumn(swatch, 2);
            row.Children.Add(swatch);
            var item = new MenuItem { Header = row };
            item.Click += (_, _) =>
            {
                Save(_settings with { ColorTheme = theme.Name, DarkTheme = theme.Dark });
                ApplyTheme();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = "Edit themes…" };
        edit.Click += async (_, _) => await Run(async () =>
        {
            var dialog = new ThemeEditorDialog(_themes, _themes.Resolve(_settings).Name);
            dialog.Opened += (_, _) => AppThemes.ApplyTitleBar(dialog, _themes.Resolve(_settings));
            if (await dialog.ShowDialog<bool>(this)) ApplyTheme();
        });
        menu.Items.Add(edit);
        var open = new MenuItem { Header = "Open themes file" };
        open.Click += async (_, _) => await Run(() =>
        {
            _themes.EnsureFile();
            Process.Start(new ProcessStartInfo(_themes.FilePath) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        menu.Items.Add(open);
        var reload = new MenuItem { Header = "Reload themes" };
        reload.Click += async (_, _) => await Run(() =>
        {
            _themes.Reload(_settings.ColorTheme);
            ApplyTheme();
            return Task.CompletedTask;
        });
        menu.Items.Add(reload);
        AppearanceButton.Flyout = menu;
        menu.ShowAt(AppearanceButton);
    }

    private void ApplyTheme()
    {
        var theme = _themes.Resolve(_settings);
        AppThemes.Apply(theme);
        AppThemes.ApplyTitleBar(this, theme);
    }

    private void RestorePlacement()
    {
        if (_settings.WindowWidth is { } width && _settings.WindowHeight is { } height)
        {
            Width = Math.Max(MinWidth, width);
            Height = Math.Max(MinHeight, height);
        }
        // Only if that spot is still on a screen; monitors come and go.
        if (_settings.WindowX is { } x && _settings.WindowY is { } y && Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint(x + 40, y + 20))))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
    }

    private void SavePlacement()
    {
        if (!IsVisible || WindowState != WindowState.Normal) return;
        Save(_settings with { WindowX = Position.X, WindowY = Position.Y, WindowWidth = Width, WindowHeight = Height });
    }

    private void ShowNotice(string text, string? action = null, Func<Task>? onAction = null, string? kind = null)
    {
        NoticeText.Text = text;
        NoticeAction.Content = action;
        NoticeAction.IsVisible = action != null;
        _noticeAction = onAction;
        _noticeKind = kind;
        Notice.IsVisible = true;
    }

    private void Dismiss_Click(object? sender, RoutedEventArgs e) => Notice.IsVisible = false;

    private async void NoticeAction_Click(object? sender, RoutedEventArgs e)
    {
        if (_noticeAction is not { } action) return;
        Notice.IsVisible = false;
        await Run(action);
    }

    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { ShowNotice(e.Message); }
    }

    // Dialogs need a visible owner; the window may be hidden in the tray.
    private async Task<T> ShowOwnedDialogAsync<T>(Window dialog)
    {
        if (!IsVisible) (Application.Current as App)?.ShowWindow();
        return await dialog.ShowDialog<T>(this);
    }

    private static Window Dialog(string title)
    {
        var dialog = new Window
        {
            Title = title, Width = 450, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        dialog.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.Close(); // Default result: null.
        }, RoutingStrategies.Tunnel);
        return dialog;
    }
}
