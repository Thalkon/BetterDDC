using System.Collections.Concurrent;
using BetterDDC.Native;

namespace BetterDDC.Services;

/// <summary>
/// BetterDisplay-style Software Dimming (sub-zero brightness) and Color Warmth
/// implemented via Windows GDI Gamma Ramp (SetDeviceGammaRamp).
/// </summary>
public sealed class GammaService : IDisposable
{
    private readonly ConcurrentDictionary<string, NativeMethods.RAMP> _originalRamps = new();

    public void ApplyGamma(string deviceName, int unifiedBrightness, int warmth, bool hardwareSupported)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return;

        EnsureOriginalRampSaved(deviceName);

        // Calculate brightness multiplier:
        // If hardware supports brightness, software dimming only activates below 0 (-50..0 -> 0.30..1.0).
        // If hardware does NOT support brightness, full 0..100 maps to 0.25..1.0.
        double brightnessScale;
        if (hardwareSupported)
        {
            brightnessScale = unifiedBrightness < 0
                ? Math.Clamp(1.0 + (unifiedBrightness / 50.0) * 0.70, 0.30, 1.0)
                : 1.0;
        }
        else
        {
            // Fallback software dimming when DDC/WMI is unavailable
            brightnessScale = unifiedBrightness < 0
                ? Math.Clamp(0.30 + ((unifiedBrightness + 50) / 50.0) * 0.15, 0.20, 0.45)
                : Math.Clamp(0.45 + (unifiedBrightness / 100.0) * 0.55, 0.45, 1.0);
        }

        // Warmth: 0 = neutral, 100 = warm (~2700K)
        double w = Math.Clamp(warmth / 100.0, 0.0, 1.0);
        double redScale = brightnessScale;
        double greenScale = brightnessScale * (1.0 - 0.16 * w);
        double blueScale = brightnessScale * (1.0 - 0.44 * w);

        var ramp = new NativeMethods.RAMP
        {
            Red = new ushort[256],
            Green = new ushort[256],
            Blue = new ushort[256]
        };

        if (_originalRamps.TryGetValue(deviceName, out var orig))
        {
            for (int i = 0; i < 256; i++)
            {
                ramp.Red[i] = (ushort)Math.Clamp(orig.Red[i] * redScale, 0, 65535);
                ramp.Green[i] = (ushort)Math.Clamp(orig.Green[i] * greenScale, 0, 65535);
                ramp.Blue[i] = (ushort)Math.Clamp(orig.Blue[i] * blueScale, 0, 65535);
            }
        }
        else
        {
            for (int i = 0; i < 256; i++)
            {
                int baseVal = i * 257;
                ramp.Red[i] = (ushort)Math.Clamp(baseVal * redScale, 0, 65535);
                ramp.Green[i] = (ushort)Math.Clamp(baseVal * greenScale, 0, 65535);
                ramp.Blue[i] = (ushort)Math.Clamp(baseVal * blueScale, 0, 65535);
            }
        }

        SetRamp(deviceName, ref ramp);
    }

    public void RestoreAll()
    {
        foreach (var kvp in _originalRamps)
        {
            var ramp = kvp.Value;
            SetRamp(kvp.Key, ref ramp);
        }
    }

    private void EnsureOriginalRampSaved(string deviceName)
    {
        if (_originalRamps.ContainsKey(deviceName)) return;

        IntPtr hdc = NativeMethods.CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero) return;

        try
        {
            var ramp = new NativeMethods.RAMP
            {
                Red = new ushort[256],
                Green = new ushort[256],
                Blue = new ushort[256]
            };
            if (NativeMethods.GetDeviceGammaRamp(hdc, ref ramp))
            {
                _originalRamps.TryAdd(deviceName, ramp);
            }
        }
        finally
        {
            NativeMethods.DeleteDC(hdc);
        }
    }

    private static void SetRamp(string deviceName, ref NativeMethods.RAMP ramp)
    {
        IntPtr hdc = NativeMethods.CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero) return;
        try
        {
            NativeMethods.SetDeviceGammaRamp(hdc, ref ramp);
        }
        finally
        {
            NativeMethods.DeleteDC(hdc);
        }
    }

    public void Dispose()
    {
        RestoreAll();
    }
}
