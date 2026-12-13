using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace WoWAddonUpdater;

public partial class App : Application
{
    private UpdateService? _updates;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _pauseItem;
    private NativeMenuItem? _checkItem;
    private TrayIcons? _icons;
    private readonly DispatcherTimer _spin = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private int _frame;
    private TrayMood _mood;
    private DateTime _doneUntilUtc;
    private Toast? _toast;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            _updates = new UpdateService();
            _window = new MainWindow(_updates);
            _window.OverallChanged += UpdateTray;
            _updates.Toast += ShowToast;
            BuildTray();
            // Started at sign-in it stays in the tray; started by hand too, if the setting says so.
            // Either way it shows when it needs setting up.
            if (_window.NeedsSetup || Program.StartShown || !Program.StartInTray && !_window.StartMinimized) _window.Show();
            _ = _window.StartAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void BuildTray()
    {
        var open = new NativeMenuItem("Open");
        open.Click += (_, _) => ShowWindow();
        var settings = new NativeMenuItem("Settings…");
        settings.Click += async (_, _) => { if (_window != null) await _window.OpenSettingsAsync(); };
        _checkItem = new NativeMenuItem("Check now");
        _checkItem.Click += (_, _) => _window?.CheckNow();
        _pauseItem = new NativeMenuItem("Pause updates");
        _pauseItem.Click += async (_, _) => { if (_window != null) await _window.TogglePauseAsync(); };
        var update = new NativeMenuItem("Check for updates");
        update.Click += async (_, _) =>
        {
            // The answer shows in the window.
            ShowWindow();
            if (_window != null) await _window.CheckForAppUpdateNow();
        };
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => Quit();

        _icons = new TrayIcons();
        _tray = new TrayIcon
        {
            Icon = _icons.Get(TrayMood.Idle),
            ToolTipText = "WoW Addon Updater",
            Menu = new NativeMenu { Items = { open, settings, new NativeMenuItemSeparator(), _checkItem, _pauseItem, new NativeMenuItemSeparator(), update, quit } }
        };
        _tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, [_tray]);
        _spin.Tick += (_, _) => { _frame++; ShowIcon(); };
    }

    // Spins while checking; a green tick for a few seconds when it's done.
    private void ShowIcon()
    {
        if (_tray == null || _icons == null) return;
        var mood = _mood == TrayMood.Idle && DateTime.UtcNow < _doneUntilUtc ? TrayMood.Done : _mood;
        _tray.Icon = _icons.Get(mood, _frame);
        _spin.IsEnabled = mood is TrayMood.Checking or TrayMood.Done;
    }

    private void UpdateTray()
    {
        if (_tray == null || _window == null) return;
        // Windows cuts tray tooltips off at 127 characters.
        var text = "WoW Addon Updater\n" + _window.OverallStatus;
        _tray.ToolTipText = text.Length > 127 ? text[..126] + "…" : text;
        _pauseItem!.Header = _window.Paused ? "Resume updates" : "Pause updates";
        _checkItem!.IsEnabled = _window.Mood != TrayMood.Checking;
        if (_window.Mood == _mood) return;
        if (_mood == TrayMood.Checking && _window.Mood == TrayMood.Idle) _doneUntilUtc = DateTime.UtcNow.AddSeconds(4);
        _mood = _window.Mood;
        ShowIcon();
    }

    internal void ShowToast(string head, string line)
    {
        if (_window == null || !_window.ShowToasts) return;
        if (_toast == null)
        {
            _toast = new Toast();
            _toast.Clicked += ShowWindow;
        }
        _toast.Say(head, line);
    }

    public void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Quit()
    {
        _spin.Stop();
        if (_tray != null) _tray.IsVisible = false;
        _toast?.Close();
        _window?.Quit();
        _updates?.Dispose();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
