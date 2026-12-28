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

public static partial class RecentSlotOverlayBuilder
{
    private static void RenderBlobDetections(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        string unitStr,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.BlobDetections == null)
        {
            return;
        }

        foreach (var b in result.BlobDetections)
        {
            if (b.Pass)
            {
                continue;
            }

            var bDef = config?.BlobDetections?.FirstOrDefault(x => string.Equals(x.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var stroke = RedBrush;
            const double blobThick = 2.8;

            int blobCount = b.Blobs?.Count ?? 0;
            if (blobCount > 0 && b.Blobs != null)
            {
                int n = Math.Min(blobCount, MaxBlobDrawCount);
                for (int i = 0; i < n; i++)
                {
                    var bi = b.Blobs[i];
                    var br = bi.BoundingBox;
                    if (br.Width > 0 && br.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = br.X,
                            Y = br.Y,
                            Width = br.Width,
                            Height = br.Height,
                            Angle = bi.Angle,
                            Stroke = stroke,
                            StrokeThickness = blobThick,
                            Label = string.Empty
                        });
                    }
                    else
                    {
                        AddCross(dst, bi.Centroid.X, bi.Centroid.Y, 8.0, stroke, blobThick);
                    }
                }

                if (b.MeasuredMinDistance.HasValue
                    && b.MinDistBlobAIndex.HasValue && b.MinDistBlobBIndex.HasValue
                    && b.MinDistBlobAIndex.Value >= 0 && b.MinDistBlobAIndex.Value < blobCount
                    && b.MinDistBlobBIndex.Value >= 0 && b.MinDistBlobBIndex.Value < blobCount
                    && bDef is { MinBlobDistance: > 0 }
                    && b.MeasuredMinDistance.Value < bDef.MinBlobDistance)
                {
                    var biA = b.Blobs[b.MinDistBlobAIndex.Value];
                    var biB = b.Blobs[b.MinDistBlobBIndex.Value];
                    DrawMeasurementSegment(dst, biA.Centroid, biB.Centroid, RedBrush, 2.5,
                        $"{b.MeasuredMinDistance.Value:0.##} {unitStr}");
                }
            }
            else if (bDef?.InspectRoi is { Width: > 0, Height: > 0 } inspectRoi)
            {
                DrawFailedRoiBox(dst, inspectRoi, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            double maxArea = b.Blobs is { Count: > 0 } ? b.Blobs.Max(bi => bi.Area) : 0.0;
            string label = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} ({1:0}px)", b.Name, Math.Max(0.0, maxArea));

            if (TryGetTransformedRoiTopLeft(bDef?.InspectRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, stroke, lx, ly);
            }
            else if (blobCount > 0 && b.Blobs != null)
            {
                var first = b.Blobs[0];
                addNotice(label, stroke, first.BoundingBox.X, Math.Max(4, first.BoundingBox.Y - 16));
            }
            else
            {
                addNotice(label, stroke, null, null);
            }
        }
    }

    private static void RenderSurfaceCompares(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.SurfaceCompares == null)
        {
            return;
        }

        foreach (var sc in result.SurfaceCompares)
        {
            if (sc.Pass)
            {
                continue;
            }

            var scDef = config?.SurfaceCompares?.FirstOrDefault(x => string.Equals(x.Name, sc.Name, StringComparison.OrdinalIgnoreCase));
            var stroke = RedBrush;
            const double defectThick = 2.8;

            int defectCount = sc.Defects?.Count ?? 0;
            if (defectCount > 0 && sc.Defects != null)
            {
                int n = Math.Min(defectCount, MaxSurfaceDefectDrawCount);
                for (int i = 0; i < n; i++)
                {
                    var d = sc.Defects[i];
                    var r = d.BoundingBox;
                    if (r.Width > 0 && r.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = r.X,
                            Y = r.Y,
                            Width = r.Width,
                            Height = r.Height,
                            Angle = d.Angle,
                            Stroke = stroke,
                            StrokeThickness = defectThick,
                            Label = string.Empty
                        });
                    }
                    else
                    {
                        AddCross(dst, d.Centroid.X, d.Centroid.Y, 8.0, stroke, defectThick);
                    }
                }
            }

            Roi? effectiveRoi = scDef?.InspectRoi is { Width: > 0, Height: > 0 } ir
                ? ir
                : (scDef?.TemplateRoi is { Width: > 0, Height: > 0 } tr ? tr : null);

            if (defectCount == 0 && effectiveRoi != null)
            {
                DrawFailedRoiBox(dst, effectiveRoi, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            double maxArea = sc.MaxArea > 0
                ? sc.MaxArea
                : (sc.Defects is { Count: > 0 } ? sc.Defects.Max(d => d.Area) : 0.0);
            string label = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} ({1:0}px)", sc.Name, Math.Max(0.0, maxArea));

            if (TryGetTransformedRoiTopLeft(effectiveRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, stroke, lx, ly);
            }
            else if (defectCount > 0 && sc.Defects != null)
            {
                var first = sc.Defects[0];
                addNotice(label, stroke, first.BoundingBox.X, Math.Max(4, first.BoundingBox.Y - 16));
            }
            else
            {
                addNotice(label, stroke, null, null);
            }
        }
    }

    private static void RenderContourCompares(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.ContourCompares == null)
        {
            return;
        }

        foreach (var cc in result.ContourCompares)
        {
            var ccDef = config?.ContourCompares?.FirstOrDefault(x => string.Equals(x.Name, cc.Name, StringComparison.OrdinalIgnoreCase));
            var stroke = cc.Pass ? LimeBrush : RedBrush;
            string status = cc.Pass ? "OK" : "NG";

            var tplList = cc.TemplateContours ?? (cc.TemplateContour != null ? new List<List<Point2d>> { cc.TemplateContour } : null);
            if (tplList != null)
            {
                foreach (var c in tplList)
                {
                    if (c.Count > 1)
                    {
                        dst.Add(new OverlayPolylineItem
                        {
                            Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                            IsClosed = true,
                            Stroke = GoldBrush,
                            StrokeThickness = 1.0,
                            Label = string.Empty
                        });
                    }
                }
            }

            if (cc.PassSegments != null)
            {
                foreach (var seg in cc.PassSegments)
                {
                    if (seg.Points.Count > 1)
                    {
                        dst.Add(new OverlayPolylineItem
                        {
                            Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                            IsClosed = seg.IsClosed,
                            Stroke = LimeBrush,
                            StrokeThickness = 1.8,
                            Label = string.Empty
                        });
                    }
                }
            }
            else if (cc.PassContours != null)
            {
                foreach (var c in cc.PassContours)
                {
                    if (c.Count > 1)
                    {
                        dst.Add(new OverlayPolylineItem
                        {
                            Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                            IsClosed = true,
                            Stroke = LimeBrush,
                            StrokeThickness = 1.8,
                            Label = string.Empty
                        });
                    }
                }
            }

            bool hasFailContours = false;
            if (cc.FailSegments != null)
            {
                foreach (var seg in cc.FailSegments)
                {
                    if (seg.Points.Count > 1)
                    {
                        hasFailContours = true;
                        dst.Add(new OverlayPolylineItem
                        {
                            Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                            IsClosed = seg.IsClosed,
                            Stroke = RedBrush,
                            StrokeThickness = 3.0,
                            Label = string.Empty
                        });
                    }
                }
            }
            else if (cc.FailContours != null)
            {
                foreach (var c in cc.FailContours)
                {
                    if (c.Count > 1)
                    {
                        hasFailContours = true;
                        dst.Add(new OverlayPolylineItem
                        {
                            Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                            IsClosed = false,
                            Stroke = RedBrush,
                            StrokeThickness = 2.8,
                            Label = string.Empty
                        });
                    }
                }
            }

            Roi? effectiveRoi = ccDef?.InspectRoi is { Width: > 0, Height: > 0 } ir
                ? ir
                : (ccDef?.TemplateRoi is { Width: > 0, Height: > 0 } tr ? tr : null);

            if (!cc.Pass && !hasFailContours && effectiveRoi != null)
            {
                DrawFailedRoiBox(dst, effectiveRoi, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            string label = $"{cc.Name} [{status}]: Score={cc.MatchScore:0.###}, MaxDist={cc.MaxDistancePx:0.##}px";
            if (TryGetTransformedRoiTopLeft(effectiveRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, stroke, lx, ly);
            }
            else
            {
                addNotice(label, stroke, null, null);
            }
        }
    }

    private static void RenderCodeDetections(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg)
    {
        foreach (var cdt in result.CodeDetections)
        {
            if (cdt.Found)
            {
                var stroke = cdt.Pass ? LimeBrush : RedBrush;
                if (cdt.BoundingBox.Width > 0 && cdt.BoundingBox.Height > 0)
                {
                    dst.Add(new OverlayRectItem
                    {
                        X = cdt.BoundingBox.X,
                        Y = cdt.BoundingBox.Y,
                        Width = cdt.BoundingBox.Width,
                        Height = cdt.BoundingBox.Height,
                        Angle = cdt.Angle,
                        Stroke = stroke,
                        StrokeThickness = cdt.Pass ? 2.0 : 2.5,
                        Label = $"{cdt.Name}: {cdt.Text}{(cdt.Pass ? "" : " [NG]")}"
                    });
                }
            }
            else
            {
                var def = config?.CodeDetections?.FirstOrDefault(x => string.Equals(x.Name, cdt.Name, StringComparison.OrdinalIgnoreCase));
                if (def?.SearchRoi is { Width: > 0, Height: > 0 } sr)
                {
                    DrawFailedRoiBox(dst, sr, $"{cdt.Name} [NG]: Không đọc được mã", hasOriginPose, originTeach, originFound, originAngleDeg);
                }
            }
        }
    }

    private static void RenderOcrs(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.Ocrs == null)
        {
            return;
        }

        foreach (var ocr in result.Ocrs)
        {
            var ocrDef = config?.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, ocr.Name, StringComparison.OrdinalIgnoreCase));
            var statusBrush = ocr.Pass ? LimeBrush : RedBrush;

            if (ocr.Found && ocr.BoundingBoxes is { Count: > 0 })
            {
                var charBrush = ocr.Pass ? GoldBrush : OrangeRedBrush;
                double charThick = ocr.Pass ? 1.5 : 1.8;
                foreach (var b in ocr.BoundingBoxes)
                {
                    if (b.Width > 0 && b.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = b.X,
                            Y = b.Y,
                            Width = b.Width,
                            Height = b.Height,
                            Angle = ocr.Angle,
                            Stroke = charBrush,
                            StrokeThickness = charThick,
                            Label = string.Empty
                        });
                    }
                }
            }

            if (!ocr.Pass && ocrDef?.SearchRoi is { Width: > 0, Height: > 0 } srFail)
            {
                DrawFailedRoiBox(dst, srFail, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            string label = ocr.Found
                ? $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0}) [{(ocr.Pass ? "OK" : "NG")}]"
                : $"{ocr.Name} [NG]: {(string.IsNullOrWhiteSpace(ocr.Message) ? "Không tìm thấy ký tự" : ocr.Message)}";

            if (TryGetTransformedRoiTopLeft(ocrDef?.SearchRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, statusBrush, lx, ly);
            }
            else
            {
                addNotice(label, statusBrush, null, null);
            }
        }
    }

    private static void RenderColorDiffs(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.ColorDiffs == null)
        {
            return;
        }

        foreach (var cd in result.ColorDiffs)
        {
            var cdDef = config?.ColorDiffs?.FirstOrDefault(x => string.Equals(x.Name, cd.Name, StringComparison.OrdinalIgnoreCase));
            var stroke = cd.Pass ? LimeBrush : RedBrush;

            if (!cd.Pass && cdDef?.InspectRoi is { Width: > 0, Height: > 0 } srFail)
            {
                DrawFailedRoiBox(dst, srFail, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            string label = cd.Pass
                ? $"{cd.Name} [OK]: ΔE={cd.DeltaE:F2}"
                : $"{cd.Name} [NG]: ΔE={cd.DeltaE:F2} (L={cd.MeasuredL:F1}, a={cd.MeasuredA:F1}, b={cd.MeasuredB:F1})";

            if (TryGetTransformedRoiTopLeft(cdDef?.InspectRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, stroke, lx, ly);
            }
            else
            {
                addNotice(label, stroke, null, null);
            }
        }
    }

    private static void RenderObjectCountings(
        InspectionResult result,
        VisionConfig? config,
        List<OverlayItem> dst,
        bool hasOriginPose,
        Point2d originTeach,
        Point2d originFound,
        double originAngleDeg,
        Action<string, Brush, double?, double?> addNotice)
    {
        if (result.ObjectCountings == null)
        {
            return;
        }

        foreach (var oc in result.ObjectCountings)
        {
            var ocDef = config?.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, oc.Name, StringComparison.OrdinalIgnoreCase));
            var strokeColor = oc.Pass ? LimeGreenBrush : RedBrush;
            string status = oc.Pass ? "OK" : "NG";

            int objCount = oc.Objects?.Count ?? 0;
            if (objCount > 0 && oc.Objects != null)
            {
                for (int i = 0; i < objCount; i++)
                {
                    var obj = oc.Objects[i];
                    var bb = obj.BoundingBox;
                    if (bb.Width > 0 && bb.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = bb.X,
                            Y = bb.Y,
                            Width = bb.Width,
                            Height = bb.Height,
                            Angle = obj.Angle,
                            Stroke = strokeColor,
                            StrokeThickness = oc.Pass ? 2.0 : 2.5,
                            Label = $"#{i + 1} ({obj.Score:P0}, {obj.Angle:0.#}°)"
                        });

                        double arrowLen = Math.Max(8.0, Math.Min(bb.Width, bb.Height) * 0.35);
                        double rad = obj.Angle * Math.PI / 180.0;
                        dst.Add(new OverlayLineItem
                        {
                            X1 = obj.Center.X,
                            Y1 = obj.Center.Y,
                            X2 = obj.Center.X + arrowLen * Math.Cos(rad),
                            Y2 = obj.Center.Y + arrowLen * Math.Sin(rad),
                            Stroke = Brushes.Gold,
                            StrokeThickness = 2.0
                        });
                    }

                    dst.Add(new OverlayPointItem
                    {
                        X = obj.Center.X,
                        Y = obj.Center.Y,
                        Radius = 3.0,
                        Stroke = strokeColor,
                        Fill = strokeColor,
                        Label = string.Empty
                    });
                }
            }
            else if (!oc.Pass && ocDef?.SearchRoi is { Width: > 0, Height: > 0 } srFail)
            {
                DrawFailedRoiBox(dst, srFail, string.Empty, hasOriginPose, originTeach, originFound, originAngleDeg);
            }

            string label = $"{oc.Name} [{status}]: {oc.Count} (Spec: {oc.NominalCount} ±{oc.Tolerance})";
            if (TryGetTransformedRoiTopLeft(ocDef?.SearchRoi, hasOriginPose, originTeach, originFound, originAngleDeg, out double lx, out double ly))
            {
                addNotice(label, strokeColor, lx, ly);
            }
            else
            {
                addNotice(label, strokeColor, null, null);
            }
        }
    }

    private static void RenderDefects(InspectionResult result, List<OverlayItem> dst)
    {
        if (result.Defects?.Defects == null || result.Defects.Defects.Count == 0)
        {
            return;
        }

        foreach (var d in result.Defects.Defects)
        {
            var r = d.BoundingBox;
            if (r.Width > 0 && r.Height > 0)
            {
                dst.Add(new OverlayRectItem
                {
                    X = r.X,
                    Y = r.Y,
                    Width = r.Width,
                    Height = r.Height,
                    Stroke = RedBrush,
                    StrokeThickness = 2.5,
                    Label = $"{d.Type} ({d.Area:0})"
                });
            }
        }
    }

    private static void RenderCreateGeometries(InspectionResult result, List<OverlayItem> dst)
    {
        if (result.CreatePoints != null)
        {
            foreach (var cp in result.CreatePoints)
            {
                if (!cp.Success) continue;
                AddCross(dst, cp.X, cp.Y, 12.0, LimeGreenBrush, 2.0);
                AddCircle(dst, cp.X, cp.Y, 5.0, LimeGreenBrush, 1.5);
                dst.Add(new OverlayPointItem { X = cp.X, Y = cp.Y, Radius = 2.0, Stroke = LimeGreenBrush, Label = cp.Name });
            }
        }

        if (result.CreateLines != null)
        {
            foreach (var cl in result.CreateLines)
            {
                if (!cl.Success) continue;
                dst.Add(new OverlayLineItem { X1 = cl.X1, Y1 = cl.Y1, X2 = cl.X2, Y2 = cl.Y2, Stroke = LimeGreenBrush, StrokeThickness = 2.2, Label = $"{cl.Name} (L={cl.Length:F1}px)" });
            }
        }

        if (result.CreateRects != null)
        {
            foreach (var cr in result.CreateRects)
            {
                if (!cr.Success) continue;
                dst.Add(new OverlayRectItem
                {
                    X = (int)Math.Round(cr.TopLeftX),
                    Y = (int)Math.Round(cr.TopLeftY),
                    Width = (int)Math.Round(cr.Width),
                    Height = (int)Math.Round(cr.Height),
                    Angle = cr.Angle,
                    Stroke = LimeGreenBrush,
                    StrokeThickness = 2.0,
                    Label = $"{cr.Name} ({cr.Width:F1}x{cr.Height:F1})"
                });
            }
        }

        if (result.CreateCircles != null)
        {
            foreach (var cc in result.CreateCircles)
            {
                if (!cc.Success) continue;
                AddCircle(dst, cc.CenterX, cc.CenterY, cc.Radius, LimeGreenBrush, 2.2);
                AddCross(dst, cc.CenterX, cc.CenterY, 12.0, LimeGreenBrush, 1.5);
                dst.Add(new OverlayPointItem { X = cc.CenterX, Y = cc.CenterY, Radius = 2.0, Stroke = LimeGreenBrush, Label = cc.Name });
            }
        }
    }

    private static void RenderConditions(InspectionResult result, Action<string, Brush, double?, double?> addNotice)
    {
        foreach (var c in result.Conditions)
        {
            string okText = c.Pass ? "OK" : "NG";
            string errSuffix = string.IsNullOrWhiteSpace(c.Error) ? string.Empty : $" ({c.Error})";
            addNotice($"{c.Name}: {okText}{errSuffix}", c.Pass ? LimeBrush : RedBrush, null, null);
        }
    }

    private static void RenderTextNodes(InspectionResult result, VisionConfig? config, List<OverlayItem> dst)
    {
        if (config?.TextNodes == null || config.TextNodes.Count == 0)
        {
            return;
        }

        Dictionary<string, ConditionEvaluator.Variable>? vars = null;
        try { vars = ConditionEvaluator.BuildVariableMap(result, config); } catch { vars = null; }

        foreach (var t in config.TextNodes)
        {
            if (t == null || string.IsNullOrWhiteSpace(t.Name)) continue;

            string text = ToolEditorViewModel.EvaluateTextTemplate(t.Text ?? string.Empty, vars);
            Brush brush = ToolEditorViewModel.TryParseHexBrush(t.DefaultColor) ?? WhiteBrush;
            if (vars != null && t.Conditions != null)
            {
                foreach (var c in t.Conditions)
                {
                    if (c == null || string.IsNullOrWhiteSpace(c.Expression)) continue;
                    try
                    {
                        if (ConditionEvaluator.Evaluate(c.Expression, vars))
                        {
                            brush = ToolEditorViewModel.TryParseHexBrush(c.Color) ?? brush;
                            break;
                        }
                    }
                    catch { }
                }
            }

            dst.Add(new OverlayTextItem { X = t.X, Y = t.Y, Text = text, Foreground = brush, Background = TextBgBrush });
        }
    }
}
