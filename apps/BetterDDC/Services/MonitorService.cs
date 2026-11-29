using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using BetterDDC.Models;
using BetterDDC.Native;

namespace BetterDDC.Services;

/// <summary>
/// ClickMonitorDDC-inspired DDC/CI + WMI monitor engine with:
/// - Retry-backed VCP probing (eliminates dropped 0x62 Audio Volume reads on I2C)
/// - Zero-polling SemaphoreSlim coalesced write queue for instant slider/hotkey response
/// - Background probing & live hardware value sync
/// </summary>
public sealed class MonitorService : IDisposable
{
    private readonly GammaService _gammaService;
    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<(string MonitorId, byte VcpCode), uint> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, IntPtr> _handleMap = new();
    private readonly SemaphoreSlim _writeSignal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerTask;
    private readonly object _refreshLock = new();
    private long _lastWriteTicks;

    public ObservableCollection<MonitorItem> Monitors { get; } = new();

    public MonitorService(GammaService gammaService, AppSettings settings)
    {
        _gammaService = gammaService;
        _settings = settings;
        _writerTask = Task.Run(() => ProcessWriteQueueAsync(_cts.Token));
    }

    public void RefreshMonitors()
    {
        var discovered = DiscoverAndProbeMonitors();
        ApplyDiscoveredMonitors(discovered);
    }

    public async Task RefreshMonitorsAsync()
    {
        var discovered = await Task.Run(DiscoverAndProbeMonitors);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(() => ApplyDiscoveredMonitors(discovered));
        }
        else
        {
            ApplyDiscoveredMonitors(discovered);
        }
    }

    /// <summary>
    /// Reads current hardware values from monitors in the background (e.g. when Flyout opens)
    /// so physical OSD button changes are reflected accurately without blocking UI.
    /// </summary>
    public async Task SyncLiveValuesAsync()
    {
        // Skip if a write happened in the last 400ms so we don't overwrite user's active drag
        if (Environment.TickCount64 - Interlocked.Read(ref _lastWriteTicks) < 400 || !_pendingWrites.IsEmpty)
            return;

        var snapshot = Monitors.ToList();
        await Task.Run(() =>
        {
            foreach (var m in snapshot)
            {
                if (m.IsInternal || m.PhysicalHandle == IntPtr.Zero) continue;

                if (m.SupportsDdcBrightness && TryGetVcpFeature(m.PhysicalHandle, NativeMethods.VCP_BRIGHTNESS, out uint curB, out uint maxB, retries: 1) && maxB > 0)
                {
                    int pct = (int)Math.Round(curB * 100.0 / maxB);
                    if (m.UnifiedBrightness >= 0 && m.UnifiedBrightness != pct)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => m.UnifiedBrightness = pct);
                    }
                }

                if (m.SupportsDdcVolume && TryGetVcpFeature(m.PhysicalHandle, NativeMethods.VCP_AUDIO_VOLUME, out uint curV, out uint maxV, retries: 1) && maxV > 0)
                {
                    uint effectiveMax = (_settings.FixVolumeScale100 && maxV == 255) ? 100u : maxV;
                    m.RawMaxVolume = maxV;
                    m.MaxVolume = effectiveMax;
                    int pct = Math.Clamp((int)Math.Round(curV * 100.0 / effectiveMax), 0, 100);
                    if (m.Volume != pct)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => m.Volume = pct);
                    }
                }

                if (m.SupportsDdcMute && TryGetVcpFeature(m.PhysicalHandle, NativeMethods.VCP_AUDIO_MUTE, out uint curM, out _, retries: 1))
                {
                    bool muted = curM == NativeMethods.VCP_MUTE_ON;
                    if (m.IsMuted != muted)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => m.IsMuted = muted);
                    }
                }
            }
        });
    }

    private List<MonitorItem> DiscoverAndProbeMonitors()
    {
        var discovered = new List<MonitorItem>();

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr hdcMonitor, ref NativeMethods.RECT lprcMonitor, IntPtr dwData) =>
            {
                var info = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
                if (!NativeMethods.GetMonitorInfo(hMonitor, ref info))
                    return true;

                string friendlyName = GetFriendlyMonitorName(info.szDevice);
                bool isPrimary = (info.dwFlags & 1) != 0;

                if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
                {
                    discovered.Add(new MonitorItem
                    {
                        Id = info.szDevice,
                        Name = friendlyName,
                        DeviceName = info.szDevice,
                        HMonitor = hMonitor,
                        Bounds = info.rcMonitor,
                        IsPrimary = isPrimary,
                        IsInternal = IsLikelyInternal(friendlyName)
                    });
                    return true;
                }

                var physicalMonitors = new NativeMethods.PHYSICAL_MONITOR[count];
                if (!NativeMethods.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
                    return true;

                for (int i = 0; i < count; i++)
                {
                    var pm = physicalMonitors[i];
                    string desc = !string.IsNullOrWhiteSpace(friendlyName)
                        ? friendlyName
                        : pm.szPhysicalMonitorDescription;

                    var item = new MonitorItem
                    {
                        Id = $"{info.szDevice}_{i}",
                        Name = string.IsNullOrWhiteSpace(desc) ? $"Ekran {discovered.Count + 1}" : desc,
                        DeviceName = info.szDevice,
                        HMonitor = hMonitor,
                        PhysicalHandle = pm.hPhysicalMonitor,
                        Bounds = info.rcMonitor,
                        IsPrimary = isPrimary,
                        IsInternal = false
                    };

                    ProbeMonitorCapabilities(item);
                    discovered.Add(item);
                }

                return true;
            }, IntPtr.Zero);

        ProbeWmiInternalBrightness(discovered);
        return discovered;
    }

    private void ApplyDiscoveredMonitors(List<MonitorItem> discovered)
    {
        lock (_refreshLock)
        {
            _handleMap.Clear();
            foreach (var old in Monitors)
                old.Dispose();

            Monitors.Clear();
            foreach (var m in discovered)
            {
                Monitors.Add(m);
                if (m.PhysicalHandle != IntPtr.Zero)
                    _handleMap[m.Id] = m.PhysicalHandle;
            }
        }

        UpdateActiveTargetMonitor();
    }

    public MonitorItem? GetActiveTargetMonitor()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        IntPtr hMon = fg != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(fg, 2)
            : IntPtr.Zero;

        if (hMon == IntPtr.Zero && NativeMethods.GetCursorPos(out var pt))
        {
            hMon = NativeMethods.MonitorFromPoint(pt, 2);
        }

        return Monitors.FirstOrDefault(m => m.HMonitor == hMon)
               ?? Monitors.FirstOrDefault(m => m.IsPrimary)
               ?? Monitors.FirstOrDefault();
    }

    public void UpdateActiveTargetMonitor()
    {
        var active = GetActiveTargetMonitor();
        foreach (var m in Monitors)
        {
            m.IsActiveTarget = active != null && m.Id == active.Id;
        }
    }

    public void SetBrightness(MonitorItem monitor, int unifiedValue, bool syncAll = false)
    {
        if (syncAll)
        {
            foreach (var m in Monitors)
                ApplySingleBrightness(m, unifiedValue);
        }
        else
        {
            ApplySingleBrightness(monitor, unifiedValue);
        }
    }

    private void ApplySingleBrightness(MonitorItem monitor, int unifiedValue)
    {
        monitor.UnifiedBrightness = Math.Clamp(unifiedValue, -50, 100);
        int hwPercent = Math.Max(0, monitor.UnifiedBrightness);

        if (monitor.IsInternal)
        {
            SetWmiBrightness((byte)hwPercent);
        }
        else if (monitor.SupportsDdcBrightness && monitor.PhysicalHandle != IntPtr.Zero)
        {
            uint raw = (uint)Math.Round(hwPercent / 100.0 * monitor.MaxBrightness);
            EnqueueDdcWrite(monitor.Id, NativeMethods.VCP_BRIGHTNESS, raw);
        }

        _gammaService.ApplyGamma(
            monitor.DeviceName,
            monitor.UnifiedBrightness,
            monitor.Warmth,
            monitor.IsInternal || monitor.SupportsDdcBrightness);
    }

    public void SetContrast(MonitorItem monitor, int contrastPercent)
    {
        monitor.Contrast = Math.Clamp(contrastPercent, 0, 100);
        if (monitor.SupportsDdcContrast && monitor.PhysicalHandle != IntPtr.Zero)
        {
            uint raw = (uint)Math.Round(monitor.Contrast / 100.0 * monitor.MaxContrast);
            EnqueueDdcWrite(monitor.Id, NativeMethods.VCP_CONTRAST, raw);
        }
    }

    public void SetVolume(MonitorItem monitor, int volumePercent)
    {
        monitor.Volume = Math.Clamp(volumePercent, 0, 100);
        if (monitor.SupportsDdcVolume && monitor.PhysicalHandle != IntPtr.Zero)
        {
            if (monitor.IsMuted && monitor.Volume > 0 && monitor.SupportsDdcMute)
            {
                monitor.IsMuted = false;
                EnqueueDdcWrite(monitor.Id, NativeMethods.VCP_AUDIO_MUTE, NativeMethods.VCP_MUTE_OFF);
            }

            uint raw = (uint)Math.Round(monitor.Volume / 100.0 * monitor.MaxVolume);
            EnqueueDdcWrite(monitor.Id, NativeMethods.VCP_AUDIO_VOLUME, raw);
        }
    }

    public void ToggleMute(MonitorItem monitor)
    {
        if (!monitor.SupportsDdcVolume && !monitor.SupportsDdcMute) return;

        monitor.IsMuted = !monitor.IsMuted;

        if (monitor.SupportsDdcMute && monitor.PhysicalHandle != IntPtr.Zero)
        {
            EnqueueDdcWrite(
                monitor.Id,
                NativeMethods.VCP_AUDIO_MUTE,
                monitor.IsMuted ? NativeMethods.VCP_MUTE_ON : NativeMethods.VCP_MUTE_OFF);
        }
        else if (monitor.SupportsDdcVolume && monitor.PhysicalHandle != IntPtr.Zero)
        {
            uint raw = monitor.IsMuted ? 0 : (uint)Math.Round(monitor.Volume / 100.0 * monitor.MaxVolume);
            EnqueueDdcWrite(monitor.Id, NativeMethods.VCP_AUDIO_VOLUME, raw);
        }
    }

    public void SetWarmth(MonitorItem monitor, int warmthPercent)
    {
        monitor.Warmth = Math.Clamp(warmthPercent, 0, 100);
        _gammaService.ApplyGamma(
            monitor.DeviceName,
            monitor.UnifiedBrightness,
            monitor.Warmth,
            monitor.IsInternal || monitor.SupportsDdcBrightness);
    }

    private void EnqueueDdcWrite(string monitorId, byte vcpCode, uint value)
    {
        Interlocked.Exchange(ref _lastWriteTicks, Environment.TickCount64);
        _pendingWrites[(monitorId, vcpCode)] = value;
        if (_writeSignal.CurrentCount == 0)
            _writeSignal.Release();
    }

    private async Task ProcessWriteQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _writeSignal.WaitAsync(ct);

                while (!_pendingWrites.IsEmpty && !ct.IsCancellationRequested)
                {
                    var keys = _pendingWrites.Keys.ToList();
                    foreach (var key in keys)
                    {
                        if (_pendingWrites.TryRemove(key, out uint val) &&
                            _handleMap.TryGetValue(key.MonitorId, out IntPtr handle) &&
                            handle != IntPtr.Zero)
                        {
                            NativeMethods.SetVCPFeature(handle, key.VcpCode, val);
                            await Task.Delay(18, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient I2C errors during display hot-plug
            }
        }
    }

    private void ProbeMonitorCapabilities(MonitorItem item)
    {
        if (item.PhysicalHandle == IntPtr.Zero) return;

        // Read MCCS capabilities string if available to know if audio (0x62) is declared
        string? caps = TryGetCapabilitiesString(item.PhysicalHandle);
        bool capsDeclaresVolume = caps != null && (caps.Contains(" 62") || caps.Contains("(62"));

        // Brightness (0x10)
        if (TryGetVcpFeature(item.PhysicalHandle, NativeMethods.VCP_BRIGHTNESS, out uint curB, out uint maxB) && maxB > 0)
        {
            item.SupportsDdcBrightness = true;
            item.MaxBrightness = maxB;
            item.UnifiedBrightness = (int)Math.Round(curB * 100.0 / maxB);
        }

        Thread.Sleep(10);

        // Contrast (0x12)
        if (TryGetVcpFeature(item.PhysicalHandle, NativeMethods.VCP_CONTRAST, out uint curC, out uint maxC) && maxC > 0)
        {
            item.SupportsDdcContrast = true;
            item.MaxContrast = maxC;
            item.Contrast = (int)Math.Round(curC * 100.0 / maxC);
        }

        Thread.Sleep(10);

        // Audio Volume (0x62) - retry more patiently if declared in MCCS capabilities
        int audioRetries = capsDeclaresVolume ? 4 : 3;
        if (TryGetVcpFeature(item.PhysicalHandle, NativeMethods.VCP_AUDIO_VOLUME, out uint curV, out uint maxV, audioRetries) && maxV > 0)
        {
            item.SupportsDdcVolume = true;
            item.RawMaxVolume = maxV;
            item.MaxVolume = (_settings.FixVolumeScale100 && maxV == 255) ? 100u : maxV;
            item.Volume = Math.Clamp((int)Math.Round(curV * 100.0 / item.MaxVolume), 0, 100);
        }

        Thread.Sleep(10);

        // Audio Mute (0x8D)
        if (TryGetVcpFeature(item.PhysicalHandle, NativeMethods.VCP_AUDIO_MUTE, out uint curM, out _))
        {
            item.SupportsDdcMute = true;
            item.IsMuted = curM == NativeMethods.VCP_MUTE_ON;
        }
    }

    private static bool TryGetVcpFeature(IntPtr handle, byte vcpCode, out uint currentValue, out uint maxValue, int retries = 3)
    {
        for (int attempt = 0; attempt < retries; attempt++)
        {
            if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(handle, vcpCode, out _, out currentValue, out maxValue))
                return true;

            if (attempt + 1 < retries)
                Thread.Sleep(15);
        }

        currentValue = 0;
        maxValue = 0;
        return false;
    }

    private static string? TryGetCapabilitiesString(IntPtr handle)
    {
        try
        {
            if (!NativeMethods.GetCapabilitiesStringLength(handle, out uint len) || len == 0 || len > 4096)
                return null;

            var buf = new byte[len];
            if (NativeMethods.CapabilitiesRequestAndCapabilitiesReply(handle, buf, len))
                return Encoding.ASCII.GetString(buf).TrimEnd('\0');
        }
        catch { }
        return null;
    }

    private static void ProbeWmiInternalBrightness(List<MonitorItem> monitors)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
            {
                int current = Convert.ToInt32(obj["CurrentBrightness"]);
                var target = monitors.FirstOrDefault(m => !m.SupportsDdcBrightness);
                if (target != null)
                {
                    target.IsInternal = true;
                    target.UnifiedBrightness = current;
                }
                break;
            }
        }
        catch { }
    }

    private static void SetWmiBrightness(byte level)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject obj in searcher.Get())
            {
                obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, level });
                break;
            }
        }
        catch { }
    }

    private static string GetFriendlyMonitorName(string deviceName)
    {
        var dd = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
        if (NativeMethods.EnumDisplayDevices(deviceName, 0, ref dd, 0))
        {
            if (!string.IsNullOrWhiteSpace(dd.DeviceString) && dd.DeviceString != "Generic PnP Monitor")
                return dd.DeviceString;
        }
        return deviceName.Replace(@"\\.\", "");
    }

    private static bool IsLikelyInternal(string name) =>
        name.Contains("Internal", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Integrated", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _cts.Cancel();
        try { _writeSignal.Release(); } catch { }
        try { _writerTask.Wait(300); } catch { }
        _cts.Dispose();
        _writeSignal.Dispose();
        foreach (var m in Monitors)
            m.Dispose();
    }
}
