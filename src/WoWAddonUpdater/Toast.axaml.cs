using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace WoWAddonUpdater;

// A small card above the tray that says what's being updated, then fades. Click it to open the window.
public partial class Toast : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(6) };
    // Bumped on every show, so a fade that's already going doesn't hide a newer message.
    private int _shown;

    public Toast()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Fade();
        // Stays while the mouse is on it, so it can be read.
        PointerEntered += (_, _) => _timer.Stop();
        PointerExited += (_, _) => _timer.Start();
        PointerPressed += (_, _) =>
        {
            Fade();
            Clicked?.Invoke();
        };
    }

    public event Action? Clicked;

    public void Say(string head, string line)
    {
        HeadText.Text = head;
        LineText.Text = line;
        _shown++;
        if (!IsVisible)
        {
            PlaceAboveTray();
            Show();
        }
        Card.Opacity = 1;
        _timer.Stop();
        _timer.Start();
    }

    private async void Fade()
    {
        _timer.Stop();
        var shown = _shown;
        Card.Opacity = 0;
        await Task.Delay(300);
        if (shown == _shown) Hide();
    }

    // Bottom right of the main screen's working area, which is where the tray usually is.
    private void PlaceAboveTray()
    {
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var margin = (int)(12 * scale);
        Position = new PixelPoint(area.Right - (int)(Width * scale) - margin, area.Bottom - (int)(Height * scale) - margin);
    }
}
