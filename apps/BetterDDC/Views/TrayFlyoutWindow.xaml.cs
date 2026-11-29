using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using BetterDDC.Models;
using BetterDDC.Native;
using BetterDDC.Services;

namespace BetterDDC.Views;

public partial class TrayFlyoutWindow : Window
{
    private readonly MonitorService _monitorService;
    private readonly AppSettings _settings;
    private bool _isInitializing;

    public TrayFlyoutWindow(MonitorService monitorService, AppSettings settings)
    {
        InitializeComponent();
        _monitorService = monitorService;
        _settings = settings;

        MonitorsItemsControl.ItemsSource = _monitorService.Monitors;
        SyncSettingsToUi();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int darkMode = 1;
        int cornerPref = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
    }

    public void ShowNearTray()
    {
        _monitorService.UpdateActiveTargetMonitor();
        _ = _monitorService.SyncLiveValuesAsync();
        SyncSettingsToUi();
        UpdateLayout();

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 12;
        Top = workArea.Bottom - ActualHeight - 12;

        Show();
        Activate();
    }

    private void SyncSettingsToUi()
    {
        _isInitializing = true;
        InterceptMediaCheck.IsChecked = _settings.InterceptMediaVolumeKeys;
        InterceptBrightnessCheck.IsChecked = _settings.InterceptBrightnessKeys;
        FixVolumeScaleCheck.IsChecked = _settings.FixVolumeScale100;
        SyncMonitorsCheck.IsChecked = _settings.SyncBrightnessAcrossMonitors;
        ShowOsdCheck.IsChecked = _settings.ShowOsd;
        _isInitializing = false;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        Hide();
    }

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsVisible || !IsLoaded) return;
        if (sender is Slider { Tag: MonitorItem monitor })
        {
            int targetVal = (int)Math.Round(e.NewValue);
            if (monitor.UnifiedBrightness != targetVal)
            {
                _monitorService.SetBrightness(monitor, targetVal, _settings.SyncBrightnessAcrossMonitors);
            }
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsVisible || !IsLoaded) return;
        if (sender is Slider { Tag: MonitorItem monitor })
        {
            int targetVal = (int)Math.Round(e.NewValue);
            if (monitor.Volume != targetVal)
            {
                _monitorService.SetVolume(monitor, targetVal);
            }
        }
    }

    private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsVisible || !IsLoaded) return;
        if (sender is Slider { Tag: MonitorItem monitor })
        {
            int targetVal = (int)Math.Round(e.NewValue);
            if (monitor.Contrast != targetVal)
            {
                _monitorService.SetContrast(monitor, targetVal);
            }
        }
    }

    private void WarmthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsVisible || !IsLoaded) return;
        if (sender is Slider { Tag: MonitorItem monitor })
        {
            int targetVal = (int)Math.Round(e.NewValue);
            if (monitor.Warmth != targetVal)
            {
                _monitorService.SetWarmth(monitor, targetVal);
            }
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: MonitorItem monitor })
        {
            _monitorService.ToggleMute(monitor);
        }
    }

    private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool scaleChanged = _settings.FixVolumeScale100 != (FixVolumeScaleCheck.IsChecked == true);
        _settings.InterceptMediaVolumeKeys = InterceptMediaCheck.IsChecked == true;
        _settings.InterceptBrightnessKeys = InterceptBrightnessCheck.IsChecked == true;
        _settings.FixVolumeScale100 = FixVolumeScaleCheck.IsChecked == true;
        _settings.SyncBrightnessAcrossMonitors = SyncMonitorsCheck.IsChecked == true;
        _settings.ShowOsd = ShowOsdCheck.IsChecked == true;
        SettingsService.Save(_settings);

        if (scaleChanged)
            _ = _monitorService.SyncLiveValuesAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await _monitorService.RefreshMonitorsAsync();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Application.Current.Shutdown();
    }
}
