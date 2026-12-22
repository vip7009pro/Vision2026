using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Helper dùng chung dựng toàn bộ bảng Spec, lý do NG, Code/OCR và Timing Breakdown
/// từ <see cref="InspectionResult"/> — phục vụ cả Dashboard chính lẫn cửa sổ Chi tiết 20 nấc.
/// </summary>
public static class InspectionResultSummaryBuilder
{
    private static readonly Brush TimingTotalBrush = FrozenBrush(0x4C, 0xAF, 0x50);
    private static readonly Brush TimingPhaseBrush = FrozenBrush(0x29, 0xB6, 0xF6);
    private static readonly Brush TimingToolBrush = FrozenBrush(0xCE, 0x93, 0xD8);
    private static readonly Brush TimingSourceBrush = FrozenBrush(0xFF, 0xB7, 0x4D);

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static bool IsConfigCalibrated(VisionConfig? config) =>
        config is not null && config.PixelsPerMm > 0 && Math.Abs(config.PixelsPerMm - 1.0) > 1e-6;

    public static string GetDistanceUnit(VisionConfig? config) =>
        IsConfigCalibrated(config) ? "mm" : "px";

    public static string BuildOriginScoreText(InspectionResult? res)
    {
        if (res is null) return string.Empty;
        if (res.OriginsByName.Count > 1)
        {
            return string.Join(" | ", res.OriginsByName.Values.Select(o =>
                $"{(string.IsNullOrWhiteSpace(o.Name) ? "Origin" : o.Name)}: {o.Score:F3} {(o.Pass ? "PASS" : "FAIL")}"));
        }
        return res.Origin is not null
            ? $"Origin Score: {res.Origin.Score:F3} (Min: {res.Origin.Threshold:F2}) -> {(res.Origin.Pass ? "PASS" : "FAIL")}"
            : "Origin: N/A";
    }

    public static List<string> BuildNgReasons(InspectionResult? res)
    {
        var reasons = new List<string>();
        if (res is null || res.Pass) return reasons;

        if (res.OriginsByName.Count > 0)
        {
            foreach (var ori in res.OriginsByName.Values.Where(o => o != null && !o.Pass))
            {
                reasons.Add($"• Lỗi Origin '{ori.Name}': Score {ori.Score:F3} < Ngưỡng {ori.Threshold:F2}");
            }
        }
        else if (res.Origin is not null && !res.Origin.Pass)
        {
            reasons.Add($"• Lỗi Origin '{res.Origin.Name}': Score {res.Origin.Score:F3} < Ngưỡng {res.Origin.Threshold:F2}");
        }

        if (res.Points is not null)
        {
            foreach (var p in res.Points.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi Point '{p.Name}': Score {p.Score:F3} < Ngưỡng {p.Threshold:F2}");
            }
        }

        if (res.Lines is not null)
        {
            foreach (var l in res.Lines.Where(x => !x.Found))
            {
                reasons.Add($"• Lỗi Line '{l.Name}': Không tìm thấy đủ cạnh");
            }
        }

        if (res.Calipers is not null)
        {
            foreach (var cal in res.Calipers.Where(x => !x.Found))
            {
                reasons.Add($"• Lỗi Caliper '{cal.Name}': Không tìm thấy đường biên");
            }
        }

        if (res.CircleFinders is not null)
        {
            foreach (var cf in res.CircleFinders.Where(x => !x.Found))
            {
                reasons.Add($"• Lỗi CircleFinder '{cf.Name}': Không tìm thấy đường tròn");
            }
        }

        if (res.Distances is not null)
        {
            foreach (var d in res.Distances.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi Distance '{d.Name}': Giá trị {d.Value:F3}mm nằm ngoài khoảng [{d.Nominal + d.TolMinus:F3}, {d.Nominal + d.TolPlus:F3}]");
            }
        }

        if (res.LineToLineDistances is not null)
        {
            foreach (var l2l in res.LineToLineDistances.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi LineLineDist '{l2l.Name}': Giá trị {l2l.Value:F3}mm nằm ngoài khoảng [{l2l.Nominal + l2l.TolMinus:F3}, {l2l.Nominal + l2l.TolPlus:F3}]");
            }
        }

        if (res.PointToLineDistances is not null)
        {
            foreach (var p2l in res.PointToLineDistances.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi PointLineDist '{p2l.Name}': Giá trị {p2l.Value:F3}mm nằm ngoài khoảng [{p2l.Nominal + p2l.TolMinus:F3}, {p2l.Nominal + p2l.TolPlus:F3}]");
            }
        }

        if (res.SegmentLineDistances is not null)
        {
            foreach (var sld in res.SegmentLineDistances.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi SegmentLineDist '{sld.Name}': Giá trị {sld.Value:F3}mm nằm ngoài khoảng [{sld.Nominal + sld.TolMinus:F3}, {sld.Nominal + sld.TolPlus:F3}]");
            }
        }

        if (res.Angles is not null)
        {
            foreach (var a in res.Angles.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi Angle '{a.Name}': Giá trị {a.ValueDeg:F3}° nằm ngoài khoảng [{a.Nominal + a.TolMinus:F3}, {a.Nominal + a.TolPlus:F3}]");
            }
        }

        if (res.EdgePairs is not null)
        {
            foreach (var ep in res.EdgePairs.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi EdgePair '{ep.Name}': Giá trị {ep.Value:F3}mm nằm ngoài khoảng [{ep.Nominal + ep.TolMinus:F3}, {ep.Nominal + ep.TolPlus:F3}]");
            }
        }

        if (res.EdgePairDetections is not null)
        {
            foreach (var epd in res.EdgePairDetections.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi EdgePairDetect '{epd.Name}': Giá trị {epd.Value:F3}mm nằm ngoài khoảng [{epd.Nominal + epd.TolMinus:F3}, {epd.Nominal + epd.TolPlus:F3}]");
            }
        }

        if (res.LinePairDetections is not null)
        {
            foreach (var lpd in res.LinePairDetections.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi LinePairDetect '{lpd.Name}': Giá trị {lpd.Value:F3}mm nằm ngoài khoảng [{lpd.Nominal + lpd.TolMinus:F3}, {lpd.Nominal + lpd.TolPlus:F3}]");
            }
        }

        if (res.Diameters is not null)
        {
            foreach (var dia in res.Diameters.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi Diameter '{dia.Name}': Giá trị {dia.Value:F3}mm nằm ngoài khoảng [{dia.Nominal + dia.TolMinus:F3}, {dia.Nominal + dia.TolPlus:F3}]");
            }
        }

        if (res.BlobDetections is not null)
        {
            foreach (var bd in res.BlobDetections.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi BlobDetection '{bd.Name}': Số đốm {bd.Count} (tối đa {bd.MaxAllowedBlobs})");
            }
        }

        if (res.Conditions is not null)
        {
            foreach (var c in res.Conditions.Where(x => !x.Pass))
            {
                var errStr = string.IsNullOrWhiteSpace(c.Error) ? "" : $" ({c.Error})";
                reasons.Add($"• Lỗi Condition '{c.Name}': Biểu thức [{c.Expression}] sai{errStr}");
            }
        }

        if (res.SurfaceCompares is not null)
        {
            foreach (var sc in res.SurfaceCompares.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi SurfaceCompare '{sc.Name}': Phát hiện {sc.Count} điểm lỗi (Diện tích tối đa: {sc.MaxArea:0} px)");
            }
        }

        if (res.ContourCompares is not null)
        {
            foreach (var cc in res.ContourCompares.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi ContourCompare '{cc.Name}': Score {cc.MatchScore:F3}, MaxDist {cc.MaxDistancePx:F2}px");
            }
        }

        if (res.ObjectCountings is not null)
        {
            foreach (var oc in res.ObjectCountings.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi ObjectCounting '{oc.Name}': Đếm {oc.FoundCount} (yêu cầu {oc.MinCount}..{oc.MaxCount})");
            }
        }

        if (res.CodeDetections is not null)
        {
            foreach (var cd in res.CodeDetections.Where(x => !x.Pass))
            {
                if (!cd.Found)
                {
                    reasons.Add($"• Lỗi CodeDetection '{cd.Name}': Không đọc được mã (Barcode/QR)");
                }
                else
                {
                    reasons.Add($"• Lỗi CodeDetection '{cd.Name}': Mã đọc được '{cd.Text}' không khớp tiêu chuẩn '{cd.ExpectedSpec}'");
                }
            }
        }

        if (res.Ocrs is not null)
        {
            foreach (var ocr in res.Ocrs.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi OCR '{ocr.Name}': '{(ocr.Found ? ocr.RecognizedText : "Không đọc được ký tự")}' (Tiêu chuẩn: '{ocr.ExpectedSpec}')");
            }
        }

        if (res.ColorDiffs is not null)
        {
            foreach (var cd in res.ColorDiffs.Where(x => !x.Pass))
            {
                reasons.Add($"• Lỗi ColorDiff '{cd.Name}': ΔE = {cd.DeltaE:F2} > Ngưỡng tối đa {cd.MaxDeltaE:F2}");
            }
        }

        var defectCount = res.Defects?.Defects?.Count ?? 0;
        if (defectCount > 0)
        {
            reasons.Add($"• Lỗi Defect: Phát hiện {defectCount} khuyết tật");
        }

        if (reasons.Count == 0)
        {
            reasons.Add("• Không đạt tiêu chí đánh giá chung (Một hoặc nhiều tool/điều kiện trong Flow bị NG).");
        }

        return reasons;
    }

    public static string BuildNgReasonsText(InspectionResult? res) =>
        string.Join("\n", BuildNgReasons(res));

    public static List<ToolEditorViewModel.SpecResultRow> BuildSpecResultRows(
        InspectionResult? res,
        VisionConfig? config,
        string blobDistanceUnit = "px",
        bool includeAllTools = false)
    {
        var rows = new List<ToolEditorViewModel.SpecResultRow>();
        if (res is null) return rows;

        var isCalibrated = IsConfigCalibrated(config);
        var distUnit = isCalibrated ? "mm" : "px";

        if (includeAllTools)
        {
            if (res.Origin is not null)
            {
                var o = res.Origin;
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "Origin",
                    o.Name,
                    $"({o.Position.X:0.0}, {o.Position.Y:0.0})",
                    $"Ang: {o.AngleDeg:0.00}°",
                    o.Score,
                    o.Threshold,
                    1.0 - o.Threshold,
                    0.0,
                    o.Pass,
                    "score"));
            }

            if (res.Points is not null)
            {
                foreach (var p in res.Points)
                {
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "Point",
                        p.Name,
                        $"({p.Position.X:0.0}, {p.Position.Y:0.0})",
                        $"Thr: {p.Threshold:0.00}",
                        p.Score,
                        p.Threshold,
                        1.0 - p.Threshold,
                        0.0,
                        p.Pass,
                        "score"));
                }
            }

            if (res.Lines is not null)
            {
                foreach (var l in res.Lines)
                {
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "Line",
                        l.Name,
                        l.Found ? "Found" : "Not Found",
                        $"({l.P1.X:0},{l.P1.Y:0})→({l.P2.X:0},{l.P2.Y:0})",
                        l.Found ? l.LengthPx : 0.0,
                        0.0,
                        0.0,
                        0.0,
                        l.Found,
                        "px"));
                }
            }

            if (res.Calipers is not null)
            {
                foreach (var c in res.Calipers)
                {
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "Caliper",
                        c.Name,
                        c.Found ? "Found" : "Not Found",
                        $"{c.Points?.Count ?? 0} pts",
                        c.AvgStrength,
                        0.0,
                        0.0,
                        0.0,
                        c.Found,
                        "line"));
                }
            }

            if (res.CircleFinders is not null)
            {
                foreach (var cf in res.CircleFinders)
                {
                    var rVal = (isCalibrated && config!.PixelsPerMm > 0) ? cf.RadiusPx / config.PixelsPerMm : cf.RadiusPx;
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "CircleFinder",
                        cf.Name,
                        cf.Found ? $"({cf.Center.X:0.0}, {cf.Center.Y:0.0})" : "Not Found",
                        $"Score: {cf.Score:0.00}",
                        cf.Found ? rVal : 0.0,
                        0.0,
                        0.0,
                        0.0,
                        cf.Found,
                        distUnit));
                }
            }
        }

        if (res.Distances is not null)
        {
            foreach (var d in res.Distances)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "Distance",
                    d.Name,
                    d.PointA,
                    d.PointB,
                    d.Value,
                    d.Nominal,
                    d.TolPlus,
                    d.TolMinus,
                    d.Pass,
                    distUnit));
            }
        }

        if (res.LineToLineDistances is not null)
        {
            foreach (var l2l in res.LineToLineDistances)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "LineLineDist",
                    l2l.Name,
                    l2l.RefA,
                    l2l.RefB,
                    l2l.Value,
                    l2l.Nominal,
                    l2l.TolPlus,
                    l2l.TolMinus,
                    l2l.Pass,
                    distUnit));
            }
        }

        if (res.PointToLineDistances is not null)
        {
            foreach (var p2l in res.PointToLineDistances)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "PointLineDist",
                    p2l.Name,
                    p2l.RefA,
                    p2l.RefB,
                    p2l.Value,
                    p2l.Nominal,
                    p2l.TolPlus,
                    p2l.TolMinus,
                    p2l.Pass,
                    distUnit));
            }
        }

        if (res.SegmentLineDistances is not null)
        {
            foreach (var sld in res.SegmentLineDistances)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "SegmentLineDist",
                    sld.Name,
                    sld.RefA,
                    sld.RefB,
                    sld.Value,
                    sld.Nominal,
                    sld.TolPlus,
                    sld.TolMinus,
                    sld.Pass,
                    distUnit));
            }
        }

        if (res.Angles is not null)
        {
            foreach (var ang in res.Angles)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "Angle",
                    ang.Name,
                    ang.LineA,
                    ang.LineB,
                    ang.ValueDeg,
                    ang.Nominal,
                    ang.TolPlus,
                    ang.TolMinus,
                    ang.Pass,
                    "°"));
            }
        }

        if (res.EdgePairs is not null)
        {
            foreach (var ep in res.EdgePairs)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "EdgePair",
                    ep.Name,
                    ep.RefA,
                    ep.RefB,
                    ep.Value,
                    ep.Nominal,
                    ep.TolPlus,
                    ep.TolMinus,
                    ep.Pass,
                    distUnit));
            }
        }

        if (res.EdgePairDetections is not null)
        {
            foreach (var epd in res.EdgePairDetections)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "EdgePairDetect",
                    epd.Name,
                    "-",
                    "-",
                    epd.Value,
                    epd.Nominal,
                    epd.TolPlus,
                    epd.TolMinus,
                    epd.Pass,
                    distUnit));
            }
        }

        if (res.LinePairDetections is not null)
        {
            foreach (var lpd in res.LinePairDetections)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "LinePairDetect",
                    lpd.Name,
                    "-",
                    "-",
                    lpd.Value,
                    lpd.Nominal,
                    lpd.TolPlus,
                    lpd.TolMinus,
                    lpd.Pass,
                    distUnit));
            }
        }

        if (res.Diameters is not null)
        {
            foreach (var dia in res.Diameters)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "Diameter",
                    dia.Name,
                    dia.CircleRef,
                    "-",
                    dia.Value,
                    dia.Nominal,
                    dia.TolPlus,
                    dia.TolMinus,
                    dia.Pass,
                    distUnit));
            }
        }

        if (res.ColorDiffs is not null)
        {
            foreach (var cd in res.ColorDiffs)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "ColorDiff",
                    cd.Name,
                    "Sample",
                    "Ref",
                    cd.DeltaE,
                    0.0,
                    cd.MaxDeltaE,
                    0.0,
                    cd.Pass,
                    "ΔE"));
            }
        }

        if (res.BlobDetections is not null)
        {
            foreach (var bd in res.BlobDetections)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "BlobDetection",
                    bd.Name,
                    "-",
                    "-",
                    bd.Count,
                    bd.MaxAllowedBlobs,
                    0.0,
                    bd.MaxAllowedBlobs,
                    bd.Pass,
                    "blobs"));

                if (bd.MinBlobDistance > 0)
                {
                    var distPass = !bd.MeasuredMinDistance.HasValue || bd.MeasuredMinDistance.Value >= bd.MinBlobDistance;
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "BlobDist",
                        $"{bd.Name}.MinDist",
                        "-",
                        "-",
                        bd.MeasuredMinDistance ?? 0.0,
                        bd.MinBlobDistance,
                        bd.MinBlobDistance,
                        999999.0,
                        distPass,
                        blobDistanceUnit));
                }

                if (bd.SpecMode == BlobSpecMode.Millimeter && (bd.MaxBlobWidth > 0 || bd.MaxBlobLength > 0))
                {
                    var sizePass = bd.InvalidSizeBlobIndices == null || bd.InvalidSizeBlobIndices.Count == 0;
                    var maxDimFound = Math.Max(bd.MeasuredMaxWidth ?? 0.0, bd.MeasuredMaxLength ?? 0.0);
                    var specMaxDim = Math.Max(bd.MaxBlobWidth, bd.MaxBlobLength);
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "BlobSize",
                        $"{bd.Name}.MaxSize",
                        "-",
                        "-",
                        maxDimFound,
                        specMaxDim,
                        0.0,
                        specMaxDim,
                        sizePass,
                        "mm"));
                }
            }
        }

        if (includeAllTools && res.SurfaceCompares is not null)
        {
            foreach (var sc in res.SurfaceCompares)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "SurfaceCompare",
                    sc.Name,
                    $"{sc.Count} lỗi",
                    $"MaxArea: {sc.MaxArea:0}",
                    sc.Count,
                    0.0,
                    0.0,
                    0.0,
                    sc.Pass,
                    "defects"));
            }
        }

        if (res.ContourCompares is not null)
        {
            foreach (var cc in res.ContourCompares)
            {
                var def = config?.ContourCompares?.FirstOrDefault(x => string.Equals(x.Name, cc.Name, StringComparison.OrdinalIgnoreCase));
                var method = def?.MatchMethod ?? ContourMatchMethod.HuMoments;

                if (method == ContourMatchMethod.HausdorffDistance)
                {
                    var tol = def?.MaxHausdorffDistPx ?? 4.0;
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "ContourCompare",
                        $"{cc.Name}.MaxDist",
                        "-",
                        "-",
                        cc.MaxDistancePx,
                        0.0,
                        tol,
                        0.0,
                        cc.Pass,
                        "px"));
                }
                else if (method == ContourMatchMethod.AreaPerimeterDiff)
                {
                    var tol = def?.MaxAreaDiffPercent ?? 5.0;
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "ContourCompare",
                        $"{cc.Name}.AreaDiff",
                        "-",
                        "-",
                        cc.AreaDiffPercent,
                        0.0,
                        tol,
                        0.0,
                        cc.Pass,
                        "%"));
                }
                else
                {
                    var tol = def?.MaxShapeMatchScore ?? 0.10;
                    rows.Add(new ToolEditorViewModel.SpecResultRow(
                        "ContourCompare",
                        $"{cc.Name}.Score",
                        "-",
                        "-",
                        cc.MatchScore,
                        0.0,
                        tol,
                        0.0,
                        cc.Pass,
                        "score"));
                }
            }
        }

        if (res.ObjectCountings is not null)
        {
            foreach (var oc in res.ObjectCountings)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "ObjectCounting",
                    oc.Name,
                    $"Nominal: {oc.NominalCount}",
                    $"Tol: -{oc.ToleranceMinus}/+{oc.TolerancePlus}",
                    oc.FoundCount,
                    oc.NominalCount,
                    oc.TolerancePlus,
                    oc.ToleranceMinus,
                    oc.Pass,
                    "pcs"));
            }
        }

        if (res.CodeDetections is not null)
        {
            foreach (var cd in res.CodeDetections)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "CodeDetection",
                    cd.Name,
                    cd.Found ? (string.IsNullOrEmpty(cd.Text) ? "(Empty)" : cd.Text) : "(Not Found)",
                    string.IsNullOrWhiteSpace(cd.ExpectedSpec) ? "(Any)" : cd.ExpectedSpec,
                    cd.Found ? 1.0 : 0.0,
                    1.0,
                    0.0,
                    0.0,
                    cd.Pass,
                    "code"));
            }
        }

        if (includeAllTools && res.Ocrs is not null)
        {
            foreach (var ocr in res.Ocrs)
            {
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "OCR",
                    ocr.Name,
                    ocr.Found ? (string.IsNullOrEmpty(ocr.RecognizedText) ? "(Empty)" : ocr.RecognizedText) : "(Not Found)",
                    string.IsNullOrWhiteSpace(ocr.ExpectedSpec) ? "(Any)" : ocr.ExpectedSpec,
                    ocr.Confidence * 100.0,
                    0.0,
                    100.0,
                    0.0,
                    ocr.Pass,
                    "%"));
            }
        }

        if (includeAllTools && res.Defects is not null)
        {
            var defectList = res.Defects.Defects;
            var defectCount = defectList?.Count ?? 0;
            bool hasConfiguredDefectRoi = config?.DefectConfig != null && config.DefectConfig.InspectRoi.Width > 0 && config.DefectConfig.InspectRoi.Height > 0;
            if (hasConfiguredDefectRoi || defectCount > 0)
            {
                double maxArea = defectCount > 0 ? defectList!.Max(d => d.Area) : 0.0;
                rows.Add(new ToolEditorViewModel.SpecResultRow(
                    "Defect",
                    "DefectInspect",
                    $"{defectCount} lỗi",
                    $"MaxArea: {maxArea:0}",
                    defectCount,
                    0.0,
                    0.0,
                    0.0,
                    defectCount == 0,
                    "defects"));
            }
        }

        return rows;
    }

    public static List<ToolEditorViewModel.CodeDetectionRow> BuildCodeDetectionRows(InspectionResult? res)
    {
        var list = new List<ToolEditorViewModel.CodeDetectionRow>();
        if (res?.CodeDetections is null) return list;

        foreach (var item in res.CodeDetections)
        {
            list.Add(new ToolEditorViewModel.CodeDetectionRow(
                item.Name,
                item.Found,
                item.Text ?? "-",
                item.Pass,
                item.ExpectedSpec ?? string.Empty));
        }
        return list;
    }

    public static List<ToolEditorViewModel.OcrResultRow> BuildOcrRows(InspectionResult? res)
    {
        var list = new List<ToolEditorViewModel.OcrResultRow>();
        if (res?.Ocrs is null) return list;

        foreach (var item in res.Ocrs)
        {
            list.Add(new ToolEditorViewModel.OcrResultRow(
                item.Name,
                item.Pass,
                item.RecognizedText ?? "-",
                item.Confidence));
        }
        return list;
    }

    public static List<ToolEditorViewModel.ToolTimingRow> BuildToolTimingRows(InspectionResult? res)
    {
        var list = new List<ToolEditorViewModel.ToolTimingRow>();
        if (res?.Timings?.NodeTimings is null) return list;

        foreach (var kvp in res.Timings.NodeTimings.OrderByDescending(x => x.Value))
        {
            list.Add(new ToolEditorViewModel.ToolTimingRow(kvp.Key, kvp.Value));
        }
        return list;
    }

    public static List<ToolEditorViewModel.TimingChipRow> BuildTimingBreakdownChips(
        InspectionResult? res,
        VisionConfig? config,
        out bool hasOutOfTotal)
    {
        hasOutOfTotal = false;
        var chips = new List<ToolEditorViewModel.TimingChipRow>();
        var timings = res?.Timings;
        if (timings is null) return chips;

        chips.Add(new ToolEditorViewModel.TimingChipRow(
            "TỔNG",
            $"{timings.TotalMs:0.0}",
            TimingTotalBrush,
            $"Tổng thời gian engine chạy flow (InspectionService.Inspect): {timings.TotalMs} ms.\n" +
            "KHÔNG bao gồm thời gian chụp/đọc ảnh nguồn (đo ở tầng UI)."));

        AddTimingPhaseChip(chips, "Khởi tạo", timings.FrameworkSetupMs,
            "Dựng chỉ mục node/edge, dictionary tra cứu, Lazy/cache và khai báo local function.");
        AddTimingPhaseChip(chips, "Hiệu chuẩn", timings.CalibrationUndistortMs,
            "EnsureCalibration + Undistort ảnh full-size (20MP).");
        AddTimingPhaseChip(chips, "Tải template", timings.OriginTemplateLoadMs,
            "Nạp file ảnh template của tool Origin + chuyển sang ảnh gray.");
        AddTimingPhaseChip(chips, "Chờ slot tool", timings.ToolQueueWaitMs,
            "Tổng thời gian các heavy tool phải CHỜ slot chạy (semaphore) + độ trễ scheduling.\n" +
            "Đây là thời gian xếp hàng, KHÔNG phải thời gian tính toán của tool.");
        AddTimingPhaseChip(chips, "Preprocess", timings.GlobalPreprocessMs,
            "Preprocess toàn ảnh (global preprocess) dùng chung cho nhiều tool — không thuộc riêng tool nào.");

        var sourceNodes = new List<(string Name, int Ms)>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var graphNodes = config?.ToolGraph?.Nodes;
        if (graphNodes is not null)
        {
            foreach (var node in graphNodes)
            {
                var name = node?.RefName;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!timings.NodeTimings.TryGetValue(name, out var ms)) continue;
                if (!placed.Add(name)) continue;

                if (timings.SourceNodeNames.Contains(name))
                {
                    sourceNodes.Add((name, ms));
                    continue;
                }

                chips.Add(new ToolEditorViewModel.TimingChipRow(
                    ShortChipLabel(name),
                    $"{ms:0.0}",
                    TimingToolBrush,
                    $"{name} ({node!.Type}): {ms} ms — nằm trong TỔNG."));
            }
        }

        foreach (var kvp in timings.NodeTimings)
        {
            if (placed.Contains(kvp.Key)) continue;
            if (timings.SourceNodeNames.Contains(kvp.Key)) continue;
            placed.Add(kvp.Key);

            chips.Add(new ToolEditorViewModel.TimingChipRow(
                ShortChipLabel(kvp.Key),
                $"{kvp.Value:0.0}",
                TimingToolBrush,
                $"{kvp.Key}: {kvp.Value} ms — nằm trong TỔNG."));
        }

        AddTimingPhaseChip(chips, "Điều kiện", timings.ConditionsMs,
            "Đánh giá toàn bộ biểu thức điều kiện logic (Conditions) của job.");
        AddTimingPhaseChip(chips, "Defect", timings.DefectsNetMs,
            $"Phát hiện khuyết tật (defect detection): {timings.DefectsNetMs} ms.\n" +
            $"Đã trừ {timings.GlobalPreprocessMs} ms preprocess toàn ảnh dùng chung (hiển thị riêng).");
        AddTimingPhaseChip(chips, "Ghép KQ & làm tròn", timings.ResultAssemblyMs,
            $"Phần còn lại của TỔNG sau khi trừ HẾT mọi pha đo được: {timings.ResultAssemblyMs} ms.\n" +
            "Bao gồm: ghép/khởi tạo đối tượng kết quả, cập nhật tracking sản phẩm,\n" +
            "và sai số làm tròn (mỗi tool/node được làm tròn XUỐNG theo ms).\n" +
            "Con số này LUÔN nhỏ; nếu phình to nghĩa là có pha chưa được đo.");

        foreach (var (name, ms) in sourceNodes)
        {
            chips.Add(new ToolEditorViewModel.TimingChipRow(
                ShortChipLabel(name),
                $"{ms:0.0}",
                TimingSourceBrush,
                $"{name} (nguồn ảnh: chụp camera / đọc file): {ms} ms.\n" +
                "⚠️ NẰM NGOÀI TỔNG — thời gian này được đo ở tầng UI trước khi gọi engine."));
        }

        if (timings.SourceCaptureMs > 0 && sourceNodes.Count == 0)
        {
            chips.Add(new ToolEditorViewModel.TimingChipRow(
                "Chụp ảnh",
                $"{timings.SourceCaptureMs:0.0}",
                TimingSourceBrush,
                $"Chuẩn bị ảnh nguồn: {timings.SourceCaptureMs} ms.\n⚠️ NẰM NGOÀI TỔNG."));
        }

        hasOutOfTotal = sourceNodes.Count > 0 || timings.SourceCaptureMs > 0;
        return chips;
    }

    private static void AddTimingPhaseChip(
        List<ToolEditorViewModel.TimingChipRow> chips,
        string label,
        int ms,
        string toolTip)
    {
        if (ms <= 0) return;
        chips.Add(new ToolEditorViewModel.TimingChipRow(label, $"{ms:0.0}", TimingPhaseBrush, $"{label}: {ms} ms — nằm trong TỔNG.\n{toolTip}"));
    }

    private static string ShortChipLabel(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "-";
        var trimmed = name.Trim();
        return trimmed.Length <= 10 ? trimmed : trimmed[..9] + "…";
    }
}
