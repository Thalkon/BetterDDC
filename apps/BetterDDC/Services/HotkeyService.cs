using System.Diagnostics;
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
/// Intercepts global media volume keys (WH_KEYBOARD_LL) and Ctrl+Alt+Arrow hotkeys
/// to drive hardware DDC/CI monitor volume and brightness directly.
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
    private IntPtr _hookId = IntPtr.Zero;
    private HwndSource? _hwndSource;

    public event Action<OsdNotification>? OsdTriggered;

    public HotkeyService(MonitorService monitorService, AppSettings settings)
    {
        _monitorService = monitorService;
        _settings = settings;
        _hookProc = HookCallback;
    }

    public void Start()
    {
        // 1. Install Low-Level Keyboard Hook for Media Keys (Volume Up/Down/Mute)
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;
        _hookId = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL,
            _hookProc,
            NativeMethods.GetModuleHandle(curModule.ModuleName),
            0);

        // 2. Hidden message-only window for RegisterHotKey (Ctrl+Alt+Arrows)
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
                var kb = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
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
                        // Swallow the key so Windows doesn't also change software volume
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
        if (msg == NativeMethods.WM_HOTKEY)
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
    }
}
