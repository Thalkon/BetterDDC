using System.ComponentModel;
using System.Runtime.CompilerServices;
using BetterDDC.Native;

namespace BetterDDC.Models;

public sealed class MonitorItem : INotifyPropertyChanged, IDisposable
{
    private int _unifiedBrightness = 70; // -50..100 (0..100 = hardware, -50..0 = software gamma dimming)
    private int _contrast = 50;
    private int _volume = 50;
    private bool _isMuted;
    private int _warmth; // 0..100 (0 = neutral 6500K, 100 = warm ~2700K)
    private bool _isActiveTarget;

    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string DeviceName { get; init; }
    public IntPtr HMonitor { get; init; }
    public IntPtr PhysicalHandle { get; set; }
    public NativeMethods.RECT Bounds { get; init; }
    public bool IsPrimary { get; init; }
    public bool IsInternal { get; set; }

    public bool SupportsDdcBrightness { get; set; }
    public bool SupportsDdcContrast { get; set; }
    public bool SupportsDdcVolume { get; set; }
    public bool SupportsDdcMute { get; set; }

    public uint MaxBrightness { get; set; } = 100;
    public uint MaxContrast { get; set; } = 100;
    public uint MaxVolume { get; set; } = 100;
    public uint RawMaxVolume { get; set; } = 100;

    public string ConnectionBadge => IsInternal
        ? "WMI Dahili"
        : (SupportsDdcBrightness || SupportsDdcVolume ? "DDC/CI" : "Yazılımsal");

    public bool IsActiveTarget
    {
        get => _isActiveTarget;
        set => SetField(ref _isActiveTarget, value);
    }

    /// <summary>
    /// Unified BetterDisplay-style brightness:
    /// 0 to 100 maps to hardware brightness (DDC/CI or WMI).
    /// -50 to 0 keeps hardware at 0% and applies smooth Gamma Ramp dimming.
    /// </summary>
    public int UnifiedBrightness
    {
        get => _unifiedBrightness;
        set
        {
            int clamped = Math.Clamp(value, -50, 100);
            if (SetField(ref _unifiedBrightness, clamped))
            {
                OnPropertyChanged(nameof(BrightnessDisplayText));
                OnPropertyChanged(nameof(IsSubZeroDimming));
            }
        }
    }

    public bool IsSubZeroDimming => _unifiedBrightness < 0;

    public string BrightnessDisplayText => _unifiedBrightness < 0
        ? $"0% (Dim {_unifiedBrightness}%)"
        : $"{_unifiedBrightness}%";

    public int Contrast
    {
        get => _contrast;
        set => SetField(ref _contrast, Math.Clamp(value, 0, 100));
    }

    public int Volume
    {
        get => _volume;
        set
        {
            if (SetField(ref _volume, Math.Clamp(value, 0, 100)))
            {
                OnPropertyChanged(nameof(VolumeDisplayText));
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetField(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(VolumeDisplayText));
            }
        }
    }

    public string VolumeDisplayText => _isMuted ? "Sessiz" : $"{_volume}%";

    public int Warmth
    {
        get => _warmth;
        set
        {
            if (SetField(ref _warmth, Math.Clamp(value, 0, 100)))
            {
                OnPropertyChanged(nameof(WarmthDisplayText));
            }
        }
    }

    public string WarmthDisplayText => _warmth == 0 ? "Doğal" : $"+{_warmth}% Sıcak";

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (PhysicalHandle != IntPtr.Zero)
        {
            var arr = new[]
            {
                new NativeMethods.PHYSICAL_MONITOR { hPhysicalMonitor = PhysicalHandle, szPhysicalMonitorDescription = Name }
            };
            NativeMethods.DestroyPhysicalMonitors(1, arr);
            PhysicalHandle = IntPtr.Zero;
        }
    }
}
