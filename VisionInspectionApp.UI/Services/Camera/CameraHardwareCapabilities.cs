using System;
using System.Collections.Generic;

namespace VisionInspectionApp.UI.Services.Camera;

/// <summary>
/// Ràng buộc phần cứng GenICam thực tế đọc từ camera (ROI Min/Inc/Max, dải Exposure/Gain/Gamma).
/// </summary>
public sealed class CameraHardwareCapabilities
{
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

    public bool HasGammaRange { get; set; }
    public float GammaMin { get; set; } = 0.1f;
    public float GammaMax { get; set; } = 4.0f;
    public bool IsGammaSupported { get; set; } = true;

    public CameraHardwareCapabilities Clone()
    {
        return (CameraHardwareCapabilities)MemberwiseClone();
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
    public float? AppliedGainDb { get; set; }
    public string? GainMessage { get; set; }

    public bool GammaApplied { get; set; } = true;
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
