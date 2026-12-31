using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace VisionInspectionApp.Models;

public struct DefectBox
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public DefectBox(int x, int y, int width, int height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }
}

/// <summary>
/// Mức độ nghiêm trọng của vết lỗi trên cuộn
/// </summary>
public enum DefectSeverity
{
    Info = 0,
    Warning = 1,
    Reject = 2,
    Critical = 3
}

/// <summary>
/// Đại diện cho một vết khuyết tật vật lý được ghi nhớ trên cuộn sản phẩm
/// </summary>
public sealed class RollDefectItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RollSessionId { get; set; } = string.Empty;
    public long FrameIndex { get; set; }

    /// <summary>
    /// Số thứ tự con hàng trên cuộn (1-based: #1, #2, ..., #N) — dùng cho máy không có encoder
    /// </summary>
    public long PartIndex { get; set; }

    /// <summary>
    /// Vị trí ngang tương đối trên khung ảnh/sản phẩm trong [0.0 .. 1.0] (0.0 = mép trái, 0.5 = giữa, 1.0 = mép phải)
    /// </summary>
    public double NormalizedX { get; set; } = 0.5;

    /// <summary>
    /// Mô tả chi tiết ngắn gọn lý do lỗi (tên tool, giá trị đo, kích thước px...)
    /// </summary>
    public string DetailMessage { get; set; } = string.Empty;

    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string DefectType { get; set; } = "Defect";
    public DefectSeverity Severity { get; set; } = DefectSeverity.Reject;

    /// <summary>
    /// Vị trí ngang trên dải cuộn (mm tính từ mép cuộn bên trái)
    /// </summary>
    public double WebX_Mm { get; set; }

    /// <summary>
    /// Vị trí dọc mét dài tuyệt đối của vết lỗi trên cuộn (mm tính từ đầu cuộn)
    /// </summary>
    public double WebY_Mm { get; set; }

    public double Width_Mm { get; set; }
    public double Length_Mm { get; set; }
    public double Area_Mm2 { get; set; }
    public DefectBox BoundingBox { get; set; }
    public bool RejectTriggered { get; set; }
    public DateTime? RejectTriggeredTime { get; set; }
    public string? ImageCropBase64 { get; set; }

    [JsonIgnore]
    public string PartIndexDisplay => PartIndex > 0 ? $"#{PartIndex:N0}" : $"#{Math.Max(1, FrameIndex):N0}";

    [JsonIgnore]
    public string HorizontalPosDisplay => $"{Math.Clamp(NormalizedX, 0.0, 1.0) * 100.0:F0}%";

    [JsonIgnore]
    public string LocalTimeDisplay => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");

    [JsonIgnore]
    public string SizePxDisplay => BoundingBox.Width > 0 && BoundingBox.Height > 0
        ? $"{BoundingBox.Width}×{BoundingBox.Height} px"
        : "-";
}

/// <summary>
/// Phiên kiểm tra của một cuộn sản phẩm (theo số thứ tự con hàng #1..#N hoặc mét dài tương thích cũ)
/// </summary>
public sealed class RollSession
{
    public string SessionId { get; set; } = $"ROLL-{DateTime.Now:yyyyMMdd-HHmmss}";
    public string RollId { get => SessionId; set => SessionId = value; }
    public string LotNumber { get; set; } = "LOT-001";
    public string OperatorName { get; set; } = "Operator";
    public string JobName { get; set; } = "DefaultJob";
    public DateTime StartTime { get; set; } = DateTime.UtcNow;
    public DateTime? EndTime { get; set; }
    public long TotalPartsInspected { get; set; }
    public long OkPartsCount { get; set; }
    public long NgPartsCount { get; set; }
    public double TotalLengthMeters { get; set; }
    public double RollWidthMm { get; set; } = 500.0; // Khổ cuộn tiêu chuẩn 500mm
    public List<RollDefectItem> Defects { get; set; } = new();

    public int TotalDefects => Defects.Count;
    public int TotalDefectsCount => Defects.Count;
    public int RejectCount => Defects.FindAll(d => d.Severity >= DefectSeverity.Reject).Count;
    public int WarningCount => Defects.FindAll(d => d.Severity == DefectSeverity.Warning).Count;

    /// <summary>
    /// Tỷ lệ sản phẩm đạt tiêu chuẩn chất lượng (%). Ưu tiên tính theo số con hàng OK/Tổng khi có dữ liệu con hàng.
    /// </summary>
    public double QualityYieldPercentage
    {
        get
        {
            if (TotalPartsInspected > 0)
            {
                double ok = OkPartsCount > 0 || NgPartsCount > 0
                    ? OkPartsCount
                    : Math.Max(0, TotalPartsInspected - NgPartsCount);
                return Math.Clamp((ok / TotalPartsInspected) * 100.0, 0.0, 100.0);
            }

            if (TotalLengthMeters <= 0) return 100.0;
            // Fallback tương thích ngược khi phiên cũ chỉ ghi theo mét dài
            double defectLengthMeters = RejectCount * 0.1;
            double validMeters = Math.Max(0, TotalLengthMeters - defectLengthMeters);
            return Math.Min(100.0, (validMeters / TotalLengthMeters) * 100.0);
        }
    }
}

/// <summary>
/// Ảnh chụp bất biến (immutable snapshot) của phiên cuộn hiện tại để UI render an toàn đa luồng.
/// </summary>
public sealed record RollSessionSnapshot(
    string SessionId,
    string LotNumber,
    string OperatorName,
    string JobName,
    DateTime StartTime,
    DateTime? EndTime,
    long TotalPartsInspected,
    long OkPartsCount,
    long NgPartsCount,
    int TotalDefectsCount,
    int RejectCount,
    int WarningCount,
    double QualityYieldPercentage,
    double TotalLengthMeters,
    double RollWidthMm,
    long PartRevision,
    long DefectRevision,
    IReadOnlyList<RollDefectItem> Defects);
