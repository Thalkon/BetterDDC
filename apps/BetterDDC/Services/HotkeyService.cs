using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using BetterDDC.Models;
using BetterDDC.Native;

namespace BetterDDC.Services;

public enum OsdKind
{
    Brightness,
    Volume,
    Mute
}

public sealed record OsdNotification(MonitorItem Monitor, OsdKind Kind, int Value, bool IsMuted = false);

/// <summary>
/// Intercepts:
/// 1. Global media volume keys (WH_KEYBOARD_LL) -> DDC/CI Volume/Mute
/// 2. HID Consumer Control Brightness Up/Down (WM_INPUT / Raw Input, e.g. Logitech MX Keys F1/F2) -> DDC/CI + Gamma Brightness
/// 3. Global Ctrl+Alt+Arrow hotkeys
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int HOTKEY_BRIGHTNESS_UP = 9001;
    private const int HOTKEY_BRIGHTNESS_DOWN = 9002;
    private const int HOTKEY_VOLUME_UP = 9003;
    private const int HOTKEY_VOLUME_DOWN = 9004;
    private const int HOTKEY_VOLUME_MUTE = 9005;

    private readonly MonitorService _monitorService;
    private readonly AppSettings _settings;
    private readonly NativeMethods.LowLevelKeyboardProc _hookProc;
    private readonly Dictionary<IntPtr, IntPtr> _preparsedCache = new();
    private IntPtr _hookId = IntPtr.Zero;
    private HwndSource? _hwndSource;
    private long _lastHidBrightnessTicks;

    public event Action<OsdNotification>? OsdTriggered;

    public HotkeyService(MonitorService monitorService, AppSettings settings)
    {
        _monitorService = monitorService;
        _settings = settings;
        _hookProc = HookCallback;
    }

    public void Start()
    {
        // 1. Low-Level Keyboard Hook for Media Volume Keys
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        _hookId = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL,
            _hookProc,
            NativeMethods.GetModuleHandle(curModule.ModuleName),
            0);

        // 2. Hidden message-only window for RegisterHotKey + WM_INPUT (Raw Input)
        var parameters = new HwndSourceParameters("BetterDDC_HotkeySink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        IntPtr hwnd = _hwndSource.Handle;

        // Register Raw Input for HID Consumer Control (Logitech MX Keys F1/F2 brightness keys)
        var rid = new[]
        {
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = NativeMethods.HID_USAGE_PAGE_CONSUMER,
                usUsage = NativeMethods.HID_USAGE_CONSUMER_CONTROL,
                dwFlags = NativeMethods.RIDEV_INPUTSINK,
                hwndTarget = hwnd
            }
        };
        NativeMethods.RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());

        // Register Ctrl+Alt+Arrow fallback hotkeys
        uint mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
        NativeMethods.RegisterHotKey(hwnd, HOTKEY_BRIGHTNESS_UP, mods, NativeMethods.VK_UP);
        NativeMethods.RegisterHotKey(hwnd, HOTKEY_BRIGHTNESS_DOWN, mods, NativeMethods.VK_DOWN);
        NativeMethods.RegisterHotKey(hwnd, HOTKEY_VOLUME_UP, mods, NativeMethods.VK_RIGHT);
        NativeMethods.RegisterHotKey(hwnd, HOTKEY_VOLUME_DOWN, mods, NativeMethods.VK_LEFT);
        NativeMethods.RegisterHotKey(hwnd, HOTKEY_VOLUME_MUTE, mods, (uint)'M');
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN))
        {
            if (_settings.InterceptMediaVolumeKeys)
            {
                var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)kb.vkCode;

                if (vk is NativeMethods.VK_VOLUME_UP or NativeMethods.VK_VOLUME_DOWN or NativeMethods.VK_VOLUME_MUTE)
                {
                    var target = _monitorService.GetActiveTargetMonitor();
                    if (target != null && target.SupportsDdcVolume)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            HandleVolumeKey(target, vk);
                        });
                        return (IntPtr)1;
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void HandleVolumeKey(MonitorItem target, int vk)
    {
        if (vk == NativeMethods.VK_VOLUME_UP)
        {
            _monitorService.SetVolume(target, target.Volume + _settings.StepSize);
            OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Volume, target.Volume, target.IsMuted));
        }
        else if (vk == NativeMethods.VK_VOLUME_DOWN)
        {
            _monitorService.SetVolume(target, target.Volume - _settings.StepSize);
            OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Volume, target.Volume, target.IsMuted));
        }
        else if (vk == NativeMethods.VK_VOLUME_MUTE)
        {
            _monitorService.ToggleMute(target);
            OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Mute, target.Volume, target.IsMuted));
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_INPUT && _settings.InterceptBrightnessKeys)
        {
            HandleRawInput(lParam);
        }
        else if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            var target = _monitorService.GetActiveTargetMonitor();
            if (target != null)
            {
                switch (id)
                {
                    case HOTKEY_BRIGHTNESS_UP:
                        _monitorService.SetBrightness(target, target.UnifiedBrightness + _settings.StepSize, _settings.SyncBrightnessAcrossMonitors);
                        OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Brightness, target.UnifiedBrightness));
                        handled = true;
                        break;
                    case HOTKEY_BRIGHTNESS_DOWN:
                        _monitorService.SetBrightness(target, target.UnifiedBrightness - _settings.StepSize, _settings.SyncBrightnessAcrossMonitors);
                        OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Brightness, target.UnifiedBrightness));
                        handled = true;
                        break;
                    case HOTKEY_VOLUME_UP when target.SupportsDdcVolume:
                        _monitorService.SetVolume(target, target.Volume + _settings.StepSize);
                        OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Volume, target.Volume, target.IsMuted));
                        handled = true;
                        break;
                    case HOTKEY_VOLUME_DOWN when target.SupportsDdcVolume:
                        _monitorService.SetVolume(target, target.Volume - _settings.StepSize);
                        OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Volume, target.Volume, target.IsMuted));
                        handled = true;
                        break;
                    case HOTKEY_VOLUME_MUTE when target.SupportsDdcVolume || target.SupportsDdcMute:
                        _monitorService.ToggleMute(target);
                        OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Mute, target.Volume, target.IsMuted));
                        handled = true;
                        break;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void HandleRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size == 0)
            return;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, buffer, ref size, headerSize) != size)
                return;

            var rawHid = Marshal.PtrToStructure<NativeMethods.RAWINPUTHID>(buffer);
            if (rawHid.header.dwType != NativeMethods.RIM_TYPEHID || rawHid.hid.dwCount == 0 || rawHid.hid.dwSizeHid == 0)
                return;

            IntPtr preparsed = GetOrLoadPreparsedData(rawHid.header.hDevice);
            if (preparsed == IntPtr.Zero) return;

            int hidHeaderOffset = Marshal.SizeOf<NativeMethods.RAWINPUTHID>();
            var report = new byte[rawHid.hid.dwSizeHid];
            var usages = new ushort[16];

            for (int i = 0; i < rawHid.hid.dwCount; i++)
            {
                Marshal.Copy(buffer + hidHeaderOffset + i * (int)rawHid.hid.dwSizeHid, report, 0, (int)rawHid.hid.dwSizeHid);

                uint usageCount = (uint)usages.Length;
                int status = NativeMethods.HidP_GetUsages(
                    NativeMethods.HIDP_INPUT,
                    NativeMethods.HID_USAGE_PAGE_CONSUMER,
                    0,
                    usages,
                    ref usageCount,
                    preparsed,
                    report,
                    rawHid.hid.dwSizeHid);

                if (status != NativeMethods.HIDP_STATUS_SUCCESS || usageCount == 0)
                    continue;

                for (int u = 0; u < usageCount; u++)
                {
                    ushort usage = usages[u];
                    if (usage is NativeMethods.HID_USAGE_BRIGHTNESS_UP or NativeMethods.HID_USAGE_BRIGHTNESS_DOWN)
                    {
                        long now = Environment.TickCount64;
                        if (now - _lastHidBrightnessTicks < 35) return;
                        _lastHidBrightnessTicks = now;

                        int delta = usage == NativeMethods.HID_USAGE_BRIGHTNESS_UP
                            ? _settings.StepSize
                            : -_settings.StepSize;

                        var target = _monitorService.GetActiveTargetMonitor();
                        // Skip internal WMI panel so Windows doesn't double-adjust it
                        if (target != null && !target.IsInternal)
                        {
                            _monitorService.SetBrightness(target, target.UnifiedBrightness + delta, _settings.SyncBrightnessAcrossMonitors);
                            OsdTriggered?.Invoke(new OsdNotification(target, OsdKind.Brightness, target.UnifiedBrightness));
                        }
                        return;
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private IntPtr GetOrLoadPreparsedData(IntPtr hDevice)
    {
        if (_preparsedCache.TryGetValue(hDevice, out IntPtr cached))
            return cached;

        uint size = 0;
        NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
        if (size == 0)
        {
            _preparsedCache[hDevice] = IntPtr.Zero;
            return IntPtr.Zero;
        }

        IntPtr data = Marshal.AllocHGlobal((int)size);
        if (NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, data, ref size) != size)
        {
            Marshal.FreeHGlobal(data);
            _preparsedCache[hDevice] = IntPtr.Zero;
            return IntPtr.Zero;
        }

        _preparsedCache[hDevice] = data;
        return data;
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }

        if (_hwndSource != null)
        {
            IntPtr hwnd = _hwndSource.Handle;
            NativeMethods.UnregisterHotKey(hwnd, HOTKEY_BRIGHTNESS_UP);
            NativeMethods.UnregisterHotKey(hwnd, HOTKEY_BRIGHTNESS_DOWN);
            NativeMethods.UnregisterHotKey(hwnd, HOTKEY_VOLUME_UP);
            NativeMethods.UnregisterHotKey(hwnd, HOTKEY_VOLUME_DOWN);
            NativeMethods.UnregisterHotKey(hwnd, HOTKEY_VOLUME_MUTE);
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }

        foreach (var ptr in _preparsedCache.Values)
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeHGlobal(ptr);
        }
        _preparsedCache.Clear();
    }
}
