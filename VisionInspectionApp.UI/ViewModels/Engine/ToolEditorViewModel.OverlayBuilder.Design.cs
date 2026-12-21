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
        private void AddConfigRois(List<OverlayItem> dst)
        {
            if (_config is null || !ShowRoisInFinalPreview)
            {
                return;
            }

            var renderedRefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Render ROIs from all active canvas nodes (guarantees ColorDiff, CircleFinder, LinePair, EdgePair, Point, Line, etc. are always included)
            if (Nodes is not null && Nodes.Count > 0)
            {
                foreach (var node in Nodes)
                {
                    if (node is null || string.Equals(node.Type, "ResultView", StringComparison.OrdinalIgnoreCase) || string.Equals(node.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    AddConfigRoisForNode(node, dst);
                    if (!string.IsNullOrWhiteSpace(node.RefName))
                    {
                        renderedRefNames.Add(node.RefName);
                    }
                }
            }

            // 2. Fallback for config items that might not be explicitly represented in Nodes
            var config = _config;
            if (config.Origin.SearchRoi.Width > 0 && config.Origin.SearchRoi.Height > 0 && !renderedRefNames.Contains("Origin"))
            {
                dst.Add(new OverlayRectItem
                {
                    X = config.Origin.SearchRoi.X,
                    Y = config.Origin.SearchRoi.Y,
                    Width = config.Origin.SearchRoi.Width,
                    Height = config.Origin.SearchRoi.Height,
                    Angle = 0,
                    Stroke = Brushes.Lime,
                    Label = "Origin S"
                });
            }
            if (_config.DefectConfig.InspectRoi.Width > 0 && _config.DefectConfig.InspectRoi.Height > 0)
            {
                dst.Add(CreateRotatedRoi(_config.DefectConfig.InspectRoi, Brushes.Orange, "DefectROI"));
            }
        }

        private void BuildOverlayForNode(ToolGraphNodeViewModel node, Mat image, List<OverlayItem> dst)
        {
            if (_config is null)
            {
                return;
            }
    
            var showRois = ShowRoisInSelectedPreview;
            if (string.Equals(node.Type, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                if (showRois && _config.Origin.SearchRoi.Width > 0 && _config.Origin.SearchRoi.Height > 0)
                {
                    dst.Add(new OverlayRectItem
                    {
                        X = _config.Origin.SearchRoi.X,
                        Y = _config.Origin.SearchRoi.Y,
                        Width = _config.Origin.SearchRoi.Width,
                        Height = _config.Origin.SearchRoi.Height,
                        Angle = 0,
                        Stroke = Brushes.Lime,
                        Label = "Origin S"
                    });
                }

                if (showRois && _config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(_config.Origin.TemplateRoi, Brushes.Gold, "Origin T"));
                }

                return;
            }
    
            if (string.Equals(node.Type, "Point", StringComparison.OrdinalIgnoreCase))
            {
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (p is null)
                {
                    return;
                }
    
                if (showRois && p.SearchRoi.Width > 0 && p.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(p.SearchRoi, Brushes.DeepSkyBlue, $"{p.Name} S"));
                }
    
                if (showRois && p.TemplateRoi.Width > 0 && p.TemplateRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(p.TemplateRoi, Brushes.Gold, $"{p.Name} T"));
                }
    
                if (p.TemplateRoi.Width > 0 && p.TemplateRoi.Height > 0)
                {
                    var (patternCenter, patternAngle) = GetCurrentPointPatternCenterAndAngle(p);
                    var rad = patternAngle * Math.PI / 180.0;
                    var rotX = p.OffsetPx.X * Math.Cos(rad) - p.OffsetPx.Y * Math.Sin(rad);
                    var rotY = p.OffsetPx.X * Math.Sin(rad) + p.OffsetPx.Y * Math.Cos(rad);
                    dst.Add(new OverlayPointItem { X = patternCenter.X + rotX, Y = patternCenter.Y + rotY, Stroke = Brushes.DeepSkyBlue, Label = p.Name });
                }
    
                return;
            }
    
            if (string.Equals(node.Type, "Line", StringComparison.OrdinalIgnoreCase))
            {
                var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (l is null)
                {
                    return;
                }
    
                if (showRois && l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(l.SearchRoi, Brushes.MediumPurple, $"{l.Name} L"));
                }
    
                if (_lineDetector is not null && image is not null && !image.Empty())
                {
                    using var processed = ResolveToolPreprocessForPreview(image, node);
                    if (processed is not null && !processed.Empty())
                    {
                        var det = _lineDetector.DetectLongestLine(processed, l.SearchRoi, l.Canny1, l.Canny2, l.HoughThreshold, l.MinLineLength, l.MaxLineGap);
                        if (det.Found)
                        {
                            dst.Add(new OverlayLineItem { X1 = det.P1.X, Y1 = det.P1.Y, X2 = det.P2.X, Y2 = det.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = l.Name });
                        }
                    }
                }
    
                return;
            }

            if (string.Equals(node.Type, "Caliper", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }

                if (showRois && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    AddConfigRoisForNode(node, dst);
                }

                var hasOriginPose = _lastRun?.Origin is not null && _lastRun.Origin.Pass && (_lastRun.Origin.MatchRect.Width > 0 || _lastRun.Origin.Position.X != 0 || _lastRun.Origin.Position.Y != 0);
                var originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                    ? new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0)
                    : new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                }

                var mr = _lastRun?.Origin?.MatchRect ?? default;
                var originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(_lastRun?.Origin?.Position.X ?? originTeach.X, _lastRun?.Origin?.Position.Y ?? originTeach.Y);
                var angleDeg = hasOriginPose ? _lastRun!.Origin.AngleDeg : 0.0;

                if (image is not null && !image.Empty())
                {
                    using var processed = ResolveToolPreprocessForPreview(image, node);
                    if (processed is not null && !processed.Empty())
                    {
                        var det = CaliperDetector.Detect(processed, c, originTeach, originFound, angleDeg);
                        if (det.Found)
                        {
                            dst.Add(new OverlayLineItem { X1 = det.LineP1.X, Y1 = det.LineP1.Y, X2 = det.LineP2.X, Y2 = det.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = c.Name });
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

                return;
            }

            if (string.Equals(node.Type, "Distance", StringComparison.OrdinalIgnoreCase))
            {
                var d = _config.Distances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (d is null)
                {
                    return;
                }
    
                var pa = _config.Points.FirstOrDefault(x => string.Equals(x.Name, d.PointA, StringComparison.OrdinalIgnoreCase));
                var pb = _config.Points.FirstOrDefault(x => string.Equals(x.Name, d.PointB, StringComparison.OrdinalIgnoreCase));
                if (pa is null || pb is null)
                {
                    return;
                }
    
                dst.Add(new OverlayPointItem { X = pa.WorldPosition.X, Y = pa.WorldPosition.Y, Stroke = Brushes.DeepSkyBlue, Label = pa.Name });
                dst.Add(new OverlayPointItem { X = pb.WorldPosition.X, Y = pb.WorldPosition.Y, Stroke = Brushes.DeepSkyBlue, Label = pb.Name });
                var paPt = new Point2d(pa.WorldPosition.X, pa.WorldPosition.Y);
                var pbPt = new Point2d(pb.WorldPosition.X, pb.WorldPosition.Y);
                var distPx = Geometry2D.Distance(paPt, pbPt);
                var value = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(paPt, pbPt, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                dst.Add(new OverlayLineItem { X1 = pa.WorldPosition.X, Y1 = pa.WorldPosition.Y, X2 = pb.WorldPosition.X, Y2 = pb.WorldPosition.Y, Stroke = Brushes.Lime, Label = $"{d.Name}: {value:0.###}" });
                return;
            }
    
            if (string.Equals(node.Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = _config.LineToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                var a = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, dd.LineA, StringComparison.OrdinalIgnoreCase));
                var b = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, dd.LineB, StringComparison.OrdinalIgnoreCase));
                if (a is null || b is null)
                {
                    return;
                }
    
                // ✅ PHASE 2: tái sử dụng ảnh Global-Preprocess của lượt refresh.
                var processed = GetPassPreprocessed() ?? OwnForPass(_preprocessor.Run(image, _config.Preprocess));
                var la = _lineDetector.DetectLongestLine(processed, a.SearchRoi, a.Canny1, a.Canny2, a.HoughThreshold, a.MinLineLength, a.MaxLineGap);
                var lb = _lineDetector.DetectLongestLine(processed, b.SearchRoi, b.Canny1, b.Canny2, b.HoughThreshold, b.MinLineLength, b.MaxLineGap);
                if (!la.Found || !lb.Found)
                {
                    return;
                }
    
                dst.Add(new OverlayLineItem { X1 = la.P1.X, Y1 = la.P1.Y, X2 = la.P2.X, Y2 = la.P2.Y, Stroke = Brushes.MediumPurple, Label = a.Name });
                dst.Add(new OverlayLineItem { X1 = lb.P1.X, Y1 = lb.P1.Y, X2 = lb.P2.X, Y2 = lb.P2.Y, Stroke = Brushes.MediumPurple, Label = b.Name });
                var(distPx, ca, cb) = Geometry2D.SegmentToSegmentDistance(la.P1, la.P2, lb.P1, lb.P2);
                var value = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(ca, cb, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                dst.Add(new OverlayLineItem { X1 = ca.X, Y1 = ca.Y, X2 = cb.X, Y2 = cb.Y, Stroke = Brushes.Lime, Label = $"{dd.Name}: {value:0.###}" });
                return;
            }
    
            if (string.Equals(node.Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var dd = _config.PointToLineDistances.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (dd is null)
                {
                    return;
                }
    
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, dd.Point, StringComparison.OrdinalIgnoreCase));
                var ldef = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, dd.Line, StringComparison.OrdinalIgnoreCase));
                if (p is null || ldef is null)
                {
                    return;
                }
    
                // ✅ PHASE 2: tái sử dụng ảnh Global-Preprocess của lượt refresh.
                var processed = GetPassPreprocessed() ?? OwnForPass(_preprocessor.Run(image, _config.Preprocess));
                var l = _lineDetector.DetectLongestLine(processed, ldef.SearchRoi, ldef.Canny1, ldef.Canny2, ldef.HoughThreshold, ldef.MinLineLength, ldef.MaxLineGap);
                if (!l.Found)
                {
                    return;
                }
    
                var pp = new Point2d(p.WorldPosition.X, p.WorldPosition.Y);
                var(distPx, closestOnSeg) = Geometry2D.PointToSegmentDistance(pp, l.P1, l.P2);
                var value = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(pp, closestOnSeg, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                dst.Add(new OverlayPointItem { X = pp.X, Y = pp.Y, Stroke = Brushes.DeepSkyBlue, Label = p.Name });
                dst.Add(new OverlayLineItem { X1 = l.P1.X, Y1 = l.P1.Y, X2 = l.P2.X, Y2 = l.P2.Y, Stroke = Brushes.MediumPurple, Label = ldef.Name });
                dst.Add(new OverlayLineItem { X1 = pp.X, Y1 = pp.Y, X2 = closestOnSeg.X, Y2 = closestOnSeg.Y, Stroke = Brushes.Lime, Label = $"{dd.Name}: {value:0.###}" });
                return;
            }

            if (string.Equals(node.Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                var sldDef = _config?.SegmentLineDistances?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (sldDef is not null)
                {
                    GetOriginPose(out var originTeach, out var originFound, out var originAngleDeg);
                    RenderSegmentLineDistanceOverlay(sldDef, image, _lastRun, dst, originTeach, originFound, originAngleDeg);
                }
                return;
            }

            if (string.Equals(node.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }

                if (showRois && c.SearchRoi.Width > 0 && c.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(c.SearchRoi, Brushes.Lime, $"{c.Name} C"));
                }

                if (_lastRun is not null && _lastRun.CodeDetections is not null)
                {
                    var cdt = _lastRun.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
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
                }
                return;
            }

            if (string.Equals(node.Type, "OCR", StringComparison.OrdinalIgnoreCase))
            {
                var ocrDef = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (ocrDef is null) return;

                if (showRois && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoiWithPose(ocrDef.SearchRoi, Brushes.MediumSpringGreen, $"{ocrDef.Name} OCR"));
                }

                if (_lastRun is not null && _lastRun.Ocrs is not null)
                {
                    var ocr = _lastRun.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (ocr is not null)
                    {
                        var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                        if (ocr.Found && ocr.BoundingBoxes != null)
                        {
                            foreach (var b in ocr.BoundingBoxes)
                            {
                                dst.Add(new OverlayRectItem
                                {
                                    X = b.X,
                                    Y = b.Y,
                                    Width = b.Width,
                                    Height = b.Height,
                                    Angle = 0,
                                    Stroke = Brushes.Yellow,
                                    Label = ""
                                });
                            }
                        }

                        if (ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                        {
                            var textLabel = ocr.Found
                                ? $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0}) [{(ocr.Pass ? "OK" : "NG")}]"
                                : $"{ocr.Name}: [NG] {(string.IsNullOrWhiteSpace(ocr.Message) ? "Không tìm thấy ký tự" : ocr.Message)}";

                            var ocrBannerRoi = new Roi
                            {
                                X = ocrDef.SearchRoi.X,
                                Y = Math.Max(0, ocrDef.SearchRoi.Y - 22),
                                Width = ocrDef.SearchRoi.Width,
                                Height = 22,
                                Angle = ocrDef.SearchRoi.Angle
                            };
                            dst.Add(CreateRotatedRoiWithPose(ocrBannerRoi, brush, textLabel));
                        }
                    }
                }
                return;
            }

            if (string.Equals(node.Type, "DefectRoi", StringComparison.OrdinalIgnoreCase))
            {
                if (_config.DefectConfig.InspectRoi.Width > 0 && _config.DefectConfig.InspectRoi.Height > 0)
                {
                    dst.Add(CreateRotatedRoi(_config.DefectConfig.InspectRoi, Brushes.Orange, "DefectROI"));
                }
    
                return;
            }

            BuildFinalOverlay(image, dst);
        }

        private void BuildFinalOverlay(Mat image, List<OverlayItem> dst)
        {
            if (_config is null)
            {
                return;
            }

            // ✅ PHASE 2: Tái sử dụng ảnh đã Global-Preprocess của lượt refresh hiện tại
            // (trước đây hàm này chạy lại _preprocessor.Run trên ảnh full-size 20MP một lần nữa).
            Mat processed;
            var passProcessed = GetPassPreprocessed();
            if (passProcessed is not null && !passProcessed.IsDisposed && !passProcessed.Empty())
            {
                processed = passProcessed;   // thuộc sở hữu của lượt refresh — KHÔNG dispose ở đây
            }
            else
            {
                processed = OwnForPass((_preprocessor is not null && image is not null && !image.Empty())
                    ? _preprocessor.Run(image, _config.Preprocess)
                    : (image is not null && !image.Empty() ? image.Clone() : new Mat()));
            }

            Point2d originTeach = default;
            Point2d originFound = default;
            double originAngleDeg = 0.0;

            if (_config.Origin is not null && (_config.Origin.TemplateRoi.Width > 0 || _config.Origin.SearchRoi.Width > 0))
            {
                originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                    ? new Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0)
                    : new Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
                {
                    originTeach = new Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                }

                if (_lastRun?.Origin is not null && _lastRun.Origin.Pass)
                {
                    var mr = _lastRun.Origin.MatchRect;
                    originFound = (mr.Width > 0 && mr.Height > 0)
                        ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                        : new Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
                    originAngleDeg = _lastRun.Origin.AngleDeg;
                }
                else
                {
                    originFound = originTeach;
                }
            }

            // 1. Lines
            var detectedLines = new System.Collections.Generic.Dictionary<string, LineDetectResult>(StringComparer.OrdinalIgnoreCase);
            if (_lineDetector is not null && image is not null && !image.Empty())
            {
                foreach (var l in _config.Lines)
                {
                    if (l.SearchRoi.Width <= 0 || l.SearchRoi.Height <= 0)
                    {
                        continue;
                    }

                    var lineNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, l.Name, StringComparison.OrdinalIgnoreCase));
                    using var matForLine = lineNode != null ? ResolveToolPreprocessForPreview(image, lineNode) : processed.Clone();
                    if (matForLine is null || matForLine.Empty())
                    {
                        continue;
                    }

                    var det = _lineDetector.DetectLongestLine(matForLine, l.SearchRoi, l.Canny1, l.Canny2, l.HoughThreshold, l.MinLineLength, l.MaxLineGap, originTeach, originFound, originAngleDeg);
                    var named = det with
                    {
                        Name = l.Name
                    };
                    detectedLines[l.Name] = named;
                    if (named.Found)
                    {
                        dst.Add(new OverlayLineItem { X1 = named.P1.X, Y1 = named.P1.Y, X2 = named.P2.X, Y2 = named.P2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = named.Name });
                    }
                }
            }

            // 2. Calipers
            if (image is not null && !image.Empty())
            {
                foreach (var c in _config.Calipers)
                {
                    if (c.SearchRoi.Width <= 0 || c.SearchRoi.Height <= 0)
                    {
                        continue;
                    }

                    var calNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, c.Name, StringComparison.OrdinalIgnoreCase));
                    using var matForCal = calNode != null ? ResolveToolPreprocessForPreview(image, calNode) : processed.Clone();
                    if (matForCal is null || matForCal.Empty())
                    {
                        continue;
                    }

                    var det = CaliperDetector.Detect(matForCal, c, originTeach, originFound, originAngleDeg);
                    if (det.Found)
                    {
                        dst.Add(new OverlayLineItem { X1 = det.LineP1.X, Y1 = det.LineP1.Y, X2 = det.LineP2.X, Y2 = det.LineP2.Y, Stroke = Brushes.Lime, StrokeThickness = 2.0, Label = c.Name });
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

            // 3. LinePairDetections
            if (_lineDetector is not null && processed is not null && !processed.Empty())
            {
                foreach (var lpd in _config.LinePairDetections)
                {
                    if (lpd.SearchRoi.Width <= 0 || lpd.SearchRoi.Height <= 0) continue;
                    var top = _lineDetector.DetectTopLines(processed, lpd.SearchRoi, lpd.Canny1, lpd.Canny2, lpd.HoughThreshold, lpd.MinLineLength, lpd.MaxLineGap, topN: 2, originTeach, originFound, originAngleDeg);
                    if (top.Count >= 2)
                    {
                        var l1 = top[0];
                        var l2 = top[1];
                        var (distPx, ca, cb) = Geometry2D.SegmentToSegmentDistance(l1.P1, l1.P2, l2.P1, l2.P2);
                        var value = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                            ? Geometry2D.DistanceMm(ca, cb, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                            : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                        var pass = value >= (lpd.Nominal - lpd.ToleranceMinus) && value <= (lpd.Nominal + lpd.TolerancePlus);
                        dst.Add(new OverlayLineItem { X1 = l1.P1.X, Y1 = l1.P1.Y, X2 = l1.P2.X, Y2 = l1.P2.Y, Stroke = Brushes.MediumPurple, Label = lpd.Name });
                        dst.Add(new OverlayLineItem { X1 = l2.P1.X, Y1 = l2.P1.Y, X2 = l2.P2.X, Y2 = l2.P2.Y, Stroke = Brushes.MediumPurple, Label = string.Empty });
                        dst.Add(new OverlayLineItem { X1 = ca.X, Y1 = ca.Y, X2 = cb.X, Y2 = cb.Y, Stroke = pass ? Brushes.Lime : Brushes.Red, Label = $"{lpd.Name}: {value:0.###}" });
                    }
                }
            }
    
            foreach (var dd in _config.LineToLineDistances)
            {
                if (string.IsNullOrWhiteSpace(dd.Name) || string.IsNullOrWhiteSpace(dd.LineA) || string.IsNullOrWhiteSpace(dd.LineB))
                {
                    continue;
                }
    
                if (!detectedLines.TryGetValue(dd.LineA, out var la) || !detectedLines.TryGetValue(dd.LineB, out var lb) || !la.Found || !lb.Found)
                {
                    continue;
                }
    
                var(distPx, ca, cb) = CalculateLineLineDistance(la, lb, dd.Mode);
                var mm = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(ca, cb, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                var pass = mm >= (dd.Nominal - dd.ToleranceMinus) && mm <= (dd.Nominal + dd.TolerancePlus);
                dst.Add(new OverlayLineItem { X1 = ca.X, Y1 = ca.Y, X2 = cb.X, Y2 = cb.Y, Stroke = pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {mm:0.00} mm" });
            }
    
            foreach (var dd in _config.PointToLineDistances)
            {
                if (string.IsNullOrWhiteSpace(dd.Name) || string.IsNullOrWhiteSpace(dd.Point) || string.IsNullOrWhiteSpace(dd.Line))
                {
                    continue;
                }
    
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, dd.Point, StringComparison.OrdinalIgnoreCase));
                if (p is null)
                {
                    continue;
                }
    
                if (!detectedLines.TryGetValue(dd.Line, out var l) || !l.Found)
                {
                    continue;
                }
    
                var pp = new Point2d(p.WorldPosition.X, p.WorldPosition.Y);
                var(distPx, closest) = CalculatePointLineDistance(pp, l, dd.Mode);
                var mm = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(pp, closest, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                var pass = mm >= (dd.Nominal - dd.ToleranceMinus) && mm <= (dd.Nominal + dd.TolerancePlus);
                dst.Add(new OverlayLineItem { X1 = pp.X, Y1 = pp.Y, X2 = closest.X, Y2 = closest.Y, Stroke = pass ? Brushes.Lime : Brushes.Red, Label = $"{dd.Name}: {mm:0.00} mm" });
            }
    
            foreach (var d in _config.Distances)
            {
                var pa = _config.Points.FirstOrDefault(x => string.Equals(x.Name, d.PointA, StringComparison.OrdinalIgnoreCase));
                var pb = _config.Points.FirstOrDefault(x => string.Equals(x.Name, d.PointB, StringComparison.OrdinalIgnoreCase));
                if (pa is null || pb is null)
                {
                    continue;
                }
    
                var paPoint = new Point2d(pa.WorldPosition.X, pa.WorldPosition.Y);
                var pbPoint = new Point2d(pb.WorldPosition.X, pb.WorldPosition.Y);
                var distPx = Geometry2D.Distance(paPoint, pbPoint);
                var mm = (_config != null && (_config.PixelsPerMmX > 0.0001 || _config.PixelsPerMmY > 0.0001))
                    ? Geometry2D.DistanceMm(paPoint, pbPoint, _config.GetEffectivePpmX(), _config.GetEffectivePpmY())
                    : (_config?.PixelsPerMm > 0 ? distPx / _config.PixelsPerMm : distPx);
                dst.Add(new OverlayLineItem { X1 = pa.WorldPosition.X, Y1 = pa.WorldPosition.Y, X2 = pb.WorldPosition.X, Y2 = pb.WorldPosition.Y, Stroke = Brushes.Yellow, Label = $"{d.Name}: {mm:0.00} mm" });
            }

            if (_config.SegmentLineDistances != null)
            {
                foreach (var sld in _config.SegmentLineDistances)
                {
                    RenderSegmentLineDistanceOverlay(sld, image, _lastRun, dst, originTeach, originFound, originAngleDeg);
                }
            }
        }

    }
}
