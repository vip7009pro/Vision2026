using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Tạo tập overlay vector trực tiếp cho preview của từng nấc trên thanh 20 nấc:
/// - Không vẽ ROI cấu hình như preview bên trái.
/// - Chỉ hiển thị kết quả đo/phát hiện có ý nghĩa và khoanh viền đỏ nổi bật các vị trí/vùng bị lỗi NG
///   (tương đương ảnh Output kết quả nhưng render vector sắc nét trên preview).
/// </summary>
public static partial class RecentSlotOverlayBuilder
{
    private const int MaxBlobDrawCount = 300;
    private const int MaxSurfaceDefectDrawCount = 300;
    private const int MaxCaliperPointDrawCount = 60;

    private static readonly Brush LimeBrush = Brushes.Lime;
    private static readonly Brush LimeGreenBrush = Brushes.LimeGreen;
    private static readonly Brush RedBrush = Brushes.Red;
    private static readonly Brush OrangeRedBrush = Brushes.OrangeRed;
    private static readonly Brush CyanBrush = Brushes.Cyan;
    private static readonly Brush GoldBrush = Brushes.Gold;
    private static readonly Brush DeepSkyBlueBrush = Brushes.DeepSkyBlue;
    private static readonly Brush MediumPurpleBrush = Brushes.MediumPurple;
    private static readonly Brush WhiteBrush = Brushes.White;
    private static readonly Brush TextBgBrush = CreateFrozenBrush(Color.FromArgb(140, 0, 0, 0));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// Dựng overlay vector riêng cho một nhánh camera cụ thể (dùng cho lưới 1x2 / 2x2 và preview 20 nấc Multi-Camera).
    /// Với job 1 camera (BranchDetailResults rỗng), fallback sang Build(masterResult, ...).
    /// </summary>
    public static List<OverlayItem> BuildForBranch(
        InspectionResult? masterResult,
        VisionConfig? config,
        string? branchCameraName,
        int imageWidth,
        int imageHeight)
    {
        if (masterResult is null)
        {
            return new List<OverlayItem>();
        }

        if (!string.IsNullOrWhiteSpace(branchCameraName) &&
            masterResult.BranchDetailResults.TryGetValue(branchCameraName.Trim(), out var branchDetail))
        {
            return Build(branchDetail, config, imageWidth, imageHeight);
        }

        if (masterResult.BranchDetailResults.Count == 0)
        {
            return Build(masterResult, config, imageWidth, imageHeight);
        }

        var firstDetail = masterResult.BranchDetailResults.Values.FirstOrDefault();
        return firstDetail != null
            ? Build(firstDetail, config, imageWidth, imageHeight)
            : new List<OverlayItem>();
    }

    private static PointDefinition? FindOriginDefForResult(InspectionResult result, VisionConfig? config)
    {
        if (config is null) return null;
        if (!string.IsNullOrWhiteSpace(result.Origin?.Name) && config.Origins != null)
        {
            var matched = config.Origins.FirstOrDefault(o =>
                o != null && string.Equals(o.Name, result.Origin.Name, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }
        return config.Origin;
    }

    public static List<OverlayItem> Build(
        InspectionResult result,
        VisionConfig? config,
        int imageWidth,
        int imageHeight)
    {
        var dst = new List<OverlayItem>();
        if (result is null)
        {
            return dst;
        }

        ResolveOriginPose(result, config, out var hasOriginPose, out var originTeach, out var originFound, out var originAngleDeg);
        bool isCalibrated = config is not null && ((config.PixelsPerMmX > 0.0001 || config.PixelsPerMmY > 0.0001) || (config.PixelsPerMm > 0 && Math.Abs(config.PixelsPerMm - 1.0) > 1e-6));
        string unitStr = isCalibrated ? "mm" : "px";
        double ppm = config is not null && config.PixelsPerMm > 0 ? config.PixelsPerMm : 1.0;

        double fallbackNoticeY = 14.0;
        void AddNotice(string text, Brush stroke, double? x = null, double? y = null)
        {
            double nx = x ?? 14.0;
            double ny = y ?? fallbackNoticeY;
            if (!y.HasValue)
            {
                fallbackNoticeY += 22.0;
            }
            dst.Add(new OverlayPointItem
            {
                X = nx,
                Y = ny,
                Radius = 2.0,
                Stroke = stroke,
                Fill = stroke,
                Label = text
            });
        }

        // 1. Origin
        RenderOrigin(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 2. Points
        RenderPoints(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 3. Lines
        RenderLines(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 4. Calipers
        RenderCalipers(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 5. CircleFinders
        RenderCircleFinders(result, config, dst, isCalibrated, ppm, unitStr, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 6. LinePairDetections
        RenderLinePairDetections(result, config, dst, unitStr, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 7. EdgePairDetections
        RenderEdgePairDetections(result, config, dst, unitStr, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 8. EdgePairs
        RenderEdgePairs(result, dst, unitStr, AddNotice);

        // 9. Diameters
        RenderDiameters(result, dst, unitStr, AddNotice);

        // 10. Distances
        RenderDistances(result, dst, unitStr, AddNotice);

        // 11. LineToLineDistances & PointToLineDistances
        RenderSegmentPairDistances(result.LineToLineDistances, dst, unitStr, AddNotice);
        RenderSegmentPairDistances(result.PointToLineDistances, dst, unitStr, AddNotice);

        // 12. SegmentLineDistances (đọc trực tiếp kết quả lịch sử)
        RenderSegmentLineDistances(result, dst, imageWidth, imageHeight, unitStr, AddNotice);

        // 13. Angles (vẽ 1 lần, ký tự ° chuẩn)
        RenderAngles(result, dst, imageWidth, imageHeight, AddNotice);

        // 14. BlobDetections (chỉ hiển thị NG đỏ + nhãn ngắn Tên (maxpx), bỏ qua OK và 0-blob NG khoanh vùng đỏ)
        RenderBlobDetections(result, config, dst, unitStr, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 15. SurfaceCompares (chỉ hiển thị NG đỏ + nhãn ngắn Tên (maxpx), bỏ qua OK và 0-defect NG khoanh vùng đỏ)
        RenderSurfaceCompares(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 16. ContourCompares
        RenderContourCompares(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 17. CodeDetections
        RenderCodeDetections(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg);

        // 18. Ocrs
        RenderOcrs(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 19. ColorDiffs
        RenderColorDiffs(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 20. ObjectCountings
        RenderObjectCountings(result, config, dst, hasOriginPose, originTeach, originFound, originAngleDeg, AddNotice);

        // 21. Defects (DefectDetectionResult)
        RenderDefects(result, dst);

        // 22. CreatePoints / CreateLines / CreateRects / CreateCircles
        RenderCreateGeometries(result, dst);

        // 23. Conditions
        RenderConditions(result, AddNotice);

        // 24. TextNodes
        RenderTextNodes(result, config, dst);

        return dst;
    }

    private static void RenderOrigin(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.Origin is null)
        {
            return;
        }

        var origin = result.Origin;
        var mr = origin.MatchRect;
        var brush = origin.Pass ? LimeBrush : RedBrush;

        var originName = string.IsNullOrWhiteSpace(origin.Name) ? "Origin" : origin.Name;
        if (mr.Width > 0 && mr.Height > 0)
        {
            double cx = mr.X + mr.Width / 2.0;
            double cy = mr.Y + mr.Height / 2.0;
            DrawRotatedAxes(dst, cx, cy, mr.Width / 2.0, mr.Height / 2.0, origin.AngleDeg, brush, origin.Pass ? 2.0 : 2.5);
            if (!origin.Pass)
            {
                dst.Add(new OverlayRectItem
                {
                    X = mr.X,
                    Y = mr.Y,
                    Width = mr.Width,
                    Height = mr.Height,
                    Angle = origin.AngleDeg,
                    Stroke = RedBrush,
                    StrokeThickness = 2.5,
                    Label = string.Empty
                });
            }

            string lbl = origin.Pass ? $"{originName}: {origin.Score:0.00}" : $"{originName} [NG]: {origin.Score:0.00}";
            dst.Add(new OverlayPointItem { X = cx, Y = cy, Radius = 3.5, Stroke = brush, Fill = brush, Label = lbl });
            return;
        }

        if (origin.Position.X != 0 || origin.Position.Y != 0)
        {
            AddCross(dst, origin.Position.X, origin.Position.Y, 14.0, brush, origin.Pass ? 2.0 : 2.5);
            string lbl = origin.Pass ? $"{originName}: {origin.Score:0.00}" : $"{originName} [NG]: {origin.Score:0.00}";
            dst.Add(new OverlayPointItem { X = origin.Position.X, Y = origin.Position.Y, Radius = 3.5, Stroke = brush, Fill = brush, Label = lbl });
            return;
        }

        if (!origin.Pass)
        {
            var oriDef = FindOriginDefForResult(result, config);
            var roi = oriDef?.SearchRoi is { Width: > 0, Height: > 0 } sr
                ? sr
                : (oriDef?.TemplateRoi is { Width: > 0, Height: > 0 } tr ? tr : null);
            if (roi != null)
            {
                DrawFailedRoiBox(dst, roi, $"{originName} [NG]: Không tìm thấy", hasOriginPose: false, originTeach, originFound, originAngleDeg);
            }
            else
            {
                addNotice($"{originName} [NG]: Không tìm thấy", RedBrush, null, null);
            }
        }
    }

    private static void RenderPoints(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var p in result.Points)
        {
            var brush = p.Pass ? DeepSkyBlueBrush : RedBrush;
            var mr = p.MatchRect;
            if (mr.Width > 0 && mr.Height > 0)
            {
                DrawRotatedAxes(dst, p.Position.X, p.Position.Y, mr.Width / 2.0, mr.Height / 2.0, p.AngleDeg, brush, p.Pass ? 1.8 : 2.5);
                if (!p.Pass)
                {
                    dst.Add(new OverlayRectItem
                    {
                        X = (int)Math.Round(p.Position.X - mr.Width / 2.0),
                        Y = (int)Math.Round(p.Position.Y - mr.Height / 2.0),
                        Width = mr.Width,
                        Height = mr.Height,
                        Angle = p.AngleDeg,
                        Stroke = RedBrush,
                        StrokeThickness = 2.5,
                        Label = string.Empty
                    });
                }

                string lbl = p.Pass ? p.Name : $"{p.Name} [NG]: {p.Score:0.00}";
                dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Radius = 3.0, Stroke = brush, Fill = brush, Label = lbl });
                continue;
            }

            if (p.Position.X != 0 || p.Position.Y != 0)
            {
                AddCross(dst, p.Position.X, p.Position.Y, 10.0, brush, p.Pass ? 1.8 : 2.5);
                string lbl = p.Pass ? p.Name : $"{p.Name} [NG]: {p.Score:0.00}";
                dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Radius = 3.0, Stroke = brush, Fill = brush, Label = lbl });
                continue;
            }

            if (!p.Pass)
            {
                var pDef = config?.Points?.FirstOrDefault(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                if (pDef?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{p.Name} [NG]: Không tìm thấy", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderLines(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var l in result.Lines)
        {
            if (l.Found)
            {
                dst.Add(new OverlayLineItem { X1 = l.P1.X, Y1 = l.P1.Y, X2 = l.P2.X, Y2 = l.P2.Y, Stroke = LimeBrush, StrokeThickness = 2.0, Label = l.Name });
            }
            else
            {
                var lDef = config?.Lines?.FirstOrDefault(x => string.Equals(x.Name, l.Name, StringComparison.OrdinalIgnoreCase));
                if (lDef?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{l.Name} [NG]: Không tìm thấy cạnh", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderCalipers(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var cal in result.Calipers)
        {
            if (cal.Found)
            {
                dst.Add(new OverlayLineItem { X1 = cal.LineP1.X, Y1 = cal.LineP1.Y, X2 = cal.LineP2.X, Y2 = cal.LineP2.Y, Stroke = LimeBrush, StrokeThickness = 2.0, Label = cal.Name });
                if (cal.Points is { Count: > 0 })
                {
                    int step = Math.Max(1, cal.Points.Count / MaxCaliperPointDrawCount);
                    for (int i = 0; i < cal.Points.Count; i += step)
                    {
                        var pt = cal.Points[i];
                        dst.Add(new OverlayPointItem { X = pt.X, Y = pt.Y, Radius = 2.5, Stroke = GoldBrush, Fill = GoldBrush, Label = string.Empty });
                    }
                }
            }
            else
            {
                var cDef = config?.Calipers?.FirstOrDefault(x => string.Equals(x.Name, cal.Name, StringComparison.OrdinalIgnoreCase));
                if (cDef?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{cal.Name} [NG]: Không tìm thấy", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderCircleFinders(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool isCalibrated,
        double ppm,
        string unitStr,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var c in result.CircleFinders)
        {
            if (c.Found && c.RadiusPx > 0)
            {
                if (c.EdgePoints is { Count: > 0 })
                {
                    for (int i = 0; i < c.EdgePoints.Count; i++)
                    {
                        var pt = c.EdgePoints[i];
                        bool isInlier = c.InlierFlags != null && i < c.InlierFlags.Count && c.InlierFlags[i];
                        AddCross(dst, pt.X, pt.Y, 5.0, isInlier ? LimeBrush : RedBrush, 1.5);
                    }
                }

                AddCircle(dst, c.Center.X, c.Center.Y, c.RadiusPx, LimeBrush, 2.0);
                AddCross(dst, c.Center.X, c.Center.Y, 10.0, LimeBrush, 2.0);
                double rVal = isCalibrated && ppm > 0 ? c.RadiusPx / ppm : c.RadiusPx;
                dst.Add(new OverlayPointItem { X = c.Center.X, Y = c.Center.Y, Radius = 1.5, Stroke = LimeBrush, Label = $"{c.Name}: R={rVal:0.##} {unitStr}" });
            }
            else
            {
                var cfDef = config?.CircleFinders?.FirstOrDefault(x => string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase));
                if (cfDef?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{c.Name} [NG]: Không tìm thấy đường tròn", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderLinePairDetections(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        string unitStr,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var lpd in result.LinePairDetections)
        {
            if (lpd.Found && !double.IsNaN(lpd.Value))
            {
                var edgeBrush = lpd.Pass ? CyanBrush : OrangeRedBrush;
                var measureBrush = lpd.Pass ? LimeBrush : RedBrush;
                double measureThick = lpd.Pass ? 2.0 : 2.5;

                dst.Add(new OverlayLineItem { X1 = lpd.L1P1.X, Y1 = lpd.L1P1.Y, X2 = lpd.L1P2.X, Y2 = lpd.L1P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = string.Empty });
                dst.Add(new OverlayLineItem { X1 = lpd.L2P1.X, Y1 = lpd.L2P1.Y, X2 = lpd.L2P2.X, Y2 = lpd.L2P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = string.Empty });
                DrawMeasurementSegment(dst, lpd.ClosestA, lpd.ClosestB, measureBrush, measureThick,
                    $"{lpd.Name}: {lpd.Value:0.###} {unitStr}{(lpd.Pass ? "" : " [NG]")}");
            }
            else if (!lpd.Pass)
            {
                var def = config?.LinePairDetections?.FirstOrDefault(x => string.Equals(x.Name, lpd.Name, StringComparison.OrdinalIgnoreCase));
                if (def?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{lpd.Name} [NG]: Không tìm thấy cặp đường", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderEdgePairDetections(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        string unitStr,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var epd in result.EdgePairDetections)
        {
            if (epd.Found && !double.IsNaN(epd.Value))
            {
                var edgeBrush = epd.Pass ? CyanBrush : OrangeRedBrush;
                var measureBrush = epd.Pass ? LimeBrush : RedBrush;
                double measureThick = epd.Pass ? 2.0 : 2.5;

                dst.Add(new OverlayLineItem { X1 = epd.L1P1.X, Y1 = epd.L1P1.Y, X2 = epd.L1P2.X, Y2 = epd.L1P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = $"{epd.Name} E1" });
                dst.Add(new OverlayLineItem { X1 = epd.L2P1.X, Y1 = epd.L2P1.Y, X2 = epd.L2P2.X, Y2 = epd.L2P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = $"{epd.Name} E2" });
                DrawMeasurementSegment(dst, epd.ClosestA, epd.ClosestB, measureBrush, measureThick,
                    $"{epd.Name}: {epd.Value:0.###} {unitStr}{(epd.Pass ? "" : " [NG]")}");
            }
            else if (!epd.Pass)
            {
                var def = config?.EdgePairDetections?.FirstOrDefault(x => string.Equals(x.Name, epd.Name, StringComparison.OrdinalIgnoreCase));
                if (def?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{epd.Name} [NG]: Không tìm thấy cặp cạnh", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderEdgePairs(
        InspectionResult result,
        List<OverlayItem> dst,
        string unitStr,
        Action<string, Brush, double?, double?> addNotice)
    {
        foreach (var ep in result.EdgePairs)
        {
            if (ep.Found && !double.IsNaN(ep.Value))
            {
                var edgeBrush = ep.Pass ? MediumPurpleBrush : OrangeRedBrush;
                var measureBrush = ep.Pass ? LimeBrush : RedBrush;
                double measureThick = ep.Pass ? 2.0 : 2.5;

                dst.Add(new OverlayLineItem { X1 = ep.L1P1.X, Y1 = ep.L1P1.Y, X2 = ep.L1P2.X, Y2 = ep.L1P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = ep.RefA });
                dst.Add(new OverlayLineItem { X1 = ep.L2P1.X, Y1 = ep.L2P1.Y, X2 = ep.L2P2.X, Y2 = ep.L2P2.Y, Stroke = edgeBrush, StrokeThickness = 1.8, Label = ep.RefB });
                DrawMeasurementSegment(dst, ep.ClosestA, ep.ClosestB, measureBrush, measureThick,
                    $"{ep.Name}: {ep.Value:0.###} {unitStr}{(ep.Pass ? "" : " [NG]")}");
            }
            else if (!ep.Pass)
            {
                addNotice($"{ep.Name} [NG]: Không đo được cặp cạnh", RedBrush, null, null);
            }
        }
    }

    private static void RenderDiameters(
        InspectionResult result,
        List<OverlayItem> dst,
        string unitStr,
        Action<string, Brush, double?, double?> addNotice)
    {
        foreach (var d in result.Diameters)
        {
            if (d.Found && !double.IsNaN(d.Value) && d.RadiusPx > 0)
            {
                var stroke = d.Pass ? LimeBrush : RedBrush;
                double thick = d.Pass ? 2.0 : 2.8;
                AddCircle(dst, d.Center.X, d.Center.Y, d.RadiusPx, stroke, thick);
                AddCross(dst, d.Center.X, d.Center.Y, 12.0, stroke, thick);
                dst.Add(new OverlayPointItem
                {
                    X = d.Center.X,
                    Y = d.Center.Y,
                    Radius = 2.0,
                    Stroke = stroke,
                    Fill = stroke,
                    Label = $"{d.Name}: {d.Value:0.###} {unitStr}{(d.Pass ? "" : " [NG]")}"
                });
            }
            else if (!d.Pass)
            {
                addNotice($"{d.Name} [NG]: Không đo được đường kính", RedBrush, null, null);
            }
        }
    }

    private static void RenderDistances(
        InspectionResult result,
        List<OverlayItem> dst,
        string unitStr,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.Distances.Count == 0)
        {
            return;
        }

        var anchorMap = new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);
        if (result.Origin is not null && (result.Origin.MatchRect.Width > 0 || result.Origin.Position.X != 0 || result.Origin.Position.Y != 0))
        {
            var mr = result.Origin.MatchRect;
            var pt = (mr.Width > 0 && mr.Height > 0)
                ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                : result.Origin.Position;
            anchorMap["Origin"] = pt;
            if (!string.IsNullOrWhiteSpace(result.Origin.Name))
            {
                anchorMap[result.Origin.Name] = pt;
            }
        }

        foreach (var p in result.Points)
        {
            anchorMap[p.Name] = p.Position;
        }

        if (result.CreatePoints != null)
        {
            foreach (var cp in result.CreatePoints)
            {
                if (cp.Success) anchorMap[cp.Name] = new Point2d(cp.X, cp.Y);
            }
        }

        foreach (var c in result.CircleFinders)
        {
            if (c.Found) anchorMap[c.Name] = c.Center;
        }

        foreach (var d in result.Diameters)
        {
            if (d.Found) anchorMap[d.Name] = d.Center;
        }

        foreach (var ep in result.EdgePairs)
        {
            if (ep.Found) anchorMap[ep.Name] = new Point2d((ep.ClosestA.X + ep.ClosestB.X) / 2.0, (ep.ClosestA.Y + ep.ClosestB.Y) / 2.0);
        }

        foreach (var epd in result.EdgePairDetections)
        {
            if (epd.Found) anchorMap[epd.Name] = new Point2d((epd.ClosestA.X + epd.ClosestB.X) / 2.0, (epd.ClosestA.Y + epd.ClosestB.Y) / 2.0);
        }

        foreach (var b in result.BlobDetections)
        {
            if (b.Blobs is { Count: > 0 }) anchorMap[b.Name] = b.Blobs[0].Centroid;
        }

        foreach (var cal in result.Calipers)
        {
            if (cal.Found) anchorMap[cal.Name] = new Point2d((cal.LineP1.X + cal.LineP2.X) / 2.0, (cal.LineP1.Y + cal.LineP2.Y) / 2.0);
        }

        foreach (var d in result.Distances)
        {
            if (!double.IsNaN(d.Value)
                && anchorMap.TryGetValue(d.PointA, out var pa)
                && anchorMap.TryGetValue(d.PointB, out var pb))
            {
                var stroke = d.Pass ? LimeBrush : RedBrush;
                DrawMeasurementSegment(dst, pa, pb, stroke, d.Pass ? 2.0 : 2.5,
                    $"{d.Name}: {d.Value:0.###} {unitStr}{(d.Pass ? "" : " [NG]")}");
            }
            else if (!d.Pass)
            {
                addNotice($"{d.Name} [NG]: Không đo được khoảng cách", RedBrush, null, null);
            }
        }
    }

    private static void RenderSegmentPairDistances(
        List<SegmentDistanceResult> items,
        List<OverlayItem> dst,
        string unitStr,
        Action<string, Brush, double?, double?> addNotice)
    {
        foreach (var dd in items)
        {
            if (!double.IsNaN(dd.Value))
            {
                var stroke = dd.Pass ? LimeBrush : RedBrush;
                DrawMeasurementSegment(dst, dd.ClosestA, dd.ClosestB, stroke, dd.Pass ? 2.0 : 2.5,
                    $"{dd.Name}: {dd.Value:0.##} {unitStr}{(dd.Pass ? "" : " [NG]")}");
            }
            else if (!dd.Pass)
            {
                addNotice($"{dd.Name} [NG]: Không đo được khoảng cách", RedBrush, null, null);
            }
        }
    }

    private static void RenderSegmentLineDistances(
        InspectionResult result,
        List<OverlayItem> dst,
        int imageWidth,
        int imageHeight,
        string unitStr,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.SegmentLineDistances.Count == 0)
        {
            return;
        }

        var lineLookup = BuildHistoricalLineLookup(result);
        foreach (var sld in result.SegmentLineDistances)
        {
            if (!string.IsNullOrWhiteSpace(sld.RefA) && lineLookup.TryGetValue(sld.RefA, out var la))
            {
                dst.Add(new OverlayLineItem
                {
                    X1 = la.P1.X,
                    Y1 = la.P1.Y,
                    X2 = la.P2.X,
                    Y2 = la.P2.Y,
                    Stroke = DeepSkyBlueBrush,
                    StrokeThickness = 2.0,
                    Label = $"{la.Name} (Seg)"
                });
            }

            if (!string.IsNullOrWhiteSpace(sld.RefB) && lineLookup.TryGetValue(sld.RefB, out var lb))
            {
                var ip = new System.Windows.Point(lb.P1.X, lb.P1.Y);
                var dir = new System.Windows.Point(lb.P2.X - lb.P1.X, lb.P2.Y - lb.P1.Y);
                if (imageWidth > 0 && imageHeight > 0 && TryClipInfiniteLineToImage(ip, dir, imageWidth, imageHeight, out var p1, out var p2))
                {
                    dst.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = GoldBrush, StrokeThickness = 1.5, Label = $"{lb.Name} (Inf)" });
                }
                else
                {
                    double len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
                    if (len > 1e-6)
                    {
                        double ux = dir.X / len;
                        double uy = dir.Y / len;
                        dst.Add(new OverlayLineItem { X1 = lb.P1.X - 5000 * ux, Y1 = lb.P1.Y - 5000 * uy, X2 = lb.P1.X + 5000 * ux, Y2 = lb.P1.Y + 5000 * uy, Stroke = GoldBrush, StrokeThickness = 1.5, Label = $"{lb.Name} (Inf)" });
                    }
                }

                dst.Add(new OverlayLineItem { X1 = lb.P1.X, Y1 = lb.P1.Y, X2 = lb.P2.X, Y2 = lb.P2.Y, Stroke = GoldBrush, StrokeThickness = 2.0, Label = string.Empty });
            }

            if (!double.IsNaN(sld.Value))
            {
                var stroke = sld.Pass ? LimeBrush : RedBrush;
                DrawMeasurementSegment(dst, sld.ClosestA, sld.ClosestB, stroke, sld.Pass ? 2.0 : 2.5,
                    $"{sld.Name}: {sld.Value:0.###} {unitStr}{(sld.Pass ? "" : " [NG]")}");
            }
            else if (!sld.Pass)
            {
                addNotice($"{sld.Name} [NG]: Không đo được khoảng cách đoạn-đường", RedBrush, null, null);
            }
        }
    }

    private static void RenderAngles(
        InspectionResult result,
        List<OverlayItem> dst,
        int imageWidth,
        int imageHeight,
        Action<string, Brush, double?, double?> addNotice)
    {
        foreach (var a in result.Angles)
        {
            if (a.Found && !double.IsNaN(a.ValueDeg))
            {
                var stroke = a.Pass ? LimeBrush : RedBrush;
                if (imageWidth > 0 && imageHeight > 0)
                {
                    var ip = new System.Windows.Point(a.Intersection.X, a.Intersection.Y);
                    if (TryClipInfiniteLineToImage(ip, new System.Windows.Point(a.ADir.X, a.ADir.Y), imageWidth, imageHeight, out var a1, out var a2))
                    {
                        dst.Add(new OverlayLineItem { X1 = a1.X, Y1 = a1.Y, X2 = a2.X, Y2 = a2.Y, Stroke = MediumPurpleBrush, StrokeThickness = 1.6, Label = a.LineA });
                    }
                    if (TryClipInfiniteLineToImage(ip, new System.Windows.Point(a.BDir.X, a.BDir.Y), imageWidth, imageHeight, out var b1, out var b2))
                    {
                        dst.Add(new OverlayLineItem { X1 = b1.X, Y1 = b1.Y, X2 = b2.X, Y2 = b2.Y, Stroke = GoldBrush, StrokeThickness = 1.6, Label = a.LineB });
                    }
                }
                else
                {
                    const double len = 70.0;
                    dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.ADir.X * len, Y2 = a.Intersection.Y + a.ADir.Y * len, Stroke = MediumPurpleBrush, Label = a.LineA });
                    dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.BDir.X * len, Y2 = a.Intersection.Y + a.BDir.Y * len, Stroke = GoldBrush, Label = a.LineB });
                }

                AddAngleArc(dst, a.Intersection.X, a.Intersection.Y, a.ADir.X, a.ADir.Y, a.BDir.X, a.BDir.Y, 35.0, stroke);
                dst.Add(new OverlayPointItem
                {
                    X = a.Intersection.X,
                    Y = a.Intersection.Y,
                    Radius = 3.5,
                    Stroke = stroke,
                    Fill = stroke,
                    Label = $"{a.Name}: {a.ValueDeg:0.##}°{(a.Pass ? "" : " [NG]")}"
                });
            }
            else if (!a.Pass)
            {
                addNotice($"{a.Name} [NG]: Không đo được góc", RedBrush, null, null);
            }
        }
    }

    private static Dictionary<string, LineDetectResult> BuildHistoricalLineLookup(InspectionResult result)
    {
        var map = new Dictionary<string, LineDetectResult>(StringComparer.OrdinalIgnoreCase);

        foreach (var l in result.Lines)
        {
            if (l.Found) map[l.Name] = l;
        }

        foreach (var c in result.Calipers)
        {
            if (c.Found)
            {
                double len = Hypot(c.LineP2.X - c.LineP1.X, c.LineP2.Y - c.LineP1.Y);
                map[c.Name] = new LineDetectResult(c.Name, c.LineP1, c.LineP2, len, true);
            }
        }

        if (result.CreateLines != null)
        {
            foreach (var cl in result.CreateLines)
            {
                if (cl.Success)
                {
                    map[cl.Name] = new LineDetectResult(cl.Name, new Point2d(cl.X1, cl.Y1), new Point2d(cl.X2, cl.Y2), cl.Length, true);
                }
            }
        }

        foreach (var lpd in result.LinePairDetections)
        {
            if (lpd.Found)
            {
                double len1 = Hypot(lpd.L1P2.X - lpd.L1P1.X, lpd.L1P2.Y - lpd.L1P1.Y);
                double len2 = Hypot(lpd.L2P2.X - lpd.L2P1.X, lpd.L2P2.Y - lpd.L2P1.Y);
                var l1 = new LineDetectResult(lpd.Name, lpd.L1P1, lpd.L1P2, len1, true);
                var l2 = new LineDetectResult($"{lpd.Name}.L2", lpd.L2P1, lpd.L2P2, len2, true);
                map[lpd.Name] = l1;
                map[$"{lpd.Name}.L1"] = l1;
                map[$"{lpd.Name}_L1"] = l1;
                map[$"{lpd.Name}.Line1"] = l1;
                map[$"{lpd.Name}.L2"] = l2;
                map[$"{lpd.Name}_L2"] = l2;
                map[$"{lpd.Name}.Line2"] = l2;
            }
        }

        foreach (var epd in result.EdgePairDetections)
        {
            if (epd.Found)
            {
                double len1 = Hypot(epd.L1P2.X - epd.L1P1.X, epd.L1P2.Y - epd.L1P1.Y);
                double len2 = Hypot(epd.L2P2.X - epd.L2P1.X, epd.L2P2.Y - epd.L2P1.Y);
                var l1 = new LineDetectResult(epd.Name, epd.L1P1, epd.L1P2, len1, true);
                var l2 = new LineDetectResult($"{epd.Name}.E2", epd.L2P1, epd.L2P2, len2, true);
                map[epd.Name] = l1;
                map[$"{epd.Name}.E1"] = l1;
                map[$"{epd.Name}_E1"] = l1;
                map[$"{epd.Name}.Line1"] = l1;
                map[$"{epd.Name}.E2"] = l2;
                map[$"{epd.Name}_E2"] = l2;
                map[$"{epd.Name}.Line2"] = l2;
            }
        }

        return map;
    }

    private static void ResolveOriginPose(
        InspectionResult result,
        VisionConfig? config,
        out bool hasOriginPose,
        out Point2d originTeach,
        out Point2d originFound,
        out double originAngleDeg)
    {
        originTeach = default;
        originFound = default;
        originAngleDeg = 0.0;
        hasOriginPose = false;

        var originDef = FindOriginDefForResult(result, config);
        if (originDef != null)
        {
            if (originDef.WorldPosition.X != 0 || originDef.WorldPosition.Y != 0)
            {
                originTeach = new Point2d(originDef.WorldPosition.X, originDef.WorldPosition.Y);
            }
            else if (originDef.TemplateRoi.Width > 0 && originDef.TemplateRoi.Height > 0)
            {
                originTeach = new Point2d(originDef.TemplateRoi.X + originDef.TemplateRoi.Width / 2.0, originDef.TemplateRoi.Y + originDef.TemplateRoi.Height / 2.0);
            }
            else if (originDef.SearchRoi.Width > 0 && originDef.SearchRoi.Height > 0)
            {
                originTeach = new Point2d(originDef.SearchRoi.X + originDef.SearchRoi.Width / 2.0, originDef.SearchRoi.Y + originDef.SearchRoi.Height / 2.0);
            }
        }

        if (result.Origin != null && (result.Origin.MatchRect.Width > 0 || result.Origin.Position.X != 0 || result.Origin.Position.Y != 0))
        {
            var mr = result.Origin.MatchRect;
            originFound = (mr.Width > 0 && mr.Height > 0)
                ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                : result.Origin.Position;
            originAngleDeg = result.Origin.AngleDeg;
            hasOriginPose = true;
        }
    }

    private static void DrawFailedRoiBox(
        List<OverlayItem> dst,
        Roi teachRoi,
        string label,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        var transformed = TransformRoiByOriginPose(teachRoi, hasOriginPose, originTeach, originFound, originAngleDeg);
        dst.Add(new OverlayRectItem
        {
            X = transformed.X,
            Y = transformed.Y,
            Width = transformed.Width,
            Height = transformed.Height,
            Angle = transformed.Angle,
            Stroke = RedBrush,
            StrokeThickness = 2.5,
            Label = label
        });
    }

    private static Roi TransformRoiByOriginPose(
        Roi teachRoi,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        if (!hasOriginPose || teachRoi.Width <= 0 || teachRoi.Height <= 0)
        {
            return teachRoi;
        }

        var centerTeach = new Point2d(teachRoi.X + teachRoi.Width / 2.0, teachRoi.Y + teachRoi.Height / 2.0);
        var centerFound = TransformPose(centerTeach, originTeach, originFound, originAngleDeg);
        return new Roi
        {
            X = (int)Math.Round(centerFound.X - teachRoi.Width / 2.0),
            Y = (int)Math.Round(centerFound.Y - teachRoi.Height / 2.0),
            Width = teachRoi.Width,
            Height = teachRoi.Height,
            Angle = teachRoi.Angle + originAngleDeg
        };
    }

    private static bool TryGetTransformedRoiTopLeft(
        Roi? teachRoi,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        out double x,
        out double y)
    {
        if (teachRoi == null || teachRoi.Width <= 0 || teachRoi.Height <= 0)
        {
            x = 0;
            y = 0;
            return false;
        }

        if (hasOriginPose)
        {
            var topLeft = TransformPose(new Point2d(teachRoi.X, teachRoi.Y), originTeach, originFound, originAngleDeg);
            x = topLeft.X + 4;
            y = topLeft.Y + 4;
        }
        else
        {
            x = teachRoi.X + 4;
            y = teachRoi.Y + 4;
        }
        return true;
    }

    private static Point2d Rotate(Point2d p, Point2d origin, double angleDeg)
    {
        if (Math.Abs(angleDeg) < 1e-6)
        {
            return p;
        }

        double a = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(a);
        double sin = Math.Sin(a);
        double dx = p.X - origin.X;
        double dy = p.Y - origin.Y;
        return new Point2d(dx * cos - dy * sin + origin.X, dx * sin + dy * cos + origin.Y);
    }

    private static Point2d TransformPose(Point2d p, Point2d originTeach, Point2d originFound, double angleDeg)
    {
        var pr = Rotate(p, originTeach, angleDeg);
        return new Point2d(pr.X + (originFound.X - originTeach.X), pr.Y + (originFound.Y - originTeach.Y));
    }

    private static void DrawRotatedAxes(
        List<OverlayItem> dst,
        double cx,
        double cy,
        double halfW,
        double halfH,
        double angleDeg,
        Brush stroke,
        double thickness)
    {
        if (Math.Abs(angleDeg) > 1e-4)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            var hx = new Point2d(halfW * cos, halfW * sin);
            var hy = new Point2d(-halfH * sin, halfH * cos);
            dst.Add(new OverlayLineItem { X1 = cx - hx.X, Y1 = cy - hx.Y, X2 = cx + hx.X, Y2 = cy + hx.Y, Stroke = stroke, StrokeThickness = thickness, Label = string.Empty });
            dst.Add(new OverlayLineItem { X1 = cx - hy.X, Y1 = cy - hy.Y, X2 = cx + hy.X, Y2 = cy + hy.Y, Stroke = stroke, StrokeThickness = thickness, Label = string.Empty });
        }
        else
        {
            dst.Add(new OverlayLineItem { X1 = cx - halfW, Y1 = cy, X2 = cx + halfW, Y2 = cy, Stroke = stroke, StrokeThickness = thickness, Label = string.Empty });
            dst.Add(new OverlayLineItem { X1 = cx, Y1 = cy - halfH, X2 = cx, Y2 = cy + halfH, Stroke = stroke, StrokeThickness = thickness, Label = string.Empty });
        }
    }

    private static void DrawMeasurementSegment(
        List<OverlayItem> dst,
        Point2d a,
        Point2d b,
        Brush stroke,
        double thickness,
        string label)
    {
        dst.Add(new OverlayLineItem
        {
            X1 = a.X,
            Y1 = a.Y,
            X2 = b.X,
            Y2 = b.Y,
            Stroke = stroke,
            StrokeThickness = thickness,
            Label = label
        });
        dst.Add(new OverlayPointItem { X = a.X, Y = a.Y, Radius = 3.0, Stroke = stroke, Fill = stroke, Label = string.Empty });
        dst.Add(new OverlayPointItem { X = b.X, Y = b.Y, Radius = 3.0, Stroke = stroke, Fill = stroke, Label = string.Empty });
    }

    private static void AddCross(List<OverlayItem> dst, double cx, double cy, double size, Brush stroke, double strokeThickness)
    {
        double s = Math.Max(1.0, size);
        dst.Add(new OverlayLineItem { X1 = cx - s, Y1 = cy, X2 = cx + s, Y2 = cy, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });
        dst.Add(new OverlayLineItem { X1 = cx, Y1 = cy - s, X2 = cx, Y2 = cy + s, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });
    }

    private static void AddCircle(List<OverlayItem> dst, double cx, double cy, double radius, Brush stroke, double strokeThickness)
    {
        if (radius <= 0.0) return;
        const int steps = 72;
        double prevX = cx + radius;
        double prevY = cy;
        for (int i = 1; i <= steps; i++)
        {
            double a = 2.0 * Math.PI * i / steps;
            double x = cx + Math.Cos(a) * radius;
            double y = cy + Math.Sin(a) * radius;
            dst.Add(new OverlayLineItem { X1 = prevX, Y1 = prevY, X2 = x, Y2 = y, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });
            prevX = x;
            prevY = y;
        }
    }

    private static void AddAngleArc(
        List<OverlayItem> dst,
        double cx,
        double cy,
        double ax,
        double ay,
        double bx,
        double by,
        double radius,
        Brush stroke)
    {
        double a0 = Math.Atan2(ay, ax);
        double a1 = Math.Atan2(by, bx);
        double d = a1 - a0;
        while (d <= -Math.PI) d += 2 * Math.PI;
        while (d > Math.PI) d -= 2 * Math.PI;
        int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(d) / (Math.PI / 18.0)), 4, 36);
        double prevX = cx + Math.Cos(a0) * radius;
        double prevY = cy + Math.Sin(a0) * radius;
        for (int i = 1; i <= steps; i++)
        {
            double aa = a0 + d * i / steps;
            double x = cx + Math.Cos(aa) * radius;
            double y = cy + Math.Sin(aa) * radius;
            dst.Add(new OverlayLineItem { X1 = prevX, Y1 = prevY, X2 = x, Y2 = y, Stroke = stroke, StrokeThickness = 2.0, Label = string.Empty });
            prevX = x;
            prevY = y;
        }
    }

    private static bool TryClipInfiniteLineToImage(
        System.Windows.Point p,
        System.Windows.Point dir,
        int width,
        int height,
        out System.Windows.Point p1,
        out System.Windows.Point p2)
    {
        p1 = default;
        p2 = default;
        double dx = dir.X;
        double dy = dir.Y;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9)
        {
            return false;
        }

        var ts = new List<double>(4);
        if (Math.Abs(dx) > 1e-9)
        {
            double t = (0.0 - p.X) / dx;
            double y = p.Y + t * dy;
            if (y >= 0 && y <= height) ts.Add(t);

            t = (width - p.X) / dx;
            y = p.Y + t * dy;
            if (y >= 0 && y <= height) ts.Add(t);
        }

        if (Math.Abs(dy) > 1e-9)
        {
            double t = (0.0 - p.Y) / dy;
            double x = p.X + t * dx;
            if (x >= 0 && x <= width) ts.Add(t);

            t = (height - p.Y) / dy;
            x = p.X + t * dx;
            if (x >= 0 && x <= width) ts.Add(t);
        }

        if (ts.Count < 2)
        {
            return false;
        }

        ts.Sort();
        double t1 = ts[0];
        double t2 = ts[^1];
        p1 = new System.Windows.Point(p.X + t1 * dx, p.Y + t1 * dy);
        p2 = new System.Windows.Point(p.X + t2 * dx, p.Y + t2 * dy);
        return true;
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
}
