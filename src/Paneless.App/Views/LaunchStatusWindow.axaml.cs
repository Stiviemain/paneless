using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Paneless.App.Views;

/// <summary>Compact non-activating floating HUD shown in the bottom-right corner when opening a remote app from a
/// desktop/Start Menu shortcut, so cold starts give immediate visual feedback without stealing focus or blocking input.</summary>
public partial class LaunchStatusWindow : Window
{
    readonly int _stackIndex;
    bool _closed;

    public event Action? DismissedByUser;

    public LaunchStatusWindow() => InitializeComponent();   // for the XAML previewer

    public LaunchStatusWindow(string appName, Bitmap? icon, string initialStage, int stackIndex = 0) : this()
    {
        _stackIndex = stackIndex;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        AppNameText.Text = appName;
        AppIcon.Source = icon;
        StageText.Text = initialStage;
        PositionBottomRight();
        Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is { } h and not 0)
                Platform.Win32.MakeToolWindow(h);
            PositionBottomRight();
        };
    }

    void PositionBottomRight()
    {
        var screen = Screens.Primary;
        if (screen == null) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var wPx = (int)Math.Round((Bounds.Width > 0 ? Bounds.Width : Width) * scale);
        var hPx = (int)Math.Round((Bounds.Height > 0 ? Bounds.Height : 82) * scale);
        var marginPx = (int)Math.Round(16 * scale);
        var stackStepPx = (int)Math.Round(78 * scale);
        var x = Math.Max(area.X, area.Right - wPx - marginPx);
        var y = Math.Max(area.Y, area.Bottom - hPx - marginPx - _stackIndex * stackStepPx);
        Position = new PixelPoint(x, y);
    }

    public void SetStage(string text)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed) StageText.Text = text;
        });
    }

    public void CloseSafe()
    {
        if (_closed) return;
        _closed = true;
        Dispatcher.UIThread.Post(() =>
        {
            try { Close(); } catch { }
        });
    }

    void OnDismissClick(object? sender, RoutedEventArgs e)
    {
        DismissedByUser?.Invoke();
        CloseSafe();
    }
}
