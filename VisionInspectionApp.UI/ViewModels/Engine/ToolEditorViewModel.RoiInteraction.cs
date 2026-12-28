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
        private static bool TryParseRoiLabel(string? labelRaw, out string name, out string kind)
        {
            name = string.Empty;
            kind = string.Empty;
            if (string.IsNullOrWhiteSpace(labelRaw))
            {
                return false;
            }

            var label = labelRaw.Trim();
            var statusStart = label.IndexOf('[');
            if (statusStart >= 0)
            {
                label = label[..statusStart].TrimEnd();
            }

            var separator = label.LastIndexOf(' ');
            if (separator <= 0 || separator == label.Length - 1)
            {
                return false;
            }

            name = label[..separator].Trim();
            kind = label[(separator + 1)..].Trim();
            return name.Length > 0 && kind.Length > 0;
        }

        private void OnRoiDeleted(string? labelRaw)
        {
            if (string.IsNullOrWhiteSpace(labelRaw) || _config is null)
            {
                return;
            }
    
            var label = labelRaw.Trim();
            // Defect / Origin / Point / Line deletes are not supported (for safety).
            // For BlobDetection we allow deleting: B (legacy inspect roi) and B#/BX# (multi rois).
            if (!TryParseRoiLabel(label, out var name, out var kind))
            {
                return;
            }

            if (kind.StartsWith("PR", StringComparison.OrdinalIgnoreCase) && TryDeletePreprocessMaskRoi(name, kind))
            {
                return;
            }

            if (string.Equals(kind, "CIR", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (c is null)
                {
                    return;
                }
    
                c.SearchRoi = new Roi();
                RunFlow();
                RequestAutoSave();
                return;
            }
    
            if (kind.StartsWith("SC", StringComparison.OrdinalIgnoreCase))
            {
                var sc = _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (sc is null)
                {
                    return;
                }
    
                if (string.Equals(kind, "SC", StringComparison.OrdinalIgnoreCase))
                {
                    sc.InspectRoi = new Roi();
                    sc.Rois.Clear();
                    RunFlow();
                    RequestAutoSave();
                    return;
                }
    
                // Multi ROI edit labels are index-based: SC1,SC2,... and SCX1,SCX2,...
                var scIsExclude = kind.StartsWith("SCX", StringComparison.OrdinalIgnoreCase);
                var scNumPart = scIsExclude ? kind.Substring(3) : kind.Substring(2);
                if (!int.TryParse(scNumPart, out var scIdx1) || scIdx1 <= 0)
                {
                    return;
                }
    
                var scIdx = scIdx1 - 1;
                if (scIdx < 0 || scIdx >= sc.Rois.Count)
                {
                    return;
                }
    
                sc.Rois.RemoveAt(scIdx);
                sc.InspectRoi = ComputeSurfaceCompareInspectRoi(sc);
                RunFlow();
                RequestAutoSave();
                return;
            }
    
            if (!kind.StartsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
    
            var b = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (b is null)
            {
                return;
            }
    
            if (string.Equals(kind, "B", StringComparison.OrdinalIgnoreCase))
            {
                b.InspectRoi = new Roi();
                b.Rois.Clear();
                RunFlow();
                RequestAutoSave();
                return;
            }
    
            // Multi ROI edit labels are index-based: B1,B2,... and BX1,BX2,...
            var isExclude = kind.StartsWith("BX", StringComparison.OrdinalIgnoreCase);
            var numPart = isExclude ? kind.Substring(2) : kind.Substring(1);
            if (!int.TryParse(numPart, out var idx1) || idx1 <= 0)
            {
                return;
            }
    
            var idx = idx1 - 1;
            if (idx < 0 || idx >= b.Rois.Count)
            {
                return;
            }
    
            b.Rois.RemoveAt(idx);
            b.InspectRoi = ComputeBlobInspectRoi(b);
            RunFlow();
            RequestAutoSave();
        }
    
        private static Roi ComputeSurfaceCompareInspectRoi(SurfaceCompareDefinition sc)
        {
            if (sc.Rois is null || sc.Rois.Count == 0)
            {
                return sc.InspectRoi;
            }
    
            var inc = sc.Rois.Where(x => x.Mode == BlobRoiMode.Include && x.Roi.Width > 0 && x.Roi.Height > 0).Select(x => x.Roi).ToList();
            if (inc.Count == 0)
            {
                return sc.InspectRoi;
            }
    
            var minX = inc.Min(x => x.X);
            var minY = inc.Min(x => x.Y);
            var maxX = inc.Max(x => x.X + x.Width);
            var maxY = inc.Max(x => x.Y + x.Height);
            return new Roi
            {
                X = minX,
                Y = minY,
                Width = Math.Max(1, maxX - minX),
                Height = Math.Max(1, maxY - minY)
            };
        }

        /// Kéo vẽ ROI mới trên Canvas. Buộc RefreshPreviews() chạy ĐỒNG BỘ để overlay được dựng xong
        /// trước khi ImageViewerControl gọi RedrawOverlays() ngay sau lệnh commit.
        /// </summary>
        private void OnRoiSelected(object? arg)
        {
            if (_config is null)
            {
                return;
            }

            System.Threading.Interlocked.Increment(ref _forceSyncPreviewRefresh);
            try
            {
                OnRoiSelectedCore(arg);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _forceSyncPreviewRefresh);
            }
        }

        private void OnRoiSelectedCore(object? arg)
        {
            if (_config is null)
            {
                return;
            }
    
            if (arg is RoiSelection rs)
            {
                // Treat drawing as "set this ROI" for the active label (S/T/L/DefectROI)
                // Special case: BlobDetection supports multi ROI include/exclude
                if (SelectedNode is not null && string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(SelectedNode.RefName))
                {
                    var def = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                    if (def is not null)
                    {
                        if (rs.Modifiers.HasFlag(ModifierKeys.Control))
                        {
                            def.Rois.Add(new BlobRoiDefinition { Mode = BlobRoiMode.Include, Roi = rs.Roi });
                            def.InspectRoi = ComputeBlobInspectRoi(def);
                        }
                        else if (rs.Modifiers.HasFlag(ModifierKeys.Shift))
                        {
                            def.Rois.Add(new BlobRoiDefinition { Mode = BlobRoiMode.Exclude, Roi = rs.Roi });
                            def.InspectRoi = ComputeBlobInspectRoi(def);
                        }
                        else
                        {
                            var unTransformedRoi = UnTransformRoi(rs.Roi, rs.Label);
                            ApplyRoiForLabel(rs.Label, unTransformedRoi);
                            def.InspectRoi = ComputeBlobInspectRoi(def);
                        }
                    }
                }
                else
                {
                    var unTransformedRoi = UnTransformRoi(rs.Roi, rs.Label);
                    ApplyRoiForLabel(rs.Label, unTransformedRoi);
                }
    
                RefreshPreviews();
                RaiseToolPropertyPanelsChanged();
                RequestAutoSave();
                return;
            }
    
            if (arg is Roi roi)
            {
                // Fallback: when no label is available, apply to the selected node's primary ROI
                if (SelectedNode is null)
                {
                    return;
                }
    
                if (IsOriginNodeType(SelectedNode.Type))
                {
                    var targetOrigin = SelectedOriginDef(createIfMissing: true) ?? _config.Origin;
                    targetOrigin.SearchRoi = roi;
                }
                else if (string.Equals(SelectedNode.Type, "Point", StringComparison.OrdinalIgnoreCase))
                {
                    var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                    if (p is not null)
                        p.SearchRoi = roi;
                }
                else if (string.Equals(SelectedNode.Type, "Line", StringComparison.OrdinalIgnoreCase))
                {
                    var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                    if (l is not null)
                        l.SearchRoi = roi;
                }
                else if (string.Equals(SelectedNode.Type, "DefectRoi", StringComparison.OrdinalIgnoreCase))
                {
                    _config.DefectConfig.InspectRoi = roi;
                }
                else if (string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
                {
                    var b = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                    if (b is not null)
                        b.InspectRoi = roi;
                }
                else if (string.Equals(SelectedNode.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase))
                {
                    var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                    if (c is not null)
                        c.SearchRoi = roi;
                }
    
                RefreshPreviews();
                RaiseToolPropertyPanelsChanged();
                RequestAutoSave();
            }
        }

        private void ApplyRoiForLabel(string labelRaw, Roi roi)
        {
            if (_config is null)
            {
                return;
            }
    
            if (string.IsNullOrWhiteSpace(labelRaw))
            {
                return;
            }
    
            var label = labelRaw.Trim();
            if (string.Equals(label, "DefectROI", StringComparison.OrdinalIgnoreCase))
            {
                _config.DefectConfig.InspectRoi = roi;
                return;
            }
    
            if (string.Equals(label, "Origin S", StringComparison.OrdinalIgnoreCase))
            {
                var targetOrigin = SelectedOriginDef(createIfMissing: true) ?? _config.Origin;
                targetOrigin.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(label, "Origin T", StringComparison.OrdinalIgnoreCase))
            {
                var targetOrigin = SelectedOriginDef(createIfMissing: true) ?? _config.Origin;
                targetOrigin.TemplateRoi = roi;
                targetOrigin.WorldPosition = RoiCenterToWorld(roi);
                return;
            }
    
            if (!TryParseRoiLabel(label, out var name, out var kind))
            {
                return;
            }
            if (string.Equals(kind, "S", StringComparison.OrdinalIgnoreCase))
            {
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                    p.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(kind, "T", StringComparison.OrdinalIgnoreCase))
            {
                var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                {
                    p.TemplateRoi = roi;
                    p.WorldPosition = RoiCenterToWorld(roi);
                    TrySaveTemplateImage(name, roi, isOrigin: false, pointName: name);
                }
    
                return;
            }
    
            if (string.Equals(kind, "L", StringComparison.OrdinalIgnoreCase))
            {
                var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (l is not null)
                    l.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(kind, "Cal", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (c is not null)
                {
                    c.SearchRoi = roi;
                    SyncCaliperStripsFromRoi(c);
                }
                return;
            }
    
            if (string.Equals(kind, "LP", StringComparison.OrdinalIgnoreCase))
            {
                var l = _config.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (l is not null)
                    l.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(kind, "EPD", StringComparison.OrdinalIgnoreCase))
            {
                var e = _config.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (e is not null)
                {
                    e.SearchRoi = roi;
                    SyncEpdStripsFromRoi(e);
                }
                return;
            }
    
            if (string.Equals(kind, "CIR", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (c is not null)
                    c.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(kind, "C", StringComparison.OrdinalIgnoreCase))
            {
                var c = _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (c is not null)
                    c.SearchRoi = roi;
                return;
            }

            if (string.Equals(kind, "OCR", StringComparison.OrdinalIgnoreCase) || (string.Equals(kind, "S", StringComparison.OrdinalIgnoreCase) && _config.Ocrs.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))))
            {
                var ocr = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (ocr is not null)
                    ocr.SearchRoi = roi;
                return;
            }

            if (string.Equals(kind, "Crop", StringComparison.OrdinalIgnoreCase))
            {
                var cropDef = _config.Crops.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cropDef is not null)
                    cropDef.CropRoi = roi;
                return;
            }

            if (string.Equals(kind, "Sample", StringComparison.OrdinalIgnoreCase))
            {
                var cdDef = _config.ColorDiffs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cdDef is not null)
                    cdDef.InspectRoi = roi;
                return;
            }

            if (string.Equals(kind, "Ref", StringComparison.OrdinalIgnoreCase))
            {
                var cdDef = _config.ColorDiffs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cdDef is not null)
                    cdDef.RefRoi = roi;
                return;
            }
    
            if (kind.StartsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                var b = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (b is null)
                {
                    return;
                }
    
                if (string.Equals(kind, "B", StringComparison.OrdinalIgnoreCase))
                {
                    b.InspectRoi = roi;
                    return;
                }
    
                // Multi ROI edit labels:
                // - Include:  B1, B2, ...
                // - Exclude:  BX1, BX2, ...
                var isExclude = kind.StartsWith("BX", StringComparison.OrdinalIgnoreCase);
                var numPart = isExclude ? kind.Substring(2) : kind.Substring(1);
                if (!int.TryParse(numPart, out var idx1) || idx1 <= 0)
                {
                    return;
                }
    
                var idx = idx1 - 1;
                if (idx < 0)
                {
                    return;
                }

                if (idx >= b.Rois.Count)
                {
                    return;
                }
    
                b.Rois[idx].Mode = isExclude ? BlobRoiMode.Exclude : BlobRoiMode.Include;
                b.Rois[idx].Roi = roi;
                b.InspectRoi = ComputeBlobInspectRoi(b);
                return;
            }
    
            if (kind.StartsWith("SC", StringComparison.OrdinalIgnoreCase))
            {
                var sc = _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (sc is null)
                {
                    return;
                }
    
                if (string.Equals(kind, "SC", StringComparison.OrdinalIgnoreCase))
                {
                    sc.InspectRoi = roi;
                    if (sc.TemplateRoi.Width <= 0 || sc.TemplateRoi.Height <= 0)
                    {
                        sc.TemplateRoi = roi;
                    }

                    return;
                }
    
                if (string.Equals(kind, "SCT", StringComparison.OrdinalIgnoreCase))
                {
                    sc.TemplateRoi = roi;
                    return;
                }
    
                // Multi ROI edit labels:
                // - Include:  SC1, SC2, ...
                // - Exclude:  SCX1, SCX2, ...
                var isExclude = kind.StartsWith("SCX", StringComparison.OrdinalIgnoreCase);
                var numPart = isExclude ? kind.Substring(3) : kind.Substring(2);
                if (!int.TryParse(numPart, out var idx1) || idx1 <= 0)
                {
                    return;
                }
    
                var idx = idx1 - 1;
                if (idx < 0 || idx >= sc.Rois.Count)
                {
                    return;
                }
    
                sc.Rois[idx].Mode = isExclude ? BlobRoiMode.Exclude : BlobRoiMode.Include;
                sc.Rois[idx].Roi = roi;
                sc.InspectRoi = ComputeSurfaceCompareInspectRoi(sc);
                return;
            }

            if (kind.StartsWith("CC", StringComparison.OrdinalIgnoreCase))
            {
                var cc = _config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cc is null) return;

                if (string.Equals(kind, "CC", StringComparison.OrdinalIgnoreCase))
                {
                    cc.InspectRoi = roi;
                    if (cc.TemplateRoi.Width <= 0 || cc.TemplateRoi.Height <= 0) cc.TemplateRoi = roi;
                    return;
                }

                if (string.Equals(kind, "CCT", StringComparison.OrdinalIgnoreCase))
                {
                    cc.TemplateRoi = roi;
                    if (cc.InspectRoi.Width <= 0 || cc.InspectRoi.Height <= 0) cc.InspectRoi = roi;
                    return;
                }
            }

            if (string.Equals(kind, "OC", StringComparison.OrdinalIgnoreCase))
            {
                var oc = _config.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (oc is not null)
                {
                    oc.SearchRoi = roi;
                    if (oc.TemplateRoi.Width <= 0 || oc.TemplateRoi.Height <= 0)
                    {
                        oc.TemplateRoi = roi;
                    }
                }
                return;
            }

            if (string.Equals(kind, "OCT", StringComparison.OrdinalIgnoreCase))
            {
                var oc = _config.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (oc is not null)
                {
                    oc.TemplateRoi = roi;
                    if (oc.SearchRoi.Width <= 0 || oc.SearchRoi.Height <= 0)
                    {
                        oc.SearchRoi = roi;
                    }
                    // KHÔNG tự động ghi đè template khi di chuyển/resize/xoay Template ROI.
                    // Người dùng sẽ chủ động bấm nút "Dạy Mẫu (Set Template)".
                }
                return;
            }

            if (kind.StartsWith("PR", StringComparison.OrdinalIgnoreCase))
            {
                var preDef = _config.PreprocessNodes.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (preDef is not null && preDef.Rois is not null)
                {
                    var vParts = kind.Split("_V", StringSplitOptions.RemoveEmptyEntries);
                    var roiKind = vParts[0];

                    var digitsStr = new string(roiKind.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digitsStr, out var idx) && idx >= 1 && idx <= preDef.Rois.Count)
                    {
                        var targetRoi = preDef.Rois[idx - 1];

                        // If dragging an individual vertex handle V1, V2, ... Vn:
                        if (vParts.Length == 2 && int.TryParse(vParts[1], out var vIdx) && vIdx >= 1 && targetRoi.PolygonPoints != null && vIdx <= targetRoi.PolygonPoints.Count)
                        {
                            targetRoi.PolygonPoints[vIdx - 1] = new Point2dModel
                            {
                                X = Math.Round(roi.X + roi.Width / 2.0),
                                Y = Math.Round(roi.Y + roi.Height / 2.0)
                            };
                            return;
                        }

                        if (targetRoi.Shape == PreprocessRoiShape.Circle)
                        {
                            targetRoi.CircleRadius = (int)Math.Max(5, Math.Max(roi.Width, roi.Height) / 2.0);
                            targetRoi.CircleCenterX = (int)(roi.X + roi.Width / 2.0);
                            targetRoi.CircleCenterY = (int)(roi.Y + roi.Height / 2.0);
                        }
                        else if (targetRoi.Shape == PreprocessRoiShape.Polygon)
                        {
                            if (targetRoi.PolygonPoints != null && targetRoi.PolygonPoints.Count >= 3)
                            {
                                double oldMinX = targetRoi.PolygonPoints.Min(p => p.X);
                                double oldMinY = targetRoi.PolygonPoints.Min(p => p.Y);
                                double oldW = Math.Max(1.0, targetRoi.PolygonPoints.Max(p => p.X) - oldMinX);
                                double oldH = Math.Max(1.0, targetRoi.PolygonPoints.Max(p => p.Y) - oldMinY);

                                double scaleX = roi.Width / oldW;
                                double scaleY = roi.Height / oldH;

                                for (int pIdx = 0; pIdx < targetRoi.PolygonPoints.Count; pIdx++)
                                {
                                    var p = targetRoi.PolygonPoints[pIdx];
                                    targetRoi.PolygonPoints[pIdx] = new Point2dModel
                                    {
                                        X = Math.Round(roi.X + (p.X - oldMinX) * scaleX),
                                        Y = Math.Round(roi.Y + (p.Y - oldMinY) * scaleY)
                                    };
                                }
                            }
                        }
                        else
                        {
                            targetRoi.X = (int)roi.X;
                            targetRoi.Y = (int)roi.Y;
                            targetRoi.Width = (int)roi.Width;
                            targetRoi.Height = (int)roi.Height;
                            targetRoi.Angle = roi.Angle;
                        }
                    }
                }
                return;
            }
        }
    
        private static Roi ComputeBlobInspectRoi(BlobDetectionDefinition b)
        {
            if (b.Rois is null || b.Rois.Count == 0)
            {
                return b.InspectRoi;
            }
    
            var inc = b.Rois.Where(x => x.Mode == BlobRoiMode.Include && x.Roi.Width > 0 && x.Roi.Height > 0).Select(x => x.Roi).ToList();
            if (inc.Count == 0)
            {
                return b.InspectRoi;
            }
    
            var minX = inc.Min(x => x.X);
            var minY = inc.Min(x => x.Y);
            var maxX = inc.Max(x => x.X + x.Width);
            var maxY = inc.Max(x => x.Y + x.Height);
            return new Roi
            {
                X = minX,
                Y = minY,
                Width = Math.Max(1, maxX - minX),
                Height = Math.Max(1, maxY - minY)
            };
        }

        private Roi? GetRoiForLabel(string labelRaw)
        {
            if (_config is null || string.IsNullOrWhiteSpace(labelRaw)) return null;
            var label = labelRaw.Trim();
            var statusStart = label.IndexOf('[');
            if (statusStart >= 0)
            {
                label = label[..statusStart].TrimEnd();
            }
            if (string.Equals(label, "DefectROI", StringComparison.OrdinalIgnoreCase)) return _config.DefectConfig.InspectRoi;
            if (string.Equals(label, "Origin S", StringComparison.OrdinalIgnoreCase)) return (SelectedOriginDef() ?? _config.Origin).SearchRoi;
            if (string.Equals(label, "Origin T", StringComparison.OrdinalIgnoreCase)) return (SelectedOriginDef() ?? _config.Origin).TemplateRoi;
            if (!TryParseRoiLabel(label, out var name, out var kind)) return null;
            if (string.Equals(kind, "Point", StringComparison.OrdinalIgnoreCase))
            {
                var cp = _config.CreatePoints?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cp != null) return new Roi { X = (int)cp.X - 10, Y = (int)cp.Y - 10, Width = 20, Height = 20 };
            }
            if (string.Equals(kind, "Line", StringComparison.OrdinalIgnoreCase))
            {
                var cl = _config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cl != null)
                {
                    double minX = Math.Min(cl.X1, cl.X2);
                    double minY = Math.Min(cl.Y1, cl.Y2);
                    double w = Math.Max(10, Math.Abs(cl.X2 - cl.X1));
                    double h = Math.Max(10, Math.Abs(cl.Y2 - cl.Y1));
                    return new Roi { X = (int)minX, Y = (int)minY, Width = (int)w, Height = (int)h, Angle = cl.Angle };
                }
            }
            if (string.Equals(kind, "Rect", StringComparison.OrdinalIgnoreCase))
            {
                var cr = _config.CreateRects?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cr != null)
                {
                    var (tlX, tlY) = GeometryCreationProcessor.CalculateRectTopLeft(cr.X, cr.Y, cr.Width, cr.Height, cr.Anchor);
                    return new Roi { X = (int)tlX, Y = (int)tlY, Width = (int)cr.Width, Height = (int)cr.Height, Angle = cr.Angle };
                }
            }
            if (string.Equals(kind, "Circle", StringComparison.OrdinalIgnoreCase))
            {
                var cc = _config.CreateCircles?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (cc != null)
                {
                    int r = (int)cc.Radius;
                    return new Roi { X = (int)cc.CenterX - r, Y = (int)cc.CenterY - r, Width = r * 2, Height = r * 2 };
                }
            }
            if (string.Equals(kind, "S", StringComparison.OrdinalIgnoreCase)) return _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "T", StringComparison.OrdinalIgnoreCase)) return _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.TemplateRoi;
            if (string.Equals(kind, "L", StringComparison.OrdinalIgnoreCase)) return _config.Lines.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "Cal", StringComparison.OrdinalIgnoreCase)) return _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "LP", StringComparison.OrdinalIgnoreCase)) return _config.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "EPD", StringComparison.OrdinalIgnoreCase)) return _config.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "CIR", StringComparison.OrdinalIgnoreCase)) return _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "Crop", StringComparison.OrdinalIgnoreCase)) return _config.Crops.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.CropRoi;
            if (string.Equals(kind, "Sample", StringComparison.OrdinalIgnoreCase)) return _config.ColorDiffs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.InspectRoi;
            if (string.Equals(kind, "Ref", StringComparison.OrdinalIgnoreCase)) return _config.ColorDiffs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.RefRoi;
            if (string.Equals(kind, "C", StringComparison.OrdinalIgnoreCase)) return _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "OCR", StringComparison.OrdinalIgnoreCase)) return _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (kind.StartsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                var blob = _config.BlobDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (blob is null) return null;
                if (string.Equals(kind, "B", StringComparison.OrdinalIgnoreCase)) return blob.InspectRoi;
                var blobIndexText = kind.StartsWith("BX", StringComparison.OrdinalIgnoreCase) ? kind[2..] : kind[1..];
                return int.TryParse(blobIndexText, out var blobIndex) && blobIndex > 0 && blobIndex <= blob.Rois.Count
                    ? blob.Rois[blobIndex - 1].Roi
                    : null;
            }
            if (string.Equals(kind, "SCT", StringComparison.OrdinalIgnoreCase)) return _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.TemplateRoi;
            if (kind.StartsWith("SC", StringComparison.OrdinalIgnoreCase))
            {
                var surface = _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (surface is null) return null;
                if (string.Equals(kind, "SC", StringComparison.OrdinalIgnoreCase)) return surface.InspectRoi;
                var surfaceIndexText = kind.StartsWith("SCX", StringComparison.OrdinalIgnoreCase) ? kind[3..] : kind[2..];
                return int.TryParse(surfaceIndexText, out var surfaceIndex) && surfaceIndex > 0 && surfaceIndex <= surface.Rois.Count
                    ? surface.Rois[surfaceIndex - 1].Roi
                    : null;
            }
            if (string.Equals(kind, "CC", StringComparison.OrdinalIgnoreCase)) return _config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.InspectRoi;
            if (string.Equals(kind, "CCT", StringComparison.OrdinalIgnoreCase)) return _config.ContourCompares.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.TemplateRoi;
            if (string.Equals(kind, "OC", StringComparison.OrdinalIgnoreCase)) return _config.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.SearchRoi;
            if (string.Equals(kind, "OCT", StringComparison.OrdinalIgnoreCase)) return _config.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.TemplateRoi;
            if (kind.StartsWith("PR", StringComparison.OrdinalIgnoreCase))
            {
                var preDef = _config.PreprocessNodes.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (preDef is not null && preDef.Rois is not null)
                {
                    var vParts = kind.Split("_V", StringSplitOptions.RemoveEmptyEntries);
                    var roiKind = vParts[0];

                    var digitsStr = new string(roiKind.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digitsStr, out var idx) && idx >= 1 && idx <= preDef.Rois.Count)
                    {
                        var r = preDef.Rois[idx - 1];
                        if (vParts.Length == 2 && int.TryParse(vParts[1], out var vIdx) && vIdx >= 1 && r.PolygonPoints != null && vIdx <= r.PolygonPoints.Count)
                        {
                            var pt = r.PolygonPoints[vIdx - 1];
                            int handleSize = 14;
                            return new Roi { X = (int)(pt.X - handleSize / 2.0), Y = (int)(pt.Y - handleSize / 2.0), Width = handleSize, Height = handleSize };
                        }

                        if (r.Shape == PreprocessRoiShape.Circle)
                        {
                            int rad = Math.Max(5, r.CircleRadius);
                            return new Roi { X = r.CircleCenterX - rad, Y = r.CircleCenterY - rad, Width = rad * 2, Height = rad * 2 };
                        }
                        if (r.Shape == PreprocessRoiShape.Polygon && r.PolygonPoints != null && r.PolygonPoints.Count >= 3)
                        {
                            double minX = r.PolygonPoints.Min(p => p.X);
                            double minY = r.PolygonPoints.Min(p => p.Y);
                            double maxX = r.PolygonPoints.Max(p => p.X);
                            double maxY = r.PolygonPoints.Max(p => p.Y);
                            return new Roi { X = (int)minX, Y = (int)minY, Width = Math.Max(10, (int)(maxX - minX)), Height = Math.Max(10, (int)(maxY - minY)) };
                        }
                        return new Roi { X = r.X, Y = r.Y, Width = r.Width, Height = r.Height, Angle = r.Angle };
                    }
                }
                return null;
            }
            return null;
        }


        /// <summary>
        /// Thao tác chỉnh sửa ROI (move / resize / rotate / kéo vẽ ROI mới) hoặc xoá ROI.
        /// Trong suốt thời gian xử lý, buộc RefreshPreviews() chạy ĐỒNG BỘ để OverlayItems được
        /// cập nhật xong TRƯỚC khi ImageViewerControl vẽ lại overlay (RedrawOverlays).
        /// </summary>
        private void OnRoiEdited(RoiSelection? sel)
        {
            if (sel is null || _config is null || string.IsNullOrWhiteSpace(sel.Label))
            {
                return;
            }

            System.Threading.Interlocked.Increment(ref _forceSyncPreviewRefresh);
            try
            {
                OnRoiEditedCore(sel);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _forceSyncPreviewRefresh);
            }
        }

        private void OnRoiEditedCore(RoiSelection? sel)
        {
            if (sel is null || _config is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(sel.Label))
            {
                return;
            }

            var rawLabel = sel.Label.Trim();
            var statusStart = rawLabel.IndexOf('[');
            var label = statusStart >= 0 ? rawLabel[..statusStart].TrimEnd() : rawLabel;
            var oldRoi = GetRoiForLabel(label);
            var oldRoiCopy = oldRoi is not null ? new Roi { X = oldRoi.X, Y = oldRoi.Y, Width = oldRoi.Width, Height = oldRoi.Height, Angle = oldRoi.Angle } : null;
            var roi = UnTransformRoi(sel.Roi, label);

            if (IsPreprocessMaskRoiLabel(label))
            {
                HandlePreprocessMaskRoiEdited(rawLabel, oldRoiCopy, roi);
                return;
            }

            if (oldRoiCopy is not null && (Math.Abs(oldRoiCopy.X - roi.X) > 0.1 || Math.Abs(oldRoiCopy.Y - roi.Y) > 0.1 || Math.Abs(oldRoiCopy.Width - roi.Width) > 0.1 || Math.Abs(oldRoiCopy.Height - roi.Height) > 0.1 || Math.Abs(oldRoiCopy.Angle - roi.Angle) > 0.1))
            {
                var newRoiCopy = new Roi { X = roi.X, Y = roi.Y, Width = roi.Width, Height = roi.Height, Angle = roi.Angle };
                var labelToUpdate = rawLabel;
                UndoManager.Execute(new UndoRedoManager.DelegateAction(
                    doAction: () =>
                    {
                        ApplyRoiForLabel(labelToUpdate, newRoiCopy);
                        RefreshPreviews();
                        RequestAutoSave();
                    },
                    undoAction: () =>
                    {
                        ApplyRoiForLabel(labelToUpdate, oldRoiCopy);
                        RefreshPreviews();
                        RequestAutoSave();
                    }
                ));
            }

            if (string.Equals(label, "DefectROI", StringComparison.OrdinalIgnoreCase))
            {
                _config.DefectConfig.InspectRoi = roi;
                RefreshPreviews();
                RequestAutoSave();
                return;
            }
    
            if (string.Equals(label, "Origin S", StringComparison.OrdinalIgnoreCase))
            {
                var targetOrigin = SelectedOriginDef(createIfMissing: true) ?? _config.Origin;
                targetOrigin.SearchRoi = roi;
                if (targetOrigin.TemplateRoi.Width <= 0 || targetOrigin.TemplateRoi.Height <= 0)
                {
                    targetOrigin.TemplateRoi = roi;
                    targetOrigin.WorldPosition = RoiCenterToWorld(roi);
                }
    
                RefreshPreviews();
                RequestAutoSave();
                return;
            }
    
            if (string.Equals(label, "Origin T", StringComparison.OrdinalIgnoreCase))
            {
                // Khung Template ROI là Read-Only trên Canvas chính (việc Train/chỉnh sửa Template ROI được thực hiện trong cửa sổ Train Template)
                return;
            }
    
            if (TryParseRoiLabel(label, out var name, out var kind))
            {
                if (string.Equals(kind, "S", StringComparison.OrdinalIgnoreCase))
                {
                    var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (p is not null)
                    {
                        p.SearchRoi = roi;
                        if (p.TemplateRoi.Width <= 0 || p.TemplateRoi.Height <= 0)
                        {
                            p.TemplateRoi = roi;
                            p.WorldPosition = RoiCenterToWorld(roi);
                        }

                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "Sample", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kind, "Ref", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }
    
                if (string.Equals(kind, "T", StringComparison.OrdinalIgnoreCase))
                {
                    var p = _config.Points.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (p is not null)
                    {
                        p.TemplateRoi = roi;
                        p.WorldPosition = RoiCenterToWorld(roi);
                        TrySaveTemplateImage(name, roi, isOrigin: false, pointName: name);
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "L", StringComparison.OrdinalIgnoreCase))
                {
                    var l = _config.Lines.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (l is not null)
                    {
                        l.SearchRoi = roi;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "LP", StringComparison.OrdinalIgnoreCase))
                {
                    var l = _config.LinePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (l is not null)
                    {
                        l.SearchRoi = roi;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "Cal", StringComparison.OrdinalIgnoreCase))
                {
                    var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (c is not null)
                    {
                        c.SearchRoi = roi;
                        SyncCaliperStripsFromRoi(c);
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "Cal_Strip", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Strip", StringComparison.OrdinalIgnoreCase))
                {
                    var c = _config.Calipers.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (c is not null)
                    {
                        SyncCaliperStripsFromRoi(c);
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "EPD", StringComparison.OrdinalIgnoreCase))
                {
                    var e = _config.EdgePairDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (e is not null)
                    {
                        e.SearchRoi = roi;
                        SyncEpdStripsFromRoi(e);
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "C", StringComparison.OrdinalIgnoreCase))
                {
                    var c = _config.CodeDetections.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (c is not null)
                    {
                        c.SearchRoi = roi;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "OCR", StringComparison.OrdinalIgnoreCase))
                {
                    var ocr = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (ocr is not null)
                    {
                        ocr.SearchRoi = roi;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (string.Equals(kind, "CIR", StringComparison.OrdinalIgnoreCase))
                {
                    var c = _config.CircleFinders.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (c is not null)
                    {
                        c.SearchRoi = roi;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
    
                if (kind.StartsWith("B", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }
    
                if (kind.StartsWith("SC", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }

                if (kind.StartsWith("CC", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }

                if (string.Equals(kind, "OC", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "OCT", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }

                if (kind.StartsWith("PR", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyRoiForLabel(label, roi);
                    OnPropertyChanged(nameof(PreprocessRois));
                    RefreshPreviews();
                    RequestAutoSave();
                    return;
                }

                if (string.Equals(kind, "Point", StringComparison.OrdinalIgnoreCase))
                {
                    var cp = _config.CreatePoints?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (cp is not null)
                    {
                        cp.X = roi.X + roi.Width / 2.0;
                        cp.Y = roi.Y + roi.Height / 2.0;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "Line", StringComparison.OrdinalIgnoreCase))
                {
                    var cl = _config.CreateLines?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (cl is not null)
                    {
                        cl.X1 = roi.X;
                        cl.Y1 = roi.Y;
                        cl.X2 = roi.X + roi.Width;
                        cl.Y2 = roi.Y + roi.Height;
                        cl.Angle = roi.Angle;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "Rect", StringComparison.OrdinalIgnoreCase))
                {
                    var cr = _config.CreateRects?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (cr is not null)
                    {
                        cr.Width = roi.Width;
                        cr.Height = roi.Height;
                        cr.Angle = roi.Angle;
                        var (anchorX, anchorY) = GeometryCreationProcessor.CalculateAnchorFromTopLeft(roi.X, roi.Y, roi.Width, roi.Height, cr.Anchor);
                        cr.X = anchorX;
                        cr.Y = anchorY;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }

                if (string.Equals(kind, "Circle", StringComparison.OrdinalIgnoreCase))
                {
                    var cc = _config.CreateCircles?.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (cc is not null)
                    {
                        cc.CenterX = roi.X + roi.Width / 2.0;
                        cc.CenterY = roi.Y + roi.Height / 2.0;
                        cc.Radius = Math.Min(roi.Width, roi.Height) / 2.0;
                        RefreshPreviews();
                        RequestAutoSave();
                        return;
                    }
                }
            }
    
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
            RequestAutoSave();
        }

        private OverlayRectItem CreateRotatedRoiWithPose(Roi roi, System.Windows.Media.Brush? stroke, string? label, DoubleCollection? dashArray = null, bool isCaliperStrip = false, bool isHorizontalStrip = true)
        {
            return CreateRotatedRoiWithPose(new OpenCvSharp.Rect(roi.X, roi.Y, roi.Width, roi.Height), stroke, label, roi.Angle, dashArray, isCaliperStrip, isHorizontalStrip);
        }

        private OverlayRectItem CreateRotatedRoiWithPose(OpenCvSharp.Rect roi, System.Windows.Media.Brush? stroke, string? label, double roiAngle = 0, DoubleCollection? dashArray = null, bool isCaliperStrip = false, bool isHorizontalStrip = true)
        {
            bool isStrip = isCaliperStrip || (!string.IsNullOrWhiteSpace(label) && label.EndsWith(" Cal_Strip", StringComparison.OrdinalIgnoreCase));

            var overlayRun = ActiveOverlayRun;
            var (branchOriginDef, branchOriginMatch) = ResolveBranchOriginAndMatch(SelectedNode, overlayRun);
            if (overlayRun is not null && branchOriginDef is not null && branchOriginMatch is not null && (branchOriginMatch.MatchRect.Width > 0 || branchOriginMatch.Position.X != 0 || branchOriginMatch.Position.Y != 0))
            {
                var originTeach = new OpenCvSharp.Point2d(branchOriginDef.WorldPosition.X, branchOriginDef.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && branchOriginDef.TemplateRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(branchOriginDef.TemplateRoi.X + branchOriginDef.TemplateRoi.Width / 2.0, branchOriginDef.TemplateRoi.Y + branchOriginDef.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && branchOriginDef.SearchRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(branchOriginDef.SearchRoi.X + branchOriginDef.SearchRoi.Width / 2.0, branchOriginDef.SearchRoi.Y + branchOriginDef.SearchRoi.Height / 2.0);
                }

                var mr = branchOriginMatch.MatchRect;
                var originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(branchOriginMatch.Position.X, branchOriginMatch.Position.Y);

                var angleDeg = branchOriginMatch.AngleDeg;

                var centerTeach = new OpenCvSharp.Point2d(roi.X + roi.Width / 2.0, roi.Y + roi.Height / 2.0);
                var centerFound = TransformPose(centerTeach, originTeach, originFound, angleDeg);

                var finalLabel = label;
                if (!string.IsNullOrWhiteSpace(label) && label.StartsWith("Origin", StringComparison.OrdinalIgnoreCase))
                {
                    var status = branchOriginMatch.Pass ? "OK" : "NG";
                    finalLabel = $"{label} [{status}] Score: {branchOriginMatch.Score:0.00} (Thr: {branchOriginMatch.Threshold:0.00}) Ang: {branchOriginMatch.AngleDeg:0.0}°";
                }

                return new OverlayRectItem
                {
                    X = (int)Math.Round(centerFound.X - roi.Width / 2.0),
                    Y = (int)Math.Round(centerFound.Y - roi.Height / 2.0),
                    Width = roi.Width,
                    Height = roi.Height,
                    Angle = roiAngle + angleDeg,
                    Stroke = branchOriginMatch.Pass ? stroke : System.Windows.Media.Brushes.Red,
                    Label = finalLabel,
                    DashArray = dashArray,
                    IsCaliperStrip = isStrip,
                    IsHorizontalStrip = isHorizontalStrip
                };
            }

            return new OverlayRectItem
            {
                X = roi.X,
                Y = roi.Y,
                Width = roi.Width,
                Height = roi.Height,
                Angle = roiAngle,
                Stroke = stroke,
                Label = label,
                DashArray = dashArray,
                IsCaliperStrip = isStrip,
                IsHorizontalStrip = isHorizontalStrip
            };
        }

        private OverlayRectItem CreateRotatedRoi(OpenCvSharp.Rect roi, System.Windows.Media.Brush? stroke, string? label)
        {
            return CreateRotatedRoi(new Roi { X = roi.X, Y = roi.Y, Width = roi.Width, Height = roi.Height }, stroke, label);
        }

        private PreprocessRoiDefinition? GetPreprocessRoiForLabel(string? label)
        {
            if (string.IsNullOrWhiteSpace(label) || _config?.PreprocessNodes is null) return null;
            if (!TryParseRoiLabel(label, out var name, out var kind)) return null;

            var preDef = _config.PreprocessNodes.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preDef is null || preDef.Rois is null) return null;

            var vParts = kind.Split("_V", StringSplitOptions.RemoveEmptyEntries);
            var roiKind = vParts[0];
            var digitsStr = new string(roiKind.Where(char.IsDigit).ToArray());
            if (int.TryParse(digitsStr, out var idx) && idx >= 1 && idx <= preDef.Rois.Count)
            {
                return preDef.Rois[idx - 1];
            }
            return null;
        }

        private bool IsRawImageRoi(string? label)
        {
            if (string.IsNullOrWhiteSpace(label)) return true;
            var l = label.Trim();
            if (l.StartsWith("Origin", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(l, "DefectROI", StringComparison.OrdinalIgnoreCase) ||
                   l.EndsWith("Crop", StringComparison.OrdinalIgnoreCase) ||
                   l.Contains("Crop", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (l.Contains("PR", StringComparison.OrdinalIgnoreCase))
            {
                var preRoi = GetPreprocessRoiForLabel(l);
                if (preRoi != null)
                {
                    return !preRoi.FollowOrigin;
                }
            }

            return false;
        }

        private Roi UnTransformRoi(Roi roi, string? label = null)
        {
            if (IsRawImageRoi(label) || _lastRun is null || _config is null || _lastRun.Origin is null)
            {
                return roi;
            }
    
            var originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
            var originFound = new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
            var angleDeg = _lastRun.Origin.AngleDeg;
            if (Math.Abs(angleDeg) < 0.0001 && Math.Abs(originFound.X - originTeach.X) < 0.0001 && Math.Abs(originFound.Y - originTeach.Y) < 0.0001)
            {
                return roi;
            }
    
            var centerFoundX = roi.X + roi.Width / 2.0;
            var centerFoundY = roi.Y + roi.Height / 2.0;
            var rotX = centerFoundX - (originFound.X - originTeach.X);
            var rotY = centerFoundY - (originFound.Y - originTeach.Y);
            var a = -angleDeg * Math.PI / 180.0;
            var cos = Math.Cos(a);
            var sin = Math.Sin(a);
            var dx = rotX - originTeach.X;
            var dy = rotY - originTeach.Y;
            var centerTeachX = dx * cos - dy * sin + originTeach.X;
            var centerTeachY = dx * sin + dy * cos + originTeach.Y;
            return new Roi
            {
                X = (int)Math.Round(centerTeachX - roi.Width / 2.0),
                Y = (int)Math.Round(centerTeachY - roi.Height / 2.0),
                Width = roi.Width,
                Height = roi.Height,
                Angle = Math.Round(roi.Angle - angleDeg, 1)
            };
        }
    
        private OverlayRectItem CreateRotatedRoi(Roi roi, System.Windows.Media.Brush? stroke, string? label)
        {
            var overlayRun = ActiveOverlayRun;
            if (!IsRawImageRoi(label) && overlayRun is not null && _config is not null && overlayRun.Origin is not null)
            {
                var originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                }
                var mr = overlayRun.Origin.MatchRect;
                var originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(overlayRun.Origin.Position.X, overlayRun.Origin.Position.Y);
                var angleDeg = overlayRun.Origin.AngleDeg;
                if (Math.Abs(angleDeg) < 0.0001 && Math.Abs(originFound.X - originTeach.X) < 0.0001 && Math.Abs(originFound.Y - originTeach.Y) < 0.0001)
                {
                    return new OverlayRectItem
                    {
                        X = roi.X,
                        Y = roi.Y,
                        Width = roi.Width,
                        Height = roi.Height,
                        Angle = roi.Angle,
                        Stroke = stroke,
                        Label = label
                    };
                }
    
                var centerTeachX = roi.X + roi.Width / 2.0;
                var centerTeachY = roi.Y + roi.Height / 2.0;
                var a = angleDeg * Math.PI / 180.0;
                var cos = Math.Cos(a);
                var sin = Math.Sin(a);
                var dx = centerTeachX - originTeach.X;
                var dy = centerTeachY - originTeach.Y;
                var rotX = dx * cos - dy * sin + originTeach.X;
                var rotY = dx * sin + dy * cos + originTeach.Y;
                var centerFoundX = rotX + (originFound.X - originTeach.X);
                var centerFoundY = rotY + (originFound.Y - originTeach.Y);
                return new OverlayRectItem
                {
                    X = (int)Math.Round(centerFoundX - roi.Width / 2.0),
                    Y = (int)Math.Round(centerFoundY - roi.Height / 2.0),
                    Width = roi.Width,
                    Height = roi.Height,
                    Angle = angleDeg + roi.Angle,
                    Stroke = stroke,
                    Label = label ?? string.Empty
                };
            }
    
            return new OverlayRectItem
            {
                X = roi.X,
                Y = roi.Y,
                Width = roi.Width,
                Height = roi.Height,
                Angle = roi.Angle,
                Stroke = stroke,
                Label = label ?? string.Empty
            };
        }

        private void GetOriginPose(out Point2d originTeach, out Point2d originFound, out double originAngleDeg)
        {
            originTeach = default;
            originFound = default;
            originAngleDeg = 0.0;
            if (_config?.Origin is null) return;

            var overlayRun = ActiveOverlayRun;
            var hasOriginPose = overlayRun?.Origin is not null && overlayRun.Origin.Pass && (overlayRun.Origin.MatchRect.Width > 0 || overlayRun.Origin.Position.X != 0 || overlayRun.Origin.Position.Y != 0);
            originTeach = (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                ? new Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Height / 2.0 + _config.Origin.TemplateRoi.Y)
                : new Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Height / 2.0 + _config.Origin.SearchRoi.Y);
            if (_config.Origin.WorldPosition.X != 0 || _config.Origin.WorldPosition.Y != 0)
            {
                originTeach = new Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
            }

            var mr = overlayRun?.Origin?.MatchRect ?? default;
            originFound = (mr.Width > 0 && mr.Height > 0)
                ? new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                : new Point2d(overlayRun?.Origin?.Position.X ?? originTeach.X, overlayRun?.Origin?.Position.Y ?? originTeach.Y);
            originAngleDeg = hasOriginPose ? overlayRun!.Origin.AngleDeg : 0.0;
        }

    }
}
