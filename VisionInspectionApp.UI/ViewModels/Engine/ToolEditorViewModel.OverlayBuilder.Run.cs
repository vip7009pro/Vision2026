using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.Services.Camera.Drivers;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        private InspectionResult? ActiveOverlayRun => _lastRun;

        private void BuildFinalOverlayFromRunWithConfig(InspectionResult run, List<OverlayItem> dst)
        {
            if (!ShowResultOverlay)
            {
                return;
            }

            BuildFinalOverlayFromRunWithConfigCore(
                run,
                dst,
                showRois: ShowRoisInSelectedPreview && ShowRoisInFinalPreview,
                includeLiveFallback: true,
                imageWidth: _lastPreviewImageWidth,
                imageHeight: _lastPreviewImageHeight);
        }

        private void BuildFinalOverlayFromRunWithConfigCore(
            InspectionResult run,
            List<OverlayItem> dst,
            bool showRois,
            bool includeLiveFallback,
            int imageWidth,
            int imageHeight)
        {
            BuildFinalOverlayFromRun(run, dst, _config, showRois);

            GetOriginPose(out var originTeach, out var originFound, out var originAngleDeg);
            if (_config?.SegmentLineDistances != null && _config.SegmentLineDistances.Count > 0)
            {
                if (includeLiveFallback)
                {
                    // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh thay vì clone thêm 60MB mỗi lần.
                    var snap = AcquireSnapshotForOverlay(out var ownsSnap);
                    try
                    {
                        if (snap is not null && !snap.IsDisposed && !snap.Empty())
                        {
                            foreach (var sld in _config.SegmentLineDistances)
                            {
                                RenderSegmentLineDistanceOverlay(sld, snap, run, dst, originTeach, originFound, originAngleDeg);
                            }
                        }
                    }
                    finally
                    {
                        if (ownsSnap) snap?.Dispose();
                    }
                }
                else
                {
                    foreach (var sld in _config.SegmentLineDistances)
                    {
                        RenderSegmentLineDistanceOverlay(sld, null, run, dst, originTeach, originFound, originAngleDeg);
                    }
                }
            }

            // Angle overlays need image bounds for full infinite-line rendering.
            if (imageWidth > 0 && imageHeight > 0)
            {
                foreach (var a in run.Angles)
                {
                    if (double.IsNaN(a.ValueDeg) || !a.Found)
                    {
                        continue;
                    }
    
                    var ip = new System.Windows.Point(a.Intersection.X, a.Intersection.Y);
                    var aDir = new System.Windows.Point(a.ADir.X, a.ADir.Y);
                    var bDir = new System.Windows.Point(a.BDir.X, a.BDir.Y);
                    if (TryClipInfiniteLineToImage(ip, aDir, imageWidth, imageHeight, out var a1, out var a2))
                    {
                        dst.Add(new OverlayLineItem { X1 = a1.X, Y1 = a1.Y, X2 = a2.X, Y2 = a2.Y, Stroke = Brushes.MediumPurple, Label = a.LineA });
                    }
    
                    if (TryClipInfiniteLineToImage(ip, bDir, imageWidth, imageHeight, out var b1, out var b2))
                    {
                        dst.Add(new OverlayLineItem { X1 = b1.X, Y1 = b1.Y, X2 = b2.X, Y2 = b2.Y, Stroke = Brushes.Gold, Label = a.LineB });
                    }
    
                    AddAngleArc(dst, a.Intersection.X, a.Intersection.Y, a.ADir.X, a.ADir.Y, a.BDir.X, a.BDir.Y, radius: 35.0, stroke: a.Pass ? Brushes.Lime : Brushes.Red);
                    dst.Add(new OverlayPointItem { X = a.Intersection.X, Y = a.Intersection.Y, Radius = 3.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });
                }
            }
    
            if (!includeLiveFallback)
            {
                return;
            }

            // Live Fallback for Lines not found in run
            if (_config.Lines != null && _config.Lines.Count > 0)
            {
                // ✅ PHASE 2: chỉ lấy snapshot 1 LẦN cho cả vòng lặp (trước đây clone 60MB mỗi line chưa found).
                Mat? fbLineSnap = null;
                var ownsLineSnap = false;
                try
                {
                    foreach (var lDef in _config.Lines)
                    {
                        if (lDef.SearchRoi.Width <= 0 || lDef.SearchRoi.Height <= 0) continue;
                        var rLine = run.Lines.FirstOrDefault(x => string.Equals(x.Name, lDef.Name, StringComparison.OrdinalIgnoreCase));
                        if (rLine is null || !rLine.Found)
                        {
                            if (fbLineSnap is null || fbLineSnap.IsDisposed || fbLineSnap.Empty())
                            {
                                fbLineSnap = AcquireSnapshotForOverlay(out ownsLineSnap);
                            }
                            if (fbLineSnap is not null && !fbLineSnap.IsDisposed && !fbLineSnap.Empty())
                            {
                                var lineNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, lDef.Name, StringComparison.OrdinalIgnoreCase));
                                using var matForLine = lineNode != null ? ResolveToolPreprocessForPreview(fbLineSnap, lineNode) : fbLineSnap.Clone();
                                var det = _lineDetector.DetectLongestLine(matForLine, lDef.SearchRoi, lDef.Canny1, lDef.Canny2, lDef.HoughThreshold, lDef.MinLineLength, lDef.MaxLineGap, originTeach, originFound, originAngleDeg);
                                if (det.Found)
                                {
                                    dst.Add(new OverlayLineItem { X1 = det.P1.X, Y1 = det.P1.Y, X2 = det.P2.X, Y2 = det.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = lDef.Name });
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (ownsLineSnap) fbLineSnap?.Dispose();
                }
            }

            // Live Fallback for Calipers not found in run
            if (_config.Calipers != null && _config.Calipers.Count > 0)
            {
                // ✅ PHASE 2: chỉ lấy snapshot 1 LẦN cho cả vòng lặp.
                Mat? fbCalSnap = null;
                var ownsCalSnap = false;
                try
                {
                    foreach (var cDef in _config.Calipers)
                    {
                        if (cDef.SearchRoi.Width <= 0 || cDef.SearchRoi.Height <= 0) continue;
                        var rCal = run.Calipers.FirstOrDefault(x => string.Equals(x.Name, cDef.Name, StringComparison.OrdinalIgnoreCase));
                        if (rCal is null || !rCal.Found)
                        {
                            if (fbCalSnap is null || fbCalSnap.IsDisposed || fbCalSnap.Empty())
                            {
                                fbCalSnap = AcquireSnapshotForOverlay(out ownsCalSnap);
                            }
                            if (fbCalSnap is not null && !fbCalSnap.IsDisposed && !fbCalSnap.Empty())
                            {
                                var calNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, cDef.Name, StringComparison.OrdinalIgnoreCase));
                                using var matForCal = calNode != null ? ResolveToolPreprocessForPreview(fbCalSnap, calNode) : fbCalSnap.Clone();
                                var det = CaliperDetector.Detect(matForCal, cDef, originTeach, originFound, originAngleDeg);
                                if (det.Found)
                                {
                                    dst.Add(new OverlayLineItem { X1 = det.LineP1.X, Y1 = det.LineP1.Y, X2 = det.LineP2.X, Y2 = det.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = cDef.Name });
                                    if (det.Points is not null && det.Points.Count > 0)
                                    {
                                        var step = Math.Max(1, det.Points.Count / 80);
                                        for (var i = 0; i < det.Points.Count; i += step)
                                        {
                                            var p = det.Points[i];
                                            dst.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 3.0, Stroke = Brushes.Gold, Fill = Brushes.Gold, Label = string.Empty });
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (ownsCalSnap) fbCalSnap?.Dispose();
                }
            }
        }

        private void BuildOverlayForNodeFromRunWithConfig(ToolGraphNodeViewModel node, InspectionResult run, List<OverlayItem> dst)
        {
            if (node is null || !ShowResultOverlay)
            {
                return;
            }

            if (string.Equals(node.Type, "ResultView", StringComparison.OrdinalIgnoreCase))
            {
                BuildFinalOverlayFromRunWithConfig(run, dst);
                return;
            }

            BuildOverlayForNodeFromRun(node, run, dst);
            if (_config is null)
            {
                return;
            }
    
            if (string.Equals(node.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is null || def.InspectRoi.Width <= 0 || def.InspectRoi.Height <= 0)
                {
                    return;
                }
    
                var r = run.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null)
                {
                    return;
                }
    
                var strokeColor = r.Pass ? Brushes.LimeGreen : Brushes.Crimson;

                if (r.Blobs is null || r.Blobs.Count == 0)
                {
                    return;
                }
    
                var n = Math.Min(r.Blobs.Count, MaxBlobOverlayCount);
                for (var i = 0; i < n; i++)
                {
                    var bi = r.Blobs[i];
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
                            Stroke = strokeColor,
                            Label = string.Empty
                        });
                    }
    
                    dst.Add(new OverlayPointItem { X = bi.Centroid.X, Y = bi.Centroid.Y, Radius = 3.0, Stroke = strokeColor, Label = string.Empty });
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is null || def.InspectRoi.Width <= 0 || def.InspectRoi.Height <= 0)
                {
                    return;
                }
    
                var r = run.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null)
                {
                    return;
                }
    
                var stroke = r.Pass ? Brushes.Lime : Brushes.Red;
                var status = r.Pass ? "OK" : "NG";
                GetOriginPose(out var scOriginTeach, out var scOriginFound, out var scOriginAngle);
                var scLabelPos = TransformPose(new Point2d(def.InspectRoi.X, def.InspectRoi.Y), scOriginTeach, scOriginFound, scOriginAngle);
                dst.Add(new OverlayPointItem { X = scLabelPos.X + 2, Y = scLabelPos.Y + 2, Radius = 1.0, Stroke = stroke, Label = $"{def.Name} [{status}]: S\u1ed1 l\u1ed7i: {r.Count}, S.L\u1edbn nh\u1ea5t: {r.MaxArea:0}" });
                if (r.Defects is null || r.Defects.Count == 0)
                {
                    return;
                }
    
                var n = Math.Min(r.Defects.Count, MaxBlobOverlayCount);
                for (var i = 0; i < n; i++)
                {
                    var d = r.Defects[i];
                    var br = d.BoundingBox;
                    if (br.Width > 0 && br.Height > 0)
                    {
                        dst.Add(new OverlayRectItem { X = br.X, Y = br.Y, Width = br.Width, Height = br.Height, Stroke = stroke, StrokeThickness = 2.0, Angle = d.Angle, // Thicker boxes for better visibility
     Label = string.Empty });
                    }
                }
    
                if (r.Defects.Count > MaxBlobOverlayCount)
                {
                    dst.Add(new OverlayPointItem { X = scLabelPos.X + 2, Y = scLabelPos.Y + 16, Radius = 1.0, Stroke = stroke, Label = $"+{r.Defects.Count - MaxBlobOverlayCount}" });
                    return;
                }
            }

            if (string.Equals(node.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is null || def.InspectRoi.Width <= 0 || def.InspectRoi.Height <= 0) return;

                var r = run.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null) return;

                var stroke = r.Pass ? Brushes.Lime : Brushes.Red;
                var status = r.Pass ? "OK" : "NG";
                GetOriginPose(out var ccOriginTeach, out var ccOriginFound, out var ccOriginAngle);
                var ccLabelPos = TransformPose(new Point2d(def.InspectRoi.X, def.InspectRoi.Y), ccOriginTeach, ccOriginFound, ccOriginAngle);
                dst.Add(new OverlayPointItem { X = ccLabelPos.X + 2, Y = ccLabelPos.Y + 2, Radius = 1.0, Stroke = stroke, Label = $"{def.Name} [{status}]: Score: {r.MatchScore:0.####}, MaxDist: {r.MaxDistancePx:0.##}px" });
                return;
            }

            if (string.Equals(node.Type, "CreatePoint", StringComparison.OrdinalIgnoreCase))
            {
                var cp = run.CreatePoints?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cp is not null && cp.Success)
                {
                    if (ShowRoisInSelectedPreview)
                    {
                        dst.Add(CreateRotatedRoi(new Roi { X = (int)cp.X - 10, Y = (int)cp.Y - 10, Width = 20, Height = 20 }, Brushes.LimeGreen, $"{cp.Name} Point ({cp.X:F1}, {cp.Y:F1})"));
                    }
                    AddCross(dst, cp.X, cp.Y, 20, Brushes.LimeGreen, 2.0);
                    AddCircle(dst, cp.X, cp.Y, 6, Brushes.LimeGreen, 1.5);
                }
                else
                {
                    var cpDef = _config.CreatePoints?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (cpDef is not null)
                    {
                        var pts = GetCurrentPointsMap();
                        var res = GeometryCreationProcessor.EvaluateCreatePoint(cpDef, pts);
                        if (ShowRoisInSelectedPreview)
                        {
                            dst.Add(CreateRotatedRoi(new Roi { X = (int)res.X - 10, Y = (int)res.Y - 10, Width = 20, Height = 20 }, Brushes.LimeGreen, $"{cpDef.Name} Point ({res.X:F1}, {res.Y:F1})"));
                        }
                        AddCross(dst, res.X, res.Y, 20, Brushes.LimeGreen, 2.0);
                        AddCircle(dst, res.X, res.Y, 6, Brushes.LimeGreen, 1.5);
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "CreateLine", StringComparison.OrdinalIgnoreCase))
            {
                var cl = run.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cl is not null && cl.Success)
                {
                    if (ShowRoisInSelectedPreview)
                    {
                        double minX = Math.Min(cl.X1, cl.X2);
                        double minY = Math.Min(cl.Y1, cl.Y2);
                        double w = Math.Max(10, Math.Abs(cl.X2 - cl.X1));
                        double h = Math.Max(10, Math.Abs(cl.Y2 - cl.Y1));
                        dst.Add(CreateRotatedRoi(new Roi { X = (int)minX, Y = (int)minY, Width = (int)w, Height = (int)h, Angle = cl.Angle }, Brushes.LimeGreen, $"{cl.Name} Line"));
                    }
                    dst.Add(new OverlayLineItem { X1 = cl.X1, Y1 = cl.Y1, X2 = cl.X2, Y2 = cl.Y2, Stroke = Brushes.LimeGreen, StrokeThickness = 2.5, Label = $"{cl.Name} (L={cl.Length:F1}px)" });
                    AddCross(dst, cl.X1, cl.Y1, 10, Brushes.LimeGreen, 1.5);
                    AddCross(dst, cl.X2, cl.Y2, 10, Brushes.LimeGreen, 1.5);
                }
                else
                {
                    var clDef = _config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (clDef is not null)
                    {
                        var pts = GetCurrentPointsMap();
                        var res = GeometryCreationProcessor.EvaluateCreateLine(clDef, pts);
                        if (ShowRoisInSelectedPreview)
                        {
                            double minX = Math.Min(res.X1, res.X2);
                            double minY = Math.Min(res.Y1, res.Y2);
                            double w = Math.Max(10, Math.Abs(res.X2 - res.X1));
                            double h = Math.Max(10, Math.Abs(res.Y2 - res.Y1));
                            dst.Add(CreateRotatedRoi(new Roi { X = (int)minX, Y = (int)minY, Width = (int)w, Height = (int)h, Angle = res.Angle }, Brushes.LimeGreen, $"{clDef.Name} Line"));
                        }
                        dst.Add(new OverlayLineItem { X1 = res.X1, Y1 = res.Y1, X2 = res.X2, Y2 = res.Y2, Stroke = Brushes.LimeGreen, StrokeThickness = 2.5, Label = $"{clDef.Name} (L={res.Length:F1}px)" });
                        AddCross(dst, res.X1, res.Y1, 10, Brushes.LimeGreen, 1.5);
                        AddCross(dst, res.X2, res.Y2, 10, Brushes.LimeGreen, 1.5);
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "CreateRect", StringComparison.OrdinalIgnoreCase))
            {
                var cr = run.CreateRects?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cr is not null && cr.Success)
                {
                    if (ShowRoisInSelectedPreview)
                    {
                        dst.Add(CreateRotatedRoi(new Roi { X = (int)cr.TopLeftX, Y = (int)cr.TopLeftY, Width = (int)cr.Width, Height = (int)cr.Height, Angle = cr.Angle }, Brushes.LimeGreen, $"{cr.Name} ROI"));
                    }
                    dst.Add(new OverlayRectItem { X = (int)cr.TopLeftX, Y = (int)cr.TopLeftY, Width = (int)cr.Width, Height = (int)cr.Height, Angle = cr.Angle, Stroke = Brushes.LimeGreen, StrokeThickness = 2.0, Label = $"{cr.Name} Rect ({cr.Width:F1}x{cr.Height:F1})" });
                    AddCross(dst, cr.X, cr.Y, 12, Brushes.LimeGreen, 1.5);
                }
                else
                {
                    var crDef = _config.CreateRects?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (crDef is not null)
                    {
                        var pts = GetCurrentPointsMap();
                        var res = GeometryCreationProcessor.EvaluateCreateRect(crDef, pts);
                        if (ShowRoisInSelectedPreview)
                        {
                            dst.Add(CreateRotatedRoi(new Roi { X = (int)res.TopLeftX, Y = (int)res.TopLeftY, Width = (int)res.Width, Height = (int)res.Height, Angle = res.Angle }, Brushes.LimeGreen, $"{crDef.Name} ROI"));
                        }
                        dst.Add(new OverlayRectItem { X = (int)res.TopLeftX, Y = (int)res.TopLeftY, Width = (int)res.Width, Height = (int)res.Height, Angle = res.Angle, Stroke = Brushes.LimeGreen, StrokeThickness = 2.0, Label = $"{crDef.Name} Rect ({res.Width:F1}x{res.Height:F1})" });
                        AddCross(dst, res.X, res.Y, 12, Brushes.LimeGreen, 1.5);
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "CreateCircle", StringComparison.OrdinalIgnoreCase))
            {
                var cc = run.CreateCircles?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cc is not null && cc.Success)
                {
                    if (ShowRoisInSelectedPreview)
                    {
                        int r = (int)cc.Radius;
                        dst.Add(CreateRotatedRoi(new Roi { X = (int)cc.CenterX - r, Y = (int)cc.CenterY - r, Width = r * 2, Height = r * 2 }, Brushes.LimeGreen, $"{cc.Name} Circle"));
                    }
                    AddCircle(dst, cc.CenterX, cc.CenterY, cc.Radius, Brushes.LimeGreen, 2.5);
                    AddCross(dst, cc.CenterX, cc.CenterY, 15, Brushes.LimeGreen, 1.5);
                }
                else
                {
                    var ccDef = _config.CreateCircles?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (ccDef is not null)
                    {
                        var pts = GetCurrentPointsMap();
                        var res = GeometryCreationProcessor.EvaluateCreateCircle(ccDef, pts);
                        if (ShowRoisInSelectedPreview)
                        {
                            int r = (int)res.Radius;
                            dst.Add(CreateRotatedRoi(new Roi { X = (int)res.CenterX - r, Y = (int)res.CenterY - r, Width = r * 2, Height = r * 2 }, Brushes.LimeGreen, $"{ccDef.Name} Circle"));
                        }
                        AddCircle(dst, res.CenterX, res.CenterY, res.Radius, Brushes.LimeGreen, 2.5);
                        AddCross(dst, res.CenterX, res.CenterY, 15, Brushes.LimeGreen, 1.5);
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null && ShowRoisInSelectedPreview && def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(def.SearchRoi, Brushes.Lime, $"{def.Name} C"));
                }

                var cdt = run.CodeDetections?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cdt is not null && cdt.Found && cdt.BoundingBox.Width > 0 && cdt.BoundingBox.Height > 0)
                {
                    var bb = cdt.BoundingBox;
                    dst.Add(new OverlayRectItem
                    {
                        X = bb.X,
                        Y = bb.Y,
                        Width = bb.Width,
                        Height = bb.Height,
                        Angle = cdt.Angle,
                        Stroke = Brushes.Lime,
                        Label = $"{cdt.Name}: {cdt.Text}"
                    });
                }
                return;
            }

            if (string.Equals(node.Type, "OCR", StringComparison.OrdinalIgnoreCase))
            {
                var def = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (def is not null && ShowRoisInSelectedPreview && def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(def.SearchRoi, Brushes.MediumSpringGreen, $"{def.Name} OCR"));
                }

                var ocr = run.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ocr is not null && ocr.Found)
                {
                    var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                    if (ocr.BoundingBoxes != null)
                    {
                        foreach (var b in ocr.BoundingBoxes)
                        {
                            if (b.Width <= 0 || b.Height <= 0) continue;
                            dst.Add(new OverlayRectItem
                            {
                                X = b.X,
                                Y = b.Y,
                                Width = b.Width,
                                Height = b.Height,
                                Angle = ocr.Angle,
                                Stroke = Brushes.Yellow,
                                Label = ""
                            });
                        }
                    }

                    string label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})";
                    if (ocr.BoundingBox.Width > 0 && ocr.BoundingBox.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = ocr.BoundingBox.X,
                            Y = ocr.BoundingBox.Y,
                            Width = ocr.BoundingBox.Width,
                            Height = ocr.BoundingBox.Height,
                            Angle = ocr.Angle,
                            Stroke = brush,
                            Label = label
                        });
                    }
                    else if (def != null && def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                    {
                        dst.Add(CreateRotatedRoiWithPose(def.SearchRoi, brush, label));
                    }
                }
                else if (ocr is not null && !ocr.Found && def != null && def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(def.SearchRoi, Brushes.OrangeRed, $"{ocr.Name}: NG"));
                }
                return;
            }
        }

        private static void BuildFinalOverlayFromRun(InspectionResult run, List<OverlayItem> dst, VisionConfig? config, bool showRois = true)
        {
            if (run.Origin is not null)
            {
                var mr = run.Origin.MatchRect;
                if (mr.Width > 0 && mr.Height > 0)
                {
                    var cx = mr.X + mr.Width / 2.0;
                    var cy = mr.Y + mr.Height / 2.0;
                    var angleDeg = run.Origin.AngleDeg;
                    var a = angleDeg * Math.PI / 180.0;
                    var cos = Math.Cos(a);
                    var sin = Math.Sin(a);
                    var hw = mr.Width / 2.0;
                    var hh = mr.Height / 2.0;
                    var hx = new Point2d(hw * cos, hw * sin);
                    var hy = new Point2d(-hh * sin, hh * cos);
                    var cp1 = new Point2d(cx - hx.X, cy - hx.Y);
                    var cp2 = new Point2d(cx + hx.X, cy + hx.Y);
                    var cp3 = new Point2d(cx - hy.X, cy - hy.Y);
                    var cp4 = new Point2d(cx + hy.X, cy + hy.Y);
                    dst.Add(new OverlayLineItem { X1 = cp1.X, Y1 = cp1.Y, X2 = cp2.X, Y2 = cp2.Y, Stroke = run.Origin.Pass ? Brushes.Lime : Brushes.Red });
                    dst.Add(new OverlayLineItem { X1 = cp3.X, Y1 = cp3.Y, X2 = cp4.X, Y2 = cp4.Y, Stroke = run.Origin.Pass ? Brushes.Lime : Brushes.Red });
                }
    
                dst.Add(new OverlayPointItem { X = mr.Width > 0 && mr.Height > 0 ? mr.X + mr.Width / 2.0 : run.Origin.Position.X, Y = mr.Width > 0 && mr.Height > 0 ? mr.Y + mr.Height / 2.0 : run.Origin.Position.Y, Stroke = run.Origin.Pass ? Brushes.Lime : Brushes.Red, Label = $"Origin: {run.Origin.Score:0.00}" });
            }
    
            foreach (var p in run.Points)
            {
                var mr = p.MatchRect;
                if (mr.Width > 0 && mr.Height > 0)
                {
                    var cx = p.Position.X;
                    var cy = p.Position.Y;
                    var halfW = mr.Width / 2.0;
                    var halfH = mr.Height / 2.0;
                    if (Math.Abs(p.AngleDeg) > 1e-4)
                    {
                        var rad = p.AngleDeg * Math.PI / 180.0;
                        var cos = Math.Cos(rad);
                        var sin = Math.Sin(rad);
    
                        var hx = new OpenCvSharp.Point2d(halfW * cos, halfW * sin);
                        var hy = new OpenCvSharp.Point2d(-halfH * sin, halfH * cos);
    
                        dst.Add(new OverlayLineItem { X1 = cx - hx.X, Y1 = cy - hx.Y, X2 = cx + hx.X, Y2 = cy + hx.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                        dst.Add(new OverlayLineItem { X1 = cx - hy.X, Y1 = cy - hy.Y, X2 = cx + hy.X, Y2 = cy + hy.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                    }
                    else
                    {
                        dst.Add(new OverlayLineItem { X1 = cx - halfW, Y1 = cy, X2 = cx + halfW, Y2 = cy, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                        dst.Add(new OverlayLineItem { X1 = cx, Y1 = cy - halfH, X2 = cx, Y2 = cy + halfH, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                    }
                }
    
                dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, Label = p.Name });
            }
    
            var distanceAnchorMap = new System.Collections.Generic.Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in run.Points)
            {
                distanceAnchorMap[p.Name] = p.Position;
            }
    
            foreach (var c in run.CircleFinders)
            {
                if (c.Found)
                {
                    distanceAnchorMap[c.Name] = c.Center;
                }
            }
    
            foreach (var d in run.Diameters)
            {
                if (d.Found)
                {
                    distanceAnchorMap[d.Name] = d.Center;
                }
            }
    
            foreach (var l in run.Lines)
            {
                if (!l.Found)
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = l.P1.X, Y1 = l.P1.Y, X2 = l.P2.X, Y2 = l.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = l.Name });
            }
    
            var isCalibrated = config is not null && config.PixelsPerMm > 0 && Math.Abs(config.PixelsPerMm - 1.0) > 1e-6;
            var unitStr = isCalibrated ? "mm" : "px";

            foreach (var lpd in run.LinePairDetections)
            {
                if (!lpd.Found)
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = lpd.L1P1.X, Y1 = lpd.L1P1.Y, X2 = lpd.L1P2.X, Y2 = lpd.L1P2.Y, Stroke = Brushes.MediumPurple, Label = lpd.Name });
                dst.Add(new OverlayLineItem { X1 = lpd.L2P1.X, Y1 = lpd.L2P1.Y, X2 = lpd.L2P2.X, Y2 = lpd.L2P2.Y, Stroke = Brushes.MediumPurple, Label = string.Empty });
                dst.Add(new OverlayLineItem { X1 = lpd.ClosestA.X, Y1 = lpd.ClosestA.Y, X2 = lpd.ClosestB.X, Y2 = lpd.ClosestB.Y, Stroke = lpd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{lpd.Name}: {lpd.Value:0.###} {unitStr}" });
            }
    
            foreach (var epd in run.EdgePairDetections)
            {
                if (!epd.Found || double.IsNaN(epd.Value))
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = epd.L1P1.X, Y1 = epd.L1P1.Y, X2 = epd.L1P2.X, Y2 = epd.L1P2.Y, Stroke = Brushes.MediumPurple, Label = $"{epd.Name} E1" });
                dst.Add(new OverlayLineItem { X1 = epd.L2P1.X, Y1 = epd.L2P1.Y, X2 = epd.L2P2.X, Y2 = epd.L2P2.Y, Stroke = Brushes.MediumPurple, Label = $"{epd.Name} E2" });
                dst.Add(new OverlayLineItem { X1 = epd.ClosestA.X, Y1 = epd.ClosestA.Y, X2 = epd.ClosestB.X, Y2 = epd.ClosestB.Y, Stroke = epd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{epd.Name}: {epd.Value:0.###} {unitStr}" });
            }
    
            foreach (var ep in run.EdgePairs)
            {
                if (!ep.Found || double.IsNaN(ep.Value))
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = ep.L1P1.X, Y1 = ep.L1P1.Y, X2 = ep.L1P2.X, Y2 = ep.L1P2.Y, Stroke = Brushes.MediumPurple, Label = ep.RefA });
                dst.Add(new OverlayLineItem { X1 = ep.L2P1.X, Y1 = ep.L2P1.Y, X2 = ep.L2P2.X, Y2 = ep.L2P2.Y, Stroke = Brushes.MediumPurple, Label = ep.RefB });
                dst.Add(new OverlayLineItem { X1 = ep.ClosestA.X, Y1 = ep.ClosestA.Y, X2 = ep.ClosestB.X, Y2 = ep.ClosestB.Y, Stroke = ep.Pass ? Brushes.Lime : Brushes.Red, Label = $"{ep.Name}: {ep.Value:0.###} {unitStr}" });
            }
    
            foreach (var cal in run.Calipers)
            {
                if (!cal.Found)
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = cal.LineP1.X, Y1 = cal.LineP1.Y, X2 = cal.LineP2.X, Y2 = cal.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = cal.Name });
                if (cal.Points is not null && cal.Points.Count > 0)
                {
                    var step = Math.Max(1, cal.Points.Count / 80);
                    for (var i = 0; i < cal.Points.Count; i += step)
                    {
                        var p = cal.Points[i];
                        dst.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 3.0, Stroke = Brushes.Gold, Fill = Brushes.Gold, Label = string.Empty });
                    }
                }
            }
    
            foreach (var cdt in run.CodeDetections)
            {
                if (!cdt.Found)
                {
                    var cdtDef = config?.CodeDetections?.FirstOrDefault(x => string.Equals(x.Name, cdt.Name, StringComparison.OrdinalIgnoreCase));
                    if (cdtDef is not null && cdtDef.SearchRoi.Width > 0 && cdtDef.SearchRoi.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = cdtDef.SearchRoi.X,
                            Y = cdtDef.SearchRoi.Y,
                            Width = cdtDef.SearchRoi.Width,
                            Height = cdtDef.SearchRoi.Height,
                            Angle = cdtDef.SearchRoi.Angle,
                            Stroke = Brushes.Crimson,
                            Label = $"{cdt.Name}: NG (Not Found)"
                        });
                    }
                    continue;
                }
    
                var bb = cdt.BoundingBox;
                if (bb.Width > 0 && bb.Height > 0)
                {
                    var strokeBrush = cdt.Pass ? Brushes.Lime : Brushes.Crimson;
                    dst.Add(new OverlayRectItem
                    {
                        X = bb.X,
                        Y = bb.Y,
                        Width = bb.Width,
                        Height = bb.Height,
                        Angle = cdt.Angle,
                        Stroke = strokeBrush,
                        Label = $"{cdt.Name}: {cdt.Text}{(cdt.Pass ? "" : " [NG]")}"
                    });
                }
            }

            if (run.Ocrs != null)
            {
                foreach (var ocr in run.Ocrs)
                {
                    if (!ocr.Found) continue;
                    var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                    if (ocr.BoundingBoxes != null)
                    {
                        foreach (var b in ocr.BoundingBoxes)
                        {
                            if (b.Width <= 0 || b.Height <= 0) continue;
                            dst.Add(new OverlayRectItem
                            {
                                X = b.X,
                                Y = b.Y,
                                Width = b.Width,
                                Height = b.Height,
                                Angle = ocr.Angle,
                                Stroke = Brushes.Yellow,
                                Label = ""
                            });
                        }
                    }

                    string label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})";
                    if (ocr.BoundingBox.Width > 0 && ocr.BoundingBox.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = ocr.BoundingBox.X,
                            Y = ocr.BoundingBox.Y,
                            Width = ocr.BoundingBox.Width,
                            Height = ocr.BoundingBox.Height,
                            Angle = ocr.Angle,
                            Stroke = brush,
                            Label = label
                        });
                    }
                    else
                    {
                        var ocrDef = config?.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, ocr.Name, StringComparison.OrdinalIgnoreCase));
                        if (ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                        {
                            dst.Add(new OverlayRectItem
                            {
                                X = ocrDef.SearchRoi.X,
                                Y = ocrDef.SearchRoi.Y,
                                Width = ocrDef.SearchRoi.Width,
                                Height = ocrDef.SearchRoi.Height,
                                Angle = ocr.Angle,
                                Stroke = brush,
                                Label = label
                            });
                        }
                    }
                }
            }
    
            foreach (var d in run.Distances)
            {
                if (!distanceAnchorMap.TryGetValue(d.PointA, out var pa) || !distanceAnchorMap.TryGetValue(d.PointB, out var pb))
                {
                    continue;
                }
    
                dst.Add(new OverlayLineItem { X1 = pa.X, Y1 = pa.Y, X2 = pb.X, Y2 = pb.Y, Stroke = d.Pass ? Brushes.Lime : Brushes.Red, Label = $"{d.Name}: {d.Value:0.###} {unitStr}" });
            }
    
            foreach (var dd in run.LineToLineDistances)
            {
                dst.Add(new OverlayLineItem { X1 = dd.ClosestA.X, Y1 = dd.ClosestA.Y, X2 = dd.ClosestB.X, Y2 = dd.ClosestB.Y, Stroke = dd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {dd.Value:0.00} {unitStr}" });
            }
    
            foreach (var dd in run.PointToLineDistances)
            {
                dst.Add(new OverlayLineItem { X1 = dd.ClosestA.X, Y1 = dd.ClosestA.Y, X2 = dd.ClosestB.X, Y2 = dd.ClosestB.Y, Stroke = dd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {dd.Value:0.00} {unitStr}" });
            }
    
            // SegmentLineDistances are rendered with full input segments, target line, and distance line in BuildFinalOverlayFromRunWithConfig / RenderSegmentLineDistanceOverlay
    
            foreach (var c in run.CircleFinders)
            {
                if (!c.Found || c.RadiusPx <= 0)
                {
                    continue;
                }
    
                if (c.EdgePoints is not null && c.EdgePoints.Count > 0)
                {
                    for (var i = 0; i < c.EdgePoints.Count; i++)
                    {
                        var pt = c.EdgePoints[i];
                        var isInlier = c.InlierFlags is not null && i < c.InlierFlags.Count && c.InlierFlags[i];
                        var ptStroke = isInlier ? Brushes.Lime : Brushes.Red;
                        AddCross(dst, pt.X, pt.Y, size: 6.0, stroke: ptStroke, strokeThickness: 1.5);
                    }
                }
    
                AddCircle(dst, c.Center.X, c.Center.Y, c.RadiusPx, stroke: Brushes.Lime, strokeThickness: 2.0);
                AddCross(dst, c.Center.X, c.Center.Y, size: 10.0, stroke: Brushes.Lime, strokeThickness: 2.0);
                var rVal = (isCalibrated && config!.PixelsPerMm > 0) ? c.RadiusPx / config.PixelsPerMm : c.RadiusPx;
                dst.Add(new OverlayPointItem { X = c.Center.X, Y = c.Center.Y, Radius = 1.0, Stroke = Brushes.Lime, Label = $"{c.Name}: R={rVal:0.##} {unitStr}" });
            }
    
            foreach (var d in run.Diameters)
            {
                if (!d.Found || double.IsNaN(d.Value) || d.RadiusPx <= 0)
                {
                    continue;
                }
    
                var stroke = d.Pass ? Brushes.Lime : Brushes.Red;
                AddCircle(dst, d.Center.X, d.Center.Y, d.RadiusPx, stroke: stroke, strokeThickness: 2.0);
                AddCross(dst, d.Center.X, d.Center.Y, size: 12.0, stroke: stroke, strokeThickness: 2.0);
                dst.Add(new OverlayPointItem { X = d.Center.X, Y = d.Center.Y, Radius = 1.0, Stroke = stroke, Label = $"{d.Name}: {d.Value:0.###} mm" });
            }
    
            foreach (var a in run.Angles)
            {
                if (double.IsNaN(a.ValueDeg))
                {
                    continue;
                }
    
                if (!a.Found)
                {
                    dst.Add(new OverlayPointItem { X = 12, Y = 12, Radius = 1.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });
                    continue;
                }
    
                // In final overlay we may not know the current preview image size, so draw short rays.
                var len = 60.0;
                dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.ADir.X * len, Y2 = a.Intersection.Y + a.ADir.Y * len, Stroke = Brushes.MediumPurple, Label = a.LineA });
                dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.BDir.X * len, Y2 = a.Intersection.Y + a.BDir.Y * len, Stroke = Brushes.Gold, Label = a.LineB });
                AddAngleArc(dst, a.Intersection.X, a.Intersection.Y, a.ADir.X, a.ADir.Y, a.BDir.X, a.BDir.Y, radius: 35.0, stroke: a.Pass ? Brushes.Lime : Brushes.Red);
                dst.Add(new OverlayPointItem { X = a.Intersection.X, Y = a.Intersection.Y, Radius = 3.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });
            }
    
            if (run.SurfaceCompares is not null)
            {
                foreach (var sc in run.SurfaceCompares)
                {
                    var stroke = sc.Pass ? Brushes.Lime : Brushes.Red;
                    var defectThick = sc.Pass ? 2.0 : 2.8;
                    var status = sc.Pass ? "OK" : "NG";
                    if (sc.Defects is not null && sc.Defects.Count > 0)
                    {
                        var n = Math.Min(sc.Defects.Count, 300);
                        for (var i = 0; i < n; i++)
                        {
                            var d = sc.Defects[i];
                            var r = d.BoundingBox;
                            if (r.Width > 0 && r.Height > 0)
                            {
                                dst.Add(new OverlayRectItem { X = r.X, Y = r.Y, Width = r.Width, Height = r.Height, Stroke = stroke, StrokeThickness = defectThick, Angle = d.Angle, Label = string.Empty });
                            }
                        }
                    }

                    Roi? effectiveRoi = null;
                    if (config is not null)
                    {
                        var scDef = config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, sc.Name, StringComparison.OrdinalIgnoreCase));
                        if (scDef is not null)
                        {
                            effectiveRoi = (scDef.InspectRoi.Width > 0 && scDef.InspectRoi.Height > 0)
                                ? scDef.InspectRoi
                                : ((scDef.TemplateRoi.Width > 0 && scDef.TemplateRoi.Height > 0) ? scDef.TemplateRoi : null);
                        }
                    }

                    var lx = 12.0;
                    var ly = 12.0;
                    if (effectiveRoi is not null && config is not null)
                    {
                        Point2d centerTeach = new(effectiveRoi.X + effectiveRoi.Width / 2.0, effectiveRoi.Y + effectiveRoi.Height / 2.0);
                        Point2d topLeftPos;
                        if (run.Origin is not null)
                        {
                            Point2d originTeach;
                            if (config.Origin.WorldPosition.X != 0 || config.Origin.WorldPosition.Y != 0)
                            {
                                originTeach = new Point2d(config.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                            }
                            else if (config.Origin.TemplateRoi.Width > 0 && config.Origin.TemplateRoi.Height > 0)
                            {
                                originTeach = new Point2d(config.Origin.TemplateRoi.X + config.Origin.TemplateRoi.Width / 2.0, config.Origin.TemplateRoi.Y + config.Origin.TemplateRoi.Height / 2.0);
                            }
                            else
                            {
                                originTeach = new Point2d(config.Origin.SearchRoi.X + config.Origin.SearchRoi.Width / 2.0, config.Origin.SearchRoi.Y + config.Origin.SearchRoi.Height / 2.0);
                            }

                            var mr = run.Origin.MatchRect;
                            var originFound = (mr.Width > 0 && mr.Height > 0)
                                ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                                : run.Origin.Position;
                            topLeftPos = TransformPose(new Point2d(effectiveRoi.X, effectiveRoi.Y), originTeach, originFound, run.Origin.AngleDeg);
                            if (!sc.Pass && (sc.Defects is null || sc.Defects.Count == 0))
                            {
                                var centerFound = TransformPose(centerTeach, originTeach, originFound, run.Origin.AngleDeg);
                                dst.Add(new OverlayRectItem
                                {
                                    X = (int)Math.Round(centerFound.X - effectiveRoi.Width / 2.0),
                                    Y = (int)Math.Round(centerFound.Y - effectiveRoi.Height / 2.0),
                                    Width = effectiveRoi.Width,
                                    Height = effectiveRoi.Height,
                                    Angle = effectiveRoi.Angle + run.Origin.AngleDeg,
                                    Stroke = Brushes.Red,
                                    StrokeThickness = 2.5,
                                    Label = string.Empty
                                });
                            }
                        }
                        else
                        {
                            topLeftPos = new Point2d(effectiveRoi.X, effectiveRoi.Y);
                            if (!sc.Pass && (sc.Defects is null || sc.Defects.Count == 0))
                            {
                                dst.Add(new OverlayRectItem
                                {
                                    X = effectiveRoi.X,
                                    Y = effectiveRoi.Y,
                                    Width = effectiveRoi.Width,
                                    Height = effectiveRoi.Height,
                                    Angle = effectiveRoi.Angle,
                                    Stroke = Brushes.Red,
                                    StrokeThickness = 2.5,
                                    Label = string.Empty
                                });
                            }
                        }

                        lx = topLeftPos.X + 2;
                        ly = topLeftPos.Y + 2;
                    }
    
                    dst.Add(new OverlayPointItem { X = lx, Y = ly, Radius = 1.0, Stroke = stroke, Label = $"{sc.Name} [{status}]: S\u1ed1 l\u1ed7i: {sc.Count}, S.L\u1edbn nh\u1ea5t: {sc.MaxArea:0}" });
                }
            }

            if (run.ContourCompares is not null)
            {
                foreach (var cc in run.ContourCompares)
                {
                    var stroke = cc.Pass ? Brushes.Lime : Brushes.Red;
                    var status = cc.Pass ? "OK" : "NG";

                    var lx = 12.0;
                    var ly = 12.0;
                    if (config is not null)
                    {
                        var ccDef = config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, cc.Name, StringComparison.OrdinalIgnoreCase));
                        if (ccDef is not null && ccDef.InspectRoi.Width > 0 && ccDef.InspectRoi.Height > 0)
                        {
                            if (run.Origin is not null)
                            {
                                var originTeach = new Point2d(config.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                                var tr = TransformPose(new Point2d(ccDef.InspectRoi.X, ccDef.InspectRoi.Y), originTeach, run.Origin.Position, run.Origin.AngleDeg);
                                lx = tr.X + 2;
                                ly = tr.Y + 2;
                            }
                            else
                            {
                                lx = ccDef.InspectRoi.X + 2;
                                ly = ccDef.InspectRoi.Y + 2;
                            }
                        }
                    }

                    var tplList = cc.TemplateContours ?? (cc.TemplateContour is not null ? new List<List<Point2d>> { cc.TemplateContour } : null);
                    if (tplList is not null)
                    {
                        foreach (var c in tplList)
                        {
                            if (c.Count > 1)
                            {
                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                    IsClosed = true,
                                    Stroke = Brushes.Gold,
                                    StrokeThickness = 1.0,
                                    Label = string.Empty
                                });
                            }
                        }
                    }

                    if (cc.PassSegments is not null)
                    {
                        foreach (var seg in cc.PassSegments)
                        {
                            if (seg.Points.Count > 1)
                            {
                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                    IsClosed = seg.IsClosed,
                                    Stroke = Brushes.Lime,
                                    StrokeThickness = 1.8,
                                    Label = string.Empty
                                });
                            }
                        }
                    }
                    else if (cc.PassContours is not null)
                    {
                        foreach (var c in cc.PassContours)
                        {
                            if (c.Count > 1)
                            {
                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                    IsClosed = true,
                                    Stroke = Brushes.Lime,
                                    StrokeThickness = 1.8,
                                    Label = string.Empty
                                });
                            }
                        }
                    }

                    if (cc.FailSegments is not null)
                    {
                        foreach (var seg in cc.FailSegments)
                        {
                            if (seg.Points.Count > 1)
                            {
                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                    IsClosed = seg.IsClosed,
                                    Stroke = Brushes.Red,
                                    StrokeThickness = 2.8,
                                    Label = string.Empty
                                });
                            }
                        }
                    }
                    else if (cc.FailContours is not null)
                    {
                        foreach (var c in cc.FailContours)
                        {
                            if (c.Count > 1)
                            {
                                dst.Add(new OverlayPolylineItem
                                {
                                    Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                    IsClosed = false,
                                    Stroke = Brushes.Red,
                                    StrokeThickness = 2.0,
                                    Label = string.Empty
                                });
                            }
                        }
                    }

                    dst.Add(new OverlayPointItem { X = lx, Y = ly, Radius = 1.0, Stroke = stroke, Label = $"{cc.Name} [{status}]: Score: {cc.MatchScore:0.####}, MaxDist: {cc.MaxDistancePx:0.##}px" });
                }
            }

            var showRoisInFinal = showRois;

            if (run.CreatePoints is not null)
            {
                foreach (var cp in run.CreatePoints)
                {
                    if (!cp.Success) continue;
                    if (showRoisInFinal)
                    {
                        dst.Add(new OverlayRectItem { X = (int)cp.X - 10, Y = (int)cp.Y - 10, Width = 20, Height = 20, Stroke = Brushes.LimeGreen, StrokeThickness = 1.5, Label = $"{cp.Name} Point ({cp.X:F1}, {cp.Y:F1})" });
                    }
                    AddCross(dst, cp.X, cp.Y, 20, Brushes.LimeGreen, 2.0);
                    AddCircle(dst, cp.X, cp.Y, 6, Brushes.LimeGreen, 1.5);
                }
            }

            if (run.CreateLines is not null)
            {
                foreach (var cl in run.CreateLines)
                {
                    if (!cl.Success) continue;
                    if (showRoisInFinal)
                    {
                        double minX = Math.Min(cl.X1, cl.X2);
                        double minY = Math.Min(cl.Y1, cl.Y2);
                        double w = Math.Max(10, Math.Abs(cl.X2 - cl.X1));
                        double h = Math.Max(10, Math.Abs(cl.Y2 - cl.Y1));
                        dst.Add(new OverlayRectItem { X = (int)minX, Y = (int)minY, Width = (int)w, Height = (int)h, Angle = cl.Angle, Stroke = Brushes.LimeGreen, StrokeThickness = 1.5, Label = $"{cl.Name} Line" });
                    }
                    dst.Add(new OverlayLineItem { X1 = cl.X1, Y1 = cl.Y1, X2 = cl.X2, Y2 = cl.Y2, Stroke = Brushes.LimeGreen, StrokeThickness = 2.5, Label = $"{cl.Name} (L={cl.Length:F1}px)" });
                    AddCross(dst, cl.X1, cl.Y1, 10, Brushes.LimeGreen, 1.5);
                    AddCross(dst, cl.X2, cl.Y2, 10, Brushes.LimeGreen, 1.5);
                }
            }

            if (run.CreateRects is not null)
            {
                foreach (var cr in run.CreateRects)
                {
                    if (!cr.Success) continue;
                    dst.Add(new OverlayRectItem { X = (int)cr.TopLeftX, Y = (int)cr.TopLeftY, Width = (int)cr.Width, Height = (int)cr.Height, Angle = cr.Angle, Stroke = Brushes.LimeGreen, StrokeThickness = 2.0, Label = $"{cr.Name} Rect ({cr.Width:F1}x{cr.Height:F1})" });
                    AddCross(dst, cr.X, cr.Y, 12, Brushes.LimeGreen, 1.5);
                }
            }

            if (run.CreateCircles is not null)
            {
                foreach (var cc in run.CreateCircles)
                {
                    if (!cc.Success) continue;
                    if (showRoisInFinal)
                    {
                        int r = (int)cc.Radius;
                        dst.Add(new OverlayRectItem { X = (int)cc.CenterX - r, Y = (int)cc.CenterY - r, Width = r * 2, Height = r * 2, Stroke = Brushes.LimeGreen, StrokeThickness = 1.5, Label = $"{cc.Name} Circle" });
                    }
                    AddCircle(dst, cc.CenterX, cc.CenterY, cc.Radius, Brushes.LimeGreen, 2.5);
                    AddCross(dst, cc.CenterX, cc.CenterY, 15, Brushes.LimeGreen, 1.5);
                }
            }

            if (run.Conditions.Count > 0)
            {
                var y = 14.0;
                foreach (var c in run.Conditions)
                {
                    var okText = c.Pass ? "OK" : "NG";
                    dst.Add(new OverlayPointItem { X = 12, Y = y, Radius = 1.0, Stroke = c.Pass ? Brushes.Lime : Brushes.Red, Label = $"{c.Name}: {okText}" + (string.IsNullOrWhiteSpace(c.Error) ? string.Empty : $" ({c.Error})") });
                    y += 16.0;
                }
            }
    
            if (config is not null && config.TextNodes is not null && config.TextNodes.Count > 0)
            {
                Dictionary<string, ConditionEvaluator.Variable>? vars = null;
                try
                {
                    vars = ConditionEvaluator.BuildVariableMap(run, config);
                }
                catch
                {
                    vars = null;
                }
    
                foreach (var t in config.TextNodes)
                {
                    if (t is null || string.IsNullOrWhiteSpace(t.Name))
                    {
                        continue;
                    }
    
                    var text = EvaluateTextTemplate(t.Text ?? string.Empty, vars);
                    var brush = TryParseHexBrush(t.DefaultColor) ?? Brushes.White;
                    if (vars is not null && t.Conditions is not null)
                    {
                        foreach (var c in t.Conditions)
                        {
                            if (c is null || string.IsNullOrWhiteSpace(c.Expression))
                                continue;
                            try
                            {
                                if (ConditionEvaluator.Evaluate(c.Expression, vars))
                                {
                                    brush = TryParseHexBrush(c.Color) ?? brush;
                                    break;
                                }
                            }
                            catch
                            {
                            // ignore bad expressions
                            }
                        }
                    }
    
                    dst.Add(new OverlayTextItem { X = t.X, Y = t.Y, Text = text, Foreground = brush, Background = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)) });
                }
            }

            if (run.BlobDetections is not null)
            {
                foreach (var b in run.BlobDetections)
                {
                    var bDef = config?.BlobDetections?.FirstOrDefault(x => string.Equals(x.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                    var lx = 12.0;
                    var ly = 12.0;
                    if (bDef is not null && bDef.InspectRoi.Width > 0 && bDef.InspectRoi.Height > 0)
                    {
                        if (run.Origin is not null)
                        {
                            var originTeach = new Point2d(config!.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                            var tr = TransformPose(new Point2d(bDef.InspectRoi.X, bDef.InspectRoi.Y), originTeach, run.Origin.Position, run.Origin.AngleDeg);
                            lx = tr.X + 2;
                            ly = tr.Y + 2;
                        }
                        else
                        {
                            lx = bDef.InspectRoi.X + 2;
                            ly = bDef.InspectRoi.Y + 2;
                        }
                    }

                    var strokeColor = b.Pass ? Brushes.LimeGreen : Brushes.Crimson;
                    if (b.Blobs is not null && b.Blobs.Count > 0)
                    {
                        var n = Math.Min(b.Blobs.Count, 300);
                        for (var i = 0; i < n; i++)
                        {
                            var bi = b.Blobs[i];
                            var br = bi.BoundingBox;
                            var blobColor = (b.InvalidSizeBlobIndices != null && b.InvalidSizeBlobIndices.Contains(i)) ? Brushes.Crimson : strokeColor;
                            if (br.Width > 0 && br.Height > 0)
                            {
                                dst.Add(new OverlayRectItem
                                {
                                    X = br.X,
                                    Y = br.Y,
                                    Width = br.Width,
                                    Height = br.Height,
                                    Angle = bi.Angle,
                                    Stroke = blobColor,
                                    Label = string.Empty
                                });
                            }
                            dst.Add(new OverlayPointItem { X = bi.Centroid.X, Y = bi.Centroid.Y, Radius = 3.0, Stroke = blobColor, Label = string.Empty });
                        }

                        if (b.MeasuredMinDistance.HasValue &&
                            b.MinDistBlobAIndex.HasValue && b.MinDistBlobBIndex.HasValue &&
                            b.MinDistBlobAIndex.Value >= 0 && b.MinDistBlobAIndex.Value < b.Blobs.Count &&
                            b.MinDistBlobBIndex.Value >= 0 && b.MinDistBlobBIndex.Value < b.Blobs.Count &&
                            bDef is not null && bDef.MinBlobDistance > 0)
                        {
                            var biA = b.Blobs[b.MinDistBlobAIndex.Value];
                            var biB = b.Blobs[b.MinDistBlobBIndex.Value];
                            var lineBrush = b.MeasuredMinDistance.Value >= bDef.MinBlobDistance ? Brushes.LimeGreen : Brushes.Crimson;
                            var distUnit = (config is not null && config.PixelsPerMm > 0 && Math.Abs(config.PixelsPerMm - 1.0) > 1e-6) ? "mm" : "px";
                            dst.Add(new OverlayLineItem
                            {
                                X1 = biA.Centroid.X,
                                Y1 = biA.Centroid.Y,
                                X2 = biB.Centroid.X,
                                Y2 = biB.Centroid.Y,
                                Stroke = lineBrush,
                                StrokeThickness = 1.5,
                                Label = $"{b.MeasuredMinDistance.Value:0.##} {distUnit}"
                            });
                        }
                    }
                }
            }

            if (run.ColorDiffs is not null)
            {
                foreach (var cd in run.ColorDiffs)
                {
                    var stroke = cd.Pass ? Brushes.Lime : Brushes.Red;
                    var status = cd.Pass ? "OK" : "NG";
                    var cdDef = config?.ColorDiffs?.FirstOrDefault(x => string.Equals(x.Name, cd.Name, StringComparison.OrdinalIgnoreCase));
                    var lx = 12.0;
                    var ly = 12.0;
                    if (cdDef is not null && cdDef.InspectRoi.Width > 0 && cdDef.InspectRoi.Height > 0)
                    {
                        if (run.Origin is not null && run.Origin.Pass)
                        {
                            var originTeach = new Point2d(config!.Origin.WorldPosition.X, config.Origin.WorldPosition.Y);
                            if (originTeach.X == 0 && originTeach.Y == 0 && config.Origin.TemplateRoi.Width > 0)
                            {
                                originTeach = new Point2d(config.Origin.TemplateRoi.X + config.Origin.TemplateRoi.Width / 2.0, config.Origin.TemplateRoi.Y + config.Origin.TemplateRoi.Height / 2.0);
                            }
                            else if (originTeach.X == 0 && originTeach.Y == 0 && config.Origin.SearchRoi.Width > 0)
                            {
                                originTeach = new Point2d(config.Origin.SearchRoi.X + config.Origin.SearchRoi.Width / 2.0, config.Origin.SearchRoi.Y + config.Origin.SearchRoi.Height / 2.0);
                            }
                            var centerTeach = new Point2d(cdDef.InspectRoi.X + cdDef.InspectRoi.Width / 2.0, cdDef.InspectRoi.Y + cdDef.InspectRoi.Height / 2.0);
                            var centerFound = TransformPose(centerTeach, originTeach, run.Origin.Position, run.Origin.AngleDeg);
                            lx = centerFound.X - cdDef.InspectRoi.Width / 2.0 + 4;
                            ly = centerFound.Y - cdDef.InspectRoi.Height / 2.0 + 4;
                        }
                        else
                        {
                            lx = cdDef.InspectRoi.X + 4;
                            ly = cdDef.InspectRoi.Y + 4;
                        }
                    }

                    var text = $"{cd.Name} [{status}]: ΔE={cd.DeltaE:F2} (L={cd.MeasuredL:F1}, a={cd.MeasuredA:F1}, b={cd.MeasuredB:F1})";
                    dst.Add(new OverlayTextItem
                    {
                        X = lx,
                        Y = ly,
                        Text = text,
                        Foreground = stroke,
                        Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0))
                    });
                }
            }

            if (run.ObjectCountings is not null)
            {
                foreach (var oc in run.ObjectCountings)
                {
                    var ocDef = config?.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, oc.Name, StringComparison.OrdinalIgnoreCase));
                    var strokeColor = oc.Pass ? Brushes.LimeGreen : Brushes.Crimson;
                    var status = oc.Pass ? "OK" : "NG";

                    if (oc.Objects is not null)
                    {
                        for (var i = 0; i < oc.Objects.Count; i++)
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
                                    StrokeThickness = 2.0,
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
                                Label = string.Empty
                            });
                        }
                    }

                    var lx = 12.0;
                    var ly = 12.0;
                    if (ocDef is not null && ocDef.SearchRoi.Width > 0 && ocDef.SearchRoi.Height > 0)
                    {
                        lx = ocDef.SearchRoi.X + 4;
                        ly = ocDef.SearchRoi.Y + 4;
                    }

                    var text = $"{oc.Name} [{status}]: Đếm được: {oc.Count} (Spec: {oc.NominalCount} ±{oc.Tolerance})";
                    dst.Add(new OverlayTextItem
                    {
                        X = lx,
                        Y = ly,
                        Text = text,
                        Foreground = strokeColor,
                        Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0))
                    });
                }
            }
        }
    
        private void BuildOverlayForNodeFromRun(ToolGraphNodeViewModel node, InspectionResult run, List<OverlayItem> dst)
        {
            var isCalibrated = _config is not null && _config.PixelsPerMm > 0 && Math.Abs(_config.PixelsPerMm - 1.0) > 1e-6;
            var unitStr = isCalibrated ? "mm" : "px";

            if (IsOriginNodeType(node.Type))
            {
                var oriRes = run.GetOriginResult(node.RefName);
                if (oriRes is null)
                {
                    return;
                }
    
                var mr = oriRes.MatchRect;
                if (mr.Width > 0 && mr.Height > 0)
                {
                    var cx = mr.X + mr.Width / 2.0;
                    var cy = mr.Y + mr.Height / 2.0;
                    var angleDeg = oriRes.AngleDeg;
                    var a = angleDeg * Math.PI / 180.0;
                    var cos = Math.Cos(a);
                    var sin = Math.Sin(a);
                    var hw = mr.Width / 2.0;
                    var hh = mr.Height / 2.0;
                    var hx = new Point2d(hw * cos, hw * sin);
                    var hy = new Point2d(-hh * sin, hh * cos);
                    var cp1 = new Point2d(cx - hx.X, cy - hx.Y);
                    var cp2 = new Point2d(cx + hx.X, cy + hx.Y);
                    var cp3 = new Point2d(cx - hy.X, cy - hy.Y);
                    var cp4 = new Point2d(cx + hy.X, cy + hy.Y);
                    dst.Add(new OverlayLineItem { X1 = cp1.X, Y1 = cp1.Y, X2 = cp2.X, Y2 = cp2.Y, Stroke = oriRes.Pass ? Brushes.Lime : Brushes.Red });
                    dst.Add(new OverlayLineItem { X1 = cp3.X, Y1 = cp3.Y, X2 = cp4.X, Y2 = cp4.Y, Stroke = oriRes.Pass ? Brushes.Lime : Brushes.Red });
                }
    
                var oriLabelName = string.IsNullOrWhiteSpace(oriRes.Name) ? "Origin" : oriRes.Name;
                dst.Add(new OverlayPointItem { X = mr.Width > 0 && mr.Height > 0 ? mr.X + mr.Width / 2.0 : oriRes.Position.X, Y = mr.Width > 0 && mr.Height > 0 ? mr.Y + mr.Height / 2.0 : oriRes.Position.Y, Stroke = oriRes.Pass ? Brushes.Lime : Brushes.Red, Label = $"{oriLabelName}: {oriRes.Score:0.00}" });
                if (oriRes.FeaturePoints != null && oriRes.Pass)
                {
                    var ptBrush = Brushes.LawnGreen;
                    foreach (var fp in oriRes.FeaturePoints)
                    {
                        dst.Add(new OverlayPointItem { X = fp.X, Y = fp.Y, Radius = 1.0, Stroke = ptBrush, StrokeThickness = 1.0, Label = string.Empty });
                    }
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "Point", StringComparison.OrdinalIgnoreCase))
            {
                var p = run.Points.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (p is null)
                {
                    return;
                }
    
                var mr = p.MatchRect;
                if (mr.Width > 0 && mr.Height > 0)
                {
                    var cx = p.Position.X;
                    var cy = p.Position.Y;
                    var halfW = mr.Width / 2.0;
                    var halfH = mr.Height / 2.0;
                    if (Math.Abs(p.AngleDeg) > 1e-4)
                    {
                        var rad = p.AngleDeg * Math.PI / 180.0;
                        var cos = Math.Cos(rad);
                        var sin = Math.Sin(rad);

                        var hx = new OpenCvSharp.Point2d(halfW * cos, halfW * sin);
                        var hy = new OpenCvSharp.Point2d(-halfH * sin, halfH * cos);

                        dst.Add(new OverlayLineItem { X1 = cx - hx.X, Y1 = cy - hx.Y, X2 = cx + hx.X, Y2 = cy + hx.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                        dst.Add(new OverlayLineItem { X1 = cx - hy.X, Y1 = cy - hy.Y, X2 = cx + hy.X, Y2 = cy + hy.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                    }
                    else
                    {
                        dst.Add(new OverlayLineItem { X1 = cx - halfW, Y1 = cy, X2 = cx + halfW, Y2 = cy, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                        dst.Add(new OverlayLineItem { X1 = cx, Y1 = cy - halfH, X2 = cx, Y2 = cy + halfH, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red });
                    }
                }
    
                dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, Label = p.Name });
                if (p.FeaturePoints != null && p.Pass)
                {
                    var ptBrush = Brushes.DeepSkyBlue;
                    foreach (var fp in p.FeaturePoints)
                    {
                        dst.Add(new OverlayPointItem { X = fp.X, Y = fp.Y, Radius = 1.0, Stroke = ptBrush, StrokeThickness = 1.0, Label = string.Empty });
                    }
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "Line", StringComparison.OrdinalIgnoreCase))
            {
                var l = run.Lines.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (l is not null && l.Found)
                {
                    dst.Add(new OverlayLineItem { X1 = l.P1.X, Y1 = l.P1.Y, X2 = l.P2.X, Y2 = l.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = l.Name });
                }
                else
                {
                    var lDef = _config?.Lines.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (lDef is not null && lDef.SearchRoi.Width > 0 && lDef.SearchRoi.Height > 0)
                    {
                        // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh.
                        using var snapScope = AcquireSnapshotScope();
                        var snap = snapScope.Mat;
                        if (snap is not null && !snap.Empty())
                        {
                            using var processed = ResolveToolPreprocessForPreview(snap, node);
                            var det = _lineDetector.DetectLongestLine(processed, lDef.SearchRoi, lDef.Canny1, lDef.Canny2, lDef.HoughThreshold, lDef.MinLineLength, lDef.MaxLineGap);
                            if (det.Found)
                            {
                                dst.Add(new OverlayLineItem { X1 = det.P1.X, Y1 = det.P1.Y, X2 = det.P2.X, Y2 = det.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = lDef.Name });
                            }
                        }
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "Caliper", StringComparison.OrdinalIgnoreCase))
            {
                var r = run.Calipers.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is not null && r.Found)
                {
                    dst.Add(new OverlayLineItem { X1 = r.LineP1.X, Y1 = r.LineP1.Y, X2 = r.LineP2.X, Y2 = r.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = r.Name });
                    if (r.Points is not null && r.Points.Count > 0)
                    {
                        var n = Math.Min(r.Points.Count, 80);
                        for (var i = 0; i < n; i++)
                        {
                            var p = r.Points[i];
                            dst.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 3.0, Stroke = Brushes.Gold, Fill = Brushes.Gold, Label = string.Empty });
                        }
                    }
                }
                else
                {
                    var cDef = _config?.Calipers.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (cDef is not null && cDef.SearchRoi.Width > 0 && cDef.SearchRoi.Height > 0)
                    {
                        // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh.
                        using var snapScope = AcquireSnapshotScope();
                        var snap = snapScope.Mat;
                        if (snap is not null && !snap.Empty())
                        {
                            var hasOriginPose = run.Origin is not null && run.Origin.Pass && (run.Origin.MatchRect.Width > 0 || run.Origin.Position.X != 0 || run.Origin.Position.Y != 0);
                            var originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                                ? new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0)
                                : new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                            if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
                            {
                                originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                            }

                            var mr = run.Origin?.MatchRect ?? default;
                            var originFound = (mr.Width > 0 && mr.Height > 0)
                                ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                                : new OpenCvSharp.Point2d(run.Origin?.Position.X ?? originTeach.X, run.Origin?.Position.Y ?? originTeach.Y);
                            var angleDeg = hasOriginPose ? run.Origin!.AngleDeg : 0.0;

                            using var processed = ResolveToolPreprocessForPreview(snap, node);
                            var det = CaliperDetector.Detect(processed, cDef, originTeach, originFound, angleDeg);
                            if (det.Found)
                            {
                                dst.Add(new OverlayLineItem { X1 = det.LineP1.X, Y1 = det.LineP1.Y, X2 = det.LineP2.X, Y2 = det.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = cDef.Name });
                            }
                            if (det.Points is not null && det.Points.Count > 0)
                            {
                                var n = Math.Min(det.Points.Count, 80);
                                for (var i = 0; i < n; i++)
                                {
                                    var p = det.Points[i];
                                    dst.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 3.0, Stroke = Brushes.Gold, Fill = Brushes.Gold, Label = string.Empty });
                                }
                            }
                        }
                    }
                }
                return;
            }
    
            if (string.Equals(node.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase))
            {
                var r = run.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null || !r.Found || double.IsNaN(r.Value))
                {
                    return;
                }
    
                dst.Add(new OverlayLineItem { X1 = r.L1P1.X, Y1 = r.L1P1.Y, X2 = r.L1P2.X, Y2 = r.L1P2.Y, Stroke = Brushes.MediumPurple, Label = $"{r.Name} E1" });
                dst.Add(new OverlayLineItem { X1 = r.L2P1.X, Y1 = r.L2P1.Y, X2 = r.L2P2.X, Y2 = r.L2P2.Y, Stroke = Brushes.MediumPurple, Label = $"{r.Name} E2" });
                dst.Add(new OverlayLineItem { X1 = r.ClosestA.X, Y1 = r.ClosestA.Y, X2 = r.ClosestB.X, Y2 = r.ClosestB.Y, Stroke = r.Pass ? Brushes.Lime : Brushes.Red, Label = $"{r.Name}: {r.Value:0.###} {unitStr}" });
                return;
            }
    
            if (string.Equals(node.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
            {
                var c = run.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null || !c.Found || c.RadiusPx <= 0)
                {
                    return;
                }

                if (c.EdgePoints is not null && c.EdgePoints.Count > 0)
                {
                    for (var i = 0; i < c.EdgePoints.Count; i++)
                    {
                        var pt = c.EdgePoints[i];
                        var isInlier = c.InlierFlags is not null && i < c.InlierFlags.Count && c.InlierFlags[i];
                        var ptStroke = isInlier ? Brushes.Lime : Brushes.Red;
                        AddCross(dst, pt.X, pt.Y, size: 6.0, stroke: ptStroke, strokeThickness: 1.5);
                    }
                }

                AddCircle(dst, c.Center.X, c.Center.Y, c.RadiusPx, stroke: Brushes.Lime, strokeThickness: 2.0);
                AddCross(dst, c.Center.X, c.Center.Y, size: 12.0, stroke: Brushes.Lime, strokeThickness: 2.0);
                var rVal = (isCalibrated && _config!.PixelsPerMm > 0) ? c.RadiusPx / _config.PixelsPerMm : c.RadiusPx;
                dst.Add(new OverlayPointItem { X = c.Center.X, Y = c.Center.Y, Radius = 1.0, Stroke = Brushes.Lime, Label = $"{c.Name}: R={rVal:0.##} {unitStr}" });
                return;
            }
    
            if (string.Equals(node.Type, "Diameter", StringComparison.OrdinalIgnoreCase))
            {
                var d = run.Diameters.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (d is null || !d.Found || double.IsNaN(d.Value) || d.RadiusPx <= 0)
                {
                    return;
                }
    
                var stroke = d.Pass ? Brushes.Lime : Brushes.Red;
                AddCircle(dst, d.Center.X, d.Center.Y, d.RadiusPx, stroke: stroke, strokeThickness: 2.0);
                AddCross(dst, d.Center.X, d.Center.Y, size: 12.0, stroke: stroke, strokeThickness: 2.0);
                dst.Add(new OverlayPointItem { X = d.Center.X, Y = d.Center.Y, Radius = 1.0, Stroke = stroke, Label = $"{d.Name}: {d.Value:0.###} {unitStr}" });
                return;
            }
    
            if (string.Equals(node.Type, "Angle", StringComparison.OrdinalIgnoreCase))
            {
                var a = run.Angles.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (a is null || double.IsNaN(a.ValueDeg))
                {
                    return;
                }
    
                if (a.Found)
                {
                    if (_lastPreviewImageWidth > 0 && _lastPreviewImageHeight > 0)
                    {
                        var ip = new System.Windows.Point(a.Intersection.X, a.Intersection.Y);
                        var aDir = new System.Windows.Point(a.ADir.X, a.ADir.Y);
                        var bDir = new System.Windows.Point(a.BDir.X, a.BDir.Y);
                        if (TryClipInfiniteLineToImage(ip, aDir, _lastPreviewImageWidth, _lastPreviewImageHeight, out var a1, out var a2))
                        {
                            dst.Add(new OverlayLineItem { X1 = a1.X, Y1 = a1.Y, X2 = a2.X, Y2 = a2.Y, Stroke = Brushes.MediumPurple, Label = a.LineA });
                        }
                        else
                        {
                            var len = 60.0;
                            dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.ADir.X * len, Y2 = a.Intersection.Y + a.ADir.Y * len, Stroke = Brushes.MediumPurple, Label = a.LineA });
                        }
    
                        if (TryClipInfiniteLineToImage(ip, bDir, _lastPreviewImageWidth, _lastPreviewImageHeight, out var b1, out var b2))
                        {
                            dst.Add(new OverlayLineItem { X1 = b1.X, Y1 = b1.Y, X2 = b2.X, Y2 = b2.Y, Stroke = Brushes.Gold, Label = a.LineB });
                        }
                        else
                        {
                            var len = 60.0;
                            dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.BDir.X * len, Y2 = a.Intersection.Y + a.BDir.Y * len, Stroke = Brushes.Gold, Label = a.LineB });
                        }
                    }
                    else
                    {
                        var len = 60.0;
                        dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.ADir.X * len, Y2 = a.Intersection.Y + a.ADir.Y * len, Stroke = Brushes.MediumPurple, Label = a.LineA });
                        dst.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.BDir.X * len, Y2 = a.Intersection.Y + a.BDir.Y * len, Stroke = Brushes.Gold, Label = a.LineB });
                    }
    
                    AddAngleArc(dst, a.Intersection.X, a.Intersection.Y, a.ADir.X, a.ADir.Y, a.BDir.X, a.BDir.Y, radius: 35.0, stroke: a.Pass ? Brushes.Lime : Brushes.Red);
                    dst.Add(new OverlayPointItem { X = a.Intersection.X, Y = a.Intersection.Y, Radius = 3.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });
                }
                else
                {
                    dst.Add(new OverlayPointItem { X = 12, Y = 12, Radius = 1.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "Distance", StringComparison.OrdinalIgnoreCase))
            {
                var d = run.Distances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (d is null)
                {
                    return;
                }
    
                var anchorMap = new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in run.Points)
                {
                    anchorMap[p.Name] = p.Position;
                }
    
                foreach (var c in run.CircleFinders)
                {
                    if (c.Found)
                    {
                        anchorMap[c.Name] = c.Center;
                    }
                }
    
                foreach (var dia in run.Diameters)
                {
                    if (dia.Found)
                    {
                        anchorMap[dia.Name] = dia.Center;
                    }
                }
    
                if (!anchorMap.TryGetValue(d.PointA, out var a) || !anchorMap.TryGetValue(d.PointB, out var b))
                {
                    return;
                }
    
                void AddAnchorOverlay(string anchorName)
                {
                    if (string.IsNullOrWhiteSpace(anchorName))
                    {
                        return;
                    }
    
                    var p = run.Points.FirstOrDefault(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase));
                    if (p is not null)
                    {
                        dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, Label = p.Name });
                        return;
                    }
    
                    var c = run.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase));
                    if (c is not null && c.Found && c.RadiusPx > 0)
                    {
                        AddCircle(dst, c.Center.X, c.Center.Y, c.RadiusPx, stroke: Brushes.MediumPurple, strokeThickness: 2.0);
                        AddCross(dst, c.Center.X, c.Center.Y, size: 12.0, stroke: Brushes.MediumPurple, strokeThickness: 2.0);
                        dst.Add(new OverlayPointItem { X = c.Center.X, Y = c.Center.Y, Radius = 1.0, Stroke = Brushes.MediumPurple, Label = c.Name });
                        return;
                    }
    
                    var dia = run.Diameters.FirstOrDefault(x => string.Equals(x.Name, anchorName, StringComparison.OrdinalIgnoreCase));
                    if (dia is not null && dia.Found && dia.RadiusPx > 0)
                    {
                        var stroke = dia.Pass ? Brushes.Lime : Brushes.Red;
                        AddCircle(dst, dia.Center.X, dia.Center.Y, dia.RadiusPx, stroke: stroke, strokeThickness: 2.0);
                        AddCross(dst, dia.Center.X, dia.Center.Y, size: 12.0, stroke: stroke, strokeThickness: 2.0);
                        dst.Add(new OverlayPointItem { X = dia.Center.X, Y = dia.Center.Y, Radius = 1.0, Stroke = stroke, Label = $"{dia.Name}: {dia.Value:0.###} mm" });
                    }
                }
    
                AddAnchorOverlay(d.PointA);
                AddAnchorOverlay(d.PointB);
                dst.Add(new OverlayLineItem { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = d.Pass ? Brushes.Lime : Brushes.Red, Label = $"{d.Name}: {d.Value:0.###} {unitStr}" });
                return;
            }
    
            if (string.Equals(node.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = run.LineToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                static LineDetectResult? ResolveLineRef(InspectionResult r, string name)
                {
                    var l = r.Lines.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (l is not null)
                        return l;
                    var c = r.Calipers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (c is not null && c.Found)
                    {
                        var dx = c.LineP2.X - c.LineP1.X;
                        var dy = c.LineP2.Y - c.LineP1.Y;
                        var len = Math.Sqrt(dx * dx + dy * dy);
                        return new LineDetectResult(c.Name, c.LineP1, c.LineP2, len, Found: true);
                    }
    
                    return null;
                }
    
                var la = ResolveLineRef(run, dd.RefA);
                var lb = ResolveLineRef(run, dd.RefB);
                if (la is null || lb is null || !la.Found || !lb.Found)
                {
                    return;
                }
    
                dst.Add(new OverlayLineItem { X1 = la.P1.X, Y1 = la.P1.Y, X2 = la.P2.X, Y2 = la.P2.Y, Stroke = Brushes.MediumPurple, Label = la.Name });
                dst.Add(new OverlayLineItem { X1 = lb.P1.X, Y1 = lb.P1.Y, X2 = lb.P2.X, Y2 = lb.P2.Y, Stroke = Brushes.MediumPurple, Label = lb.Name });
                dst.Add(new OverlayLineItem { X1 = dd.ClosestA.X, Y1 = dd.ClosestA.Y, X2 = dd.ClosestB.X, Y2 = dd.ClosestB.Y, Stroke = dd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {dd.Value:0.###} {unitStr}" });
                return;
            }
    
            if (string.Equals(node.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = run.PointToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                var p = run.Points.FirstOrDefault(x => string.Equals(x.Name, dd.RefA, StringComparison.OrdinalIgnoreCase));
                LineDetectResult? l;
                {
                    var ll = run.Lines.FirstOrDefault(x => string.Equals(x.Name, dd.RefB, StringComparison.OrdinalIgnoreCase));
                    if (ll is not null)
                        l = ll;
                    else
                    {
                        var c = run.Calipers.FirstOrDefault(x => string.Equals(x.Name, dd.RefB, StringComparison.OrdinalIgnoreCase));
                        if (c is not null && c.Found)
                        {
                            var dx = c.LineP2.X - c.LineP1.X;
                            var dy = c.LineP2.Y - c.LineP1.Y;
                            var len = Math.Sqrt(dx * dx + dy * dy);
                            l = new LineDetectResult(c.Name, c.LineP1, c.LineP2, len, Found: true);
                        }
                        else
                        {
                            l = null;
                        }
                    }
                }
    
                if (p is null || l is null || !l.Found)
                {
                    return;
                }
    
                dst.Add(new OverlayPointItem { X = p.Position.X, Y = p.Position.Y, Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, Label = p.Name });
                dst.Add(new OverlayLineItem { X1 = l.P1.X, Y1 = l.P1.Y, X2 = l.P2.X, Y2 = l.P2.Y, Stroke = Brushes.MediumPurple, Label = l.Name });
                dst.Add(new OverlayLineItem { X1 = dd.ClosestA.X, Y1 = dd.ClosestA.Y, X2 = dd.ClosestB.X, Y2 = dd.ClosestB.Y, Stroke = dd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {dd.Value:0.###} {unitStr}" });
                return;
            }

            if (string.Equals(node.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var sldDef = _config?.SegmentLineDistances?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (sldDef is not null)
                {
                    GetOriginPose(out var originTeach, out var originFound, out var originAngleDeg);
                    // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh.
                    using var snapScope = AcquireSnapshotScope();
                    var snap = snapScope.Mat;
                    if (snap is not null && !snap.IsDisposed && !snap.Empty())
                    {
                        RenderSegmentLineDistanceOverlay(sldDef, snap, run, dst, originTeach, originFound, originAngleDeg);
                    }
                }
                return;
            }
    
            if (string.Equals(node.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
            {
                var sc = run.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (sc is null)
                {
                    return;
                }
    
                var scDef = _config?.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, sc.Name, StringComparison.OrdinalIgnoreCase));
                var stroke = sc.Pass ? Brushes.Lime : Brushes.Red;
                var status = sc.Pass ? "OK" : "NG";
                if (sc.Defects is not null && sc.Defects.Count > 0)
                {
                    var n = Math.Min(sc.Defects.Count, 300);
                    for (var i = 0; i < n; i++)
                    {
                        var d = sc.Defects[i];
                        var r = d.BoundingBox;
                        if (r.Width > 0 && r.Height > 0)
                        {
                            dst.Add(new OverlayRectItem { X = r.X, Y = r.Y, Width = r.Width, Height = r.Height, Stroke = stroke, StrokeThickness = 2.0, Angle = d.Angle, Label = string.Empty });
                        }
                    }
                }
    
                double lx = 12, ly = 12;
                if (scDef is not null)
                {
                    lx = scDef.InspectRoi.X + 2;
                    ly = scDef.InspectRoi.Y + 2;
                }
    
                dst.Add(new OverlayPointItem { X = lx, Y = ly, Radius = 1.0, Stroke = stroke, Label = $"{sc.Name} [{status}]: S\u1ed1 l\u1ed7i: {sc.Count}, Di\u1ec7n t\u00edch l\u1edbn nh\u1ea5t: {sc.MaxArea:0}" });
                return;
            }

            if (string.Equals(node.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase))
            {
                var cc = run.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cc is null) return;

                var ccDef = _config?.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, cc.Name, StringComparison.OrdinalIgnoreCase));
                var stroke = cc.Pass ? Brushes.Lime : Brushes.Red;
                var status = cc.Pass ? "OK" : "NG";

                double lx = 12, ly = 12;
                if (ccDef is not null)
                {
                    lx = ccDef.InspectRoi.X + 2;
                    ly = ccDef.InspectRoi.Y + 2;
                }

                var tplList = cc.TemplateContours ?? (cc.TemplateContour is not null ? new List<List<Point2d>> { cc.TemplateContour } : null);
                if (tplList is not null)
                {
                    foreach (var c in tplList)
                    {
                        if (c.Count > 1)
                        {
                            dst.Add(new OverlayPolylineItem
                            {
                                Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                IsClosed = true,
                                Stroke = Brushes.Gold,
                                StrokeThickness = 1.0,
                                Label = string.Empty
                            });
                        }
                    }
                }

                if (cc.PassSegments is not null)
                {
                    foreach (var seg in cc.PassSegments)
                    {
                        if (seg.Points.Count > 1)
                        {
                            dst.Add(new OverlayPolylineItem
                            {
                                Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                IsClosed = seg.IsClosed,
                                Stroke = Brushes.Lime,
                                StrokeThickness = 1.8,
                                Label = string.Empty
                            });
                        }
                    }
                }
                else if (cc.PassContours is not null)
                {
                    foreach (var c in cc.PassContours)
                    {
                        if (c.Count > 1)
                        {
                            dst.Add(new OverlayPolylineItem
                            {
                                Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                IsClosed = true,
                                Stroke = Brushes.Lime,
                                StrokeThickness = 1.8,
                                Label = string.Empty
                            });
                        }
                    }
                }

                if (cc.FailSegments is not null)
                {
                    foreach (var seg in cc.FailSegments)
                    {
                        if (seg.Points.Count > 1)
                        {
                            dst.Add(new OverlayPolylineItem
                            {
                                Points = seg.Points.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                IsClosed = seg.IsClosed,
                                Stroke = Brushes.Red,
                                StrokeThickness = 2.8,
                                Label = string.Empty
                            });
                        }
                    }
                }
                else if (cc.FailContours is not null)
                {
                    foreach (var c in cc.FailContours)
                    {
                        if (c.Count > 1)
                        {
                            dst.Add(new OverlayPolylineItem
                            {
                                Points = c.Select(p => new System.Windows.Point(p.X, p.Y)).ToList(),
                                IsClosed = false,
                                Stroke = Brushes.Red,
                                StrokeThickness = 2.0,
                                Label = string.Empty
                            });
                        }
                    }
                }

                dst.Add(new OverlayPointItem { X = lx, Y = ly, Radius = 1.0, Stroke = stroke, Label = $"{cc.Name} [{status}]: Score: {cc.MatchScore:0.####}, MaxDist: {cc.MaxDistancePx:0.##}px" });
                return;
            }
    
            if (string.Equals(node.Type, "Condition", StringComparison.OrdinalIgnoreCase))
            {
                var c = run.Conditions.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }
    
                var okText = c.Pass ? "OK" : "NG";
                dst.Add(new OverlayPointItem { X = 12, Y = 12, Radius = 1.0, Stroke = c.Pass ? Brushes.Lime : Brushes.Red, Label = $"{c.Name}: {okText}" + (string.IsNullOrWhiteSpace(c.Error) ? string.Empty : $" ({c.Error})") });
                return;
            }
    
            if (string.Equals(node.Type, "Text", StringComparison.OrdinalIgnoreCase))
            {
                if (_config is null)
                    return;
                var t = _config.TextNodes.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (t is null)
                    return;
                Dictionary<string, ConditionEvaluator.Variable>? vars = null;
                try
                {
                    vars = ConditionEvaluator.BuildVariableMap(run, _config);
                }
                catch
                {
                    vars = null;
                }
    
                var text = EvaluateTextTemplate(t.Text ?? string.Empty, vars);
                var brush = TryParseHexBrush(t.DefaultColor) ?? Brushes.White;
                if (vars is not null && t.Conditions is not null)
                {
                    foreach (var c in t.Conditions)
                    {
                        if (c is null || string.IsNullOrWhiteSpace(c.Expression))
                            continue;
                        try
                        {
                            if (ConditionEvaluator.Evaluate(c.Expression, vars))
                            {
                                brush = TryParseHexBrush(c.Color) ?? brush;
                                break;
                            }
                        }
                        catch
                        { /* ignore bad expressions */
                        }
                    }
                }

                dst.Add(new OverlayTextItem { X = t.X, Y = t.Y, Text = text, Foreground = brush, Background = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)) });
                return;
            }

            if (string.Equals(node.Type, "ColorDiff", StringComparison.OrdinalIgnoreCase))
            {
                var cdRes = run.ColorDiffs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                var cdDef = _config?.ColorDiffs?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cdDef is not null)
                {
                    var brush = (cdRes?.Pass ?? false) ? Brushes.Lime : Brushes.Red;
                    dst.Add(CreateRotatedRoiWithPose(cdDef.InspectRoi, brush, $"{cdDef.Name} Sample"));

                    if (cdRes is not null)
                    {
                        var originTeach = new Point2d(_config!.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                        if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
                        {
                            originTeach = new Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
                        }
                        else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
                        {
                            originTeach = new Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                        }
                        var centerTeach = new Point2d(cdDef.InspectRoi.X + cdDef.InspectRoi.Width / 2.0, cdDef.InspectRoi.Y + cdDef.InspectRoi.Height / 2.0);
                        var centerFound = (run.Origin is not null && run.Origin.Pass) 
                            ? TransformPose(centerTeach, originTeach, run.Origin.Position, run.Origin.AngleDeg) 
                            : centerTeach;

                        var text = $"{cdRes.Name}: ΔE = {cdRes.DeltaE:F2} (L={cdRes.MeasuredL:F1}, a={cdRes.MeasuredA:F1}, b={cdRes.MeasuredB:F1})";
                        dst.Add(new OverlayTextItem
                        {
                            X = centerFound.X - cdDef.InspectRoi.Width / 2.0 + 4,
                            Y = centerFound.Y - cdDef.InspectRoi.Height / 2.0 + 4,
                            Text = text,
                            Foreground = brush,
                            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0))
                        });
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
            {
                var cdt = run.CodeDetections?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (cdt is not null && cdt.Found && cdt.BoundingBox.Width > 0 && cdt.BoundingBox.Height > 0)
                {
                    var bb = cdt.BoundingBox;
                    dst.Add(new OverlayRectItem
                    {
                        X = bb.X,
                        Y = bb.Y,
                        Width = bb.Width,
                        Height = bb.Height,
                        Angle = cdt.Angle,
                        Stroke = Brushes.Lime,
                        Label = $"{cdt.Name}: {cdt.Text}"
                    });
                }
                return;
            }

            if (string.Equals(node.Type, "OCR", StringComparison.OrdinalIgnoreCase))
            {
                var ocr = run.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                var ocrDef = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ocr is not null && ocr.Found)
                {
                    var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                    if (ocr.BoundingBoxes != null)
                    {
                        foreach (var b in ocr.BoundingBoxes)
                        {
                            if (b.Width <= 0 || b.Height <= 0) continue;
                            dst.Add(new OverlayRectItem
                            {
                                X = b.X,
                                Y = b.Y,
                                Width = b.Width,
                                Height = b.Height,
                                Angle = ocr.Angle,
                                Stroke = Brushes.Yellow,
                                Label = ""
                            });
                        }
                    }

                    string label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})";
                    if (ocr.BoundingBox.Width > 0 && ocr.BoundingBox.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = ocr.BoundingBox.X,
                            Y = ocr.BoundingBox.Y,
                            Width = ocr.BoundingBox.Width,
                            Height = ocr.BoundingBox.Height,
                            Angle = ocr.Angle,
                            Stroke = brush,
                            Label = label
                        });
                    }
                    else if (ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                    {
                        dst.Add(CreateRotatedRoiWithPose(ocrDef.SearchRoi, brush, label));
                    }
                }
                else if (ocr is not null && !ocr.Found && ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(ocrDef.SearchRoi, Brushes.OrangeRed, $"{ocr.Name}: NG"));
                }
                return;
            }

            if (string.Equals(node.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(node.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
            {
                var oc = run.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (oc is not null)
                {
                    var ocDef = _config?.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    var strokeColor = oc.Pass ? Brushes.LimeGreen : Brushes.Crimson;
                    var status = oc.Pass ? "OK" : "NG";

                    if (oc.Objects is not null)
                    {
                        for (var i = 0; i < oc.Objects.Count; i++)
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
                                    StrokeThickness = 2.0,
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
                                Label = string.Empty
                            });
                        }
                    }

                    var lx = 12.0;
                    var ly = 12.0;
                    if (ocDef is not null && ocDef.SearchRoi.Width > 0 && ocDef.SearchRoi.Height > 0)
                    {
                        lx = ocDef.SearchRoi.X + 4;
                        ly = ocDef.SearchRoi.Y + 4;
                    }

                    var text = $"{oc.Name} [{status}]: Đếm được: {oc.Count} (Spec: {oc.NominalCount} ±{oc.Tolerance})";
                    dst.Add(new OverlayTextItem
                    {
                        X = lx,
                        Y = ly,
                        Text = text,
                        Foreground = strokeColor,
                        Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0))
                    });
                }
                return;
            }
        }

        private LineDetectResult? ResolveOrDetectLine(
            string lineName,
            Mat? image,
            InspectionResult? run,
            Point2d originTeach,
            Point2d originFound,
            double originAngleDeg)
        {
            if (string.IsNullOrWhiteSpace(lineName)) return null;

            // 1. Try from run result if available and found
            if (run is not null)
            {
                var l = run.Lines.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (l is not null && l.Found) return l;

                var c = run.Calipers.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (c is not null && c.Found)
                {
                    var dx = c.LineP2.X - c.LineP1.X;
                    var dy = c.LineP2.Y - c.LineP1.Y;
                    var len = Math.Sqrt(dx * dx + dy * dy);
                    return new LineDetectResult(c.Name, c.LineP1, c.LineP2, len, Found: true);
                }

                var lpd = run.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (lpd is not null && lpd.Found)
                {
                    var dx = lpd.L1P2.X - lpd.L1P1.X;
                    var dy = lpd.L1P2.Y - lpd.L1P1.Y;
                    var len = Math.Sqrt(dx * dx + dy * dy);
                    return new LineDetectResult(lpd.Name, lpd.L1P1, lpd.L1P2, len, Found: true);
                }

                var epd = run.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (epd is not null && epd.Found)
                {
                    var dx = epd.L1P2.X - epd.L1P1.X;
                    var dy = epd.L1P2.Y - epd.L1P1.Y;
                    var len = Math.Sqrt(dx * dx + dy * dy);
                    return new LineDetectResult(epd.Name, epd.L1P1, epd.L1P2, len, Found: true);
                }

                var cl = run.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
                if (cl is not null && cl.Success)
                {
                    var p1 = new Point2d(cl.X1, cl.Y1);
                    var p2 = new Point2d(cl.X2, cl.Y2);
                    var dx = p2.X - p1.X;
                    var dy = p2.Y - p1.Y;
                    var len = Math.Sqrt(dx * dx + dy * dy);
                    return new LineDetectResult(cl.Name, p1, p2, len, Found: true);
                }
            }

            // 2. Fallback to live detection on image
            if (image is null || image.Empty() || _config is null) return null;

            var lDef = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
            if (_lineDetector is not null && lDef is not null && lDef.SearchRoi.Width > 0 && lDef.SearchRoi.Height > 0)
            {
                var lineNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, lDef.Name, StringComparison.OrdinalIgnoreCase));
                using var matForLine = lineNode != null ? ResolveToolPreprocessForPreview(image, lineNode) : image.Clone();
                if (matForLine is not null && !matForLine.Empty())
                {
                    var det = _lineDetector.DetectLongestLine(matForLine, lDef.SearchRoi, lDef.Canny1, lDef.Canny2, lDef.HoughThreshold, lDef.MinLineLength, lDef.MaxLineGap, originTeach, originFound, originAngleDeg);
                    if (det.Found)
                    {
                        return det with { Name = lDef.Name };
                    }
                }
            }

            var cDef = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
            if (cDef is not null && cDef.SearchRoi.Width > 0 && cDef.SearchRoi.Height > 0)
            {
                var calNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, cDef.Name, StringComparison.OrdinalIgnoreCase));
                using var matForCal = calNode != null ? ResolveToolPreprocessForPreview(image, calNode) : image.Clone();
                if (matForCal is not null && !matForCal.Empty())
                {
                    var det = CaliperDetector.Detect(matForCal, cDef, originTeach, originFound, originAngleDeg);
                    if (det.Found)
                    {
                        var dx = det.LineP2.X - det.LineP1.X;
                        var dy = det.LineP2.Y - det.LineP1.Y;
                        var len = Math.Sqrt(dx * dx + dy * dy);
                        return new LineDetectResult(cDef.Name, det.LineP1, det.LineP2, len, Found: true);
                    }
                }
            }

            var lpdDef = _config.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
            if (_lineDetector is not null && lpdDef is not null && lpdDef.SearchRoi.Width > 0 && lpdDef.SearchRoi.Height > 0)
            {
                var lpdNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, lpdDef.Name, StringComparison.OrdinalIgnoreCase));
                using var matForLpd = lpdNode != null ? ResolveToolPreprocessForPreview(image, lpdNode) : image.Clone();
                if (matForLpd is not null && !matForLpd.Empty())
                {
                    var top = _lineDetector.DetectTopLines(matForLpd, lpdDef.SearchRoi, lpdDef.Canny1, lpdDef.Canny2, lpdDef.HoughThreshold, lpdDef.MinLineLength, lpdDef.MaxLineGap, topN: 2, originTeach, originFound, originAngleDeg);
                    if (top.Count > 0)
                    {
                        return top[0] with { Name = lpdDef.Name };
                    }
                }
            }

            var clDef = _config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, lineName, StringComparison.OrdinalIgnoreCase));
            if (clDef is not null)
            {
                var pts = GetCurrentPointsMap();
                var res = GeometryCreationProcessor.EvaluateCreateLine(clDef, pts);
                if (res.Success)
                {
                    var p1 = new Point2d(res.X1, res.Y1);
                    var p2 = new Point2d(res.X2, res.Y2);
                    var dx = p2.X - p1.X;
                    var dy = p2.Y - p1.Y;
                    var len = Math.Sqrt(dx * dx + dy * dy);
                    return new LineDetectResult(clDef.Name, p1, p2, len, Found: true);
                }
            }

            return null;
        }

        private void RenderSegmentLineDistanceOverlay(
            SegmentLineDistance dd,
            Mat? image,
            InspectionResult? run,
            List<OverlayItem> dst,
            Point2d originTeach,
            Point2d originFound,
            double originAngleDeg)
        {
            if (dd is null || string.IsNullOrWhiteSpace(dd.Name))
            {
                return;
            }

            var lineAName = dd.LineA;
            var lineBName = dd.LineB;
            if (string.IsNullOrWhiteSpace(lineAName) || string.IsNullOrWhiteSpace(lineBName))
            {
                var sldNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase) && string.Equals(n.RefName, dd.Name, StringComparison.OrdinalIgnoreCase));
                if (sldNode is not null)
                {
                    foreach (var edge in Edges.Where(e => string.Equals(e.ToNodeId, sldNode.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        var fromNode = Nodes.FirstOrDefault(n => string.Equals(n.Id, edge.FromNodeId, StringComparison.OrdinalIgnoreCase));
                        if (fromNode is null || !IsLineSourceNodeType(fromNode.Type) || string.IsNullOrWhiteSpace(fromNode.RefName))
                            continue;

                        if (string.Equals(edge.ToPort, "L1", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "LineA", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "InA", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "In1", StringComparison.OrdinalIgnoreCase))
                            lineAName = fromNode.RefName;
                        else if (string.Equals(edge.ToPort, "L2", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "LineB", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "InB", StringComparison.OrdinalIgnoreCase) || string.Equals(edge.ToPort, "In2", StringComparison.OrdinalIgnoreCase))
                            lineBName = fromNode.RefName;
                    }
                }
            }

            var isCalibrated = _config is not null && ((_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001) || (_config.PixelsPerMm > 0 && Math.Abs(_config.PixelsPerMm - 1.0) > 1e-6));
            var unitStr = isCalibrated ? "mm" : "px";

            var la = !string.IsNullOrWhiteSpace(lineAName) ? ResolveOrDetectLine(lineAName, image, run, originTeach, originFound, originAngleDeg) : null;
            var lb = !string.IsNullOrWhiteSpace(lineBName) ? ResolveOrDetectLine(lineBName, image, run, originTeach, originFound, originAngleDeg) : null;

            if (la is not null && la.Found)
            {
                dst.Add(new OverlayLineItem { X1 = la.P1.X, Y1 = la.P1.Y, X2 = la.P2.X, Y2 = la.P2.Y, Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2.0, Label = $"{la.Name} (Seg)" });
            }

            if (lb is not null && lb.Found)
            {
                var ip = new System.Windows.Point(lb.P1.X, lb.P1.Y);
                var dir = new System.Windows.Point(lb.P2.X - lb.P1.X, lb.P2.Y - lb.P1.Y);
                var previewW = _lastPreviewImageWidth;
                var previewH = _lastPreviewImageHeight;
                if (previewW > 0 && previewH > 0 && TryClipInfiniteLineToImage(ip, dir, previewW, previewH, out var p1, out var p2))
                {
                    dst.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = Brushes.Gold, StrokeThickness = 1.5, Label = $"{lb.Name} (Inf)" });
                }
                else
                {
                    var len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
                    if (len > 1e-6)
                    {
                        var uX = dir.X / len;
                        var uY = dir.Y / len;
                        dst.Add(new OverlayLineItem { X1 = lb.P1.X - 5000 * uX, Y1 = lb.P1.Y - 5000 * uY, X2 = lb.P1.X + 5000 * uX, Y2 = lb.P1.Y + 5000 * uY, Stroke = Brushes.Gold, StrokeThickness = 1.5, Label = $"{lb.Name} (Inf)" });
                    }
                    else
                    {
                        dst.Add(new OverlayLineItem { X1 = lb.P1.X, Y1 = lb.P1.Y, X2 = lb.P2.X, Y2 = lb.P2.Y, Stroke = Brushes.Gold, StrokeThickness = 1.5, Label = $"{lb.Name} (Inf)" });
                    }
                }
                dst.Add(new OverlayLineItem { X1 = lb.P1.X, Y1 = lb.P1.Y, X2 = lb.P2.X, Y2 = lb.P2.Y, Stroke = Brushes.Gold, StrokeThickness = 2.0, Label = string.Empty });
            }

            if (la is null || !la.Found || lb is null || !lb.Found)
            {
                return;
            }

            Roi? searchRoiA = _config?.Lines?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                ?? _config?.Calipers?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                ?? _config?.LinePairDetections?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi
                ?? _config?.EdgePairDetections?.FirstOrDefault(x => string.Equals(x.Name, lineAName, StringComparison.OrdinalIgnoreCase))?.SearchRoi;

            var (distPx, ca, cb) = Geometry2D.CalculateSegmentLineDistance(la, lb, dd.Mode, dd.ExtensionMode, searchRoiA, originTeach, originFound, originAngleDeg);
            var value = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                ? Geometry2D.DistanceMm(ca, cb, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
            var pass = value >= (dd.Nominal - dd.ToleranceMinus) && value <= (dd.Nominal + dd.TolerancePlus);
            var stroke = pass ? Brushes.Lime : Brushes.Red;

            dst.Add(new OverlayLineItem { X1 = ca.X, Y1 = ca.Y, X2 = cb.X, Y2 = cb.Y, Stroke = stroke, StrokeThickness = 2.0, Label = $"{dd.Name}: {value:0.###} {unitStr}" });
            dst.Add(new OverlayPointItem { X = ca.X, Y = ca.Y, Radius = 3.5, Stroke = stroke, Fill = stroke, Label = string.Empty });
            dst.Add(new OverlayPointItem { X = cb.X, Y = cb.Y, Radius = 3.5, Stroke = stroke, Fill = stroke, Label = string.Empty });
        }
    
        private void AddEpdSearchStripsOverlay(List<OverlayItem> dst, EdgePairDetectDefinition e, bool showRois)
        {
            if (!showRois || e.SearchRoi.Width <= 0 || e.SearchRoi.Height <= 0)
            {
                return;
            }

            dst.Add(CreateRotatedRoiWithPose(e.SearchRoi, Brushes.MediumPurple, $"{e.Name} EPD"));

            // Tự động đồng bộ StripLength và StripWidth theo kích thước SearchRoi
            SyncEpdStripsFromRoi(e);

            var stripCount = Math.Clamp(e.StripCount, 1, 100);
            var stripLength = Math.Max(3, e.StripLength);
            if (stripCount <= 0)
            {
                return;
            }

            var roiCenter = new OpenCvSharp.Point2d(e.SearchRoi.X + e.SearchRoi.Width / 2.0, e.SearchRoi.Y + e.SearchRoi.Height / 2.0);
            var roiAngle = e.SearchRoi.Angle;

            var hasOriginPose = _lastRun?.Origin is not null && (_lastRun.Origin.MatchRect.Width > 0 || _lastRun.Origin.Position.X != 0 || _lastRun.Origin.Position.Y != 0);
            OpenCvSharp.Point2d originTeach = default;
            OpenCvSharp.Point2d originFound = default;
            double originAngleDeg = 0.0;

            if (hasOriginPose && _config?.Origin is not null)
            {
                originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                    ? new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0)
                    : new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                }

                var mr = _lastRun!.Origin.MatchRect;
                originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
                originAngleDeg = _lastRun.Origin.AngleDeg;
            }

            if (e.Orientation == CaliperOrientation.Vertical)
            {
                var y1 = e.SearchRoi.Y + (e.SearchRoi.Height - stripLength) / 2.0;
                var y2 = y1 + stripLength;
                for (var i = 0; i < stripCount; i++)
                {
                    var x = e.SearchRoi.X + (i + 0.5) * e.SearchRoi.Width / stripCount;
                    var p1 = new OpenCvSharp.Point2d(x, y1);
                    var p2 = new OpenCvSharp.Point2d(x, y2);

                    if (Math.Abs(roiAngle) > 0.0001)
                    {
                        p1 = Rotate(p1, roiCenter, roiAngle);
                        p2 = Rotate(p2, roiCenter, roiAngle);
                    }

                    if (hasOriginPose)
                    {
                        p1 = TransformPose(p1, originTeach, originFound, originAngleDeg);
                        p2 = TransformPose(p2, originTeach, originFound, originAngleDeg);
                    }

                    dst.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = Brushes.MediumPurple, StrokeThickness = 1.0 });
                }
            }
            else
            {
                var x1 = e.SearchRoi.X + (e.SearchRoi.Width - stripLength) / 2.0;
                var x2 = x1 + stripLength;
                for (var i = 0; i < stripCount; i++)
                {
                    var y = e.SearchRoi.Y + (i + 0.5) * e.SearchRoi.Height / stripCount;
                    var p1 = new OpenCvSharp.Point2d(x1, y);
                    var p2 = new OpenCvSharp.Point2d(x2, y);

                    if (Math.Abs(roiAngle) > 0.0001)
                    {
                        p1 = Rotate(p1, roiCenter, roiAngle);
                        p2 = Rotate(p2, roiCenter, roiAngle);
                    }

                    if (hasOriginPose)
                    {
                        p1 = TransformPose(p1, originTeach, originFound, originAngleDeg);
                        p2 = TransformPose(p2, originTeach, originFound, originAngleDeg);
                    }

                    dst.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = Brushes.MediumPurple, StrokeThickness = 1.0 });
                }
            }
        }

    }
}
