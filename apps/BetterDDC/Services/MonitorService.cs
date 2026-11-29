using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Management;
using System.Runtime.InteropServices;
using BetterDDC.Models;
using BetterDDC.Native;

namespace BetterDDC.Services;

/// <summary>
/// ClickMonitorDDC-inspired DDC/CI + WMI monitor engine with coalesced async writes
/// so UI sliders and rapid hotkey presses never stall the monitor I2C bus.
/// </summary>
public sealed class MonitorService : IDisposable
{
    private readonly GammaService _gammaService;
    private readonly ConcurrentDictionary<(string MonitorId, byte VcpCode), uint> _pendingWrites = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerTask;
    private readonly object _refreshLock = new();

    public ObservableCollection<MonitorItem> Monitors { get; } = new();

    public MonitorService(GammaService gammaService)
    {
        _gammaService = gammaService;
        _writerTask = Task.Run(() => ProcessWriteQueueAsync(_cts.Token));
    }

    public void RefreshMonitors()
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

        // Try WMI fallback for internal laptop panels where DDC/CI is not used
        ProbeWmiInternalBrightness(discovered);

        lock (_refreshLock)
        {
            foreach (var old in Monitors)
                old.Dispose();

            Monitors.Clear();
            foreach (var m in discovered)
                Monitors.Add(m);
        }

        UpdateActiveTargetMonitor();
    }

    public MonitorItem? GetActiveTargetMonitor()
    {
        // Prefer monitor under foreground window; fallback to cursor monitor; fallback to primary.
        IntPtr fg = NativeMethods.GetForegroundWindow();
        IntPtr hMon = fg != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(fg, 2 /* MONITOR_DEFAULTTONEAREST */)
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
            // Fallback for monitors without VCP 0x8D: set volume to 0 or restore previous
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
        _pendingWrites[(monitorId, vcpCode)] = value;
    }

    private async Task ProcessWriteQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_pendingWrites.IsEmpty)
                {
                    var keys = _pendingWrites.Keys.ToList();
                    foreach (var key in keys)
                    {
                        if (_pendingWrites.TryRemove(key, out uint val))
                        {
                            var monitor = Monitors.FirstOrDefault(m => m.Id == key.MonitorId);
                            if (monitor != null && monitor.PhysicalHandle != IntPtr.Zero)
                            {
                                NativeMethods.SetVCPFeature(monitor.PhysicalHandle, key.VcpCode, val);
                                // Respect monitor I2C bus timing (~25ms)
                                await Task.Delay(25, ct);
                            }
                        }
                    }
                }
                else
                {
                    await Task.Delay(20, ct);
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

    private static void ProbeMonitorCapabilities(MonitorItem item)
    {
        if (item.PhysicalHandle == IntPtr.Zero) return;

        // Brightness (0x10)
        if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(item.PhysicalHandle, NativeMethods.VCP_BRIGHTNESS, out _, out uint curB, out uint maxB) && maxB > 0)
        {
            item.SupportsDdcBrightness = true;
            item.MaxBrightness = maxB;
            item.UnifiedBrightness = (int)Math.Round(curB * 100.0 / maxB);
        }

        // Contrast (0x12)
        if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(item.PhysicalHandle, NativeMethods.VCP_CONTRAST, out _, out uint curC, out uint maxC) && maxC > 0)
        {
            item.SupportsDdcContrast = true;
            item.MaxContrast = maxC;
            item.Contrast = (int)Math.Round(curC * 100.0 / maxC);
        }

        // Audio Volume (0x62)
        if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(item.PhysicalHandle, NativeMethods.VCP_AUDIO_VOLUME, out _, out uint curV, out uint maxV) && maxV > 0)
        {
            item.SupportsDdcVolume = true;
            item.MaxVolume = maxV;
            item.Volume = (int)Math.Round(curV * 100.0 / maxV);
        }

        // Audio Mute (0x8D)
        if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(item.PhysicalHandle, NativeMethods.VCP_AUDIO_MUTE, out _, out uint curM, out _))
        {
            item.SupportsDdcMute = true;
            item.IsMuted = curM == NativeMethods.VCP_MUTE_ON;
        }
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
        catch
        {
            // Desktop PCs without internal panel do not expose WmiMonitorBrightness
        }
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
        catch
        {
            // Ignore if unavailable
        }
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
        try { _writerTask.Wait(300); } catch { }
        _cts.Dispose();
        foreach (var m in Monitors)
            m.Dispose();
    }
}
