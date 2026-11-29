using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BetterDDC.Services;

namespace BetterDDC.Views;

public partial class OsdWindow : Window
{
    private readonly DispatcherTimer _hideTimer;
    private string? _lastMonitorId;

    public OsdWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(180));
            fadeOut.Completed += (_, _) =>
            {
                if (!_hideTimer.IsEnabled)
                    Hide();
            };
            BeginAnimation(OpacityProperty, fadeOut);
        };
    }

    public void ShowNotification(OsdNotification notification)
    {
        _hideTimer.Stop();

        TitleText.Text = notification.Monitor.Name;

        double fillRatio;
        switch (notification.Kind)
        {
            case OsdKind.Brightness:
                IconText.Text = "\uE706";
                IconText.Foreground = notification.Value < 0
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(167, 139, 250))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 191, 36));
                ProgressFill.Background = IconText.Foreground;
                ValueText.Text = notification.Value < 0 ? $"Dim {notification.Value}%" : $"{notification.Value}%";
                fillRatio = notification.Value < 0
                    ? Math.Clamp((notification.Value + 50) / 50.0, 0.05, 1.0)
                    : Math.Clamp(notification.Value / 100.0, 0.0, 1.0);
                break;

            case OsdKind.Mute:
                IconText.Text = notification.IsMuted ? "\uE74F" : "\uE767";
                var muteColor = notification.IsMuted
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255));
                IconText.Foreground = muteColor;
                ProgressFill.Background = muteColor;
                ValueText.Text = notification.IsMuted ? "Sessiz" : $"{notification.Value}%";
                fillRatio = notification.IsMuted ? 0 : Math.Clamp(notification.Value / 100.0, 0.0, 1.0);
                break;

            default:
                IconText.Text = "\uE767";
                var volColor = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255));
                IconText.Foreground = volColor;
                ProgressFill.Background = volColor;
                ValueText.Text = $"{notification.Value}%";
                fillRatio = Math.Clamp(notification.Value / 100.0, 0.0, 1.0);
                break;
        }

        ProgressFill.Width = 240.0 * fillRatio;

        if (!IsVisible || _lastMonitorId != notification.Monitor.Id)
        {
            _lastMonitorId = notification.Monitor.Id;
            PositionOnMonitor(notification);
        }

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(110)));
        }
        else if (Opacity < 1.0)
        {
            BeginAnimation(OpacityProperty, new DoubleAnimation(Opacity, 1.0, TimeSpan.FromMilliseconds(80)));
        }

        _hideTimer.Start();
    }

    private void PositionOnMonitor(OsdNotification notification)
    {
        var bounds = notification.Monitor.Bounds;
        var source = PresentationSource.FromVisual(this);
        double dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiScaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        double monLeft = bounds.Left / dpiScaleX;
        double monWidth = (bounds.Right - bounds.Left) / dpiScaleX;
        double monBottom = bounds.Bottom / dpiScaleY;

        UpdateLayout();
        Left = monLeft + (monWidth - ActualWidth) / 2.0;
        Top = monBottom - ActualHeight - 72;
    }
}
