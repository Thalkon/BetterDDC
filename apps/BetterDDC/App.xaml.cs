using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Forms;
using BetterDDC.Services;
using BetterDDC.Views;
using Microsoft.Win32;

namespace BetterDDC;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private NotifyIcon? _trayIcon;
    private GammaService? _gammaService;
    private MonitorService? _monitorService;
    private HotkeyService? _hotkeyService;
    private TrayFlyoutWindow? _flyout;
    private OsdWindow? _osdWindow;
    private AppSettings _settings = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, "BetterDDC_SingleInstance_Mutex", out bool isNew);
        if (!isNew)
        {
            Shutdown();
            return;
        }

        _settings = SettingsService.Load();
        _gammaService = new GammaService();
        _monitorService = new MonitorService(_gammaService, _settings);
        _monitorService.RefreshMonitors();

        _osdWindow = new OsdWindow();
        _flyout = new TrayFlyoutWindow(_monitorService, _settings);

        _hotkeyService = new HotkeyService(_monitorService, _settings);
        _hotkeyService.OsdTriggered += OnOsdTriggered;
        _hotkeyService.Start();

        SetupTrayIcon();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnOsdTriggered(OsdNotification notification)
    {
        if (!_settings.ShowOsd || _osdWindow == null) return;
        Dispatcher.BeginInvoke(() => _osdWindow.ShowNotification(notification));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_monitorService != null)
            _ = Dispatcher.InvokeAsync(async () => await _monitorService.RefreshMonitorsAsync());
    }

    private void SetupTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Aç (BetterDDC)", null, (_, _) => ToggleFlyout());
        menu.Items.Add("Monitörleri Yenile", null, (_, _) =>
        {
            if (_monitorService != null)
                _ = _monitorService.RefreshMonitorsAsync();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => Shutdown());

        _trayIcon = new NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "BetterDDC — Monitör Parlaklık & Ses",
            Visible = true,
            ContextMenuStrip = menu
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
                ToggleFlyout();
        };
    }

    private void ToggleFlyout()
    {
        if (_flyout == null) return;
        if (_flyout.IsVisible)
            _flyout.Hide();
        else
            _flyout.ShowNearTray();
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Outer sun/monitor ring
        using var pen = new Pen(Color.FromArgb(96, 205, 255), 2.5f);
        g.DrawEllipse(pen, 6, 6, 20, 20);

        // Inner half-filled brightness/contrast circle
        using var brush = new SolidBrush(Color.FromArgb(251, 191, 36));
        g.FillPie(brush, 10, 10, 12, 12, 90, 180);

        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        _hotkeyService?.Dispose();
        _monitorService?.Dispose();
        _gammaService?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();

        base.OnExit(e);
    }
}
