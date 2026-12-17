using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace VisionInspectionApp.UI.Services.Camera;

/// <summary>
/// Đại diện cho một nấc Analog PreampGain phần cứng (vd: 2.0x ↔ 6.02 dB).
/// </summary>
public sealed class CameraPreampGainStep
{
    public uint EnumValue { get; set; }
    public string SymbolicName { get; set; } = string.Empty;
    public double Multiplier { get; set; } = 1.0;
    public float GainDb { get; set; }
    public string DisplayLabel { get; set; } = string.Empty;

    public CameraPreampGainStep Clone()
    {
        return (CameraPreampGainStep)MemberwiseClone();
    }

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Ràng buộc phần cứng GenICam thực tế đọc từ camera (ROI Min/Inc/Max, dải Exposure/Gain/Gamma).
/// </summary>
public sealed class CameraHardwareCapabilities
{
    private static readonly Regex IntMultiplierRegex = new(@"(\d+)x$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DecimalMultiplierRegex = new(@"(\d+(?:\.\d+)?)\s*x", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public int SensorMaxWidth { get; set; }
    public int SensorMaxHeight { get; set; }

    public int RoiWidthMin { get; set; } = 32;
    public int RoiWidthInc { get; set; } = 4;
    public int RoiHeightMin { get; set; } = 32;
    public int RoiHeightInc { get; set; } = 2;
    public int RoiOffsetXInc { get; set; } = 4;
    public int RoiOffsetYInc { get; set; } = 2;

    public bool HasExposureRange { get; set; }
    public float ExposureMinUs { get; set; } = 100.0f;
    public float ExposureMaxUs { get; set; } = 100000.0f;

    public bool HasGainRange { get; set; }
    public float GainMinDb { get; set; } = 0.0f;
    public float GainMaxDb { get; set; } = 24.0f;
    public bool UsesPreampGain { get; set; }
    public List<CameraPreampGainStep> PreampGainSteps { get; set; } = new();

    public bool HasGammaRange { get; set; }
    public float GammaMin { get; set; } = 0.1f;
    public float GammaMax { get; set; } = 4.0f;
    public bool IsGammaSupported { get; set; } = true;
    public bool IsSoftwareGammaFallback { get; set; }
    public bool IsGammaLockedByBayerPixelFormat { get; set; }
    public string ActivePixelFormat { get; set; } = string.Empty;

    public CameraHardwareCapabilities Clone()
    {
        var clone = (CameraHardwareCapabilities)MemberwiseClone();
        clone.PreampGainSteps = PreampGainSteps?.Select(s => s.Clone()).ToList() ?? new List<CameraPreampGainStep>();
        return clone;
    }

    /// <summary>
    /// Phân tích hệ số khuếch đại (multiplier) từ symbolic name hoặc enum value của node PreampGain Hikrobot.
    /// </summary>
    public static bool TryParsePreampGainMultiplier(uint enumValue, string? symbolicName, out double multiplier)
    {
        multiplier = 0.0;

        if (!string.IsNullOrWhiteSpace(symbolicName))
        {
            string trimmed = symbolicName.Trim();
            var intMatch = IntMultiplierRegex.Match(trimmed);
            if (intMatch.Success && double.TryParse(intMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out double rawInt))
            {
                double candidate = rawInt / 1000.0;
                if (candidate > 0.05 && candidate <= 100.0)
                {
                    multiplier = candidate;
                    return true;
                }
            }

            var decMatch = DecimalMultiplierRegex.Match(trimmed);
            if (decMatch.Success && double.TryParse(decMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double rawDec))
            {
                double candidate = rawDec >= 100.0 ? rawDec / 1000.0 : rawDec;
                if (candidate > 0.05 && candidate <= 100.0)
                {
                    multiplier = candidate;
                    return true;
                }
            }
        }

        if (enumValue >= 100 && enumValue <= 100000)
        {
            double candidate = enumValue / 1000.0;
            if (candidate > 0.05 && candidate <= 100.0)
            {
                multiplier = candidate;
                return true;
            }
        }

        if (enumValue <= 8)
        {
            multiplier = 1.0 + (enumValue * 0.5);
            return true;
        }

        return false;
    }

    public static float MultiplierToGainDb(double multiplier)
    {
        return (float)(20.0 * Math.Log10(Math.Max(0.01, multiplier)));
    }

    public static CameraPreampGainStep? BuildPreampGainStep(uint enumValue, string? symbolicName)
    {
        if (!TryParsePreampGainMultiplier(enumValue, symbolicName, out double mult))
        {
            return null;
        }

        float db = MultiplierToGainDb(mult);
        return new CameraPreampGainStep
        {
            EnumValue = enumValue,
            SymbolicName = symbolicName?.Trim() ?? string.Empty,
            Multiplier = mult,
            GainDb = db,
            DisplayLabel = $"{mult.ToString("0.##", CultureInfo.InvariantCulture)}x ({db.ToString("F2", CultureInfo.InvariantCulture)} dB)"
        };
    }

    public static CameraPreampGainStep? FindClosestPreampGainStep(IReadOnlyList<CameraPreampGainStep>? steps, float requestedGainDb)
    {
        if (steps == null || steps.Count == 0)
        {
            return null;
        }

        CameraPreampGainStep best = steps[0];
        float bestDiff = Math.Abs(best.GainDb - requestedGainDb);

        for (int i = 1; i < steps.Count; i++)
        {
            var candidate = steps[i];
            float diff = Math.Abs(candidate.GainDb - requestedGainDb);
            if (diff < bestDiff - 1e-4f || (Math.Abs(diff - bestDiff) <= 1e-4f && candidate.Multiplier < best.Multiplier))
            {
                best = candidate;
                bestDiff = diff;
            }
        }

        return best;
    }

    public static bool IsBayerPixelFormatName(string? pixelFormat)
    {
        return !string.IsNullOrWhiteSpace(pixelFormat) &&
               pixelFormat.Contains("Bayer", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsBayerPixelFormatCode(uint pixelFormatCode)
    {
        return pixelFormatCode switch
        {
            0x01080008 or 0x01080009 or 0x0108000A or 0x0108000B => true, // Bayer 8
            0x0110000C or 0x0110000D or 0x0110000E or 0x0110000F => true, // Bayer 10
            0x010C0026 or 0x010C0027 or 0x010C0028 or 0x010C0029 => true, // Bayer 10 Packed
            0x01100010 or 0x01100011 or 0x01100012 or 0x01100013 => true, // Bayer 12
            0x010C002A or 0x010C002B or 0x010C002C or 0x010C002D => true, // Bayer 12 Packed
            0x0110002E or 0x0110002F or 0x01100030 or 0x01100031 => true, // Bayer 16
            _ => false
        };
    }

    public static byte[] BuildSoftwareGammaLut(float gamma)
    {
        double clampedGamma = Math.Clamp(gamma, 0.1f, 4.0f);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = (byte)Math.Clamp(Math.Round(Math.Pow(i / 255.0, clampedGamma) * 255.0), 0, 255);
        }
        return lut;
    }

    /// <summary>
    /// Căn chỉnh giá trị nguyên theo chuẩn GenICam: min + k * inc nằm trong [min, max].
    /// </summary>
    public static long AlignIntToGenICamStep(long requested, long min, long max, long inc)
    {
        if (max < min)
        {
            return min;
        }

        long clamped = Math.Clamp(requested, min, max);
        if (inc <= 1)
        {
            return clamped;
        }

        long steps = (clamped - min) / inc;
        long aligned = min + (steps * inc);
        return Math.Clamp(aligned, min, max);
    }

    /// <summary>
    /// Giới hạn giá trị số thực an toàn trong khoảng [min, max], chống NaN/Infinity.
    /// </summary>
    public static float ClampFloatToRange(float requested, float min, float max)
    {
        if (float.IsNaN(requested) || float.IsInfinity(requested))
        {
            return min;
        }

        if (max < min)
        {
            return min;
        }

        return Math.Clamp(requested, min, max);
    }
}

/// <summary>
/// Kết quả và cảnh báo thực tế sau khi áp dụng thông số xuống phần cứng camera.
/// </summary>
public sealed class CameraParameterApplyReport
{
    public bool RoiRequested { get; set; }
    public bool RoiApplied { get; set; } = true;
    public int AppliedRoiOffsetX { get; set; }
    public int AppliedRoiOffsetY { get; set; }
    public int AppliedRoiWidth { get; set; }
    public int AppliedRoiHeight { get; set; }
    public string? RoiMessage { get; set; }

    public bool GainApplied { get; set; } = true;
    public bool GainUsedPreampFallback { get; set; }
    public float? AppliedGainDb { get; set; }
    public string? AppliedPreampGainLabel { get; set; }
    public string? GainMessage { get; set; }

    public bool GammaApplied { get; set; } = true;
    public bool GammaUsedSoftwareFallback { get; set; }
    public float? AppliedGamma { get; set; }
    public string? GammaMessage { get; set; }

    public bool HasWarnings =>
        !RoiApplied ||
        !GainApplied ||
        !GammaApplied ||
        !string.IsNullOrWhiteSpace(RoiMessage) ||
        !string.IsNullOrWhiteSpace(GainMessage) ||
        !string.IsNullOrWhiteSpace(GammaMessage);

    public string BuildWarningSummary()
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(RoiMessage)) parts.Add(RoiMessage!);
        if (!string.IsNullOrWhiteSpace(GainMessage)) parts.Add(GainMessage!);
        if (!string.IsNullOrWhiteSpace(GammaMessage)) parts.Add(GammaMessage!);
        return string.Join(" | ", parts);
    }

    public CameraParameterApplyReport Clone()
    {
        return (CameraParameterApplyReport)MemberwiseClone();
    }
}
