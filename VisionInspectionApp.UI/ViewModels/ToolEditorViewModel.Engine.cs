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
        [ObservableProperty]
        private string? _activeRoiLabel;
        private bool _finalPreviewDirty = true;
        private BitmapSource? _cachedFinalPreviewImage;
        private readonly System.Collections.Generic.Dictionary<string, (string SourcePath, Mat Image)> _imageSourcePreviewCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _cacheLock = new();

        private void SetImageSourceCache(string? nodeName, string sourcePath, Mat? mat)
        {
            if (string.IsNullOrWhiteSpace(nodeName) || mat is null || mat.IsDisposed || mat.Empty()) return;

            lock (_cacheLock)
            {
                if (_imageSourcePreviewCache.TryGetValue(nodeName, out var old))
                {
                    try { old.Image?.Dispose(); } catch { }
                }
                try
                {
                    _imageSourcePreviewCache[nodeName] = (sourcePath, mat.Clone());
                }
                catch { }
            }
        }

        private void ClearImageSourceCache(string? nodeName)
        {
            if (string.IsNullOrWhiteSpace(nodeName)) return;

            lock (_cacheLock)
            {
                if (_imageSourcePreviewCache.TryGetValue(nodeName, out var old))
                {
                    try { old.Image?.Dispose(); } catch { }
                    _imageSourcePreviewCache.Remove(nodeName);
                }
            }
        }

        private Mat? GetImageSourceCache(string? nodeName)
        {
            if (string.IsNullOrWhiteSpace(nodeName)) return null;

            lock (_cacheLock)
            {
                if (_imageSourcePreviewCache.TryGetValue(nodeName, out var cached))
                {
                    if (cached.Image is not null && !cached.Image.IsDisposed && !cached.Image.Empty())
                    {
                        try
                        {
                            return cached.Image.Clone();
                        }
                        catch
                        {
                            _imageSourcePreviewCache.Remove(nodeName);
                        }
                    }
                }
            }
            return null;
        }

        private void ClearAllImageSourceCache()
        {
            lock (_cacheLock)
            {
                foreach (var kv in _imageSourcePreviewCache.Values)
                {
                    try { kv.Image?.Dispose(); } catch { }
                }
                _imageSourcePreviewCache.Clear();
            }
        }
        private readonly DispatcherTimer _specEditPreviewTimer;
        private readonly DispatcherTimer _blobThresholdPreviewTimer;
        private readonly DispatcherTimer _continuousStatsTimer;
        private readonly System.Diagnostics.Stopwatch _continuousStopwatch = new();
        private CancellationTokenSource? _preprocessPreviewCts;
        private readonly object _preprocessPreviewLock = new();
        private int _lastPreviewImageWidth;
        private int _lastPreviewImageHeight;

        // ==================== PERFORMANCE PHASE 1: REFRESH COALESCING ====================
        /// <summary>Khoảng debounce gộp nhiều yêu cầu RefreshPreviews() vào 1 lượt duy nhất.</summary>
        private const int RefreshDebounceIntervalMs = 50;

        /// <summary>Timer gộp (coalesce) các yêu cầu làm mới Preview.</summary>
        private DispatcherTimer? _refreshThrottleTimer;

        /// <summary>
        /// Khi &gt; 0, MỌI lời gọi RefreshPreviews() sẽ chạy ĐỒNG BỘ ngay lập tức (bỏ qua debounce).
        ///
        /// Bắt buộc dùng trong ngữ cảnh thao tác ROI (kéo / resize / xoay / vẽ ROI mới):
        /// sau khi commit ROI, ImageViewerControl gọi RedrawOverlays() NGAY để vẽ lại overlay.
        /// Nếu lúc đó RefreshPreviews() còn bị debounce thì OverlayItems vẫn là danh sách CŨ,
        /// khiến ROI bị "giật về kích thước/vị trí cũ" trong ~15ms rồi mới vẽ lại đúng.
        /// </summary>
        private int _forceSyncPreviewRefresh;

        /// <summary>
        /// Cho phép chỉ định Dispatcher dùng cho cơ chế coalesce refresh.
        ///
        /// Production: để null → dùng <c>Application.Current?.Dispatcher</c> (và tự động chạy đồng bộ
        /// khi không có Application, ví dụ unit test headless).
        /// Test: gán Dispatcher của thread test để kiểm chứng đúng hành vi debounce/coalesce.
        /// </summary>
        public System.Windows.Threading.Dispatcher? RefreshCoalescingDispatcherOverride { get; set; }

        // ==================== PERFORMANCE PHASE 2: ONE SNAPSHOT / ONE PREPROCESS PER PASS ====================
        /// <summary>Đang trong 1 lượt refresh (dùng để tái sử dụng snapshot & ảnh preprocess).</summary>
        private bool _inRefreshPass;

        /// <summary>Snapshot ảnh dùng chung cho toàn bộ lượt refresh (chỉ clone 1 lần thay vì ≥2 lần 60MB).</summary>
        private Mat? _currentPassSnapshot;

        /// <summary>Ảnh đã áp dụng Global Preprocess, tính 1 lần duy nhất cho cả lượt refresh (lazy).</summary>
        private Mat? _currentPassPreprocessed;
        private bool _currentPassPreprocessComputed;

        /// <summary>Các Mat tạm phát sinh trong lượt refresh, sẽ được giải phóng khi kết thúc lượt.</summary>
        private readonly List<Mat> _passOwnedMats = new();

        private const int MaxBlobOverlayCount = 1000;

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
    
        private Mat GetNodeOutputImageForPreview(Mat raw, ToolGraphNodeViewModel node, bool skipPreprocessRoiMask = false)
        {
            if (_config is null || node is null) return raw.Clone();

            if (string.Equals(node.Type, "Crop", StringComparison.OrdinalIgnoreCase))
            {
                var cropDef = _config.Crops?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                using var inputMat = GetNodeInputImageForPreview(raw, node, "Image");
                return (cropDef != null && cropDef.CropRoi != null && cropDef.CropRoi.Width > 0 && cropDef.CropRoi.Height > 0)
                    ? CropProcessor.Run(inputMat, cropDef.CropRoi)
                    : inputMat.Clone();
            }

            if (string.Equals(node.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
            {
                var arithDef = _config.ImgArithmetics?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                using var matA = GetNodeInputImageForPreview(raw, node, "InA");
                using var matB = GetNodeInputImageForPreview(raw, node, "InB");
                return arithDef != null ? ImgArithmeticProcessor.Run(matA, matB, arithDef) : matA.Clone();
            }

            if (string.Equals(node.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
            {
                var imgSourceDef = _config.ImageSources?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (imgSourceDef is not null)
                {
                    // raw đến từ _sharedImage.GetSnapshot() vốn ĐÃ qua PrepareDisplayImageForSharedContext
                    // (tức đã Undistort đúng 1 lần khi EnableUndistort=true).
                    // TUYỆT ĐỐI KHÔNG gọi Undistort lần thứ 2 trên raw, tránh lệch méo giữa ảnh mẫu (2x undistort)
                    // và ảnh runtime trong InspectionService.Inspect (1x undistort).
                    if (raw is not null && !raw.IsDisposed && !raw.Empty())
                    {
                        return raw.Clone();
                    }

                    using var loadedMat = LoadImageFromSourceForPreview(imgSourceDef);
                    if (loadedMat is not null && !loadedMat.IsDisposed && !loadedMat.Empty())
                    {
                        return PrepareDisplayImageForSharedContext(loadedMat, imgSourceDef);
                    }
                    return new Mat();
                }
                return raw.Clone();
            }

            if (string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                var preDef = _config.PreprocessNodes?.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                var settings = preDef?.Settings ?? _config.Preprocess;
                var rois = preDef?.Rois;
                using var inputMat = GetNodeInputImageForPreview(raw, node, "In");

                OpenCvSharp.Point2d? originTeach = null;
                OpenCvSharp.Point2d? originFound = null;
                double originAngleDeg = 0.0;

                if (_lastRun?.Origin is not null && _lastRun.Origin.Pass && _config.Origin is not null)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                    var mr = _lastRun.Origin.MatchRect;
                    originFound = (mr.Width > 0 && mr.Height > 0)
                        ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                        : new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
                    originAngleDeg = _lastRun.Origin.AngleDeg;
                }

                return (_preprocessor is not null && inputMat is not null && !inputMat.Empty()) 
                    ? _preprocessor.Run(inputMat, settings, skipPreprocessRoiMask ? null : rois, originTeach, originFound, originAngleDeg) 
                    : (inputMat is not null && !inputMat.Empty() ? inputMat.Clone() : new Mat());
            }

            using var inMat = GetNodeInputImageForPreview(raw, node, "Image");
            return inMat.Clone();
        }

        public Mat PrepareDisplayImageForSharedContext(Mat rawMat, ImageSourceDefinition? sourceDef = null)
        {
            if (rawMat is null || rawMat.IsDisposed || rawMat.Empty()) return (rawMat != null && !rawMat.IsDisposed) ? rawMat.Clone() : new Mat();
            sourceDef ??= SelectedImageSourceDef() ?? _config?.ImageSources?.FirstOrDefault();
            if (sourceDef != null && sourceDef.EnableUndistort)
            {
                var calib = ChessboardCalibrationService.GetEffectiveCalibration(_config);
                if (calib != null && calib.IsCalibrated)
                {
                    return ChessboardCalibrationService.Undistort(rawMat, calib);
                }
            }
            return rawMat.Clone();
        }

        /// <summary>
        /// Đưa ảnh RAW nguồn vào _sharedImage sau khi qua đúng 1 bước Undistort (nếu EnableUndistort bật).
        /// Đảm bảo _sharedImage luôn đồng nhất không gian hiển thị / lấy mẫu với pipeline InspectionService.Inspect (1x Undistort).
        /// </summary>
        public void SetSharedImageForDisplay(Mat? rawMat, ImageSourceDefinition? sourceDef = null)
        {
            if (rawMat is null || rawMat.IsDisposed || rawMat.Empty())
            {
                _sharedImage.SetImage(null);
                return;
            }

            var displayMat = PrepareDisplayImageForSharedContext(rawMat, sourceDef);
            _sharedImage.SetImage(displayMat, transferOwnership: true);
        }

        public void UpdateSharedImageForImageSource(ImageSourceDefinition? sourceDef)
        {
            if (sourceDef == null) return;

            Mat? rawMat = null;
            try
            {
                // Ưu tiên lấy trực tiếp ảnh RAW gốc từ cache RAM để bảo toàn 100% độ phân giải (ví dụ 20MP)
                rawMat = GetImageSourceCache(sourceDef.Name);
                if (rawMat == null || rawMat.IsDisposed || rawMat.Empty())
                {
                    rawMat?.Dispose();
                    rawMat = LoadImageFromSourceForPreview(sourceDef);
                }

                if (rawMat == null || rawMat.IsDisposed || rawMat.Empty())
                {
                    rawMat?.Dispose();
                    rawMat = null;

                    using var currentSnap = _sharedImage.GetSnapshot();
                    if (currentSnap != null && !currentSnap.Empty())
                    {
                        rawMat = currentSnap.Clone();
                        SetImageSourceCache(sourceDef.Name, sourceDef.FilePath ?? "shared_snap", rawMat);
                    }
                }

                if (rawMat != null && !rawMat.IsDisposed && !rawMat.Empty())
                {
                    SetSharedImageForDisplay(rawMat, sourceDef);
                }
            }
            finally
            {
                // ✅ FIX RÒ RỈ: rawMat luôn là ảnh/bản clone do CHÍNH HÀM NÀY sở hữu
                // (từ GetImageSourceCache, LoadImageFromSourceForPreview hoặc currentSnap.Clone()).
                // Trước đây không dispose nên mỗi lần nạp Job / đổi nguồn ảnh rò rỉ ~1 ảnh full-size (~60MB).
                try { rawMat?.Dispose(); } catch { }
            }
        }

        private Mat GetNodeInputImageForPreview(Mat raw, ToolGraphNodeViewModel node, string targetPort = "Image")
        {
            if (_config is null || node is null) return raw.Clone();

            var edges = _config.ToolGraph?.Edges ?? new();
            var nodesById = Nodes.Where(n => !string.IsNullOrWhiteSpace(n.Id)).ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

            var inEdge = edges.FirstOrDefault(e => string.Equals(e.ToNodeId, node.Id, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(e.ToPort, targetPort, StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "In", StringComparison.OrdinalIgnoreCase) || string.Equals(e.ToPort, "Image", StringComparison.OrdinalIgnoreCase)));

            if (inEdge is not null && nodesById.TryGetValue(inEdge.FromNodeId, out var fromNode))
            {
                return GetNodeOutputImageForPreview(raw, fromNode);
            }

            return raw.Clone();
        }

        private Mat ResolveToolPreprocessForPreview(Mat raw, ToolGraphNodeViewModel toolNode)
        {
            if (_config is null || toolNode is null) return raw.Clone();

            if (string.Equals(toolNode.Type, "Crop", StringComparison.OrdinalIgnoreCase))
            {
                return GetNodeInputImageForPreview(raw, toolNode, "Image");
            }

            if (string.Equals(toolNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(toolNode.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(toolNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
            {
                return GetNodeOutputImageForPreview(raw, toolNode);
            }

            return GetNodeInputImageForPreview(raw, toolNode, "Image");
        }

        private Mat ResolveToolImageForPreview(Mat raw, ToolGraphNodeViewModel toolNode)
        {
            return ResolveToolPreprocessForPreview(raw, toolNode);
        }

        private Mat RenderSelectedNodePreviewMat(Mat raw, ToolGraphNodeViewModel node)
        {
            return string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase)
                ? GetNodeOutputImageForPreview(raw, node, skipPreprocessRoiMask: true)
                : ResolveToolPreprocessForPreview(raw, node);
        }
    
        private void RequestBlobThresholdPreviewUpdate()
        {
            if (!_blobThresholdPreviewTimer.IsEnabled)
            {
                _blobThresholdPreviewTimer.Start();
                return;
            }
    
            _blobThresholdPreviewTimer.Stop();
            _blobThresholdPreviewTimer.Start();
        }
    
        private void UpdateBlobThresholdPreviewFromSnapshot()
        {
            _blobThresholdPreviewTimer.Stop();
            using var rawSnap = _sharedImage.GetSnapshot();
            using var snap = rawSnap ?? new Mat();
            _lastPreviewImageWidth = snap.Width;
            _lastPreviewImageHeight = snap.Height;
            UpdateBlobThresholdPreview(snap);
        }
    
        /// <summary>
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
    
                if (string.Equals(SelectedNode.Type, "Origin", StringComparison.OrdinalIgnoreCase))
                {
                    _config.Origin.SearchRoi = roi;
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
    
        private void RefreshLineRoiPreview(Mat image)
        {
            if (!LinePreviewEnabled)
            {
                LinePreviewImage = null;
                return;
            }
    
            var def = SelectedLineDef();
            if (def is null || def.SearchRoi.Width <= 0 || def.SearchRoi.Height <= 0)
            {
                LinePreviewImage = null;
                return;
            }
    
            OpenCvSharp.Point2d originTeach = default;
            OpenCvSharp.Point2d originFound = default;
            double angleDeg = 0;
            if (_config?.Origin is not null && _lastRun?.Origin is not null && (_lastRun.Origin.MatchRect.Width > 0 || _lastRun.Origin.Position.X != 0 || _lastRun.Origin.Position.Y != 0))
            {
                originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                }

                var mr = _lastRun.Origin.MatchRect;
                originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);

                angleDeg = _lastRun.Origin.AngleDeg;
            }

            Roi targetRoi;
            if (Math.Abs(angleDeg) > 0.001 || originFound.X != 0 || originFound.Y != 0)
            {
                var centerTeach = new OpenCvSharp.Point2d(def.SearchRoi.X + def.SearchRoi.Width / 2.0, def.SearchRoi.Y + def.SearchRoi.Height / 2.0);
                var centerFound = TransformPose(centerTeach, originTeach, originFound, angleDeg);
                targetRoi = new Roi
                {
                    X = (int)Math.Round(centerFound.X - def.SearchRoi.Width / 2.0),
                    Y = (int)Math.Round(centerFound.Y - def.SearchRoi.Height / 2.0),
                    Width = def.SearchRoi.Width,
                    Height = def.SearchRoi.Height,
                    Angle = def.SearchRoi.Angle + angleDeg
                };
            }
            else
            {
                targetRoi = def.SearchRoi;
            }

            // Tối ưu: Trích xuất ROI patch trực tiếp từ ảnh gốc (chỉ vài trăm pixel thay vì 20 Megapixels)
            using var rawCrop = ExtractRoiPatch(image, targetRoi);
            if (rawCrop.Empty() || rawCrop.Width <= 0 || rawCrop.Height <= 0)
            {
                LinePreviewImage = null;
                return;
            }

            using var crop = _config is not null && PreprocessPreviewEnabled ? _preprocessor.Run(rawCrop, _config.Preprocess) : rawCrop.Clone();
            using var view = crop.Channels() == 1 ? crop.Clone() : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
            var det = _lineDetector.DetectLongestLine(view, new Roi { X = 0, Y = 0, Width = view.Width, Height = view.Height }, def.Canny1, def.Canny2, def.HoughThreshold, def.MinLineLength, def.MaxLineGap);
            if (det.Found)
            {
                var p1 = new OpenCvSharp.Point((int)Math.Round(det.P1.X), (int)Math.Round(det.P1.Y));
                var p2 = new OpenCvSharp.Point((int)Math.Round(det.P2.X), (int)Math.Round(det.P2.Y));
                Cv2.Line(view, p1, p2, Scalar.White, 2);
            }

            LinePreviewImage = view.ToBitmapSourceForDisplay();
        }
    
        private void RefreshPointEdgePreview(Mat snap)
        {
            if (!PointEdgePreviewEnabled)
            {
                PointEdgePreviewImage = null;
                return;
            }
    
            if (_config is null || SelectedNode is null || !string.Equals(SelectedNode.Type, "Point", StringComparison.OrdinalIgnoreCase))
            {
                PointEdgePreviewImage = null;
                return;
            }
    
            var def = SelectedPointDef();
            if (def is null || def.SearchRoi.Width <= 0 || def.SearchRoi.Height <= 0)
            {
                PointEdgePreviewImage = null;
                return;
            }
    
            if (def.Algorithm != PointFindAlgorithm.EdgePoint)
            {
                PointEdgePreviewImage = null;
                return;
            }
    
            var rect = new OpenCvSharp.Rect(def.SearchRoi.X, def.SearchRoi.Y, def.SearchRoi.Width, def.SearchRoi.Height);
            rect = rect.Intersect(new OpenCvSharp.Rect(0, 0, snap.Width, snap.Height));
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                PointEdgePreviewImage = null;
                return;
            }
    
            using var rawCrop = new Mat(snap, rect);
            using var crop = _config is not null && PreprocessPreviewEnabled ? _preprocessor.Run(rawCrop, _config.Preprocess) : rawCrop.Clone();
            using var gray = crop.Channels() == 1 ? crop.Clone() : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
            using var view = crop.Clone();
            var n = Math.Clamp(def.EdgePoint.StripCount, 1, 200);
            var stripW = Math.Max(1, def.EdgePoint.StripWidth);
            var stripL = Math.Max(3, def.EdgePoint.StripLength);
            var minG = Math.Max(0.0, def.EdgePoint.MinEdgeStrength);
            var foundPts = new System.Collections.Generic.List<Point2d>();
            if (def.EdgePoint.Orientation == CaliperOrientation.Vertical)
            {
                var y0 = (int)Math.Round((gray.Rows - (n - 1) * stripW) / 2.0);
                var xMid = gray.Cols / 2;
                for (var i = 0; i < n; i++)
                {
                    var y = y0 + i * stripW;
                    var rr = new OpenCvSharp.Rect(Math.Max(0, xMid - stripL / 2), Math.Max(0, y), Math.Min(stripL, gray.Cols), Math.Min(stripW, gray.Rows - y));
                    if (rr.Width <= 1 || rr.Height <= 0)
                        continue;
                    Cv2.Rectangle(view, rr, new Scalar(255, 200, 0), 1);
                    var edge = FindEdgeOnStrip(gray, rr, scanAlongX: true, def.EdgePoint.Polarity, minG);
                    if (edge.HasValue)
                    {
                        foundPts.Add(new Point2d(edge.Value.X, edge.Value.Y));
                        Cv2.Circle(view, new OpenCvSharp.Point((int)Math.Round(edge.Value.X), (int)Math.Round(edge.Value.Y)), 3, new Scalar(0, 255, 0), 2);
                    }
                }
            }
            else
            {
                var x0 = (int)Math.Round((gray.Cols - (n - 1) * stripW) / 2.0);
                var yMid = gray.Rows / 2;
                for (var i = 0; i < n; i++)
                {
                    var x = x0 + i * stripW;
                    var rr = new OpenCvSharp.Rect(Math.Max(0, x), Math.Max(0, yMid - stripL / 2), Math.Min(stripW, gray.Cols - x), Math.Min(stripL, gray.Rows));
                    if (rr.Width <= 0 || rr.Height <= 1)
                        continue;
                    Cv2.Rectangle(view, rr, new Scalar(255, 200, 0), 1);
                    var edge = FindEdgeOnStrip(gray, rr, scanAlongX: false, def.EdgePoint.Polarity, minG);
                    if (edge.HasValue)
                    {
                        foundPts.Add(new Point2d(edge.Value.X, edge.Value.Y));
                        Cv2.Circle(view, new OpenCvSharp.Point((int)Math.Round(edge.Value.X), (int)Math.Round(edge.Value.Y)), 3, new Scalar(0, 255, 0), 2);
                    }
                }
            }
    
            if (foundPts.Count > 0)
            {
                var avgX = foundPts.Average(p => p.X);
                var avgY = foundPts.Average(p => p.Y);
                Cv2.DrawMarker(view, new OpenCvSharp.Point((int)Math.Round(avgX), (int)Math.Round(avgY)), new Scalar(0, 0, 255), MarkerTypes.Cross, 20, 2);
            }
    
            PointEdgePreviewImage = view.ToBitmapSourceForDisplay();
        }
    
        private static Point2dModel RoiCenterToWorld(Roi roi)
        {
            return new Point2dModel
            {
                X = roi.X + roi.Width / 2.0,
                Y = roi.Y + roi.Height / 2.0
            };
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
                _config.Origin.SearchRoi = roi;
                return;
            }
    
            if (string.Equals(label, "Origin T", StringComparison.OrdinalIgnoreCase))
            {
                _config.Origin.TemplateRoi = roi;
                _config.Origin.WorldPosition = RoiCenterToWorld(roi);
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
                    if (string.IsNullOrWhiteSpace(cc.TemplateImageFile)) TrySaveContourCompareTemplateImage(name, cc.TemplateRoi);
                    return;
                }

                if (string.Equals(kind, "CCT", StringComparison.OrdinalIgnoreCase))
                {
                    cc.TemplateRoi = roi;
                    if (cc.InspectRoi.Width <= 0 || cc.InspectRoi.Height <= 0) cc.InspectRoi = roi;
                    TrySaveContourCompareTemplateImage(name, roi);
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
                    TrySaveObjectCountingTemplateImage(name, roi);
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

                    if (def != null && def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = def.SearchRoi.X,
                            Y = Math.Max(0, def.SearchRoi.Y - 20),
                            Width = def.SearchRoi.Width,
                            Height = 20,
                            Angle = def.SearchRoi.Angle,
                            Stroke = brush,
                            Label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})"
                        });
                    }
                }
                return;
            }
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
            if (string.Equals(label, "Origin S", StringComparison.OrdinalIgnoreCase)) return _config.Origin.SearchRoi;
            if (string.Equals(label, "Origin T", StringComparison.OrdinalIgnoreCase)) return _config.Origin.TemplateRoi;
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
                _config.Origin.SearchRoi = roi;
                if (_config.Origin.TemplateRoi.Width <= 0 || _config.Origin.TemplateRoi.Height <= 0)
                {
                    _config.Origin.TemplateRoi = roi;
                    _config.Origin.WorldPosition = RoiCenterToWorld(roi);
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
                    if (string.Equals(kind, "CCT", StringComparison.OrdinalIgnoreCase))
                    {
                        TrySaveContourCompareTemplateImage(name, roi, sel.Roi);
                    }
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
    
        private void RequestSpecEditPreviewRefresh()
        {
            _specEditPreviewTimer.Stop();
            _specEditPreviewTimer.Start();
        }
    
        [ObservableProperty]
        private bool _isLivePreviewMode = true;
        private ImageSource? _selectedNodePreviewImage;
        /// <summary>Cho phép ghi ảnh/overlay khi đang ở chế độ xem lại nấc lịch sử (chỉ dùng nội bộ).</summary>
        private bool _allowHistoricalPreviewWrite;

        /// <summary>
        /// Ảnh preview chính. Khi đang xem lại ảnh của một nấc trong thanh 20 con hàng gần nhất,
        /// MỌI luồng refresh live (debounce timer, chạy liên tục, preprocess async...) đều bị chặn ghi đè,
        /// tránh lỗi bấm lần 1 hiện ảnh live, phải bấm lần 2 mới thấy ảnh lỗi đã lưu.
        /// </summary>
        public ImageSource? SelectedNodePreviewImage
        {
            get => _selectedNodePreviewImage;
            set
            {
                if (IsViewingHistoricalRecentPart && !_allowHistoricalPreviewWrite) return;
                SetProperty(ref _selectedNodePreviewImage, value);
            }
        }

        private void SetHistoricalPreview(ImageSource? image, List<OverlayItem>? overlays)
        {
            _allowHistoricalPreviewWrite = true;
            try
            {
                SelectedNodeOverlayItems = overlays ?? new List<OverlayItem>();
                if (image != null) SelectedNodePreviewImage = image;
            }
            finally
            {
                _allowHistoricalPreviewWrite = false;
            }
        }

        [ObservableProperty]
        private ImageSource? _finalPreviewImage;
        [ObservableProperty]
        private ImageSource? _linePreviewImage;
        [ObservableProperty]
        private ImageSource? _pointEdgePreviewImage;
        [ObservableProperty]
        private ImageSource? _blobThresholdPreviewImage;
        [ObservableProperty]
        private List<OverlayItem> _finalOverlayItems = new();
        [ObservableProperty]
        private int _processedImageCount = 0;
        [ObservableProperty]
        private string _continuousElapsedAndSpeedText = "Time: 00:00:00 (0.0 pcs/s • 0 EA/h • 0 EA/day)";

        private static readonly SolidColorBrush EmeraldBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        private static readonly SolidColorBrush EmeraldBorder = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));
        private static readonly SolidColorBrush AmberBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        private static readonly SolidColorBrush AmberBorder = new SolidColorBrush(Color.FromArgb(90, 245, 158, 11));
        private static readonly SolidColorBrush RubyBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        private static readonly SolidColorBrush RubyBorder = new SolidColorBrush(Color.FromArgb(90, 239, 68, 68));

        public static readonly SolidColorBrush EmptySlotBrush = new SolidColorBrush(Color.FromArgb(24, 128, 128, 128));
        public static readonly SolidColorBrush EmptySlotBorder = new SolidColorBrush(Color.FromArgb(48, 128, 128, 128));
        public static readonly SolidColorBrush OkSlotBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        public static readonly SolidColorBrush OkSlotBorder = new SolidColorBrush(Color.FromRgb(5, 150, 105));
        public static readonly SolidColorBrush NgSlotBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
        public static readonly SolidColorBrush NgSlotBorder = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        private static readonly SolidColorBrush HighlightSlotBorder = new SolidColorBrush(Color.FromRgb(255, 213, 79)); // Amber / Gold #FFD54F

        static ToolEditorViewModel()
        {
            EmeraldBrush.Freeze();
            EmeraldBorder.Freeze();
            AmberBrush.Freeze();
            AmberBorder.Freeze();
            RubyBrush.Freeze();
            RubyBorder.Freeze();

            EmptySlotBrush.Freeze();
            EmptySlotBorder.Freeze();
            OkSlotBrush.Freeze();
            OkSlotBorder.Freeze();
            NgSlotBrush.Freeze();
            NgSlotBorder.Freeze();
            HighlightSlotBorder.Freeze();
        }

        private int _queueCurrentCount = 0;
        public int QueueCurrentCount
        {
            get => _queueCurrentCount;
            set
            {
                if (SetProperty(ref _queueCurrentCount, value))
                {
                    UpdateQueueVisuals();
                }
            }
        }

        /// <summary>
        /// Sức chứa hàng đợi frame cho Run Continuous (tương ứng thanh 16 nấc trên giao diện).
        /// Mỗi slot giữ 1 bản clone ảnh full-size (~60MB với ảnh 20MP) nên sức chứa càng lớn càng tốn RAM.
        /// </summary>
        public int QueueCapacity { get; set; } = 16;

        [ObservableProperty]
        private string _queueStatusText = "0/16";

        [ObservableProperty]
        private Brush _queueFillBrush = EmeraldBrush;

        [ObservableProperty]
        private Brush _queueBorderBrush = EmeraldBorder;

        [ObservableProperty]
        private bool _isQueueActive;

        [ObservableProperty]
        private string _queueToolTipText = "📦 Hàng Đợi Xử Lý Ảnh (Inspection Queue):\n• Đang chờ: 0/16 con hàng\n• Trạng thái: Trống\n• Chiều hiển thị: Trái ➔ Phải\n👉 Click vào khối Queue (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

        [ObservableProperty] private bool _queueSlot0Active;
        [ObservableProperty] private bool _queueSlot1Active;
        [ObservableProperty] private bool _queueSlot2Active;
        [ObservableProperty] private bool _queueSlot3Active;
        [ObservableProperty] private bool _queueSlot4Active;
        [ObservableProperty] private bool _queueSlot5Active;
        [ObservableProperty] private bool _queueSlot6Active;
        [ObservableProperty] private bool _queueSlot7Active;
        [ObservableProperty] private bool _queueSlot8Active;
        [ObservableProperty] private bool _queueSlot9Active;
        [ObservableProperty] private bool _queueSlot10Active;
        [ObservableProperty] private bool _queueSlot11Active;
        [ObservableProperty] private bool _queueSlot12Active;
        [ObservableProperty] private bool _queueSlot13Active;
        [ObservableProperty] private bool _queueSlot14Active;
        [ObservableProperty] private bool _queueSlot15Active;

        private int _isQueueVisualUpdatePending = 0;

        public void UpdateQueueVisuals()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _isQueueVisualUpdatePending, 1, 0) == 0)
                {
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            try
                            {
                                UpdateQueueVisualsDirect();
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _isQueueVisualUpdatePending, 0);
                            }
                        }));
                }
                return;
            }

            UpdateQueueVisualsDirect();
        }

        private void UpdateQueueVisualsDirect()
        {
            int count = Math.Clamp(_queueCurrentCount, 0, QueueCapacity);
            QueueStatusText = $"{count}/{QueueCapacity}";
            IsQueueActive = count > 0 || IsRunningContinuous;

            if (count >= 12)
            {
                QueueFillBrush = RubyBrush;
                QueueBorderBrush = RubyBorder;
            }
            else if (count >= 6)
            {
                QueueFillBrush = AmberBrush;
                QueueBorderBrush = AmberBorder;
            }
            else
            {
                QueueFillBrush = EmeraldBrush;
                QueueBorderBrush = EmeraldBorder;
            }

            QueueSlot0Active = count > 0;
            QueueSlot1Active = count > 1;
            QueueSlot2Active = count > 2;
            QueueSlot3Active = count > 3;
            QueueSlot4Active = count > 4;
            QueueSlot5Active = count > 5;
            QueueSlot6Active = count > 6;
            QueueSlot7Active = count > 7;
            QueueSlot8Active = count > 8;
            QueueSlot9Active = count > 9;
            QueueSlot10Active = count > 10;
            QueueSlot11Active = count > 11;
            QueueSlot12Active = count > 12;
            QueueSlot13Active = count > 13;
            QueueSlot14Active = count > 14;
            QueueSlot15Active = count > 15;

            string loadLevel = count >= 12 ? "⚠️ Tải cao (Nguy cơ rớt frame)" : (count >= 6 ? "⚡ Đang xử lý bận rộn" : (count > 0 ? "🟢 Hoạt động mượt mà" : "⚪ Hàng đợi trống"));
            QueueToolTipText = $"📦 Hàng Đợi Xử Lý Ảnh (Inspection Queue):\n" +
                               $"• Số con hàng đang chờ xử lý: {count}/{QueueCapacity}\n" +
                               $"• Tình trạng: {loadLevel}\n" +
                               $"• Tổng số ảnh đã xử lý: {ProcessedImageCount}\n" +
                               $"• Số frame bị rớt (Dropped): {_droppedContinuousFramesCount}\n" +
                               $"• Luồng xử lý: {(IsRunningContinuous ? "▶ Đang chạy liên tục" : "⏹ Tạm dừng")}\n" +
                               $"• Chiều hiển thị: {QueueDirectionDisplayText}\n" +
                               $"👉 Click vào khối Queue (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";
        }

        #region Recent 20 Parts Stepped Bar (OK/NG Inspection History)

        public readonly record struct SlotSnapshotPayload(Mat? ClonedMat, byte[]? EncodedOriginalBytes, string? SourceImageFilePath);

        public sealed class RecentPartInspectionSlotItem : IDisposable
        {
            private readonly object _snapshotLock = new();
            private bool _disposed;
            private bool _isCompressing;

            public int SlotIndex { get; set; }
            public bool IsOk { get; set; }
            public DateTime Timestamp { get; set; } = DateTime.Now;
            public string FormattedTimestamp => Timestamp.ToString("HH:mm:ss.fff");
            public string StatusText => IsOk ? "OK" : "NG";
            public string NgReason { get; set; } = "";
            public string? SavedImagePath { get; set; }
            public string? SavedOutputNodeName { get; set; }
            public string? SourceImageFilePath { get; set; }
            public int OriginalImageWidth { get; set; }
            public int OriginalImageHeight { get; set; }
            public Mat? MemorySnapshot { get; set; }
            public Mat? PendingFullResSnapshot { get; set; }
            public byte[]? EncodedOriginalBytes { get; set; }
            public InspectionResult? Result { get; set; }

            private static bool IsValidMat(Mat? mat) => mat != null && !mat.IsDisposed && !mat.Empty();

            public bool HasAnyImageData
            {
                get
                {
                    lock (_snapshotLock)
                    {
                        if (_disposed) return false;
                        return IsValidMat(MemorySnapshot)
                            || IsValidMat(PendingFullResSnapshot)
                            || (EncodedOriginalBytes != null && EncodedOriginalBytes.Length > 0)
                            || !string.IsNullOrWhiteSpace(SourceImageFilePath);
                    }
                }
            }

            public SlotSnapshotPayload ExtractSnapshotForPreview(bool preferOriginalQuality)
            {
                lock (_snapshotLock)
                {
                    if (_disposed)
                    {
                        return default;
                    }

                    Mat? cloned = null;
                    if (preferOriginalQuality)
                    {
                        if (IsValidMat(MemorySnapshot)
                            && (OriginalImageWidth <= 0 || (MemorySnapshot!.Width == OriginalImageWidth && MemorySnapshot.Height == OriginalImageHeight)))
                        {
                            try { cloned = MemorySnapshot.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(PendingFullResSnapshot))
                        {
                            try { cloned = PendingFullResSnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(MemorySnapshot))
                        {
                            try { cloned = MemorySnapshot!.Clone(); } catch { cloned = null; }
                        }

                        return new SlotSnapshotPayload(cloned, EncodedOriginalBytes, SourceImageFilePath);
                    }
                    else
                    {
                        if (IsValidMat(MemorySnapshot))
                        {
                            try { cloned = MemorySnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        if (IsValidMat(PendingFullResSnapshot))
                        {
                            try { cloned = PendingFullResSnapshot!.Clone(); } catch { cloned = null; }
                            return new SlotSnapshotPayload(cloned, null, null);
                        }

                        return new SlotSnapshotPayload(null, EncodedOriginalBytes, SourceImageFilePath);
                    }
                }
            }

            public bool TryCompressPendingFullResSnapshot(int proxyMaxWidth = 1280, int proxyMaxHeight = 720, int jpegQuality = 92)
            {
                Mat? fullMat;
                lock (_snapshotLock)
                {
                    if (_disposed || !IsValidMat(PendingFullResSnapshot))
                    {
                        return false;
                    }
                    fullMat = PendingFullResSnapshot;
                    _isCompressing = true;
                }

                Mat? proxyMat = null;
                byte[]? encoded = null;
                bool compressed = false;
                try
                {
                    proxyMat = CreateDisplayProxyMat(fullMat!, proxyMaxWidth, proxyMaxHeight);

                    Mat? encodeTemp = null;
                    try
                    {
                        Mat encodeInput = fullMat!;
                        if (fullMat!.Channels() == 4)
                        {
                            encodeTemp = new Mat();
                            Cv2.CvtColor(fullMat, encodeTemp, ColorConversionCodes.BGRA2BGR);
                            encodeInput = encodeTemp;
                        }

                        Cv2.ImEncode(".jpg", encodeInput, out byte[] rawJpg, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality));
                        if (rawJpg != null && rawJpg.Length > 0)
                        {
                            encoded = rawJpg;
                            compressed = true;
                        }
                    }
                    finally
                    {
                        encodeTemp?.Dispose();
                    }
                }
                catch
                {
                    encoded = null;
                }
                finally
                {
                    lock (_snapshotLock)
                    {
                        _isCompressing = false;
                        if (_disposed)
                        {
                            try { proxyMat?.Dispose(); } catch { }
                            try { fullMat?.Dispose(); } catch { }
                            PendingFullResSnapshot = null;
                        }
                        else
                        {
                            if (encoded != null && encoded.Length > 0)
                            {
                                EncodedOriginalBytes = encoded;
                            }
                            if (!IsValidMat(MemorySnapshot) && IsValidMat(proxyMat))
                            {
                                MemorySnapshot = proxyMat;
                            }
                            else
                            {
                                try { proxyMat?.Dispose(); } catch { }
                            }

                            try { fullMat?.Dispose(); } catch { }
                            PendingFullResSnapshot = null;
                        }
                    }
                }

                return compressed;
            }

            public void Dispose()
            {
                lock (_snapshotLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    try
                    {
                        if (MemorySnapshot != null && !MemorySnapshot.IsDisposed)
                        {
                            MemorySnapshot.Dispose();
                        }
                        MemorySnapshot = null;
                    }
                    catch { }

                    if (!_isCompressing)
                    {
                        try
                        {
                            if (PendingFullResSnapshot != null && !PendingFullResSnapshot.IsDisposed)
                            {
                                PendingFullResSnapshot.Dispose();
                            }
                            PendingFullResSnapshot = null;
                        }
                        catch { }
                    }

                    EncodedOriginalBytes = null;
                }
            }
        }

        private const long DirectFullResOkMaxBytes = 16L * 1024 * 1024;
        private const int MaxPendingOriginalCompressions = 4;
        private int _pendingOriginalCompressionCount;
        private readonly System.Threading.SemaphoreSlim _slotCompressionSemaphore = new(Math.Min(2, Math.Max(1, Environment.ProcessorCount / 2)));

        private static Mat? CreateDisplayProxyMat(Mat? source, int maxWidth = 1280, int maxHeight = 720)
        {
            if (source == null || source.IsDisposed || source.Empty() || source.Width <= 0 || source.Height <= 0)
                return null;

            if (maxWidth > 0 && maxHeight > 0 && (source.Width > maxWidth || source.Height > maxHeight))
            {
                double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
                int tw = Math.Max(1, (int)Math.Round(source.Width * scale));
                int th = Math.Max(1, (int)Math.Round(source.Height * scale));
                var proxy = new Mat();
                Cv2.Resize(source, proxy, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Linear);
                return proxy;
            }

            return source.Clone();
        }

        private readonly List<bool> _recentPartsHistory = new(20);
        private readonly List<RecentPartInspectionSlotItem> _recentPartItems = new(20);
        private readonly object _recentPartsLock = new();

        [ObservableProperty] private string _recentPartsStatusText = "OK: 0 | NG: 0";
        [ObservableProperty] private string _recentPartsYieldText = "100.0%";
        [ObservableProperty] private int _recentPartsOkCount = 0;
        [ObservableProperty] private int _recentPartsNgCount = 0;
        [ObservableProperty] private int _recentPartsTotalCount = 0;
        [ObservableProperty] private Brush _recentPartsBorderBrush = EmeraldBorder;
        [ObservableProperty] private string _recentPartsToolTipText = "🎯 20 Con Hàng Gần Nhất:\n• Chưa có sản phẩm kiểm tra\n• Chiều luồng: Trái (Mới nhất: Nấc 1) ➔ Phải (Cũ dần: Nấc 20)\n👉 Click vào từng nấc để xem lại ảnh kết quả OK/NG!\n👉 Click vào khối Recent (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

        [ObservableProperty] private int _selectedRecentSlotIndex = -1;
        [ObservableProperty] private bool _isViewingHistoricalRecentPart = false;
        [ObservableProperty] private string _historicalViewingStatusText = string.Empty;
        private bool _hasSavedHistoricalOverlayVisibility;
        private bool _savedShowResultOverlay;
        private bool _savedShowRoisInSelectedPreview;

        // 20 Slot Brushes cho 20 nấc con hàng (Background & Border)
        [ObservableProperty] private Brush _recentPartSlot0Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot0Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot1Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot1Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot2Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot2Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot3Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot3Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot4Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot4Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot5Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot5Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot6Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot6Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot7Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot7Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot8Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot8Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot9Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot9Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot10Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot10Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot11Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot11Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot12Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot12Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot13Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot13Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot14Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot14Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot15Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot15Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot16Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot16Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot17Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot17Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot18Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot18Border = EmptySlotBorder;
        [ObservableProperty] private Brush _recentPartSlot19Bg = EmptySlotBrush;
        [ObservableProperty] private Brush _recentPartSlot19Border = EmptySlotBorder;

        // 20 Slot Tooltips
        [ObservableProperty] private string _recentPartSlot0ToolTip = "⚪ Nấc 1: Trống";
        [ObservableProperty] private string _recentPartSlot1ToolTip = "⚪ Nấc 2: Trống";
        [ObservableProperty] private string _recentPartSlot2ToolTip = "⚪ Nấc 3: Trống";
        [ObservableProperty] private string _recentPartSlot3ToolTip = "⚪ Nấc 4: Trống";
        [ObservableProperty] private string _recentPartSlot4ToolTip = "⚪ Nấc 5: Trống";
        [ObservableProperty] private string _recentPartSlot5ToolTip = "⚪ Nấc 6: Trống";
        [ObservableProperty] private string _recentPartSlot6ToolTip = "⚪ Nấc 7: Trống";
        [ObservableProperty] private string _recentPartSlot7ToolTip = "⚪ Nấc 8: Trống";
        [ObservableProperty] private string _recentPartSlot8ToolTip = "⚪ Nấc 9: Trống";
        [ObservableProperty] private string _recentPartSlot9ToolTip = "⚪ Nấc 10: Trống";
        [ObservableProperty] private string _recentPartSlot10ToolTip = "⚪ Nấc 11: Trống";
        [ObservableProperty] private string _recentPartSlot11ToolTip = "⚪ Nấc 12: Trống";
        [ObservableProperty] private string _recentPartSlot12ToolTip = "⚪ Nấc 13: Trống";
        [ObservableProperty] private string _recentPartSlot13ToolTip = "⚪ Nấc 14: Trống";
        [ObservableProperty] private string _recentPartSlot14ToolTip = "⚪ Nấc 15: Trống";
        [ObservableProperty] private string _recentPartSlot15ToolTip = "⚪ Nấc 16: Trống";
        [ObservableProperty] private string _recentPartSlot16ToolTip = "⚪ Nấc 17: Trống";
        [ObservableProperty] private string _recentPartSlot17ToolTip = "⚪ Nấc 18: Trống";
        [ObservableProperty] private string _recentPartSlot18ToolTip = "⚪ Nấc 19: Trống";
        [ObservableProperty] private string _recentPartSlot19ToolTip = "⚪ Nấc 20: Trống";

        public void PushRecentPartInspectionResult(bool isOk)
        {
            PushRecentPartInspectionResult(isOk, null, null, null, "");
        }

        public void PushRecentPartInspectionResult(InspectionResult result, Mat? currentFrame = null, string? sourceImageFilePath = null)
        {
            var savedOutput = result.ImageOutputs?.FirstOrDefault(x => x.Saved && !string.IsNullOrEmpty(x.SavedFilePath));
            string? savedPath = savedOutput?.SavedFilePath;
            string ngReason = !result.Pass
                ? InspectionResultSummaryBuilder.BuildNgReasonsText(result).Replace("\n", "; ")
                : "";
            PushRecentPartInspectionResult(result.Pass, savedPath, currentFrame, result, ngReason, savedOutput?.Name, sourceImageFilePath);
        }

        public void PushRecentPartInspectionResult(bool isOk, string? savedImagePath, Mat? currentFrame, InspectionResult? result = null, string ngReason = "")
        {
            PushRecentPartInspectionResult(isOk, savedImagePath, currentFrame, result, ngReason, null, null);
        }

        private void PushRecentPartInspectionResult(
            bool isOk,
            string? savedImagePath,
            Mat? currentFrame,
            InspectionResult? result,
            string ngReason,
            string? savedOutputNodeName,
            string? sourceImageFilePath)
        {
            Mat? snapshotClone = null;
            Mat? pendingFullRes = null;
            string? validSourceFilePath = !string.IsNullOrWhiteSpace(sourceImageFilePath) && File.Exists(sourceImageFilePath)
                ? sourceImageFilePath
                : null;
            bool scheduleBackgroundCompression = false;
            int origW = 0;
            int origH = 0;

            if (currentFrame != null && !currentFrame.IsDisposed && !currentFrame.Empty())
            {
                try
                {
                    origW = currentFrame.Width;
                    origH = currentFrame.Height;
                    long rawBytes = (long)currentFrame.Rows * currentFrame.Cols * currentFrame.ElemSize();

                    if (!isOk || rawBytes <= DirectFullResOkMaxBytes)
                    {
                        // Lưu trực tiếp full-resolution lossless cho NG hoặc ảnh OK kích thước <= 16MB
                        snapshotClone = currentFrame.Clone();
                    }
                    else if (validSourceFilePath != null)
                    {
                        // Ảnh OK lớn chạy từ File/Folder: giữ proxy 1280x720 nét và đường dẫn file gốc để đọc lại khi bật Ảnh gốc
                        snapshotClone = CreateDisplayProxyMat(currentFrame, 1280, 720);
                    }
                    else
                    {
                        // Ảnh OK lớn từ Camera/RAM: clone full-res tạm rồi nén JPEG Q=92 ở nền để vừa xem Ảnh gốc sắc nét vừa tiết kiệm RAM
                        if (Interlocked.Increment(ref _pendingOriginalCompressionCount) <= MaxPendingOriginalCompressions)
                        {
                            pendingFullRes = currentFrame.Clone();
                            scheduleBackgroundCompression = true;
                        }
                        else
                        {
                            Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                            snapshotClone = CreateDisplayProxyMat(currentFrame, 1280, 720);
                        }
                    }
                }
                catch
                {
                    if (scheduleBackgroundCompression)
                    {
                        Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                        scheduleBackgroundCompression = false;
                    }
                    try { snapshotClone?.Dispose(); } catch { }
                    try { pendingFullRes?.Dispose(); } catch { }
                    snapshotClone = null;
                    pendingFullRes = null;
                }
            }

            var item = new RecentPartInspectionSlotItem
            {
                IsOk = isOk,
                Timestamp = DateTime.Now,
                SavedImagePath = savedImagePath,
                SavedOutputNodeName = savedOutputNodeName,
                SourceImageFilePath = validSourceFilePath,
                OriginalImageWidth = origW,
                OriginalImageHeight = origH,
                MemorySnapshot = snapshotClone,
                PendingFullResSnapshot = pendingFullRes,
                Result = result,
                NgReason = ngReason
            };

            lock (_recentPartsLock)
            {
                _recentPartsHistory.Insert(0, isOk);
                _recentPartItems.Insert(0, item);

                if (_recentPartsHistory.Count > 20)
                {
                    _recentPartsHistory.RemoveAt(20);
                }

                if (_recentPartItems.Count > 20)
                {
                    var oldest = _recentPartItems[20];
                    _recentPartItems.RemoveAt(20);
                    oldest.Dispose();
                }
            }

            if (scheduleBackgroundCompression)
            {
                _ = Task.Run(async () =>
                {
                    bool semaphoreAcquired = false;
                    try
                    {
                        await _slotCompressionSemaphore.WaitAsync().ConfigureAwait(false);
                        semaphoreAcquired = true;
                        item.TryCompressPendingFullResSnapshot(proxyMaxWidth: 1280, proxyMaxHeight: 720, jpegQuality: 92);
                    }
                    catch
                    {
                        // Được bảo vệ giải phóng trong item.TryCompressPendingFullResSnapshot / Dispose
                    }
                    finally
                    {
                        if (semaphoreAcquired)
                        {
                            _slotCompressionSemaphore.Release();
                        }
                        Interlocked.Decrement(ref _pendingOriginalCompressionCount);
                    }
                });
            }

            UpdateRecentPartsVisuals();
            HandleRecentPartHistoryUpdatedAfterPush();
        }

        public void ResetRecentPartsHistory()
        {
            lock (_recentPartsLock)
            {
                foreach (var item in _recentPartItems)
                {
                    item.Dispose();
                }
                _recentPartItems.Clear();
                _recentPartsHistory.Clear();
            }

            SelectedRecentSlotIndex = -1;
            IsViewingHistoricalRecentPart = false;
            HistoricalViewingStatusText = string.Empty;
            ClearRecentSlotPreviewState();

            UpdateRecentPartsVisuals();
        }

        private int _isRecentPartsVisualUpdatePending = 0;

        public void UpdateRecentPartsVisuals()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _isRecentPartsVisualUpdatePending, 1, 0) == 0)
                {
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            try
                            {
                                UpdateRecentPartsVisualsDirect();
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _isRecentPartsVisualUpdatePending, 0);
                            }
                        }));
                }
                return;
            }

            UpdateRecentPartsVisualsDirect();
        }

        private void UpdateRecentPartsVisualsDirect()
        {
            List<bool> snapshot;
            List<RecentPartInspectionSlotItem> itemsSnapshot;
            lock (_recentPartsLock)
            {
                snapshot = _recentPartsHistory.ToList();
                itemsSnapshot = _recentPartItems.ToList();
            }

            int total = snapshot.Count;
            int okCount = snapshot.Count(x => x);
            int ngCount = total - okCount;
            double yield = total > 0 ? (okCount * 100.0 / total) : 100.0;

            RecentPartsTotalCount = total;
            RecentPartsOkCount = okCount;
            RecentPartsNgCount = ngCount;
            RecentPartsStatusText = $"OK: {okCount} | NG: {ngCount}";
            RecentPartsYieldText = $"{yield:F1}%";

            if (ngCount > 0)
            {
                RecentPartsBorderBrush = ngCount >= 5 ? RubyBorder : AmberBorder;
            }
            else
            {
                RecentPartsBorderBrush = EmeraldBorder;
            }

            string recentFlowDirectionLine = IsQueueRightToLeft
                ? "• Chiều luồng: Phải (Mới nhất: Nấc 1) ➔ Trái (Cũ dần: Nấc 20)"
                : "• Chiều luồng: Trái (Mới nhất: Nấc 1) ➔ Phải (Cũ dần: Nấc 20)";
            RecentPartsToolTipText = $"🎯 Lịch Sử 20 Sản Phẩm Gần Nhất:\n" +
                                     $"• Đã kiểm tra: {total}/20 con hàng\n" +
                                     $"• Đạt (OK): {okCount} con hàng\n" +
                                     $"• Lỗi (NG): {ngCount} con hàng\n" +
                                     $"• Tỉ lệ đạt (Yield): {yield:F1}%\n" +
                                     $"{recentFlowDirectionLine}\n" +
                                     $"👉 Bấm vào từng nấc để xem lại ảnh kết quả OK/NG!\n" +
                                     $"👉 Click vào khối Recent (không bấm vào nấc) để đảo chiều hiển thị (cả 2 thanh queue)!";

            for (int i = 0; i < 20; i++)
            {
                int displaySlotNumber = i + 1;
                Brush bg = EmptySlotBrush;
                bool isSelected = SelectedRecentSlotIndex == i;
                bool isPinnedSlot = IsPinnedRecentSlot && PinnedRecentSlotIndex == i;
                Brush border = isSelected || isPinnedSlot ? HighlightSlotBorder : EmptySlotBorder;
                string pinLabel = isPinnedSlot ? " 📌 [Đang ghim]" : "";
                string tip = $"⚪ Nấc {displaySlotNumber}{pinLabel}: Trống (Chưa có sản phẩm)";

                if (i < snapshot.Count)
                {
                    bool isOk = snapshot[i];
                    bg = isOk ? OkSlotBrush : NgSlotBrush;
                    border = (isSelected || isPinnedSlot) ? HighlightSlotBorder : (isOk ? OkSlotBorder : NgSlotBorder);

                    if (i < itemsSnapshot.Count)
                    {
                        var it = itemsSnapshot[i];
                        string fileInfo = !string.IsNullOrEmpty(it.SavedImagePath) ? $"Có file: {System.IO.Path.GetFileName(it.SavedImagePath)}" : (it.HasAnyImageData ? "Lưu trong RAM" : "Không có file");
                        string reasonInfo = !isOk && !string.IsNullOrEmpty(it.NgReason) ? $"\n• Lỗi: {it.NgReason}" : "";
                        tip = $"🎯 Nấc {displaySlotNumber}{pinLabel}: {(isOk ? "OK (Đạt)" : "NG (Lỗi)")}\n" +
                              $"• Giờ kiểm tra: {it.FormattedTimestamp}{reasonInfo}\n" +
                              $"• Tệp ảnh: {fileInfo}\n" +
                              $"👉 Click để xem lại ảnh con hàng này!";
                    }
                }

                SetRecentSlotVisual(i, bg, border);
                SetRecentSlotToolTip(i, tip);
            }
        }

        private void SetRecentSlotVisual(int slotIndex, Brush bg, Brush border)
        {
            switch (slotIndex)
            {
                case 0: RecentPartSlot0Bg = bg; RecentPartSlot0Border = border; break;
                case 1: RecentPartSlot1Bg = bg; RecentPartSlot1Border = border; break;
                case 2: RecentPartSlot2Bg = bg; RecentPartSlot2Border = border; break;
                case 3: RecentPartSlot3Bg = bg; RecentPartSlot3Border = border; break;
                case 4: RecentPartSlot4Bg = bg; RecentPartSlot4Border = border; break;
                case 5: RecentPartSlot5Bg = bg; RecentPartSlot5Border = border; break;
                case 6: RecentPartSlot6Bg = bg; RecentPartSlot6Border = border; break;
                case 7: RecentPartSlot7Bg = bg; RecentPartSlot7Border = border; break;
                case 8: RecentPartSlot8Bg = bg; RecentPartSlot8Border = border; break;
                case 9: RecentPartSlot9Bg = bg; RecentPartSlot9Border = border; break;
                case 10: RecentPartSlot10Bg = bg; RecentPartSlot10Border = border; break;
                case 11: RecentPartSlot11Bg = bg; RecentPartSlot11Border = border; break;
                case 12: RecentPartSlot12Bg = bg; RecentPartSlot12Border = border; break;
                case 13: RecentPartSlot13Bg = bg; RecentPartSlot13Border = border; break;
                case 14: RecentPartSlot14Bg = bg; RecentPartSlot14Border = border; break;
                case 15: RecentPartSlot15Bg = bg; RecentPartSlot15Border = border; break;
                case 16: RecentPartSlot16Bg = bg; RecentPartSlot16Border = border; break;
                case 17: RecentPartSlot17Bg = bg; RecentPartSlot17Border = border; break;
                case 18: RecentPartSlot18Bg = bg; RecentPartSlot18Border = border; break;
                case 19: RecentPartSlot19Bg = bg; RecentPartSlot19Border = border; break;
            }
        }

        private void SetRecentSlotToolTip(int slotIndex, string tip)
        {
            switch (slotIndex)
            {
                case 0: RecentPartSlot0ToolTip = tip; break;
                case 1: RecentPartSlot1ToolTip = tip; break;
                case 2: RecentPartSlot2ToolTip = tip; break;
                case 3: RecentPartSlot3ToolTip = tip; break;
                case 4: RecentPartSlot4ToolTip = tip; break;
                case 5: RecentPartSlot5ToolTip = tip; break;
                case 6: RecentPartSlot6ToolTip = tip; break;
                case 7: RecentPartSlot7ToolTip = tip; break;
                case 8: RecentPartSlot8ToolTip = tip; break;
                case 9: RecentPartSlot9ToolTip = tip; break;
                case 10: RecentPartSlot10ToolTip = tip; break;
                case 11: RecentPartSlot11ToolTip = tip; break;
                case 12: RecentPartSlot12ToolTip = tip; break;
                case 13: RecentPartSlot13ToolTip = tip; break;
                case 14: RecentPartSlot14ToolTip = tip; break;
                case 15: RecentPartSlot15ToolTip = tip; break;
                case 16: RecentPartSlot16ToolTip = tip; break;
                case 17: RecentPartSlot17ToolTip = tip; break;
                case 18: RecentPartSlot18ToolTip = tip; break;
                case 19: RecentPartSlot19ToolTip = tip; break;
            }
        }

        [RelayCommand]
        public void SelectRecentPartSlot(object? param)
        {
            if (param == null) return;
            int slotIndex = Convert.ToInt32(param);
            if (slotIndex < 0 || slotIndex >= 20) return;

            RecentPartInspectionSlotItem? item = null;
            lock (_recentPartsLock)
            {
                if (slotIndex < _recentPartItems.Count)
                {
                    item = _recentPartItems[slotIndex];
                }
            }

            // Khi Chạy liên tục: cột Preview chính giữ nguyên Live View,
            // preview của nấc được chọn hiển thị trực tiếp ở hàng dưới cột Kết quả kiểm tra.
            if (IsRunningContinuous)
            {
                HandleSelectRecentPartSlotContinuous(slotIndex, item);
                return;
            }

            int displaySlotNumber = ToDisplaySlotNumber(slotIndex);

            if (item == null)
            {
                StatusBarText = $"Nấc #{displaySlotNumber} chưa có dữ liệu sản phẩm.";
                return;
            }

            if (!IsViewingHistoricalRecentPart)
            {
                _savedShowResultOverlay = ShowResultOverlay;
                _savedShowRoisInSelectedPreview = ShowRoisInSelectedPreview;
                _hasSavedHistoricalOverlayVisibility = true;
            }

            SelectedRecentSlotIndex = slotIndex;
            IsViewingHistoricalRecentPart = true;
            ShowResultOverlay = false;
            ShowRoisInSelectedPreview = false;
            // Hủy lượt refresh live đang chờ (do đổi ShowResultOverlay/ShowRois kích hoạt) để không ghi đè ảnh lịch sử.
            CancelPendingRefresh();
            SetHistoricalPreview(null, new List<OverlayItem>());

            // Đồng bộ luôn preview nấc để sẵn sàng khi người dùng bấm Chạy liên tục
            SyncRecentSlotPreviewFromCurrentSelection(autoFit: false);

            // Kiểm tra cấu hình Node Image Output
            var imageOutputDefs = _config?.ImageOutputs ?? new List<ImageOutputDefinition>();
            var primaryIo = imageOutputDefs.FirstOrDefault(x => x.EnableOutput) ?? imageOutputDefs.FirstOrDefault();
            var saveCondition = primaryIo?.SaveCondition ?? ImageOutputCondition.Always;

            bool loadedFromFile = false;
            if (!string.IsNullOrEmpty(item.SavedImagePath) && System.IO.File.Exists(item.SavedImagePath))
            {
                try
                {
                    using var fileMat = OpenCvSharp.Cv2.ImRead(item.SavedImagePath, OpenCvSharp.ImreadModes.Color);
                    if (fileMat != null && !fileMat.Empty())
                    {
                        var bmp = fileMat.ToBitmapSourceForDisplay();
                        if (bmp != null)
                        {
                            SetHistoricalPreview(bmp, new List<OverlayItem>());
                            loadedFromFile = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SelectRecentPartSlot] Read file error: {ex.Message}");
                }
            }

            if (loadedFromFile)
            {
                HistoricalViewingStatusText = $"🔍 Đang xem lại nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp} — Tệp ảnh: {System.IO.Path.GetFileName(item.SavedImagePath)}";
                StatusBarText = $"🔍 Đang xem lại ảnh {item.StatusText} của con hàng nấc #{displaySlotNumber} lúc {item.FormattedTimestamp}. Tệp: {item.SavedImagePath}";
            }
            else if (item.HasAnyImageData)
            {
                try
                {
                    bool useOrig = IsOriginalQualityPreview;
                    var payload = item.ExtractSnapshotForPreview(useOrig);
                    using var resolvedMat = ResolveSnapshotMatFromPayload(payload, item.OriginalImageWidth, item.OriginalImageHeight, useOrig);
                    var bmp = resolvedMat != null
                        ? ConvertSnapshotMatToBitmapSource(resolvedMat, item.OriginalImageWidth, item.OriginalImageHeight, useOrig, SelectedImageSourceDef() ?? _config?.ImageSources?.FirstOrDefault())
                        : null;
                    if (bmp != null)
                    {
                        SetHistoricalPreview(bmp, new List<OverlayItem>());
                    }

                    string conditionNotice = "";
                    if (item.IsOk && saveCondition == ImageOutputCondition.OnFail)
                    {
                        conditionNotice = " (Node Image Output đang đặt [Chỉ lưu ảnh NG], con hàng này OK nên không xuất file đĩa)";
                    }
                    else if (!item.IsOk && saveCondition == ImageOutputCondition.OnPass)
                    {
                        conditionNotice = " (Node Image Output đang đặt [Chỉ lưu ảnh OK], con hàng này NG nên không xuất file đĩa)";
                    }
                    else if (primaryIo == null || !primaryIo.EnableOutput)
                    {
                        conditionNotice = " (Chưa kích hoạt xuất file trong node Image Output)";
                    }

                    HistoricalViewingStatusText = $"🔍 Đang xem lại nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp} — Ảnh từ RAM{conditionNotice}";
                    StatusBarText = $"🔍 Đang xem lại ảnh {item.StatusText} nấc #{displaySlotNumber} lúc {item.FormattedTimestamp} (Ảnh snapshot từ bộ nhớ RAM){conditionNotice}";
                }
                catch (Exception ex)
                {
                    StatusBarText = $"Lỗi hiển thị ảnh snapshot nấc #{displaySlotNumber}: {ex.Message}";
                }
            }
            else
            {
                HistoricalViewingStatusText = $"⚠️ Nấc #{displaySlotNumber} ({item.StatusText}) lúc {item.FormattedTimestamp}: Không có ảnh lưu trữ";
                StatusBarText = $"⚠️ Con hàng nấc #{displaySlotNumber} không có tệp ảnh và không có snapshot trong RAM.";
            }

            UpdateRecentPartsVisuals();
        }

        [RelayCommand]
        public void ExitRecentPartView()
        {
            IsViewingHistoricalRecentPart = false;
            if (!IsPinnedRecentSlot)
            {
                SelectedRecentSlotIndex = -1;
            }
            HistoricalViewingStatusText = string.Empty;

            if (_hasSavedHistoricalOverlayVisibility)
            {
                ShowResultOverlay = _savedShowResultOverlay;
                ShowRoisInSelectedPreview = _savedShowRoisInSelectedPreview;
                _hasSavedHistoricalOverlayVisibility = false;
            }

            // Báo View auto-fit TRƯỚC khi dựng lại ảnh live, để View bắt được lần gán ảnh live đầu tiên (kể cả khi dựng bất đồng bộ).
            RequestAutoFitImagePreview?.Invoke();
            RefreshPreviewsNow();
            UpdateRecentPartsVisuals();
            StatusBarText = "▶ Đã quay lại màn hình kiểm tra hiện tại.";
        }

        [RelayCommand]
        public void OpenRecentPartImageFolder()
        {
            string? targetSavedPath = null;
            if (!string.IsNullOrEmpty(_displayedRecentSlotSavedPath) && System.IO.File.Exists(_displayedRecentSlotSavedPath))
            {
                targetSavedPath = _displayedRecentSlotSavedPath;
            }
            else if (SelectedRecentSlotIndex >= 0)
            {
                lock (_recentPartsLock)
                {
                    if (SelectedRecentSlotIndex < _recentPartItems.Count)
                    {
                        targetSavedPath = _recentPartItems[SelectedRecentSlotIndex].SavedImagePath;
                    }
                }
            }

            if (!string.IsNullOrEmpty(targetSavedPath) && System.IO.File.Exists(targetSavedPath))
            {
                try
                {
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{targetSavedPath}\"");
                    return;
                }
                catch { }
            }

            var folder = _config?.ImageOutputs?.FirstOrDefault(x => !string.IsNullOrEmpty(x.SaveFolderPath))?.SaveFolderPath;
            if (!string.IsNullOrEmpty(folder) && System.IO.Directory.Exists(folder))
            {
                try
                {
                    System.Diagnostics.Process.Start("explorer.exe", folder);
                }
                catch { }
            }
        }

        #endregion

        public event Action? RequestAutoFitImagePreview;

        [ObservableProperty]
        private string _instantaneousSpeedText = "0.0";

        private readonly object _instantaneousSpeedLock = new();
        private readonly System.Collections.Generic.Queue<long> _instantaneousStopwatchTicks = new();
        private const int InstantaneousWindowSize = 8;
        private long _lastPieceCompletionTimestamp = 0;

        private void RecordPieceCompleted()
        {
            long currentTick = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_instantaneousSpeedLock)
            {
                _instantaneousStopwatchTicks.Enqueue(currentTick);
                while (_instantaneousStopwatchTicks.Count > InstantaneousWindowSize)
                {
                    _instantaneousStopwatchTicks.Dequeue();
                }
                _lastPieceCompletionTimestamp = currentTick;
            }
        }

        private void ResetInstantaneousSpeed()
        {
            lock (_instantaneousSpeedLock)
            {
                _instantaneousStopwatchTicks.Clear();
                _lastPieceCompletionTimestamp = 0;
            }
            InstantaneousSpeedText = "0.0";
        }

        private static BitmapSource? _cachedStaticOkImage;
        private static readonly object _staticOkImageLock = new();

        public static BitmapSource GetOrCreateStaticOkImage()
        {
            if (_cachedStaticOkImage != null)
            {
                return _cachedStaticOkImage;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(GetOrCreateStaticOkImage);
            }

            lock (_staticOkImageLock)
            {
                if (_cachedStaticOkImage != null)
                {
                    return _cachedStaticOkImage;
                }

                const int width = 1280;
                const int height = 720;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    // Nền tối công nghiệp
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(15, 23, 42)), null, new System.Windows.Rect(0, 0, width, height));

                    // Quầng sáng mờ xung quanh
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(35, 16, 185, 129)), null, new System.Windows.Point(width / 2.0, 310), 210, 210);

                    // Khiên/Vòng tròn màu xanh lá nổi bật
                    var greenBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                    var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(52, 211, 153)), 10);
                    dc.DrawEllipse(greenBrush, borderPen, new System.Windows.Point(width / 2.0, 310), 150, 150);

                    // Chữ "OK" thật to ở giữa
                    var typefaceBold = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);
                    var okText = new FormattedText(
                        "OK",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        150,
                        Brushes.White,
                        1.0);
                    dc.DrawText(okText, new System.Windows.Point((width - okText.Width) / 2.0, 310 - okText.Height / 2.0));

                    // Tiêu đề trạng thái trên cùng
                    var topText = new FormattedText(
                        "⚡ LIVE CONTINUOUS INSPECTION",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        16,
                        new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                        1.0);
                    dc.DrawText(topText, new System.Windows.Point((width - topText.Width) / 2.0, 65));

                    // Nhãn PASS bên dưới
                    var passText = new FormattedText(
                        "CHẤT LƯỢNG ĐẠT (PASS)",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        32,
                        new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                        1.0);
                    dc.DrawText(passText, new System.Windows.Point((width - passText.Width) / 2.0, 500));

                    // Chú thích tối ưu hiệu năng
                    var typefaceRegular = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    var hintText = new FormattedText(
                        "Render Canvas: TẮT (Tối ưu tốc độ tối đa) • Tự động hiển thị chi tiết ảnh khi phát hiện lỗi NG",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        17,
                        new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                        1.0);
                    dc.DrawText(hintText, new System.Windows.Point((width - hintText.Width) / 2.0, 560));
                }

                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                ms.Position = 0;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                _cachedStaticOkImage = bmp;
                return bmp;
            }
        }

        private static BitmapSource? _cachedStaticNgImage;
        private static readonly object _staticNgImageLock = new();

        public static BitmapSource GetOrCreateStaticNgImage()
        {
            if (_cachedStaticNgImage != null)
            {
                return _cachedStaticNgImage;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(GetOrCreateStaticNgImage);
            }

            lock (_staticNgImageLock)
            {
                if (_cachedStaticNgImage != null)
                {
                    return _cachedStaticNgImage;
                }

                const int width = 1280;
                const int height = 720;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    // Nền tối công nghiệp
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(15, 23, 42)), null, new System.Windows.Rect(0, 0, width, height));

                    // Quầng sáng đỏ cảnh báo
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(40, 239, 68, 68)), null, new System.Windows.Point(width / 2.0, 310), 210, 210);

                    // Vòng tròn màu đỏ nổi bật
                    var redBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(248, 113, 113)), 10);
                    dc.DrawEllipse(redBrush, borderPen, new System.Windows.Point(width / 2.0, 310), 150, 150);

                    // Chữ "NG" thật to ở giữa
                    var typefaceBold = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal);
                    var ngText = new FormattedText(
                        "NG",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        150,
                        Brushes.White,
                        1.0);
                    dc.DrawText(ngText, new System.Windows.Point((width - ngText.Width) / 2.0, 310 - ngText.Height / 2.0));

                    // Tiêu đề trạng thái trên cùng
                    var topText = new FormattedText(
                        "⛔ PLC STOP • ERROR ACTIVE",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        16,
                        new SolidColorBrush(Color.FromRgb(248, 113, 113)),
                        1.0);
                    dc.DrawText(topText, new System.Windows.Point((width - topText.Width) / 2.0, 65));

                    // Nhãn NG bên dưới
                    var failText = new FormattedText(
                        "PHÁT HIỆN LỖI (NG)",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceBold,
                        32,
                        new SolidColorBrush(Color.FromRgb(248, 113, 113)),
                        1.0);
                    dc.DrawText(failText, new System.Windows.Point((width - failText.Width) / 2.0, 500));

                    // Chú thích trạng thái
                    var typefaceRegular = new Typeface(new FontFamily("Segoe UI, Arial, sans-serif"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    var hintText = new FormattedText(
                        "Render Canvas: TẮT • Trạng thái ảnh thay thế theo nấc đã chọn trên thanh Queue 20 nấc",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typefaceRegular,
                        17,
                        new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                        1.0);
                    dc.DrawText(hintText, new System.Windows.Point((width - hintText.Width) / 2.0, 560));
                }

                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                ms.Position = 0;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                _cachedStaticNgImage = bmp;
                return bmp;
            }
        }

        private void SetStaticOkPreview()
        {
            var okImg = GetOrCreateStaticOkImage();
            if (!ReferenceEquals(SelectedNodePreviewImage, okImg))
            {
                SelectedNodePreviewImage = okImg;
            }
            SelectedNodeOverlayItems = null;
            FinalPreviewImage = okImg;
            FinalOverlayItems = null;
            _finalPreviewDirty = false;
        }

        private void SetStaticNgPreview()
        {
            var ngImg = GetOrCreateStaticNgImage();
            if (!ReferenceEquals(SelectedNodePreviewImage, ngImg))
            {
                SelectedNodePreviewImage = ngImg;
            }
            SelectedNodeOverlayItems = null;
            FinalPreviewImage = ngImg;
            FinalOverlayItems = null;
            _finalPreviewDirty = false;
        }

        private bool? TryGetSelectedRecentSlotIsOk()
        {
            int idx = SelectedRecentSlotIndex;
            if (idx < 0 || idx >= 20)
            {
                return null;
            }

            lock (_recentPartsLock)
            {
                if (idx < _recentPartItems.Count)
                {
                    return _recentPartItems[idx].IsOk;
                }
            }

            return null;
        }

        private bool ShouldAllowCanvasRender()
        {
            if (EnableCanvasRendering) return true;
            if (!IsRunningContinuous) return false;
            if (IsPlcStopActive && IsPlcErrorActive) return false;
            if (IsPlcRunActive && !IsPlcErrorActive) return false;
            return _lastRun != null && !_lastRun.Pass;
        }

        /// <summary>
        /// Áp dụng hiển thị ảnh thay thế OK/NG trên preview bên trái khi đang chạy liên tục và bỏ chọn Render Canvas.
        /// Trả về true nếu đã xử lý bằng ảnh thay thế (không cần render canvas); trả về false nếu cần render canvas thật.
        /// </summary>
        internal bool ApplyContinuousNoRenderPreview()
        {
            if (EnableCanvasRendering || !IsRunningContinuous)
            {
                return false;
            }

            // 1. PLC đang STOP và tag ERROR đang ON -> hiển thị ảnh thay thế OK/NG theo đúng nấc đã chọn trên thanh Queue 20 nấc
            if (IsPlcStopActive && IsPlcErrorActive)
            {
                bool? selectedSlotIsOk = TryGetSelectedRecentSlotIsOk();
                bool showOk = selectedSlotIsOk ?? (_lastRun == null || _lastRun.Pass);
                if (showOk)
                {
                    SetStaticOkPreview();
                }
                else
                {
                    SetStaticNgPreview();
                }
                return true;
            }

            // 2. PLC đang RUN và không có lỗi (ERROR OFF) -> hiển thị ảnh thay thế OK của con hàng hiện tại thời gian thực
            if (IsPlcRunActive && !IsPlcErrorActive)
            {
                SetStaticOkPreview();
                return true;
            }

            // 3. Mặc định (chưa kết nối PLC / chưa cấu hình tag trạng thái / IDLE / STOP không lỗi):
            // Pass -> ảnh thay thế OK; NG -> cho phép render canvas lỗi
            if (_lastRun == null || _lastRun.Pass)
            {
                SetStaticOkPreview();
                return true;
            }

            return false;
        }

        private void UpdateContinuousStats()
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(UpdateContinuousStats));
                return;
            }

            SyncContinuousSummaryMetrics();

            int currentQueueCount = _industrialCameraFrameChannel?.Reader?.Count ?? 0;
            if (_queueCurrentCount != currentQueueCount)
            {
                QueueCurrentCount = currentQueueCount;
            }
            else
            {
                UpdateQueueVisuals();
            }

            RequestHandshakeUiUpdate();

            if (!_continuousStopwatch.IsRunning)
            {
                ContinuousElapsedAndSpeedText = "Time: 00:00:00 (0.0 pcs/s • 0 EA/h • 0 EA/day)";
                InstantaneousSpeedText = "0.0";
                return;
            }

            var elapsed = _continuousStopwatch.Elapsed;
            var elapsedSec = elapsed.TotalSeconds;
            double speedPcs = elapsedSec > 0.05 ? ProcessedImageCount / elapsedSec : 0.0;
            double speedEaHour = speedPcs * 3600.0;
            double speedEaDay = speedEaHour * 24.0;
            ContinuousElapsedAndSpeedText = $"Time: {elapsed:hh\\:mm\\:ss} ({speedPcs:F1} pcs/s • {speedEaHour:N0} EA/h • {speedEaDay:N0} EA/day)";

            // Tính toán tốc độ tức thời (Instantaneous Speed pcs/s) theo rolling window
            double instantSpeed = 0.0;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_instantaneousSpeedLock)
            {
                if (_lastPieceCompletionTimestamp > 0)
                {
                    double secondsSinceLastPiece = (double)(now - _lastPieceCompletionTimestamp) / System.Diagnostics.Stopwatch.Frequency;
                    if (secondsSinceLastPiece <= 1.5 && _instantaneousStopwatchTicks.Count >= 2)
                    {
                        long oldest = _instantaneousStopwatchTicks.Peek();
                        double windowSec = (double)(_lastPieceCompletionTimestamp - oldest) / System.Diagnostics.Stopwatch.Frequency;
                        if (windowSec > 0.001)
                        {
                            instantSpeed = (_instantaneousStopwatchTicks.Count - 1) / windowSec;
                        }
                    }
                    else if (secondsSinceLastPiece <= 1.5 && _instantaneousStopwatchTicks.Count == 1 && LastResult?.Timings?.TotalMs > 0)
                    {
                        instantSpeed = 1000.0 / LastResult.Timings.TotalMs;
                    }
                }
            }
            InstantaneousSpeedText = instantSpeed > 0 ? $"{instantSpeed:F1}" : "0.0";
        }
        public ICommand LoadPreviewImageCommand { get; internal set; }
        public ICommand CaptureCameraImageCommand { get; internal set; }
        public ICommand CaptureAndSaveImageCommand { get; internal set; }
        public ICommand RunFlowCommand { get; internal set; }
        public ICommand RunOnceCommand { get; internal set; }
        public ICommand RunContinuousCommand { get; internal set; }
        public ICommand ManualTriggerCommand { get; internal set; }
        public ICommand RoiSelectedCommand { get; internal set; }
        public ICommand RoiEditedCommand { get; internal set; }
        public ICommand RoiDeletedCommand { get; internal set; }
    
        [ObservableProperty]
        private bool _linePreviewEnabled = true;
        [ObservableProperty]
        private bool _pointEdgePreviewEnabled = true;
        [ObservableProperty]
        private bool _preprocessPreviewEnabled = true;
        [ObservableProperty]
        private bool _showRoisInSelectedPreview = true;
        [ObservableProperty]
        private bool _showRoisInFinalPreview = true;
        [ObservableProperty]
        private bool _showResultOverlay = true;
        [ObservableProperty]
        private bool _enableCanvasRendering = true;
        [ObservableProperty]
        private bool _isOriginalQualityPreview = MatExtensions.UseOriginalQualityPreview;

        partial void OnIsOriginalQualityPreviewChanged(bool value)
        {
            MatExtensions.UseOriginalQualityPreview = value;
            var settingsService = _serviceProvider?.GetService(typeof(GlobalAppSettingsService)) as GlobalAppSettingsService;
            if (settingsService != null)
            {
                settingsService.Settings.UseOriginalQualityPreview = value;
                settingsService.Save();
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnEnableCanvasRenderingChanged(bool value)
        {
            if (!value)
            {
                if (IsRunningContinuous)
                {
                    if (!ApplyContinuousNoRenderPreview())
                    {
                        _finalPreviewDirty = true;
                        RefreshPreviews();
                    }
                }
                else
                {
                    ClearAllPreviewState();
                }
            }
            else
            {
                _finalPreviewDirty = true;
                RefreshPreviews();
            }
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnShowResultOverlayChanged(bool value)
        {
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }

        partial void OnShowRoisInSelectedPreviewChanged(bool value)
        {
            if (_showRoisInFinalPreview != value)
            {
                _showRoisInFinalPreview = value;
                OnPropertyChanged(nameof(ShowRoisInFinalPreview));
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnShowRoisInFinalPreviewChanged(bool value)
        {
            if (_showRoisInSelectedPreview != value)
            {
                _showRoisInSelectedPreview = value;
                OnPropertyChanged(nameof(ShowRoisInSelectedPreview));
            }
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnLinePreviewEnabledChanged(bool value)
        {
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnPointEdgePreviewEnabledChanged(bool value)
        {
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
    
        partial void OnPreprocessPreviewEnabledChanged(bool value)
        {
            // Đổi chế độ xem Global Preprocess => preview Final phải dựng lại bitmap.
            _finalPreviewDirty = true;
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
        }
        private bool _isFetchingCameraPreview;
        private void ScheduleAsyncCameraSnapshotFetch(ImageSourceDefinition source)
        {
            if (_isFetchingCameraPreview) return;
            _isFetchingCameraPreview = true;

            var camIndex = source.CameraIndex;
            var rtspUrl = string.IsNullOrWhiteSpace(source.RtspUrl) ? null : source.RtspUrl;
            var nodeName = source.Name;

            Task.Run(async () =>
            {
                try
                {
                    var mat = await _cameraService.CaptureSnapshotAsync(camIndex, rtspUrl);
                    if (mat is not null && !mat.IsDisposed && !mat.Empty())
                    {
                        using (mat)
                        {
                            SetImageSourceCache(nodeName, "camera", mat);
                            SetSharedImageForDisplay(mat, source);
                        }

                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (SelectedNode is not null && string.Equals(SelectedNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                            {
                                // Ảnh vừa thay đổi => cần cập nhật Preview ngay lập tức.
                                RefreshPreviewsNow();
                            }
                        }, System.Windows.Threading.DispatcherPriority.Render);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Async camera preview fetch exception: {ex.Message}");
                }
                finally
                {
                    _isFetchingCameraPreview = false;
                }
            });
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingUrlDownloads = new(StringComparer.OrdinalIgnoreCase);

        public static string GetUrlImageCacheDirectory()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "UrlImages");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return dir;
        }

        public static string GetUrlImageDiskCachePath(string url)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            byte[] hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url.Trim()));
            string hashStr = Convert.ToHexString(hash);
            string ext = Path.GetExtension(url);
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 5) ext = ".png";
            return Path.Combine(GetUrlImageCacheDirectory(), $"{hashStr}{ext}");
        }

        public Mat? TryLoadUrlImageFromDiskCache(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            try
            {
                // 1. Nếu URL là đường dẫn tệp cục bộ hợp lệ đã tồn tại
                if (File.Exists(url))
                {
                    var m = Cv2.ImRead(url, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 2. Kiểm tra tệp ảnh gốc nét cao teach_image.png trong thư mục tạm thời của Job
                if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                {
                    string jobTeachPng = Path.Combine(CurrentTempWorkingDir, "teach_image.png");
                    if (File.Exists(jobTeachPng) && new FileInfo(jobTeachPng).Length > 0)
                    {
                        var m = Cv2.ImRead(jobTeachPng, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }

                    string fnInTemp = Path.GetFileName(url);
                    if (!string.IsNullOrWhiteSpace(fnInTemp) && !string.Equals(fnInTemp, "teach_preview.jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        string pFn = Path.Combine(CurrentTempWorkingDir, fnInTemp);
                        if (File.Exists(pFn) && new FileInfo(pFn).Length > 0)
                        {
                            var m = Cv2.ImRead(pFn, ImreadModes.Color);
                            if (m != null && !m.Empty()) return m;
                            m?.Dispose();
                        }
                    }
                }

                // 3. Kiểm tra Decoupled Cache ảnh gốc nét cao theo ProductCode: Cache/TeachImages/{ProductCode}_teach.png
                string teachCacheDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "TeachImages");
                if (!string.IsNullOrWhiteSpace(ProductCode))
                {
                    string prdCache = Path.Combine(teachCacheDir, $"{ProductCode}_teach.png");
                    if (File.Exists(prdCache) && new FileInfo(prdCache).Length > 0)
                    {
                        var m = Cv2.ImRead(prdCache, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }

                // 4. Kiểm tra Decoupled Cache ảnh gốc nét cao theo JobName: Cache/TeachImages/{JobName}_teach.png
                if (!string.IsNullOrWhiteSpace(CurrentJobFilePath))
                {
                    string jobName = Path.GetFileNameWithoutExtension(CurrentJobFilePath);
                    if (!string.IsNullOrWhiteSpace(jobName))
                    {
                        string jobCache = Path.Combine(teachCacheDir, $"{jobName}_teach.png");
                        if (File.Exists(jobCache) && new FileInfo(jobCache).Length > 0)
                        {
                            var m = Cv2.ImRead(jobCache, ImreadModes.Color);
                            if (m != null && !m.Empty()) return m;
                            m?.Dispose();
                        }
                    }
                }

                // 5. Kiểm tra Disk Cache riêng của URL: Cache/UrlImages/{hash}.png
                string urlCachePath = GetUrlImageDiskCachePath(url);
                if (File.Exists(urlCachePath) && new FileInfo(urlCachePath).Length > 0)
                {
                    var m = Cv2.ImRead(urlCachePath, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 6. Kiểm tra Disk Cache của JobManagerViewModel: Cache/TeachImages/{hash}.png
                string teachCachePath = JobManagerViewModel.GetDiskCacheFilePath(url);
                if (File.Exists(teachCachePath) && new FileInfo(teachCachePath).Length > 0)
                {
                    var m = Cv2.ImRead(teachCachePath, ImreadModes.Color);
                    if (m != null && !m.Empty()) return m;
                    m?.Dispose();
                }

                // 7. Kiểm tra trong thư mục Teaching/{fileName}
                string fileName = Path.GetFileName(url);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    string teachDirPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Teaching", fileName);
                    if (File.Exists(teachDirPath) && new FileInfo(teachDirPath).Length > 0)
                    {
                        var m = Cv2.ImRead(teachDirPath, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }

                // 8. FALLBACK CUỐI CÙNG (Last Resort): Chỉ nạp thumbnail nhẹ teach_preview.jpg nếu không tìm thấy bất kỳ ảnh gốc nét cao nào
                if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                {
                    string jobTeachPreview = Path.Combine(CurrentTempWorkingDir, "teach_preview.jpg");
                    if (File.Exists(jobTeachPreview) && new FileInfo(jobTeachPreview).Length > 0)
                    {
                        var m = Cv2.ImRead(jobTeachPreview, ImreadModes.Color);
                        if (m != null && !m.Empty()) return m;
                        m?.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"TryLoadUrlImageFromDiskCache error: {ex.Message}");
            }

            return null;
        }

        public void SaveUrlImageToDiskCache(string url, byte[] data)
        {
            if (string.IsNullOrWhiteSpace(url) || data == null || data.Length == 0) return;
            try
            {
                // 1. Lưu vào UrlImages cache
                string urlCachePath = GetUrlImageDiskCachePath(url);
                File.WriteAllBytes(urlCachePath, data);

                // 2. Lưu vào TeachImages cache
                string teachCachePath = JobManagerViewModel.GetDiskCacheFilePath(url);
                if (!File.Exists(teachCachePath))
                {
                    File.WriteAllBytes(teachCachePath, data);
                }

                // 3. Nếu có ProductCode, lưu vào Cache/TeachImages/{ProductCode}_teach.png
                if (!string.IsNullOrWhiteSpace(ProductCode))
                {
                    string teachDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "TeachImages");
                    Directory.CreateDirectory(teachDir);
                    string prdCache = Path.Combine(teachDir, $"{ProductCode}_teach.png");
                    File.WriteAllBytes(prdCache, data);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SaveUrlImageToDiskCache error: {ex.Message}");
            }
        }

        public void ScheduleAsyncUrlImageFetch(string nodeName, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            string key = $"{nodeName}_{url.Trim()}";
            if (!_pendingUrlDownloads.TryAdd(key, 0)) return;

            StatusBarText = $"⏳ Đang tải ảnh từ URL: {url}...";

            Task.Run(async () =>
            {
                try
                {
                    var (ok, data, err) = await _remoteServerService.DownloadFileAsync(url).ConfigureAwait(false);
                    if (ok && data != null && data.Length > 0)
                    {
                        SaveUrlImageToDiskCache(url, data);

                        var mat = Cv2.ImDecode(data, ImreadModes.Color);
                        if (mat != null && !mat.Empty())
                        {
                            // ✅ FIX RÒ RỈ: ảnh URL 20MP trước đây không bao giờ được dispose (~60MB mỗi lần tải).
                            // Chuyển quyền sở hữu cho SharedImageContext vừa tránh clone 60MB vừa đảm bảo giải phóng.
                            int matW = mat.Width;
                            int matH = mat.Height;
                            var srcDef = _config?.ImageSources?.FirstOrDefault(x => string.Equals(x.Name, nodeName, StringComparison.OrdinalIgnoreCase));
                            using (mat)
                            {
                                SetImageSourceCache(nodeName, url, mat);
                                SetSharedImageForDisplay(mat, srcDef);
                            }

                            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                            {
                                StatusBarText = $"✅ Đã tải và nạp ảnh ({matW}x{matH}) từ Server URL!";
                                // Ảnh vừa tải xong => cập nhật Preview ngay lập tức (không debounce).
                                RefreshPreviewsNow();
                            }, System.Windows.Threading.DispatcherPriority.Render);
                        }
                        else
                        {
                            mat?.Dispose();
                        }
                    }
                    else
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            StatusBarText = $"⚠️ Không thể tải ảnh từ URL: {err}";
                        });
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Async URL image preview fetch exception: {ex.Message}");
                }
                finally
                {
                    _pendingUrlDownloads.TryRemove(key, out _);
                }
            });
        }

        public Mat? LoadImageFromSourceForPreview(ImageSourceDefinition source)
        {
            try
            {
                var cachedMat = GetImageSourceCache(source.Name);
                if (cachedMat is not null && !cachedMat.Empty())
                {
                    return cachedMat;
                }

                if (source.SourceType == ImageSourceType.File)
                {
                    if (!string.IsNullOrWhiteSpace(source.FilePath) && File.Exists(source.FilePath))
                    {
                        System.Diagnostics.Debug.WriteLine($"Loading image from file: {source.FilePath}");
                        var mat = Cv2.ImRead(source.FilePath);
                        if (mat is not null && !mat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.FilePath, mat);
                            return mat;
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Url)
                {
                    if (!string.IsNullOrWhiteSpace(source.ImageUrl))
                    {
                        // 1. Thử nạp từ Disk Cache hoặc thư mục tạm của Job (.job zip)
                        var diskMat = TryLoadUrlImageFromDiskCache(source.ImageUrl);
                        if (diskMat is not null && !diskMat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.ImageUrl, diskMat);
                            return diskMat;
                        }

                        // 2. Tuyệt đối không chặn đồng bộ luồng UI WPF bằng .GetResult(). Kích hoạt tải bất đồng bộ ở background.
                        ScheduleAsyncUrlImageFetch(source.Name, source.ImageUrl);
                        return null;
                    }
                }
                else if (source.SourceType == ImageSourceType.Pdf)
                {
                    // 1. Thử nạp từ ảnh PNG đã render từ bản vẽ PDF nếu có sẵn
                    if (!string.IsNullOrWhiteSpace(source.PdfRenderedImagePath) && File.Exists(source.PdfRenderedImagePath))
                    {
                        var mat = Cv2.ImRead(source.PdfRenderedImagePath);
                        if (mat is not null && !mat.Empty())
                        {
                            SetImageSourceCache(source.Name, source.PdfRenderedImagePath, mat);
                            return mat;
                        }
                    }

                    // 2. Nếu chưa có ảnh render nhưng có tệp PDF, tự động kết xuất ra ảnh theo chế độ cấu hình
                    if (!string.IsNullOrWhiteSpace(source.PdfPath) && File.Exists(source.PdfPath))
                    {
                        try
                        {
                            int page = Math.Max(1, source.PdfPageNumber);
                            string targetDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "PdfImages");
                            if (!string.IsNullOrWhiteSpace(CurrentTempWorkingDir) && Directory.Exists(CurrentTempWorkingDir))
                            {
                                targetDir = Path.Combine(CurrentTempWorkingDir, "pdf_renders");
                            }
                            string imageFile;
                            if (source.PdfRenderMode == PdfRenderMode.MatchCamera1to1)
                            {
                                double ppm = source.PdfPixelsPerMm > 0.0001 ? source.PdfPixelsPerMm : (_config?.PixelsPerMm ?? 0.0);
                                if (ppm <= 0.001) ppm = 34.2;
                                imageFile = _pdfDocumentService.ConvertPdfToImageFileMatchingCamera(
                                    source.PdfPath,
                                    page,
                                    ppm,
                                    source.PdfFitToCameraCanvas,
                                    source.PdfCameraWidth > 0 ? source.PdfCameraWidth : 5472,
                                    source.PdfCameraHeight > 0 ? source.PdfCameraHeight : 3648,
                                    source.PdfCanvasAlignment,
                                    source.PdfCanvasOffsetX,
                                    source.PdfCanvasOffsetY,
                                    source.PdfRotation,
                                    targetDir);
                            }
                            else
                            {
                                double scale = source.PdfScale > 0 ? source.PdfScale : (300.0 / 72.0);
                                imageFile = _pdfDocumentService.ConvertPdfToImageFile(source.PdfPath, page, scale, targetDir);
                            }
                            source.PdfRenderedImagePath = imageFile;
                            var mat = Cv2.ImRead(imageFile);
                            if (mat is not null && !mat.Empty())
                            {
                                SetImageSourceCache(source.Name, imageFile, mat);
                                return mat;
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[LoadImageFromSourceForPreview] Lỗi kết xuất PDF '{source.PdfPath}': {ex.Message}");
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Folder)
                {
                    if (!string.IsNullOrWhiteSpace(source.FolderPath) && Directory.Exists(source.FolderPath))
                    {
                        var files = Directory.GetFiles(source.FolderPath, "*.*", SearchOption.TopDirectoryOnly).Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f).ToArray();
                        if (files.Length > 0)
                        {
                            var targetFile = files[_folderImageIndex % files.Length];
                            System.Diagnostics.Debug.WriteLine($"Loading image from folder: {targetFile}");
                            var mat = Cv2.ImRead(targetFile);
                            if (mat is not null && !mat.Empty())
                            {
                                SetImageSourceCache(source.Name, targetFile, mat);
                                return mat;
                            }
                        }
                    }
                }
                else if (source.SourceType == ImageSourceType.Camera)
                {
                    // 1. If camera service is running in live mode, grab latest frame instantly (0ms)
                    if (_cameraService.IsRunning)
                    {
                        var liveMat = _cameraService.TryGetLatestFrameClone();
                        if (liveMat is not null && !liveMat.Empty())
                        {
                            SetImageSourceCache(source.Name, "camera", liveMat);
                            return liveMat;
                        }
                    }

                    // 2. If shared image context already has an image, use it for instant responsive UI (0ms)
                    using var existingSnap = _sharedImage.GetSnapshot();
                    if (existingSnap is not null && !existingSnap.Empty())
                    {
                        var clone = existingSnap.Clone();
                        SetImageSourceCache(source.Name, "camera", clone);
                        return clone;
                    }

                    // 3. Otherwise, fetch snapshot asynchronously in background so UI thread NEVER blocks
                    ScheduleAsyncCameraSnapshotFetch(source);
                }
                else if (source.SourceType == ImageSourceType.AndroidCamera)
                {
                    // 1. If camera service is running with Android camera, grab latest frame
                    if (_cameraService.IsRunning && _cameraService.ActiveDriver is AndroidCameraDriver)
                    {
                        var liveMat = _cameraService.TryGetLatestFrameClone();
                        if (liveMat is not null && !liveMat.Empty())
                        {
                            SetImageSourceCache(source.Name, "android_camera", liveMat);
                            return liveMat;
                        }
                    }

                    // 2. If shared image context already has an image, use it
                    using var existingSnap = _sharedImage.GetSnapshot();
                    if (existingSnap is not null && !existingSnap.Empty())
                    {
                        var clone = existingSnap.Clone();
                        SetImageSourceCache(source.Name, "android_camera", clone);
                        return clone;
                    }

                    // 3. Fetch snapshot asynchronously from Android Camera
                    ScheduleAsyncAndroidCameraSnapshotFetch(source);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Exception in LoadImageFromSourceForPreview: {ex.Message}");
            }

            return null;
        }

        private async Task<Mat?> CaptureAndroidCameraSnapshotAsync(ImageSourceDefinition def)
        {
            try
            {
                if (_cameraService.IsRunning && _cameraService.ActiveDriver is AndroidCameraDriver activeDriver)
                {
                    return await activeDriver.GrabFrameAsync(3000);
                }

                using var driver = new AndroidCameraDriver();
                var deviceInfo = new CameraDeviceInfo
                {
                    Vendor = CameraVendor.AndroidCamera,
                    InterfaceType = CameraInterfaceType.Android,
                    AndroidHost = def.AndroidHost,
                    AndroidPort = def.AndroidPort,
                    AndroidConnectionMode = def.AndroidConnectionMode,
                    IpAddress = def.AndroidHost,
                    ModelName = "Samsung Galaxy S24 Ultra"
                };

                if (await driver.OpenAsync(deviceInfo))
                {
                    var p = new CameraParameters
                    {
                        AndroidConnectionMode = def.AndroidConnectionMode,
                        AndroidHost = def.AndroidHost,
                        AndroidPort = def.AndroidPort,
                        AndroidLens = def.AndroidLens,
                        AutoExposure = def.AndroidAutoExposure,
                        ExposureTimeUs = def.AndroidExposureTimeUs,
                        AndroidEv = def.AndroidEv,
                        AndroidIso = def.AndroidIso,
                        AndroidFocusMode = def.AndroidFocusMode,
                        AndroidFocusDistance = def.AndroidFocusDistance,
                        AndroidWhiteBalance = def.AndroidWhiteBalance,
                        AndroidEnableTorch = def.AndroidEnableTorch,
                        AndroidHighResSnapshot = def.AndroidHighResSnapshot
                    };
                    await driver.ApplyParametersAsync(p);
                    var mat = await driver.GrabFrameAsync(3500);
                    await driver.CloseAsync();
                    return mat;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CaptureAndroidCameraSnapshotAsync] Exception: {ex.Message}");
            }
            return null;
        }

        private void ScheduleAsyncAndroidCameraSnapshotFetch(ImageSourceDefinition source)
        {
            Task.Run(async () =>
            {
                var mat = await CaptureAndroidCameraSnapshotAsync(source);
                if (mat != null && !mat.Empty())
                {
                    using (mat)
                    {
                        SetImageSourceCache(source.Name, "android_camera", mat);
                        SetSharedImageForDisplay(mat, source);
                    }
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        RefreshPreviews();
                    });
                }
            });
        }

        private Mat? CaptureCameraSnapshotSafe(int cameraIndex, string? rtspUrl)
        {
            try
            {
                var task = Task.Run(async () => await _cameraService.CaptureSnapshotAsync(cameraIndex, rtspUrl));
                if (task.Wait(3500))
                {
                    return task.Result;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("Camera snapshot capture timed out (3500ms limit)");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Camera capture exception: {ex.Message}");
            }
            return null;
        }

        private CancellationTokenSource? _folderFlowCts;
        private int _folderImageIndex = 0;
        private bool _isRunningFolderFlow;
        public bool IsRunningContinuous => _isRunningFolderFlow;

        public bool IsRunningFolderFlow
        {
            get => _isRunningFolderFlow;
            set
            {
                if (_isRunningFolderFlow != value)
                {
                    _isRunningFolderFlow = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsRunningContinuous));
                    OnPropertyChanged(nameof(PreviewColumnWidth));
                    OnPropertyChanged(nameof(DebugColumnWidth));
                    UpdateRunFlowButtonProperties();
                    SetContinuousColumnVisibility(value);

                    if (value)
                    {
                        if (IsViewingHistoricalRecentPart)
                        {
                            ExitHistoricalViewPreservingSelection();
                        }
                        if (GetJobStopPointSlotIndex() >= 0)
                        {
                            SelectJobStopPointSlotForContinuousPreview(autoFit: true);
                        }
                        else if (SelectedRecentSlotIndex >= 0)
                        {
                            SyncRecentSlotPreviewFromCurrentSelection(autoFit: true);
                        }
                        else if (ShouldShowStaticOkOnRecentSlotPreview())
                        {
                            RefreshRecentSlotPreviewForRenderModeChange(autoFitOnRealRender: false);
                        }

                        _plcManagerService?.AcquirePollingLock("RunContinuousMode");
                        ResetContinuousCounters();
                        _continuousStopwatch.Restart();
                        _continuousStatsTimer?.Start();
                        ResetInstantaneousSpeed();
                        UpdateContinuousStats();
                        if (!EnableCanvasRendering)
                        {
                            ApplyContinuousNoRenderPreview();
                        }
                    }
                    else
                    {
                        _plcManagerService?.ReleasePollingLock("RunContinuousMode");
                        _continuousStopwatch.Reset();
                        _continuousStatsTimer?.Stop();
                        ResetContinuousCounters();
                        ResetInstantaneousSpeed();
                        UpdateContinuousStats();
                    }
                }
            }
        }

        private void SetContinuousColumnVisibility(bool isContinuous)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(() => SetContinuousColumnVisibility(isContinuous)));
                return;
            }

            UpdateDebugColumnRowLayout(isContinuous);

            if (isContinuous)
            {
                IsToolboxColumnVisible = false;
                IsCanvasColumnVisible = false;
                IsDebugColumnVisible = true;
            }
            else
            {
                IsToolboxColumnVisible = true;
                IsCanvasColumnVisible = true;
            }
        }

        public string RunFlowButtonIcon => IsRunningFolderFlow ? "⏹" : "▶";
        public string RunFlowButtonText => IsRunningFolderFlow ? "STOP" : "Run Flow";
        public Brush RunFlowButtonBackgroundBrush => IsRunningFolderFlow
            ? new SolidColorBrush(Color.FromRgb(211, 47, 47))
            : new SolidColorBrush(Color.FromRgb(16, 124, 16));
        public string RunFlowButtonToolTip => IsRunningFolderFlow ? "Dừng chạy luồng thư mục" : "Run Flow";

        private Channel<ContinuousFrameEnvelope>? _industrialCameraFrameChannel;
        private EventHandler<Mat>? _continuousFrameHandler;

        public string RunContinuousButtonIcon => IsRunningFolderFlow ? "⏹" : "🔁";
        public string RunContinuousButtonText => IsRunningFolderFlow ? "STOP" : "Run Continuous";
        public Brush RunContinuousButtonBackgroundBrush => IsRunningFolderFlow
            ? new SolidColorBrush(Color.FromRgb(211, 47, 47))
            : new SolidColorBrush(Color.FromRgb(46, 125, 50));
        public string RunContinuousButtonToolTip
        {
            get
            {
                if (IsRunningFolderFlow)
                {
                    var imgSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
                    var def = _config?.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imgSourceNode?.RefName, StringComparison.OrdinalIgnoreCase));
                    if (def != null && def.TriggerMode == ImageSourceTriggerMode.PlcTrigger)
                    {
                        return "Dừng chờ PLC Trigger";
                    }
                    if (def != null && IsIndustrialCameraSource(def))
                    {
                        return "Dừng chờ Camera Hardware Trigger (Line 0)";
                    }
                    return "Dừng chạy luồng liên tục";
                }
                return "Chạy liên tục qua Camera / Thư mục / PLC Trigger";
            }
        }

        private bool IsIndustrialCameraSource(ImageSourceDefinition? def)
        {
            if (def == null) return false;
            if (def.TriggerMode == ImageSourceTriggerMode.LineTrigger) return true;
            if (CameraService.IsSimulator(def.CameraIndex, def.RtspUrl)) return false;

            var selectedCam = AvailableCameraItems.FirstOrDefault(c => c.Index == def.CameraIndex);
            if (selectedCam != null)
            {
                if (selectedCam.DisplayName.Contains("Simulator", StringComparison.OrdinalIgnoreCase)) return false;
                if (selectedCam.DisplayName.Contains("Hikrobot", StringComparison.OrdinalIgnoreCase) ||
                    selectedCam.DisplayName.Contains("Basler", StringComparison.OrdinalIgnoreCase) ||
                    selectedCam.DisplayName.Contains("Cognex", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (selectedCam.DisplayName.Contains("DirectShow", StringComparison.OrdinalIgnoreCase) ||
                    selectedCam.DisplayName.Contains("Webcam", StringComparison.OrdinalIgnoreCase) ||
                    selectedCam.DisplayName.Contains("Camera Port", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (_cameraService.ActiveDeviceInfo != null)
            {
                if (_cameraService.ActiveDeviceInfo.Vendor == CameraVendor.Simulator ||
                    _cameraService.ActiveDeviceInfo.Vendor == CameraVendor.WebcamDirectShow)
                    return false;
                if (_cameraService.ActiveDeviceInfo.Vendor == CameraVendor.Hikrobot ||
                    _cameraService.ActiveDeviceInfo.Vendor == CameraVendor.Basler ||
                    _cameraService.ActiveDeviceInfo.Vendor == CameraVendor.Cognex)
                    return true;
            }

            return false;
        }

        private void UpdateRunFlowButtonProperties()
        {
            OnPropertyChanged(nameof(RunFlowButtonIcon));
            OnPropertyChanged(nameof(RunFlowButtonText));
            OnPropertyChanged(nameof(RunFlowButtonBackgroundBrush));
            OnPropertyChanged(nameof(RunFlowButtonToolTip));
            OnPropertyChanged(nameof(RunContinuousButtonIcon));
            OnPropertyChanged(nameof(RunContinuousButtonText));
            OnPropertyChanged(nameof(RunContinuousButtonBackgroundBrush));
            OnPropertyChanged(nameof(RunContinuousButtonToolTip));
        }

        public void OnRunOnceClicked()
        {
            CommitFocusedBinding();
            if (IsRunningFolderFlow)
            {
                StopContinuousFlow();
            }

            var imageSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
            if (imageSourceNode is not null && _config is not null)
            {
                var imgSourceDef = _config.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imageSourceNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (imgSourceDef is not null && imgSourceDef.SourceType == ImageSourceType.Folder)
                {
                    if (string.IsNullOrWhiteSpace(imgSourceDef.FolderPath) || !Directory.Exists(imgSourceDef.FolderPath))
                    {
                        MessageBox.Show($"Thư mục chứa ảnh không tồn tại:\n{imgSourceDef.FolderPath}", "Cảnh báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                        RunFlow();
                        return;
                    }

                    var files = Directory.GetFiles(imgSourceDef.FolderPath, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f).ToArray();

                    if (files.Length == 0)
                    {
                        MessageBox.Show($"Thư mục không có tệp ảnh hợp lệ:\n{imgSourceDef.FolderPath}", "Cảnh báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                        RunFlow();
                        return;
                    }

                    if (_folderImageIndex >= files.Length)
                    {
                        _folderImageIndex = 0;
                    }

                    var filePath = files[_folderImageIndex];
                    RunSingleFlowFromImageFile(filePath, imgSourceDef.Name);
                    _folderImageIndex = (_folderImageIndex + 1) % files.Length;
                    return;
                }
            }

            RunFlow();
        }

        private void OnRunContinuousClicked()
        {
            if (IsRunningFolderFlow)
            {
                StopContinuousFlow();
                return;
            }

            CommitFocusedBinding();

            var imageSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
            if (imageSourceNode is not null && _config is not null)
            {
                var imgSourceDef = _config.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imageSourceNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (imgSourceDef is not null)
                {
                    if (imgSourceDef.SourceType == ImageSourceType.Folder)
                    {
                        if (string.IsNullOrWhiteSpace(imgSourceDef.FolderPath) || !Directory.Exists(imgSourceDef.FolderPath))
                        {
                            MessageBox.Show($"Thư mục chứa ảnh không tồn tại:\n{imgSourceDef.FolderPath}", "Cảnh báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        var files = Directory.GetFiles(imgSourceDef.FolderPath, "*.*", SearchOption.TopDirectoryOnly)
                            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
                            .OrderBy(f => f).ToArray();

                        if (files.Length == 0)
                        {
                            MessageBox.Show($"Thư mục không có tệp ảnh hợp lệ:\n{imgSourceDef.FolderPath}", "Cảnh báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        StartFolderFlow(imgSourceDef, files);
                        return;
                    }
                    else if (imgSourceDef.SourceType == ImageSourceType.Camera || imgSourceDef.SourceType == ImageSourceType.AndroidCamera)
                    {
                        _ = StartContinuousCameraFlow(imgSourceDef);
                        return;
                    }
                    else if (imgSourceDef.TriggerMode == ImageSourceTriggerMode.PlcTrigger)
                    {
                        IsRunningFolderFlow = true;
                        _plcManagerService?.EnsureTagRegistered(imgSourceDef.PlcTriggerPlcId, imgSourceDef.PlcTriggerTagName, VisionInspectionApp.Models.PlcDataType.Bool, $"Trigger Tag ({imgSourceDef.PlcTriggerTagName})", "Trigger");
                        if (_plcManagerService != null && !_plcManagerService.IsPollingActive)
                        {
                            _ = Task.Run(() => _plcManagerService.StartPollingAsync());
                        }
                        // ✅ FIX: tạo phiên Lịch sử kiểm tra cho chế độ PLC Trigger
                        EnsureInspectionLogSession();
                        _ = SendJobRunParametersToPlcAsync();
                        StatusBarText = $"Đang chạy liên tục chế độ PLC Trigger ({imgSourceDef.PlcTriggerPlcId}.{imgSourceDef.PlcTriggerTagName})...";
                        return;
                    }
                    else if (imgSourceDef.SourceType == ImageSourceType.File || imgSourceDef.SourceType == ImageSourceType.Url || imgSourceDef.SourceType == ImageSourceType.Pdf)
                    {
                        StartFileContinuousFlow(imgSourceDef);
                        return;
                    }
                }
            }

            RunFlow();
        }

        /// <summary>
        /// Kích phát xung Trigger thủ công (Giả lập Trigger) phục vụ kiểm thử hàng đợi Queue (16 nấc).
        /// Khi đang Run Continuous: Bắn Software Trigger hoặc chụp ảnh đưa thẳng vào BoundedChannel 16 nấc.
        /// Khi chưa Run Continuous: Tự động chạy 1 lần Flow (RunOnce) để người dùng kiểm thử.
        /// </summary>
        public void OnManualTriggerClicked()
        {
            var channel = _industrialCameraFrameChannel;
            if (IsRunningFolderFlow && channel != null)
            {
                var imageSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
                var imgSourceDef = _config?.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imageSourceNode?.RefName, StringComparison.OrdinalIgnoreCase));

                System.Diagnostics.Debug.WriteLine("[ManualTrigger] Kích phát Trigger thủ công vào hàng đợi 16 nấc BoundedChannel!");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        bool triggered = _cameraService != null && await _cameraService.ExecuteSoftwareTriggerAsync();
                        if (!triggered && _cameraService != null)
                        {
                            var camIdx = imgSourceDef?.CameraIndex ?? 0;
                            var rtsp = string.IsNullOrWhiteSpace(imgSourceDef?.RtspUrl) ? null : imgSourceDef.RtspUrl;
                            var snapMat = await _cameraService.CaptureSnapshotAsync(camIdx, rtsp);
                            if (snapMat != null && !snapMat.IsDisposed && !snapMat.Empty())
                            {
                                _continuousFrameHandler?.Invoke(this, snapMat);
                                snapMat.Dispose();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ManualTrigger] Lỗi kích phát chụp ảnh: {ex.Message}");
                    }
                });
                return;
            }

            // Nếu chưa chạy Continuous: chạy 1 lượt Flow bình thường
            OnRunOnceClicked();
        }

        private string GetEffectiveProductName()
        {
            if (!string.IsNullOrWhiteSpace(_config?.ProductName))
                return _config.ProductName;
            if (!string.IsNullOrWhiteSpace(_config?.ProductCode))
                return _config.ProductCode;
            if (!string.IsNullOrWhiteSpace(ProductCode))
                return ProductCode;
            if (!string.IsNullOrWhiteSpace(CurrentJobFilePath))
                return Path.GetFileNameWithoutExtension(CurrentJobFilePath);
            return "Sản Phẩm Vision";
        }

        /// <summary>
        /// Đảm bảo luôn có MỘT phiên đang mở trong "Lịch sử kiểm tra &amp; SPC/CPK" cho MỌI loại nguồn ảnh
        /// (Camera / Folder / File / URL / PLC Trigger / Run Once).
        ///
        /// ✅ FIX: Trước đây chỉ StartContinuousCameraFlow() mới gọi StartSessionAsync(), nên chạy
        /// Continuous với nguồn Folder / File / URL / PLC Trigger (và cả Run Once) thì KHÔNG ghi được
        /// kết quả nào vào Lịch sử kiểm tra (EnqueueInspectionResult() thoát sớm vì _currentSession == null).
        /// </summary>
        private void EnsureInspectionLogSession()
        {
            try
            {
                if (_inspectionLogService is null) return;
                if (_inspectionLogService.CurrentSession is not null) return;

                _ = _inspectionLogService.StartSessionAsync(GetEffectiveProductName(), CurrentJobFilePath, "-");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[EnsureInspectionLogSession] {ex.Message}");
            }
        }

        /// <summary>
        /// Ghi kết quả kiểm tra vừa chạy vào Lịch sử kiểm tra (non-blocking qua Background Log Worker).
        /// Tự động tạo phiên nếu chưa có. Gọi TRƯỚC khi tăng ProcessedImageCount để PartIndex là 1-based.
        /// </summary>
        private void LogInspectionResultToHistory(InspectionResult? result)
        {
            if (result is null) return;

            try
            {
                EnsureInspectionLogSession();
                _inspectionLogService?.EnqueueInspectionResult(result, _config, ProcessedImageCount + 1);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LogInspectionResultToHistory] {ex.Message}");
            }
        }

        /// <summary>
        /// Công bố một kết quả kiểm tra vừa hoàn thành: ghi vào Lịch sử kiểm tra +
        /// đẩy 1 nấc vào thanh "20 con hàng gần nhất" (OK/NG).
        ///
        /// ✅ PHẢI gọi ĐÚNG MỘT LẦN cho mỗi kết quả (trước khi tăng ProcessedImageCount).
        /// Trước đây việc đẩy nấc nằm trong UpdateResultSummary() — vốn là hàm render chạy 2 lần/lần kiểm tra
        /// => thanh 20 nấc bị nhảy 2 nấc mỗi lần Run Once.
        /// </summary>
        private void PublishInspectionResult(InspectionResult? result, OpenCvSharp.Mat? currentFrame = null, string? sourceImageFilePath = null)
        {
            if (result is null) return;

            LogInspectionResultToHistory(result);
            PushRecentPartInspectionResult(result, currentFrame, sourceImageFilePath);
        }

        /// <summary>
        /// Ghi thời gian chuẩn bị ảnh nguồn (chụp camera / đọc file / tải URL) — đo Ở TẦNG UI nên
        /// NẰM NGOÀI <c>TotalMs</c> của engine — và bổ sung 0 ms cho các node Preprocess chưa từng chạy.
        ///
        /// ⚠️ KHÔNG ghi đè số đo thật: trước đây code luôn ép mọi node Preprocess về 0, làm mất
        /// thời gian preprocess có thật và khiến "thời gian ẩn" = TotalMs - Σ(tool) tăng vọt.
        /// </summary>
        private static void ApplySourceAndPreprocessTimings(
            InspectionResult result, string? sourceNodeName, int sourceMs, VisionConfig? config)
        {
            if (!string.IsNullOrWhiteSpace(sourceNodeName))
            {
                result.Timings.NodeTimings[sourceNodeName] = sourceMs;
                result.Timings.SourceCaptureMs = sourceMs;
                result.Timings.SourceNodeNames.Add(sourceNodeName);
            }

            if (config?.PreprocessNodes is null) return;

            foreach (var preNode in config.PreprocessNodes)
            {
                if (string.IsNullOrWhiteSpace(preNode.Name)) continue;

                if (!result.Timings.NodeTimings.ContainsKey(preNode.Name))
                {
                    result.Timings.NodeTimings[preNode.Name] = 0;
                }
            }
        }

        /// <summary>
        /// Nút "Reset Phiên &amp; Hàng Đợi" cạnh thanh Queue:
        ///  - Xả sạch các frame đang chờ trong hàng đợi (giải phóng Mat, không rò rỉ bộ nhớ).
        ///  - Đưa các bộ đếm về 0 (Count, frame rớt, thanh 20 con hàng gần nhất).
        ///  - Gửi xung Reset Queue sang PLC qua tag ResetQueueTagName (nếu PLC đang kết nối &amp; bật Handshake).
        ///  - Chốt phiên trong "Lịch sử kiểm tra &amp; SPC/CPK" và mở PHIÊN MỚI để số liệu SPC/CPK bắt đầu lại.
        /// </summary>
        [RelayCommand]
        private void ResetSessionAndQueue()
        {
            var confirm = MessageBox.Show(
                "Reset phiên làm việc hiện tại?\n\n" +
                "  • Hàng đợi (Queue) sẽ được xả sạch.\n" +
                "  • Count sản phẩm, số frame rớt và thanh 20 con hàng gần nhất về 0.\n" +
                "  • Nếu đang kết nối PLC & cấu hình Tag Reset Queue, sẽ gửi xung Reset đồng bộ sang PLC.\n" +
                "  • Phiên trong 'Lịch sử kiểm tra & SPC/CPK' sẽ được CHỐT và mở phiên MỚI (số liệu bắt đầu lại từ 0).",
                "Xác Nhận Reset Phiên & Hàng Đợi",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes) return;

            _ = ExecuteResetSessionAndQueueCoreAsync();
        }

        /// <summary>
        /// Thực thi reset hàng đợi khi người dùng bấm Reset trên giao diện Tool Editor (không hiện MessageBox):
        /// xóa sạch hàng đợi/bộ đếm, mở phiên log mới và gửi xung Reset Queue sang PLC qua tag đã cấu hình.
        /// </summary>
        internal async Task<bool> ExecuteResetSessionAndQueueCoreAsync()
        {
            ResetQueueAndCounters();
            _ = RestartInspectionLogSessionAsync();

            if (_handshakeStateMachine != null && _handshakeStateMachine.CanSendResetQueuePulse())
            {
                string? resetTag = _handshakeStateMachine.GetEffectiveResetQueueTag();
                bool sent = await _handshakeStateMachine.SendResetQueuePulseAsync();
                StatusBarText = sent
                    ? $"🔄 Đã reset phiên làm việc & gửi xung Reset Queue qua tag '{resetTag}' tới PLC."
                    : "🔄 Đã reset phiên làm việc: hàng đợi đã xả sạch, phiên Lịch sử kiểm tra mới đã mở.";
                return sent;
            }

            StatusBarText = "🔄 Đã reset phiên làm việc: hàng đợi đã xả sạch, phiên Lịch sử kiểm tra mới đã mở.";
            return false;
        }

        /// <summary>
        /// Xả sạch hàng đợi frame đang chờ + đưa mọi bộ đếm/thanh trạng thái về 0.
        /// Có thể gọi trực tiếp (không hỏi xác nhận) từ code hoặc test.
        /// </summary>
        public void ResetQueueAndCounters()
        {
            try
            {
                var channel = _industrialCameraFrameChannel;
                if (channel is not null)
                {
                    // Đọc & Dispose từng envelope để KHÔNG rò rỉ Mat native của các frame bị bỏ.
                    while (channel.Reader.TryRead(out var pendingEnvelope))
                    {
                        pendingEnvelope.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ResetQueueAndCounters] Xả hàng đợi: {ex.Message}");
            }

            Interlocked.Exchange(ref _droppedContinuousFramesCount, 0);
            _handshakeStateMachine?.ClearDelayedQueue();
            ResetContinuousCounters();
            QueueCurrentCount = 0;
            UpdateQueueVisuals();
            ResetRecentPartsHistory();
            if (IsRunningContinuous)
            {
                SelectJobStopPointSlotForContinuousPreview(autoFit: true);
            }
            UpdateContinuousStats();
        }

        /// <summary>
        /// Chốt phiên kiểm tra hiện tại (drain hàng đợi log rồi lưu) và mở phiên mới
        /// để số liệu SPC/CPK của ca mới bắt đầu lại từ 0.
        /// </summary>
        public async Task RestartInspectionLogSessionAsync()
        {
            try
            {
                if (_inspectionLogService is null) return;

                await _inspectionLogService.EndSessionAsync();
                await _inspectionLogService.StartSessionAsync(GetEffectiveProductName(), CurrentJobFilePath, "-");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RestartInspectionLogSessionAsync] {ex.Message}");
            }
        }

        private async Task StartContinuousCameraFlow(ImageSourceDefinition sourceDef)
        {
            StopContinuousFlow();

            _folderFlowCts = new CancellationTokenSource();
            var token = _folderFlowCts.Token;
            IsRunningFolderFlow = true;
            _continuousStopwatch.Restart();
            _continuousStatsTimer?.Start();
            ResetContinuousCounters();
            _droppedContinuousFramesCount = 0;
            UpdateContinuousStats();

            // Khởi tạo phiên kiểm tra mới trong Inspection Log Service (Background Worker)
            EnsureInspectionLogSession();

            bool isIndustrial = IsIndustrialCameraSource(sourceDef);
            bool isSimulator = CameraService.IsSimulator(sourceDef.CameraIndex, sourceDef.RtspUrl);

            if (sourceDef.TriggerMode == ImageSourceTriggerMode.PlcTrigger)
            {
                StatusBarText = $"Đang chạy liên tục: Chờ PLC Trigger ({sourceDef.PlcTriggerPlcId}.{sourceDef.PlcTriggerTagName})...";
            }
            else if (isIndustrial)
            {
                if (sourceDef.TriggerMode == ImageSourceTriggerMode.LineTrigger)
                {
                    StatusBarText = "Đang chạy liên tục: Chờ Hardware Trigger từ Camera Công Nghiệp (Line 0 / Sensor)...";
                }
                else
                {
                    int interval = Math.Max(0, sourceDef.FolderIntervalMs);
                    double fpsEst = interval > 0 ? (1000.0 / interval) : 0;
                    StatusBarText = interval > 0 
                        ? $"Đang chạy liên tục: Software Trigger (Chu kỳ {interval} ms, ~{fpsEst:F1} pcs/s • {fpsEst * 3600.0:N0} EA/h • {fpsEst * 86400.0:N0} EA/day)..."
                        : "Đang chạy liên tục: Software Trigger (Tối đa tốc độ / FreeRun)...";
                }
            }
            else if (sourceDef.SourceType == ImageSourceType.AndroidCamera)
            {
                int interval = Math.Max(0, sourceDef.FolderIntervalMs);
                StatusBarText = interval > 0
                    ? $"Đang chạy liên tục: Samsung Galaxy S24 Ultra (Chu kỳ {interval} ms)..."
                    : "Đang chạy liên tục: Samsung Galaxy S24 Ultra (Pro Mode)...";
            }
            else if (isSimulator)
            {
                int interval = Math.Max(0, sourceDef.FolderIntervalMs);
                StatusBarText = interval > 0
                    ? $"Đang chạy liên tục: Camera Giả Lập (Chu kỳ {interval} ms)..."
                    : "Đang chạy liên tục: Camera Giả Lập (Tối đa tốc độ)...";
            }
            else
            {
                int interval = Math.Max(0, sourceDef.FolderIntervalMs);
                StatusBarText = interval > 0
                    ? $"Đang chạy liên tục: Camera Stream (Chu kỳ {interval} ms)..."
                    : "Đang chạy liên tục: Camera Stream (DirectShow / RTSP)...";
            }

            SyncToolGraphToConfig();
            if (_config != null)
            {
                EnsureTemplatePathsAbsolute(_config);
            }

            // 1. Khởi động Camera stream/grabbing nếu chưa chạy (MỞ + GRAB TRƯỚC)
            if (_cameraService != null && !_cameraService.IsRunning)
            {
                var allDevices = CameraDriverFactory.ScanAllDevices();
                CameraDeviceInfo? targetDevice = null;

                if (sourceDef.SourceType == ImageSourceType.AndroidCamera)
                {
                    targetDevice = allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.AndroidCamera)
                                   ?? new CameraDeviceInfo
                                   {
                                       Vendor = CameraVendor.AndroidCamera,
                                       InterfaceType = CameraInterfaceType.Android,
                                       Index = -3,
                                       AndroidHost = sourceDef.AndroidHost,
                                       AndroidPort = sourceDef.AndroidPort,
                                       AndroidConnectionMode = sourceDef.AndroidConnectionMode,
                                       IpAddress = sourceDef.AndroidHost,
                                       ModelName = "Samsung Galaxy S24 Ultra"
                                   };
                }
                else if (isSimulator)
                {
                    targetDevice = allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Simulator)
                                   ?? new CameraDeviceInfo { Vendor = CameraVendor.Simulator, Index = CameraService.SimulatorCameraIndex, ModelName = "🎮 Camera Giả Lập Công Nghiệp" };
                }
                else
                {
                    targetDevice = allDevices.FirstOrDefault(d => d.Index == sourceDef.CameraIndex)
                                   ?? allDevices.FirstOrDefault()
                                   ?? new CameraDeviceInfo { Vendor = CameraVendor.Simulator, Index = CameraService.SimulatorCameraIndex };
                }

                await _cameraService.StartDriverCameraAsync(targetDevice, _cameraService.CurrentParameters);
            }

            // Đảm bảo camera đang grabbing (bắt buộc cho SoftTrigger continuous)
            if (_cameraService?.ActiveDriver != null && !_cameraService.ActiveDriver.IsGrabbing)
            {
                await _cameraService.ActiveDriver.StartGrabbingAsync();
            }

            // 2. Áp dụng tham số TriggerMode/Source SAU KHI camera đã mở + grabbing
            //    Điều này đảm bảo lệnh TriggerMode=On được gửi xuống thiết bị thực tế hoặc Simulator
            if (_cameraService != null)
            {
                var p = _cameraService.CurrentParameters.Clone();
                if (sourceDef.TriggerMode == ImageSourceTriggerMode.LineTrigger)
                {
                    p.TriggerMode = CameraTriggerMode.On;
                    p.TriggerSource = CameraTriggerSource.Line0;
                }
                else
                {
                    p.TriggerMode = CameraTriggerMode.On;
                    p.TriggerSource = CameraTriggerSource.Software;
                }
                await _cameraService.ApplyParametersAsync(p);
            }

            // Truyền một lần tham số Điểm dừng & Bước nhảy theo Job xuống PLC trước khi bật Vision Ready
            await SendJobRunParametersToPlcAsync(token);

            // Đưa máy trạng thái Handshake vào trạng thái sẵn sàng nhận Trigger từ PLC (Y1 = 1)
            if (_handshakeStateMachine != null)
            {
                // Trong chế độ Run Continuous có hàng đợi BoundedChannel (Pipelined Conveyor),
                // Handshake bắt buộc phải Non-blocking để giải phóng ngay kết quả (<2ms),
                // tuyệt đối không chờ PLC Ack làm chậm trễ hàng đợi 16 nấc.
                _handshakeStateMachine.NonBlockingMode = true;
                await _handshakeStateMachine.SetReadyAsync(token);
            }

            // 3. Khởi tạo Pipeline Hàng Đợi (Bounded Channel) Thống Nhất cho Tất Cả Chế Độ
            var channelOptions = new BoundedChannelOptions(QueueCapacity)
            {
                // ✅ LƯU Ý: KHÔNG dùng DropWrite/DropOldest vì khi đó TryWrite() vẫn trả về TRUE
                // dù item bị âm thầm bỏ đi => Mat của envelope đó KHÔNG BAO GIỜ được Dispose (rò rỉ bộ nhớ).
                // Dùng Wait => TryWrite() trả về false khi đầy, code bên dưới sẽ tự Dispose đúng cách.
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            };
            _industrialCameraFrameChannel = Channel.CreateBounded<ContinuousFrameEnvelope>(channelOptions);
            var channel = _industrialCameraFrameChannel;

            _continuousFrameHandler = (sender, frame) =>
            {
                if (token.IsCancellationRequested || frame == null || frame.IsDisposed || frame.Empty())
                    return;

                // 1. Drop-Before-Clone: Nếu hàng đợi đầy, chủ động lấy frame cũ ra và gọi Dispose() TRƯỚC
                // để giải phóng bộ nhớ cũ trước khi clone frame mới (tránh giữ 17 ảnh full-size cùng lúc).
                while (channel.Reader.Count >= QueueCapacity)
                {
                    if (channel.Reader.TryRead(out var droppedEnvelope))
                    {
                        droppedEnvelope.Dispose();
                        Interlocked.Increment(ref _droppedContinuousFramesCount);
                    }
                    else
                    {
                        break;
                    }
                }

                // 2. Clone frame duy nhất để đưa vào Pipeline BoundedChannel
                var frameClone = frame.Clone();
                // Chốt siêu dữ liệu Encoder và Dấu thời gian NGAY TẠI THỜI ĐIỂM CHỤP ẢNH
                var meta = _motionSyncService.CreateFrameMetadata(ProcessedImageCount);
                var envelope = new ContinuousFrameEnvelope
                {
                    Frame = frameClone,
                    Metadata = meta
                };

                if (!channel.Writer.TryWrite(envelope))
                {
                    envelope.Dispose();
                    Interlocked.Increment(ref _droppedContinuousFramesCount);
                }

                int inQueue = channel.Reader.Count;
                if (_queueCurrentCount != inQueue)
                {
                    QueueCurrentCount = inQueue;
                }
            };

            if (_cameraService != null)
            {
                _cameraService.FrameCaptured += _continuousFrameHandler;
            }

            // 4. Khởi chạy Worker Task xử lý kiểm tra (Inspection Engine) tuần tự từ Queue
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await channel.Reader.WaitToReadAsync(token))
                    {
                        while (channel.Reader.TryRead(out var envelope))
                        {
                            if (token.IsCancellationRequested || !IsRunningFolderFlow)
                            {
                                envelope.Dispose();
                                break;
                            }

                            int remainingInQueue = channel.Reader.Count;
                            if (_queueCurrentCount != remainingInQueue)
                            {
                                QueueCurrentCount = remainingInQueue;
                            }

                            try
                            {
                                await ProcessContinuousFrameAsync(envelope, sourceDef.Name, token);
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[Continuous Inspection Worker] Error processing frame: {ex.Message}");
                            }
                            finally
                            {
                                envelope.Dispose();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Continuous Inspection Worker] Exception: {ex.Message}");
                }
                finally
                {
                    while (channel.Reader.TryRead(out var leftover))
                    {
                        leftover.Dispose();
                    }
                    if (System.Windows.Application.Current?.Dispatcher != null)
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            IsRunningFolderFlow = false;
                        });
                    }
                    else
                    {
                        IsRunningFolderFlow = false;
                    }
                }
            }, token);

            // 5. Điều khiển nguồn kích phát (Trigger Generator)
            if (sourceDef.TriggerMode == ImageSourceTriggerMode.LineTrigger)
            {
                // Ở chế độ LineTrigger: Cảm biến phần cứng tự kích phát xung khi có phôi chạy qua
            }
            else if (sourceDef.TriggerMode == ImageSourceTriggerMode.PlcTrigger)
            {
                // Ở chế độ PlcTrigger: Kích phát qua tín hiệu PLC Tag trong OnPlcTagChangedForTrigger
                _plcManagerService?.EnsureTagRegistered(sourceDef.PlcTriggerPlcId, sourceDef.PlcTriggerTagName, VisionInspectionApp.Models.PlcDataType.Bool, $"Trigger Tag ({sourceDef.PlcTriggerTagName})", "Trigger");
                if (_plcManagerService != null && !_plcManagerService.IsPollingActive)
                {
                    _ = Task.Run(() => _plcManagerService.StartPollingAsync());
                }
            }
            else
            {
                // Ở chế độ SoftTrigger: Tự động kích phát xung theo chu kỳ Interval (ms) độc lập với tốc độ xử lý của Worker
                _ = Task.Run(async () =>
                {
                    var sw = new System.Diagnostics.Stopwatch();
                    int interval = Math.Max(0, sourceDef.FolderIntervalMs);
                    try
                    {
                        while (!token.IsCancellationRequested && IsRunningFolderFlow)
                        {
                            sw.Restart();

                            bool triggered = await _cameraService.ExecuteSoftwareTriggerAsync();
                            if (!triggered)
                            {
                                // Fallback chụp snapshot nếu driver không kích hoạt qua lệnh command
                                var snapMat = await _cameraService.CaptureSnapshotAsync(sourceDef.CameraIndex, string.IsNullOrWhiteSpace(sourceDef.RtspUrl) ? null : sourceDef.RtspUrl);
                                if (snapMat != null && !snapMat.IsDisposed && !snapMat.Empty() && !token.IsCancellationRequested)
                                {
                                    _continuousFrameHandler?.Invoke(this, snapMat);
                                    snapMat.Dispose();
                                }
                            }

                            sw.Stop();
                            int elapsed = (int)sw.ElapsedMilliseconds;
                            int delayMs = Math.Max(0, interval - elapsed);
                            if (delayMs > 0 && !token.IsCancellationRequested && IsRunningFolderFlow)
                            {
                                try
                                {
                                    await Task.Delay(delayMs, token);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                            }
                            else if (interval == 0 && !token.IsCancellationRequested && IsRunningFolderFlow)
                            {
                                try
                                {
                                    await Task.Delay(1, token);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Continuous SoftTrigger Generator] Exception: {ex.Message}");
                    }
                }, token);
            }
        }

        private Task StartIndustrialCameraContinuousFlow(ImageSourceDefinition sourceDef) => StartContinuousCameraFlow(sourceDef);

        private int _isUiRenderingContinuous = 0;
        private long _lastContinuousUiRenderTick = 0;

        /// <summary>
        /// Nhịp cập nhật Preview/Overlay trong Run Continuous.
        /// Mỗi lượt render phải clone ảnh full-size + Global Preprocess + Resize/convert bitmap + dựng overlay,
        /// trên ảnh 20MP tốn cỡ vài chục tới hơn trăm ms. Ở 60ms (~16 FPS) UI thread bị bão hoà dẫn tới lag;
        /// 120ms (~8 FPS) vẫn đủ mượt cho màn hình vận hành mà giải phóng đáng kể UI thread.
        /// </summary>
        private const int ContinuousUiThrottleIntervalMs = 120;
        private long _droppedContinuousFramesCount = 0;

        private async Task ProcessContinuousFrameAsync(ContinuousFrameEnvelope envelope, string sourceNodeName, CancellationToken token = default)
        {
            var frameMat = envelope.Frame;
            var frameMeta = envelope.Metadata;
            if (frameMat == null || frameMat.IsDisposed || frameMat.Empty() || _config == null || !IsRunningFolderFlow)
                return;

            _inspectionService.ResetTracking();
            var __swImg = System.Diagnostics.Stopwatch.StartNew();

            // 1. Chỉ cập nhật cache ảnh nguồn khi KHÔNG chạy luồng liên tục (tiết kiệm 75MB memcpy/con hàng)
            if (!IsRunningFolderFlow)
            {
                SetImageSourceCache(sourceNodeName, "camera", frameMat);
            }

            // 2. Không clone frameMat đưa vào _sharedImage tại đây nữa!
            // _sharedImage chỉ phục vụ UI Preview (RefreshPreviewsCore).
            // Việc cập nhật _sharedImage sẽ được thực hiện có điều kiện ở khối shouldRenderUi bên dưới.
            __swImg.Stop();
            int imageSourceMs = (int)__swImg.ElapsedMilliseconds;

            var configCopy = _config;
            InspectionResult? inspectionResult = null;
            try
            {
                _lastRunError = null;

                // 1. Kích hoạt trạng thái Bắt đầu Inspect với PLC bất đồng bộ ngầm (không chặn CPU inspect)
                if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                {
                    _ = _handshakeStateMachine.StartInspectionAsync(token);
                }

                inspectionResult = await Task.Run(() => _inspectionService.Inspect(frameMat, configCopy, _dbManagerService), token);

                if (!IsRunningFolderFlow || token.IsCancellationRequested)
                {
                    if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
                    }
                    return;
                }

                if (inspectionResult != null)
                {
                    // Gán FrameMetadata đã chốt ngay tại thời điểm chụp ảnh (Timestamp & Encoder mm)
                    inspectionResult.Metadata = frameMeta;

                    // Ghi nhận khuyết tật vào phiên cuộn và cập nhật cơ cấu Shift Register theo dõi vị trí Reject
                    _rollDefectManager.RecordDefectsFromInspectionResult(inspectionResult, inspectionResult.Metadata);
                    _shiftRegisterTracker.ProcessMotionUpdate(_motionSyncService.CurrentWebPositionMm);

                    // 2. Gửi tín hiệu bắt tay PLC (PASS/NG/DONE/M200) bất đồng bộ ngầm ngoài background (Non-blocking):
                    // Tuyệt đối KHÔNG await đồng bộ làm nghẽn Worker Task của hàng đợi 16 nấc.
                    // Khi DelayTimeMs > 0: xếp lịch trực tiếp trên Worker thread (0 I/O, <1µs) để bảo toàn tuyệt đối thứ tự FIFO.
                    if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        var isPass = inspectionResult.Pass;
                        if (_handshakeStateMachine.DelayTimeMs > 0)
                        {
                            _ = _handshakeStateMachine.CompleteHandshakeAsync(isPass, token);
                        }
                        else
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await _handshakeStateMachine.CompleteHandshakeAsync(isPass);
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"[Continuous Handshake Worker] Error: {ex.Message}");
                                }
                            });
                        }
                    }

                    // ImageSource runtime chỉ đo thời gian chuẩn bị ảnh (< 1ms), không bị gộp thời gian Inspect và PLC handshake
                    ApplySourceAndPreprocessTimings(inspectionResult, sourceNodeName, imageSourceMs, configCopy);

                    // Đẩy kết quả vào Background Logging Worker + thanh 20 con hàng gần nhất (gọi 1 lần)
                    PublishInspectionResult(inspectionResult, frameMat);
                }
                else
                {
                    if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
                    }
                }
            }
            catch (Exception ex)
            {
                inspectionResult = null;
                _lastRunError = "Lỗi khi chạy Flow: " + ex.Message;
                if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                {
                    _ = _handshakeStateMachine.CompleteHandshakeAsync(false, token);
                }
            }

            if (!IsRunningFolderFlow || token.IsCancellationRequested)
                return;

            _lastRun = inspectionResult;
            RecordContinuousPartCompleted(inspectionResult, updateStatsNow: false);

            // Cơ chế UI Frame Throttling & Non-blocking Preview Drop:
            // Chỉ yêu cầu UI render khi:
            // 1. Sản phẩm lỗi NG (ưu tiên hiển thị tức thì không bị rớt) HOẶC hàng đợi vừa xả sạch HOẶC đã cách frame render trước ít nhất ContinuousUiThrottleIntervalMs (120ms)
            // 2. UI Thread KHÔNG ĐANG BẬN render frame trước (_isUiRenderingContinuous == 0)
            // Nhờ đó, Worker Task xử lý 100% tốc độ tối đa không bao giờ bị nghẽn hay đầy queue 16 nấc!
            long nowTick = Environment.TickCount64;
            bool isCurrentNg = inspectionResult != null && !inspectionResult.Pass;
            bool isQueueDrained = _industrialCameraFrameChannel?.Reader?.Count == 0;
            bool shouldRenderUi = (isCurrentNg || isQueueDrained || nowTick - _lastContinuousUiRenderTick >= ContinuousUiThrottleIntervalMs) &&
                                  (Interlocked.CompareExchange(ref _isUiRenderingContinuous, 1, 0) == 0);

            if (shouldRenderUi)
            {
                _lastContinuousUiRenderTick = nowTick;
                var currentRun = _lastRun;
                var displayMat = PrepareDisplayImageForSharedContext(frameMat);
                _sharedImage.SetImage(displayMat, transferOwnership: true);

                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null)
                {
                    dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            try
                            {
                                if (!IsRunningFolderFlow) return;
                                // Lưu ý: set LastResult sẽ tự động gọi RefreshInspectionDashboard() qua
                                // OnLastResultChanged, nên KHÔNG gọi lại lần hai ở đây (tránh dựng dashboard 2 lần/frame).
                                var alreadySameResult = ReferenceEquals(LastResult, currentRun);
                                LastResult = currentRun;
                                if (alreadySameResult)
                                {
                                    RefreshInspectionDashboard(currentRun);
                                }
                                UpdateContinuousStats();
                                UpdateNodeExecutionTimes();
                                RefreshPreviews();
                                RaiseToolPropertyPanelsChanged();
                                OnPropertyChanged(nameof(Blob_LastRunCount));
                                OnPropertyChanged(nameof(PixelsPerMm));
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _isUiRenderingContinuous, 0);
                            }
                        }));
                }
                else
                {
                    LastResult = currentRun;
                    Interlocked.Exchange(ref _isUiRenderingContinuous, 0);
                }
            }
        }

        private void StartUsbCameraContinuousFlow(ImageSourceDefinition sourceDef)
        {
            _ = StartContinuousCameraFlow(sourceDef);
        }

        private void StartFileContinuousFlow(ImageSourceDefinition sourceDef)
        {
            StopContinuousFlow();

            _folderFlowCts = new CancellationTokenSource();
            IsRunningFolderFlow = true;
            // ✅ FIX: tạo phiên Lịch sử kiểm tra cho nguồn File / URL (trước đây chỉ Camera mới có)
            EnsureInspectionLogSession();

            var token = _folderFlowCts.Token;
            _ = SendJobRunParametersToPlcAsync(token);
            Task.Run(async () =>
            {
                int interval = Math.Max(50, sourceDef.FolderIntervalMs);

                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
                        {
                            if (!string.IsNullOrWhiteSpace(sourceDef.FilePath) && File.Exists(sourceDef.FilePath))
                            {
                                await RunSingleFlowFromImageFileAsync(sourceDef.FilePath, sourceDef.Name);
                            }
                            else
                            {
                                await RunFlowAsync();
                            }
                        });

                        try
                        {
                            await Task.Delay(interval, token);
                        }
                        catch (TaskCanceledException)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"StartFileContinuousFlow exception: {ex.Message}");
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        IsRunningFolderFlow = false;
                    });
                }
            }, token);
        }

        private DateTime _lastPlcTriggerTime = DateTime.MinValue;

        private void OnPlcTagChangedForTrigger(object? sender, Application.PLC.Services.TagChangedEventArgs e)
        {
            if (!IsRunningFolderFlow || _config is null)
            {
                return;
            }

            var imageSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
            if (imageSourceNode is null)
            {
                return;
            }

            var imgSourceDef = _config.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imageSourceNode.RefName, StringComparison.OrdinalIgnoreCase));
            if (imgSourceDef is null || imgSourceDef.TriggerMode != ImageSourceTriggerMode.PlcTrigger)
            {
                return;
            }

            string targetPlcId = (imgSourceDef.PlcTriggerPlcId ?? "").Trim();
            string targetTagName = (imgSourceDef.PlcTriggerTagName ?? "").Trim();

            // Khớp PLC theo ID hoặc theo Tên PLC
            bool matchPlc = string.IsNullOrWhiteSpace(targetPlcId) || 
                            string.Equals(e.PlcId, targetPlcId, StringComparison.OrdinalIgnoreCase) ||
                            _plcManagerService.Plcs.Any(p => (string.Equals(p.Id, e.PlcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, e.PlcId, StringComparison.OrdinalIgnoreCase)) &&
                                                              (string.Equals(p.Id, targetPlcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, targetPlcId, StringComparison.OrdinalIgnoreCase)));

            // Khớp Tag theo Tên Tag hoặc theo Địa chỉ Tag (ví dụ: X0 vs X0_Trigger)
            var plcTag = _plcManagerService.Tags.FirstOrDefault(t => string.Equals(t.Name, e.TagName, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Address, e.TagName, StringComparison.OrdinalIgnoreCase));
            string tagAddress = plcTag?.Address ?? "";

            bool matchTag = string.Equals(e.TagName?.Trim(), targetTagName, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(tagAddress) && string.Equals(tagAddress.Trim(), targetTagName, StringComparison.OrdinalIgnoreCase));

            if (!matchPlc || !matchTag)
            {
                return;
            }

            bool isTriggered = false;
            switch (imgSourceDef.PlcTriggerEdge)
            {
                case PlcTriggerEdge.RisingEdge:
                    bool oldBoolRising = ToBoolValue(e.OldValue);
                    bool newBoolRising = ToBoolValue(e.NewValue);
                    isTriggered = (e.OldValue == null && newBoolRising) || (!oldBoolRising && newBoolRising);
                    break;

                case PlcTriggerEdge.FallingEdge:
                    bool oldBoolFalling = ToBoolValue(e.OldValue);
                    bool newBoolFalling = ToBoolValue(e.NewValue);
                    isTriggered = oldBoolFalling && !newBoolFalling;
                    break;

                case PlcTriggerEdge.Changed:
                    isTriggered = !ValuesEqual(e.OldValue, e.NewValue);
                    break;
            }

            if (isTriggered)
            {
                var now = DateTime.Now;
                if ((now - _lastPlcTriggerTime).TotalMilliseconds < 15)
                {
                    return; // Skip duplicate rapid triggers (15ms debouncing chống rung tiếp điểm cơ khí/relay)
                }
                _lastPlcTriggerTime = now;

                System.Diagnostics.Debug.WriteLine($"PLC Trigger fired: Tag '{e.TagName}' on PLC '{e.PlcId}' changed from '{e.OldValue}' to '{e.NewValue}'.");

                var channel = _industrialCameraFrameChannel;
                if (IsRunningFolderFlow && channel != null)
                {
                    // Chạy kích phát chụp ảnh bất đồng bộ trên luồng nền (ThreadPool),
                    // KHÔNG BAO GIỜ Invoke lên UI Dispatcher Thread!
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            bool triggered = await _cameraService.ExecuteSoftwareTriggerAsync();
                            if (!triggered)
                            {
                                // Fallback snapshot nếu driver không kích hoạt qua lệnh software trigger command
                                var snapMat = await _cameraService.CaptureSnapshotAsync(imgSourceDef.CameraIndex, string.IsNullOrWhiteSpace(imgSourceDef.RtspUrl) ? null : imgSourceDef.RtspUrl);
                                if (snapMat != null && !snapMat.IsDisposed && !snapMat.Empty())
                                {
                                    _continuousFrameHandler?.Invoke(this, snapMat);
                                    snapMat.Dispose();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[PLC Trigger Continuous] Error: {ex.Message}");
                        }
                    });
                    return;
                }

                // Fallback nếu không ở chế độ Continuous (ví dụ kích phát đơn lẻ ngoài Run Continuous)
                System.Windows.Application.Current?.Dispatcher?.InvokeAsync(async () =>
                {
                    ClearImageSourceCache(imgSourceDef.Name);
                    await RunFlowAsync();
                });
            }
        }

        private static bool ToBoolValue(object? val)
        {
            if (val == null) return false;
            if (val is bool b) return b;
            if (int.TryParse(val.ToString(), out int i)) return i != 0;
            if (double.TryParse(val.ToString(), out double d)) return d != 0.0;
            if (bool.TryParse(val.ToString(), out bool bParsed)) return bParsed;
            return false;
        }

        private static bool ValuesEqual(object? v1, object? v2)
        {
            if (v1 == null && v2 == null) return true;
            if (v1 == null || v2 == null) return false;
            return string.Equals(v1.ToString(), v2.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        private void OnRunFlowClicked()
        {
            OnRunOnceClicked();
        }

        private void StartFolderFlow(ImageSourceDefinition sourceDef, string[] imageFiles)
        {
            StopContinuousFlow();

            _folderFlowCts = new CancellationTokenSource();
            IsRunningFolderFlow = true;
            // ✅ FIX: tạo phiên Lịch sử kiểm tra cho nguồn Folder (trước đây chỉ Camera mới có)
            EnsureInspectionLogSession();

            var token = _folderFlowCts.Token;
            _ = SendJobRunParametersToPlcAsync(token);
            Task.Run(async () =>
            {
                int index = _folderImageIndex;
                int interval = Math.Max(50, sourceDef.FolderIntervalMs);
                bool loop = sourceDef.LoopFolder;

                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        if (index >= imageFiles.Length)
                        {
                            if (loop)
                            {
                                index = 0;
                            }
                            else
                            {
                                break;
                            }
                        }

                        var filePath = imageFiles[index];
                        _folderImageIndex = index;

                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
                        {
                            await RunSingleFlowFromImageFileAsync(filePath, sourceDef.Name);
                        });

                        index++;

                        try
                        {
                            await Task.Delay(interval, token);
                        }
                        catch (TaskCanceledException)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"StartFolderFlow exception: {ex.Message}");
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        _folderImageIndex = index % Math.Max(1, imageFiles.Length);
                        IsRunningFolderFlow = false;
                    });
                }
            }, token);
        }

        public async Task<bool> SendJobRunParametersToPlcAsync(CancellationToken ct = default)
        {
            CommitFocusedBinding();

            if (_plcManagerService?.IndustrialConfig?.Handshake != null && _handshakeStateMachine != null)
            {
                _handshakeStateMachine.StopPointAddress = _plcManagerService.IndustrialConfig.Handshake.StopPointAddress;
                _handshakeStateMachine.StepSizeAddress = _plcManagerService.IndustrialConfig.Handshake.StepSizeAddress;
            }

            if (_config != null)
            {
                _config.StopPoint = JobStopPoint;
                _config.StepSize = JobStepSize;
            }

            if (_handshakeStateMachine == null)
            {
                return false;
            }

            return await _handshakeStateMachine.WriteJobRunParametersAsync(JobStopPoint, JobStepSize, ct);
        }

        private void StopContinuousFlow()
        {
            IsRunningFolderFlow = false;

            // ✅ Dọn hàng đợi Shift Register (Reject tracking). Nếu Encoder không tiến (PLC offline /
            // sai MmPerPixel) thì các item chờ sẽ không bao giờ được dequeue => phình bộ nhớ vô hạn.
            try { _shiftRegisterTracker.Reset(); } catch { }

            if (_inspectionLogService != null)
            {
                _ = _inspectionLogService.EndSessionAsync();
            }

            if (_continuousFrameHandler != null && _cameraService != null)
            {
                _cameraService.FrameCaptured -= _continuousFrameHandler;
                _continuousFrameHandler = null;
            }

            if (_industrialCameraFrameChannel != null)
            {
                _industrialCameraFrameChannel.Writer.TryComplete();
                while (_industrialCameraFrameChannel.Reader.TryRead(out var leftover))
                {
                    leftover.Dispose();
                }
                _industrialCameraFrameChannel = null;
            }

            QueueCurrentCount = 0;
            UpdateQueueVisuals();

            if (_handshakeStateMachine != null)
            {
                _ = _handshakeStateMachine.SetIdleAsync();
            }

            try
            {
                _folderFlowCts?.Cancel();
                _folderFlowCts?.Dispose();
            }
            catch { }
            finally
            {
                _folderFlowCts = null;
            }

            if (_cameraService?.ActiveDriver != null && _cameraService.ActiveDriver.IsOpened)
            {
                _ = _cameraService.StopContinuousCaptureAsync();
            }

            _continuousStopwatch.Reset();
            _continuousStatsTimer?.Stop();
            ResetContinuousCounters();
            ResetInstantaneousSpeed();
            UpdateContinuousStats();
            StatusBarText = "Đã dừng chạy liên tục.";
        }

        private void StopFolderFlow() => StopContinuousFlow();

        private async Task RunSingleFlowFromImageFileAsync(string filePath, string sourceNodeName)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || _config is null)
                return;

            var mat = await Task.Run(() => Cv2.ImRead(filePath));
            if (mat is null || mat.Empty())
                return;

            _inspectionService.ResetTracking();
            var __sw = System.Diagnostics.Stopwatch.StartNew();

            SetImageSourceCache(sourceNodeName, filePath, mat);
            var srcDef = _config?.ImageSources?.FirstOrDefault(s => string.Equals(s.Name, sourceNodeName, StringComparison.OrdinalIgnoreCase));
            if (srcDef != null && srcDef.SourceType == ImageSourceType.File)
            {
                srcDef.FilePath = filePath;
            }
            using (var displayMat = PrepareDisplayImageForSharedContext(mat, srcDef))
            {
                _sharedImage.SetImage(displayMat);
            }

            SyncToolGraphToConfig();
            EnsureTemplatePathsAbsolute(_config);

            var configCopy = _config;
            InspectionResult? inspectionResult = null;
            try
            {
                _lastRunError = null;
                // mat is owned by this method and remains read-only during inspection.
                // Passing it directly removes one full-resolution clone per file run.
                inspectionResult = await Task.Run(() => _inspectionService.Inspect(mat, configCopy, _dbManagerService));
                __sw.Stop();

                if (inspectionResult != null)
                {
                    // Ảnh đã nạp sẵn từ file => thời gian nguồn ảnh = 0 (nằm ngoài TotalMs)
                    ApplySourceAndPreprocessTimings(inspectionResult, sourceNodeName, 0, configCopy);
                }
            }
            catch (Exception ex)
            {
                inspectionResult = null;
                _lastRunError = "Lỗi khi chạy Flow: " + ex.Message;
            }

            _lastRun = inspectionResult;
            // ✅ FIX: ghi vào Lịch sử kiểm tra + đẩy 1 nấc thanh 20 con hàng kèm ảnh snapshot
            PublishInspectionResult(inspectionResult, mat, filePath);
            if (inspectionResult != null && ShouldSendHandshakeForCurrentRun())
            {
                _ = _handshakeStateMachine.CompleteHandshakeAsync(inspectionResult.Pass);
            }
            UpdateNodeExecutionTimes();
            mat?.Dispose();
            mat = null;

            if (IsRunningFolderFlow)
            {
                RecordContinuousPartCompleted(inspectionResult, updateStatsNow: true);
            }
            // ✅ Tránh dựng dashboard 2 lần/frame: setter LastResult ở cuối hàm sẽ tự gọi
            // RefreshInspectionDashboard(). Chỉ gọi trực tiếp khi reference không đổi
            // (lúc đó setter không phát PropertyChanged nên dashboard sẽ không được cập nhật).
            if (ReferenceEquals(LastResult, _lastRun))
            {
                RefreshInspectionDashboard(_lastRun);
            }
            // Bắt buộc làm mới ĐỒNG BỘ trước khi bắn sự kiện hoàn thành kiểm tra.
            RefreshPreviewsNow();
            RaiseToolPropertyPanelsChanged();
            OnPropertyChanged(nameof(Blob_LastRunCount));
            OnPropertyChanged(nameof(PixelsPerMm));
            LastResult = _lastRun;
        }

        private void RunSingleFlowFromImageFile(string filePath, string sourceNodeName) => _ = RunSingleFlowFromImageFileAsync(filePath, sourceNodeName);

        /// <summary>
        /// Xác định có gửi tín hiệu Handshake về PLC cho lượt chạy hiện tại hay không:
        /// luôn gửi khi Chạy liên tục (nếu Handshake bật), còn khi Chạy 1 lần phụ thuộc EnableHandshakeOnRunOnce.
        /// </summary>
        internal bool ShouldSendHandshakeForCurrentRun()
        {
            if (_handshakeStateMachine == null || !_handshakeStateMachine.IsEnabled)
            {
                return false;
            }

            return IsRunningFolderFlow || _handshakeStateMachine.EnableHandshakeOnRunOnce;
        }
    
        private void LoadPreviewImage()
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Image Files|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff|All Files|*.*"
            };
            if (dlg.ShowDialog() != true)
            {
                return;
            }
    
            using var mat = Cv2.ImRead(dlg.FileName, ImreadModes.Color);
            SetSharedImageForDisplay(mat);
        }
    
        private void OnCameraFrameCaptured(object? sender, Mat frame)
        {
            if (IsLivePreviewMode && _cameraService.IsRunning)
            {
                if (frame != null && !frame.Empty())
                {
                    SetSharedImageForDisplay(frame);
                }
            }
        }
    
        private async Task CaptureCameraImageAsync()
        {
            try
            {
                var imgSourceDef = SelectedImageSourceDef();
                int camIndex = imgSourceDef?.CameraIndex ?? 0;
                string? rtsp = (imgSourceDef != null && !string.IsNullOrWhiteSpace(imgSourceDef.RtspUrl)) ? imgSourceDef.RtspUrl : null;
                var mat = await _cameraService.CaptureSnapshotAsync(camIndex, rtsp);
                if (mat != null && !mat.IsDisposed && !mat.Empty())
                {
                    if (imgSourceDef is not null)
                    {
                        SetImageSourceCache(imgSourceDef.Name, "camera", mat);
                    }
                    SetSharedImageForDisplay(mat, imgSourceDef);
                    mat.Dispose();
                    RefreshPreviews();
                }
                else
                {
                    MessageBox.Show("Không thể chụp ảnh từ camera. Vui lòng kiểm tra lại kết nối camera trong tab Live Camera.", "Lỗi camera", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Lỗi chụp ảnh: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task CaptureAndSaveImageAsync()
        {
            try
            {
                var imgSourceDef = SelectedImageSourceDef();
                int camIndex = imgSourceDef?.CameraIndex ?? 0;
                string? rtsp = (imgSourceDef != null && !string.IsNullOrWhiteSpace(imgSourceDef.RtspUrl)) ? imgSourceDef.RtspUrl : null;
                
                Mat? mat = await _cameraService.CaptureSnapshotAsync(camIndex, rtsp);
                if (mat == null || mat.IsDisposed || mat.Empty())
                {
                    mat = _sharedImage.GetSnapshot();
                    if (mat == null || mat.IsDisposed || mat.Empty())
                    {
                        MessageBox.Show("Không thể chụp ảnh từ camera và chưa có ảnh nào trong bộ nhớ đệm.\nVui lòng kiểm tra lại kết nối camera trong tab Live Camera.", "Chụp ảnh thất bại", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
                else
                {
                    if (imgSourceDef is not null)
                    {
                        SetImageSourceCache(imgSourceDef.Name, "camera", mat);
                    }
                    SetSharedImageForDisplay(mat, imgSourceDef);
                    RefreshPreviews();
                }

                var sfd = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Lưu Ảnh Camera Ra File Để Tạo / Cấu Hình Job",
                    Filter = "PNG Image (*.png)|*.png|Bitmap Image (*.bmp)|*.bmp|JPEG Image (*.jpg)|*.jpg|TIFF Image (*.tif)|*.tif",
                    DefaultExt = ".png",
                    FileName = $"Camera_Capture_{DateTime.Now:yyyyMMdd_HHmmss}.png"
                };

                if (sfd.ShowDialog() == true)
                {
                    bool success = OpenCvSharp.Cv2.ImWrite(sfd.FileName, mat);
                    if (success)
                    {
                        MessageBox.Show($"Ảnh camera chất lượng gốc ({mat.Width} x {mat.Height} px) đã được lưu thành công ra file:\n\n{sfd.FileName}\n\nBạn có thể copy file ảnh này sang máy tính khác để tạo/huấn luyện Job!", "Lưu Ảnh Thành Công", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        MessageBox.Show($"Không thể ghi file ảnh tới đường dẫn: {sfd.FileName}", "Lỗi ghi file", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }

                mat.Dispose();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Lỗi trong quá trình chụp và lưu ảnh: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        private bool _isExecutingRunFlow;

        private async Task RunFlowAsync()
        {
            if (_isExecutingRunFlow)
            {
                System.Diagnostics.Debug.WriteLine("[RunFlow] Skipped re-entrant flow execution request.");
                return;
            }
            _isExecutingRunFlow = true;

            _inspectionService.ResetTracking();
            Mat? snap = null;
            try
            {
                System.Diagnostics.Debug.WriteLine($"RunFlow: Checking for ImageSource nodes. Total nodes: {Nodes.Count}, ImageSources in config: {_config?.ImageSources.Count ?? 0}");
                int? imageSourceMs = null;
                string? imageSourceNodeRefName = null;
                
                if (_config is not null && _config.ImageSources.Count > 0)
                {
                    var imageSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
                    if (imageSourceNode is not null)
                    {
                        imageSourceNodeRefName = imageSourceNode.RefName;
                        var __sw = System.Diagnostics.Stopwatch.StartNew();
                        System.Diagnostics.Debug.WriteLine($"RunFlow: Found ImageSource node: {imageSourceNode.RefName}");
                        var imgSourceDef = _config.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imageSourceNode.RefName, StringComparison.OrdinalIgnoreCase));
                        if (imgSourceDef is not null)
                        {
                            System.Diagnostics.Debug.WriteLine($"RunFlow: Found ImageSourceDef: {imgSourceDef.Name}, SourceType={imgSourceDef.SourceType}");
                            if (imgSourceDef.SourceType == ImageSourceType.Camera)
                            {
                                try
                                {
                                    var cameraMat = await _cameraService.CaptureSnapshotAsync(imgSourceDef.CameraIndex, string.IsNullOrWhiteSpace(imgSourceDef.RtspUrl) ? null : imgSourceDef.RtspUrl);
                                    if (cameraMat is not null && !cameraMat.IsDisposed && !cameraMat.Empty())
                                    {
                                        SetImageSourceCache(imgSourceDef.Name, "camera", cameraMat);
                                        using (var displayMat = PrepareDisplayImageForSharedContext(cameraMat, imgSourceDef))
                                        {
                                            _sharedImage.SetImage(displayMat);
                                        }
                                        snap = cameraMat;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"RunFlow Camera Exception: {ex.Message}");
                                }
                            }
                            else if (imgSourceDef.SourceType == ImageSourceType.AndroidCamera)
                            {
                                try
                                {
                                    var androidMat = await CaptureAndroidCameraSnapshotAsync(imgSourceDef);
                                    if (androidMat is not null && !androidMat.Empty())
                                    {
                                        SetImageSourceCache(imgSourceDef.Name, "android_camera", androidMat);
                                        using (var displayMat = PrepareDisplayImageForSharedContext(androidMat, imgSourceDef))
                                        {
                                            _sharedImage.SetImage(displayMat);
                                        }
                                        snap = androidMat;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"RunFlow AndroidCamera Exception: {ex.Message}");
                                }
                            }
                            else
                            {
                                snap = LoadImageFromSourceForPreview(imgSourceDef);
                                if (snap is not null && !snap.Empty())
                                {
                                    using (var displayMat = PrepareDisplayImageForSharedContext(snap, imgSourceDef))
                                    {
                                        _sharedImage.SetImage(displayMat);
                                    }
                                }
                            }
                            if (snap is not null && !snap.Empty())
                            {
                                System.Diagnostics.Debug.WriteLine($"RunFlow: Successfully loaded image from ImageSource: {snap.Width}x{snap.Height}");
                            }
                            else
                            {
                                System.Diagnostics.Debug.WriteLine("RunFlow: Failed to load image from ImageSource");
                                snap?.Dispose();
                                snap = null;
                            }
                        }
                        else
                        {
                            System.Diagnostics.Debug.WriteLine($"RunFlow: ImageSourceDef not found for RefName: {imageSourceNode.RefName}");
                        }
                        __sw.Stop();
                        imageSourceMs = (imgSourceDef?.SourceType == ImageSourceType.File || imgSourceDef?.SourceType == ImageSourceType.Url || imgSourceDef?.SourceType == ImageSourceType.Pdf) ? 0 : (int)__sw.ElapsedMilliseconds;
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine("RunFlow: No ImageSource node found in graph");
                    }
                }
        
                // Fallback to shared image only if no ImageSource node exists in graph
                if (snap is null && imageSourceNodeRefName == null)
                {
                    System.Diagnostics.Debug.WriteLine("RunFlow: Using shared image as fallback");
                    snap = _sharedImage.GetSnapshot();
                }
        
                if (snap is null || _config is null)
                {
                    _lastRun = null;
                    _lastRunError = "Không thể lấy ảnh từ nguồn (ImageSource) hoặc chưa có cấu hình.";
                    UpdateNodeExecutionTimes();
                    RefreshPreviews();
                    return;
                }
        
                SyncToolGraphToConfig();
                EnsureTemplatePathsAbsolute(_config);
                bool HasTemplate(PointDefinition p)
                {
                    if (p.TemplateRoi.Width <= 0 || p.TemplateRoi.Height <= 0)
                        return false;
                    if (string.IsNullOrWhiteSpace(p.TemplateImageFile))
                        return false;
                    return File.Exists(p.TemplateImageFile);
                }
        
                var originOk = HasTemplate(_config.Origin);
                var anyPointNeedsTemplate = _config.Points.Any(p => p.Algorithm == PointFindAlgorithm.TemplateMatch && (p.SearchRoi.Width > 0 && p.SearchRoi.Height > 0) && !HasTemplate(p));
                var graphNeedsOrigin = Nodes.Any(n => string.Equals(n.Type, "Origin", StringComparison.OrdinalIgnoreCase));
                var graphNeedsPoint = Nodes.Any(n => string.Equals(n.Type, "Point", StringComparison.OrdinalIgnoreCase));
                if ((graphNeedsOrigin && !originOk) || (graphNeedsPoint && anyPointNeedsTemplate))
                {
                    _lastRun = null;
                    _lastRunError = "Flow bị dừng vì node Origin hoặc Point đang chờ khởi tạo Template ảnh.";
                    UpdateNodeExecutionTimes();
                    RefreshPreviews();
                    RaiseToolPropertyPanelsChanged();
                    OnPropertyChanged(nameof(Blob_LastRunCount));
                    return;
                }
        
                var configCopy = _config;
                InspectionResult? inspectionResult = null;
                try
                {
                    _lastRunError = null;
                    // snap is owned by this method and is disposed after the read-only inspection.
                    // Do not clone a 20 MP frame solely for the Task boundary.
                    inspectionResult = await Task.Run(() => _inspectionService.Inspect(snap, configCopy, _dbManagerService));
                    if (inspectionResult != null)
                    {
                        if (imageSourceMs.HasValue && !string.IsNullOrWhiteSpace(imageSourceNodeRefName))
                        {
                            ApplySourceAndPreprocessTimings(
                                inspectionResult, imageSourceNodeRefName, imageSourceMs.Value, configCopy);
                        }
                        else if (configCopy.PreprocessNodes != null)
                        {
                            ApplySourceAndPreprocessTimings(inspectionResult, null, 0, configCopy);
                        }
                    }
                }
                catch (Exception ex)
                {
                    inspectionResult = null;
                    _lastRunError = "Lỗi khi chạy Flow: " + ex.Message;
                }
                _lastRun = inspectionResult;
                // ✅ FIX: ghi Lịch sử kiểm tra + đẩy 1 nấc thanh 20 con hàng (Run Once / PLC Trigger) kèm ảnh snap
                PublishInspectionResult(inspectionResult, snap);
                if (inspectionResult != null && ShouldSendHandshakeForCurrentRun())
                {
                    _ = _handshakeStateMachine.CompleteHandshakeAsync(inspectionResult.Pass);
                }
                UpdateNodeExecutionTimes();
                if (IsRunningFolderFlow)
                {
                    RecordContinuousPartCompleted(inspectionResult, updateStatsNow: true);
                }
                // ✅ Tránh dựng dashboard 2 lần/frame: setter LastResult ở cuối hàm sẽ tự gọi
                // RefreshInspectionDashboard(). Chỉ gọi trực tiếp khi reference không đổi.
                if (ReferenceEquals(LastResult, _lastRun))
                {
                    RefreshInspectionDashboard(_lastRun);
                }
                // Bắt buộc làm mới ĐỒNG BỘ trước khi bán sự kiện hoàn thành kiểm tra
                // (OQC Scanner đọc FinalPreviewImage ngay sau sự kiện).
                RefreshPreviewsNow();
                RaiseToolPropertyPanelsChanged();
                OnPropertyChanged(nameof(Blob_LastRunCount));
                OnPropertyChanged(nameof(PixelsPerMm));
                LastResult = _lastRun;
            }
            finally
            {
                snap?.Dispose();
                _isExecutingRunFlow = false;
            }
        }

        private void RunFlow() => _ = RunFlowAsync();

        /// <summary>
        /// Cập nhật ảnh Preview cho Preprocessor bất đồng bộ và có cơ chế Throttling/Debouncing.
        /// Chuyển toàn bộ tác vụ xử lý ảnh OpenCV sang luồng nền (Task.Run) và tự động hủy bỏ các frame cũ
        /// khi người dùng đang giữ kéo slider liên tục, đảm bảo giao diện 60+ FPS siêu mượt mà không bao giờ bị đơ lag.
        /// </summary>
        public void SchedulePreprocessPreviewUpdate()
        {
            if (!ShouldAllowCanvasRender())
            {
                return;
            }

            lock (_preprocessPreviewLock)
            {
                _preprocessPreviewCts?.Cancel();
                _preprocessPreviewCts?.Dispose();
                _preprocessPreviewCts = new CancellationTokenSource();
            }

            var token = _preprocessPreviewCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    // Debounce ngắn 10ms gom các micro-events của Slider
                    await Task.Delay(10, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    using var rawSnap = _sharedImage.GetSnapshot();
                    Mat? snapToUse = null;
                    if (rawSnap is not null && !rawSnap.Empty())
                    {
                        snapToUse = rawSnap.Clone();
                    }
                    else
                    {
                        var firstImgSource = _config?.ImageSources?.FirstOrDefault();
                        if (firstImgSource is not null)
                        {
                            using var loaded = LoadImageFromSourceForPreview(firstImgSource);
                            if (loaded is not null && !loaded.IsDisposed && !loaded.Empty())
                            {
                                snapToUse = PrepareDisplayImageForSharedContext(loaded, firstImgSource);
                            }
                        }
                    }

                    if (snapToUse is null || snapToUse.Empty())
                    {
                        snapToUse?.Dispose();
                        return;
                    }

                    using var snap = snapToUse;
                    if (token.IsCancellationRequested) return;

                    var selNode = SelectedNode;
                    var config = _config;
                    if (config is null) return;

                    BitmapSource? selectedBmp = null;
                    BitmapSource? finalBmp = null;

                    // Nếu đang chọn node Preprocess cụ thể
                    if (selNode is not null && string.Equals(selNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                    {
                        using var processedSel = RenderSelectedNodePreviewMat(snap, selNode);
                        if (token.IsCancellationRequested) return;

                        selectedBmp = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                        selectedBmp?.Freeze();

                        if (PreprocessPreviewEnabled)
                        {
                            using var processedFinal = _preprocessor.Run(snap, config.Preprocess);
                            finalBmp = processedFinal.Empty() ? null : processedFinal.ToBitmapSourceForDisplay();
                            finalBmp?.Freeze();
                        }
                        else
                        {
                            finalBmp = snap.ToBitmapSourceForDisplay();
                            finalBmp?.Freeze();
                        }
                    }
                    else
                    {
                        // Đang mở hộp thoại Global Preprocessor hoặc chọn node khác
                        if (PreprocessPreviewEnabled)
                        {
                            using var processedFinal = _preprocessor.Run(snap, config.Preprocess);
                            if (token.IsCancellationRequested) return;

                            finalBmp = processedFinal.Empty() ? null : processedFinal.ToBitmapSourceForDisplay();
                            finalBmp?.Freeze();
                        }
                        else
                        {
                            finalBmp = snap.ToBitmapSourceForDisplay();
                            finalBmp?.Freeze();
                        }

                        if (selNode is not null && string.Equals(selNode.Type, "ResultView", StringComparison.OrdinalIgnoreCase))
                        {
                            selectedBmp = finalBmp;
                        }
                        else if (selNode is not null)
                        {
                            using var processedSel = RenderSelectedNodePreviewMat(snap, selNode);
                            if (token.IsCancellationRequested) return;

                            selectedBmp = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                            selectedBmp?.Freeze();
                        }
                    }

                    if (token.IsCancellationRequested) return;

                    // Đẩy kết quả lên UI thread
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;

                        if (selectedBmp != null)
                        {
                            SelectedNodePreviewImage = selectedBmp;
                        }
                        if (finalBmp != null)
                        {
                            _cachedFinalPreviewImage = finalBmp;
                            FinalPreviewImage = finalBmp;
                        }
                    }, DispatcherPriority.Render);
                }
                catch (OperationCanceledException)
                {
                    // Bình thường khi người dùng kéo slider nhanh
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"SchedulePreprocessPreviewUpdate error: {ex.Message}");
                }
            });

            RequestAutoSave();
        }

        /// <summary>
        /// Yêu cầu làm mới Preview (ảnh + overlay) — CƠ CHẾ COALESCING.
        ///
        /// Trước đây: mỗi property setter, mỗi thao tác ROI, mỗi lần chọn/xóa node đều gọi trực tiếp
        /// RefreshPreviews() => chạy 1 lượt ĐẦY ĐỦ (clone ảnh 20MP + Global Preprocess + dựng overlay)
        /// ngay trên UI thread. Một thao tác logic (ví dụ xóa node) lại gọi 2-3 lần => giật/đơ.
        ///
        /// Nay: mọi lời gọi trong cùng khoảng debounce (~15ms) được GỘP vào ĐÚNG 1 lượt refresh duy nhất
        /// (RefreshPreviewsCore), nhờ đó thao tác chọn node / xóa node / kéo ROI chỉ tốn 1 lượt.
        /// </summary>
        public void RefreshPreviews()
        {
            // Trong ngữ cảnh thao tác ROI: refresh ĐỒNG BỘ để overlay không bị hiển thị trễ
            // (tránh hiện tượng ROI giật về kích thước/vị trí cũ sau khi nhả chuột).
            if (System.Threading.Volatile.Read(ref _forceSyncPreviewRefresh) > 0)
            {
                RefreshPreviewsNow();
                return;
            }

            if (!EnableCanvasRendering)
            {
                CancelPendingRefresh();
                if (IsRunningContinuous)
                {
                    if (ApplyContinuousNoRenderPreview())
                    {
                        return;
                    }
                    // Nếu cần render canvas cho con NG (chế độ mặc định), cho phép tiếp tục luồng bên dưới
                }
                else
                {
                    ClearAllPreviewState();
                    return;
                }
            }

            var dispatcher = RefreshCoalescingDispatcherOverride ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                // Không có Dispatcher (unit test headless) => chạy đồng bộ như hành vi cũ.
                RefreshPreviewsCore();
                return;
            }

            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(RefreshPreviews), System.Windows.Threading.DispatcherPriority.Background);
                return;
            }

            EnsureRefreshThrottleTimer();
            if (_refreshThrottleTimer is null)
            {
                RefreshPreviewsCore();
                return;
            }

            _refreshThrottleTimer.Stop();
            _refreshThrottleTimer.Start();
        }

        /// <summary>
        /// Làm mới Preview NGAY LẬP TỨC (đồng bộ, bỏ qua debounce).
        /// Dùng cho các luồng cần kết quả tức thời: Run Once / Run Flow / Run Continuous,
        /// nạp Job, đóng Job, đổi chế độ chất lượng ảnh (Original vs Downscaled).
        /// </summary>
        public void RefreshPreviewsNow()
        {
            CancelPendingRefresh();
            // Đây là các luồng "thay đổi thật" (Run, nạp Job, đổi ảnh, commit ROI) => luôn dựng lại preview Final.
            _finalPreviewDirty = true;
            RefreshPreviewsCore();
        }

        private void CancelPendingRefresh()
        {
            try
            {
                _refreshThrottleTimer?.Stop();
            }
            catch
            {
                // Bỏ qua: timer có thể đã bị dispose khi app shutdown.
            }
        }

        private void EnsureRefreshThrottleTimer()
        {
            if (_refreshThrottleTimer is not null)
            {
                return;
            }

            var dispatcher = RefreshCoalescingDispatcherOverride ?? System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            _refreshThrottleTimer = new DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(RefreshDebounceIntervalMs)
            };
            _refreshThrottleTimer.Tick += (_, _) =>
            {
                _refreshThrottleTimer.Stop();
                RefreshPreviewsCore();
            };
        }

        private void ClearAllPreviewState()
        {
            SelectedNodePreviewImage = null;
            FinalPreviewImage = null;
            _cachedFinalPreviewImage = null;
            SelectedNodeOverlayItems = null;
            FinalOverlayItems = null;
            _finalPreviewDirty = false;
        }

        /// <summary>
        /// Lượt refresh thực tế: lấy ĐÚNG 1 snapshot cho cả final preview + selected preview,
        /// và chạy Global Preprocess ĐÚNG 1 LẦN cho cả lượt (thay vì 2-3 lần như trước).
        /// </summary>
        private void RefreshPreviewsCore()
        {
            if (!EnableCanvasRendering)
            {
                if (IsRunningContinuous)
                {
                    if (ApplyContinuousNoRenderPreview())
                    {
                        return;
                    }
                    // Nếu cần render canvas cho con NG (chế độ mặc định), cho phép tiếp tục luồng bên dưới
                }
                else
                {
                    ClearAllPreviewState();
                    return;
                }
            }

            // Chống tái nhập (reentrancy): không bao giờ lồng nhiều lượt refresh vào nhau.
            if (_inRefreshPass)
            {
                return;
            }

            // Chỉ dựng lại preview "Final" (ảnh + overlay toàn bộ Flow) khi ẢNH đổi,
            // hoặc NỘI DUNG job đổi (ROI/thuộc tính/cạnh nối...), hoặc kết quả Run đổi.
            // Trước đây luôn đặt _finalPreviewDirty = true mỗi lượt => chỉ cần trỏ qua lại
            // giữa các node cũng phải clone ảnh 20MP + chạy lại preprocess + overlay cho MỌI tool
            // => cực kỳ lag. Nay chuyển node (không đổi ảnh/nội dung) sẽ bỏ qua bước này.
            if (_sharedImage.Version != _finalPreviewBuiltImageVersion
                || _previewContentRevision != _finalPreviewBuiltContentRevision
                || !ReferenceEquals(_lastRun, _finalPreviewBuiltRun))
            {
                _finalPreviewDirty = true;
            }

            // ---- 1 snapshot duy nhất cho cả lượt refresh ----
            Mat? snap = null;
            try
            {
                snap = _sharedImage.GetSnapshot();
                if (snap is null || snap.IsDisposed || snap.Empty())
                {
                    snap?.Dispose();
                    snap = null;

                    var firstImgSource = _config?.ImageSources?.FirstOrDefault();
                    if (firstImgSource is not null)
                    {
                        var loaded = LoadImageFromSourceForPreview(firstImgSource);
                        if (loaded is not null && !loaded.Empty())
                        {
                            try
                            {
                                snap = PrepareDisplayImageForSharedContext(loaded, firstImgSource);
                            }
                            finally
                            {
                                loaded.Dispose();
                            }
                        }
                        else
                        {
                            loaded?.Dispose();
                        }
                    }
                }

                snap ??= new Mat();

                _inRefreshPass = true;
                _currentPassSnapshot = snap;
                _currentPassPreprocessed = null;
                _currentPassPreprocessComputed = false;

                RefreshFinalPreview(snap);
                RefreshSelectedPreview(snap);
            }
            finally
            {
                // Giải phóng mọi Mat tạm phát sinh trong lượt (overlay detection, preprocess dự phòng...)
                foreach (var owned in _passOwnedMats)
                {
                    try { owned?.Dispose(); } catch { }
                }
                _passOwnedMats.Clear();

                try { _currentPassPreprocessed?.Dispose(); } catch { }
                _currentPassPreprocessed = null;
                _currentPassPreprocessComputed = false;

                _inRefreshPass = false;
                _currentPassSnapshot = null;

                try { snap?.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Trả về ảnh đã áp dụng Global Preprocess cho lượt refresh hiện tại.
        /// Lazy: chỉ chạy preprocess MỘT LẦN mỗi lượt, sau đó mọi nơi tái sử dụng.
        /// Mat trả về thuộc sở hữu của lượt refresh — CALLER KHÔNG ĐƯỢC DISPOSE.
        /// </summary>
        private Mat? GetPassPreprocessed()
        {
            if (_currentPassPreprocessComputed)
            {
                return _currentPassPreprocessed;
            }

            _currentPassPreprocessComputed = true;

            var src = _currentPassSnapshot;
            if (src is null || src.IsDisposed || src.Empty() || _config is null || _preprocessor is null)
            {
                return null;
            }

            try
            {
                var result = _preprocessor.Run(src, _config.Preprocess);
                if (result is not null && !result.Empty())
                {
                    _currentPassPreprocessed = result;
                }
                else
                {
                    result?.Dispose();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[GetPassPreprocessed] {ex.Message}");
            }

            return _currentPassPreprocessed;
        }

        /// <summary>
        /// Đăng ký 1 Mat tạm để tự động giải phóng khi kết thúc lượt refresh (tránh rò rỉ bộ nhớ unmanaged).
        /// </summary>
        private Mat OwnForPass(Mat mat)
        {
            if (mat is not null)
            {
                _passOwnedMats.Add(mat);
            }
            return mat;
        }

        /// <summary>
        /// Lấy snapshot ảnh cho việc dựng overlay.
        /// Trong lượt refresh: dùng lại snapshot chung (không clone, KHÔNG dispose).
        /// Ngoài lượt refresh: clone mới (caller phải dispose theo ownsSnapshot=true).
        /// </summary>
        private Mat? AcquireSnapshotForOverlay(out bool ownsSnapshot)
        {
            var borrowed = _currentPassSnapshot;
            if (borrowed is not null && !borrowed.IsDisposed && !borrowed.Empty())
            {
                ownsSnapshot = false;
                return borrowed;
            }

            ownsSnapshot = true;
            return _sharedImage.GetSnapshot();
        }

        /// <summary>
        /// Wrapper IDisposable cho snapshot: tự động chỉ dispose khi là bản clone do chính nó tạo ra.
        /// Trong 1 lượt refresh, snapshot được BORROW từ _currentPassSnapshot (không clone, không dispose).
        /// Dùng: <c>using var scope = AcquireSnapshotScope(); var snap = scope.Mat;</c>
        /// </summary>
        private readonly struct SnapshotScope : IDisposable
        {
            public Mat? Mat { get; }
            private readonly bool _owns;

            public SnapshotScope(Mat? mat, bool owns)
            {
                Mat = mat;
                _owns = owns;
            }

            public void Dispose()
            {
                if (!_owns)
                {
                    return;
                }

                try { Mat?.Dispose(); } catch { }
            }
        }

        private SnapshotScope AcquireSnapshotScope()
        {
            var borrowed = _currentPassSnapshot;
            if (borrowed is not null && !borrowed.IsDisposed && !borrowed.Empty())
            {
                return new SnapshotScope(borrowed, owns: false);
            }

            return new SnapshotScope(_sharedImage.GetSnapshot(), owns: true);
        }

        private void RefreshFinalPreview(Mat snap)
        {
            if (!ShouldAllowCanvasRender())
            {
                FinalPreviewImage = null;
                _cachedFinalPreviewImage = null;
                FinalOverlayItems = null;
                _finalPreviewDirty = false;
                return;
            }

            if (!_finalPreviewDirty)
            {
                return;
            }

            var newFinalItems = new List<OverlayItem>();

            if (snap is not null && !snap.IsDisposed && !snap.Empty())
            {
                _lastPreviewImageWidth = snap.Width;
                _lastPreviewImageHeight = snap.Height;
            }

            // ✅ PHASE 2: tái sử dụng ảnh đã Global Preprocess của lượt (không chạy lại lần 2/3).
            if (_config is not null && PreprocessPreviewEnabled && _preprocessor is not null && snap is not null && !snap.Empty())
            {
                var passProcessed = GetPassPreprocessed();
                _cachedFinalPreviewImage = (passProcessed is not null && !passProcessed.Empty())
                    ? passProcessed.ToBitmapSourceForDisplay()
                    : snap.ToBitmapSourceForDisplay();
                FinalPreviewImage = _cachedFinalPreviewImage;
            }
            else
            {
                _cachedFinalPreviewImage = (snap is null || snap.Empty()) ? null : snap.ToBitmapSourceForDisplay();
                FinalPreviewImage = _cachedFinalPreviewImage;
            }
    
            if (_config is null)
            {
                MarkFinalPreviewBuilt();
                _finalPreviewDirty = false;
                return;
            }
            // If user ran the flow, prefer showing overlays from the inspection result
            if (_lastRun is not null)
            {
                AddConfigRois(newFinalItems);
                BuildFinalOverlayFromRunWithConfig(_lastRun, newFinalItems);
            }
            else
            {
                BuildFinalOverlay(snap, newFinalItems);
            }
            
            FinalOverlayItems = newFinalItems;

            MarkFinalPreviewBuilt();
            _finalPreviewDirty = false;
        }

        /// <summary>Ghi nhận trạng thái (phiên bản ảnh + revision nội dung + kết quả Run) của lần dựng preview Final gần nhất.</summary>
        private void MarkFinalPreviewBuilt()
        {
            _finalPreviewBuiltImageVersion = _sharedImage.Version;
            _finalPreviewBuiltContentRevision = _previewContentRevision;
            _finalPreviewBuiltRun = _lastRun;
        }
    
        private void RefreshSelectedPreview(Mat snap)
        {
            if (!ShouldAllowCanvasRender())
            {
                SelectedNodePreviewImage = null;
                SelectedNodeOverlayItems = null;
                return;
            }

            var newSelectedNodeOverlayItems = new List<OverlayItem>();

            if (SelectedNode is null)
            {
                SelectedNodePreviewImage = FinalPreviewImage ?? _cachedFinalPreviewImage;
                SelectedNodeOverlayItems = FinalOverlayItems ?? new List<OverlayItem>();
                return;
            }
            
            if (string.Equals(SelectedNode.Type, "ResultView", StringComparison.OrdinalIgnoreCase))
            {
                SelectedNodePreviewImage = FinalPreviewImage ?? _cachedFinalPreviewImage;
                SelectedNodeOverlayItems = FinalOverlayItems ?? new List<OverlayItem>();
                ActiveRoiLabel = string.Empty;
                return;
            }

            if (IsImageOutputNode)
            {
                // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh (không clone, không dispose).
                var snapIO = snap ?? OwnForPass(new Mat());
                
                var ioDef = SelectedImageOutputDef();
                var inputName = ioDef?.InputNodeName;
                var targetNode = Nodes.FirstOrDefault(n => string.Equals(n.RefName, inputName, StringComparison.OrdinalIgnoreCase));
                if (targetNode is null)
                {
                    var inEdge = Edges.FirstOrDefault(e => string.Equals(e.ToNodeId, SelectedNode.Id, StringComparison.OrdinalIgnoreCase));
                    if (inEdge is not null)
                    {
                        targetNode = Nodes.FirstOrDefault(n => string.Equals(n.Id, inEdge.FromNodeId, StringComparison.OrdinalIgnoreCase));
                    }
                }

                if (targetNode is null || string.Equals(targetNode.Type, "ResultView", StringComparison.OrdinalIgnoreCase) || string.Equals(targetNode.Type, "Origin", StringComparison.OrdinalIgnoreCase))
                {
                    SelectedNodePreviewImage = FinalPreviewImage ?? _cachedFinalPreviewImage ?? (snapIO.Empty() ? null : snapIO.ToBitmapSourceForDisplay());
                    AddConfigRois(newSelectedNodeOverlayItems);
                    if (_lastRun is not null)
                    {
                        BuildFinalOverlayFromRunWithConfig(_lastRun, newSelectedNodeOverlayItems);
                    }
                    else
                    {
                        BuildFinalOverlay(snapIO, newSelectedNodeOverlayItems);
                    }
                    SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                    FinalOverlayItems = newSelectedNodeOverlayItems;
                    return;
                }

                if (string.Equals(targetNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                {
                    SelectedNodePreviewImage = snapIO.Empty() ? null : snapIO.ToBitmapSourceForDisplay();
                }
                else
                {
                    using var processedSel = ResolveToolPreprocessForPreview(snapIO, targetNode);
                    SelectedNodePreviewImage = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                }

                AddConfigRoisForNode(targetNode, newSelectedNodeOverlayItems);
                if (_lastRun is not null)
                {
                    BuildOverlayForNodeFromRunWithConfig(targetNode, _lastRun, newSelectedNodeOverlayItems);
                }
                else
                {
                    BuildOverlayForNode(targetNode, snapIO, newSelectedNodeOverlayItems);
                }
                SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                return;
            }

            // Handling for ImageSource - use the shared snapshot of this refresh pass
            if (string.Equals(SelectedNode.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
            {
                var snapSrc = snap;
                if (snapSrc is null || snapSrc.IsDisposed || snapSrc.Empty())
                {
                    var imgSourceDef = SelectedImageSourceDef();
                    var loaded = imgSourceDef is not null ? LoadImageFromSourceForPreview(imgSourceDef) : null;
                    if (loaded is not null && !loaded.Empty())
                    {
                        try
                        {
                            snapSrc = OwnForPass(PrepareDisplayImageForSharedContext(loaded, imgSourceDef));
                        }
                        finally
                        {
                            loaded.Dispose();
                        }
                    }
                    else
                    {
                        loaded?.Dispose();
                    }
                }

                if (snapSrc is not null && !snapSrc.IsDisposed && !snapSrc.Empty())
                {
                    if (_config is not null && PreprocessPreviewEnabled && _preprocessor is not null)
                    {
                        var passProcessed = GetPassPreprocessed();
                        // Chỉ dùng ảnh global-preprocessed khi nó thực sự được tính từ chính snapshot này.
                        if (passProcessed is not null && !passProcessed.Empty() && ReferenceEquals(_currentPassSnapshot, snap))
                        {
                            SelectedNodePreviewImage = passProcessed.ToBitmapSourceForDisplay();
                        }
                        else
                        {
                            using var processed = _preprocessor.Run(snapSrc, _config.Preprocess);
                            SelectedNodePreviewImage = processed.Empty() ? null : processed.ToBitmapSourceForDisplay();
                        }
                    }
                    else
                    {
                        SelectedNodePreviewImage = snapSrc.ToBitmapSourceForDisplay();
                    }
                }
                else
                {
                    SelectedNodePreviewImage = null;
                }

                AddConfigRois(newSelectedNodeOverlayItems);
                if (_lastRun is not null)
                {
                    BuildFinalOverlayFromRunWithConfig(_lastRun, newSelectedNodeOverlayItems);
                }
                SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                // Node ImageSource không phải BlobDetection => không cần preview nhị phân (tránh cấp phát Mat vô ích).
                BlobThresholdPreviewImage = null;
                return;
            }

            var snapForNode = snap ?? new Mat();

            if (string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(SelectedNode.Type, "Crop", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(SelectedNode.Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
            {
                using var processedSel = RenderSelectedNodePreviewMat(snapForNode, SelectedNode);
                SelectedNodePreviewImage = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
            }
            else if (_config is not null && PreprocessPreviewEnabled)
            {
                if (string.Equals(SelectedNode.Type, "Origin", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "Point", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "Caliper", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "EdgePair", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "CircleFinder", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "Text", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "CodeDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedNode.Type, "ColorDiff", StringComparison.OrdinalIgnoreCase))
                {
                    using var processedSel = ResolveToolPreprocessForPreview(snapForNode, SelectedNode);
                    SelectedNodePreviewImage = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                }
                else
                {
                    SelectedNodePreviewImage = _cachedFinalPreviewImage ?? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay());
                }
            }
            else
            {
                SelectedNodePreviewImage = _cachedFinalPreviewImage ?? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay());
            }
    
            if (string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
            {
                UpdateBlobThresholdPreview(snapForNode);
            }
            else
            {
                BlobThresholdPreviewImage = null;
            }

            if (_config is null)
            {
                LinePreviewImage = null;
                PointEdgePreviewImage = null;
                BlobThresholdPreviewImage = null;
                return;
            }

            if (string.Equals(SelectedNode.Type, "Line", StringComparison.OrdinalIgnoreCase))
            {
                RefreshLineRoiPreview(snapForNode);
            }
            else
            {
                LinePreviewImage = null;
            }

            if (string.Equals(SelectedNode.Type, "Point", StringComparison.OrdinalIgnoreCase))
            {
                RefreshPointEdgePreview(snapForNode);
            }
            else
            {
                PointEdgePreviewImage = null;
            }

            if (string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                BuildPreprocessNodeOverlay(SelectedNode, newSelectedNodeOverlayItems);
            }
            else if (_lastRun is not null)
            {
                AddConfigRoisForNode(SelectedNode, newSelectedNodeOverlayItems);
                BuildOverlayForNodeFromRunWithConfig(SelectedNode, _lastRun, newSelectedNodeOverlayItems);
            }
            else
            {
                BuildOverlayForNode(SelectedNode, snapForNode, newSelectedNodeOverlayItems);
            }
            SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
        }
    
        private void UpdateBlobThresholdPreview(Mat snap)
        {
            if (_config is null || SelectedNode is null || !string.Equals(SelectedNode.Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
            {
                BlobThresholdPreviewImage = null;
                return;
            }
    
            var def = SelectedBlobDetectionDef();
            if (def is null || def.InspectRoi.Width <= 0 || def.InspectRoi.Height <= 0)
            {
                BlobThresholdPreviewImage = null;
                return;
            }
    
            var previewRoi = def.InspectRoi;
            if (def.Rois is not null && def.Rois.Count > 0)
            {
                previewRoi = ComputeBlobInspectRoi(def);
            }

            OpenCvSharp.Point2d originTeach = default;
            OpenCvSharp.Point2d originFound = default;
            double angleDeg = 0;
            if (_lastRun?.Origin is not null && (_lastRun.Origin.MatchRect.Width > 0 || _lastRun.Origin.Position.X != 0 || _lastRun.Origin.Position.Y != 0))
            {
                originTeach = new OpenCvSharp.Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.TemplateRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.TemplateRoi.X + _config.Origin.TemplateRoi.Width / 2.0, _config.Origin.TemplateRoi.Y + _config.Origin.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && _config.Origin.SearchRoi.Width > 0)
                {
                    originTeach = new OpenCvSharp.Point2d(_config.Origin.SearchRoi.X + _config.Origin.SearchRoi.Width / 2.0, _config.Origin.SearchRoi.Y + _config.Origin.SearchRoi.Height / 2.0);
                }

                var mr = _lastRun.Origin.MatchRect;
                originFound = (mr.Width > 0 && mr.Height > 0)
                    ? new OpenCvSharp.Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0)
                    : new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);

                angleDeg = _lastRun.Origin.AngleDeg;
            }

            Roi targetRoi;
            if (Math.Abs(angleDeg) > 0.001 || originFound.X != 0 || originFound.Y != 0)
            {
                var centerTeach = new OpenCvSharp.Point2d(previewRoi.X + previewRoi.Width / 2.0, previewRoi.Y + previewRoi.Height / 2.0);
                var centerFound = TransformPose(centerTeach, originTeach, originFound, angleDeg);
                targetRoi = new Roi
                {
                    X = (int)Math.Round(centerFound.X - previewRoi.Width / 2.0),
                    Y = (int)Math.Round(centerFound.Y - previewRoi.Height / 2.0),
                    Width = previewRoi.Width,
                    Height = previewRoi.Height,
                    Angle = previewRoi.Angle + angleDeg
                };
            }
            else
            {
                targetRoi = previewRoi;
            }

            using var rawCrop = ExtractRoiPatch(snap, targetRoi);
            if (rawCrop.Empty() || rawCrop.Width <= 0 || rawCrop.Height <= 0)
            {
                BlobThresholdPreviewImage = null;
                return;
            }

            using var crop = _config is not null && PreprocessPreviewEnabled ? _preprocessor.Run(rawCrop, _config.Preprocess) : rawCrop.Clone();

            using var gray = crop.Channels() == 1 ? crop.Clone() : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
            using var bw = new Mat();
            var thr = Math.Clamp(def.Threshold, 0, 255);
            var thrType = def.Polarity == BlobPolarity.DarkOnLight ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
            Cv2.Threshold(gray, bw, thr, 255, thrType);
            if (def.Rois is not null && def.Rois.Count > 0)
            {
                using var mask = new Mat(bw.Rows, bw.Cols, MatType.CV_8UC1, Scalar.Black);
                var anyInclude = false;
                foreach (var rr in def.Rois)
                {
                    if (rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                    {
                        continue;
                    }
    
                    var rx = rr.Roi.X - previewRoi.X;
                    var ry = rr.Roi.Y - previewRoi.Y;
                    var r = new OpenCvSharp.Rect(rx, ry, rr.Roi.Width, rr.Roi.Height);
                    r = r.Intersect(new OpenCvSharp.Rect(0, 0, bw.Cols, bw.Rows));
                    if (r.Width <= 0 || r.Height <= 0)
                    {
                        continue;
                    }
    
                    if (rr.Mode == BlobRoiMode.Include)
                    {
                        anyInclude = true;
                        using var sub = new Mat(mask, r);
                        sub.SetTo(Scalar.White);
                    }
                }
    
                if (!anyInclude)
                {
                    mask.SetTo(Scalar.White);
                }
    
                foreach (var rr in def.Rois)
                {
                    if (rr.Mode != BlobRoiMode.Exclude || rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                    {
                        continue;
                    }
    
                    var rx = rr.Roi.X - previewRoi.X;
                    var ry = rr.Roi.Y - previewRoi.Y;
                    var r = new OpenCvSharp.Rect(rx, ry, rr.Roi.Width, rr.Roi.Height);
                    r = r.Intersect(new OpenCvSharp.Rect(0, 0, bw.Cols, bw.Rows));
                    if (r.Width <= 0 || r.Height <= 0)
                    {
                        continue;
                    }
    
                    using var sub = new Mat(mask, r);
                    sub.SetTo(Scalar.Black);
                }
    
                Cv2.BitwiseAnd(bw, mask, bw);
            }
    
            Mat view = bw;
            if (bw.Width > 260)
            {
                var scale = 260.0 / bw.Width;
                var h = Math.Max(1, (int)Math.Round(bw.Height * scale));
                var resized = new Mat();
                Cv2.Resize(bw, resized, new OpenCvSharp.Size(260, h), 0, 0, InterpolationFlags.Nearest);
                view = resized;
            }
    
            try
            {
                BlobThresholdPreviewImage = view.ToBitmapSourceForDisplay();
            }
            finally
            {
                if (!ReferenceEquals(view, bw))
                {
                    view.Dispose();
                }
            }
        }
    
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

                    var ocrDef = config?.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, ocr.Name, StringComparison.OrdinalIgnoreCase));
                    if (ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = ocrDef.SearchRoi.X,
                            Y = Math.Max(0, ocrDef.SearchRoi.Y - 20),
                            Width = ocrDef.SearchRoi.Width,
                            Height = 20,
                            Angle = ocrDef.SearchRoi.Angle,
                            Stroke = brush,
                            Label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})"
                        });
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

            if (string.Equals(node.Type, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                if (run.Origin is null)
                {
                    return;
                }
    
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
                if (run.Origin.FeaturePoints != null && run.Origin.Pass)
                {
                    var ptBrush = Brushes.LawnGreen;
                    foreach (var fp in run.Origin.FeaturePoints)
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
                if (ocr is not null && ocr.Found)
                {
                    var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                    var ocrDef = _config.Ocrs.FirstOrDefault(x => string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                    if (ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                    {
                        dst.Add(new OverlayRectItem
                        {
                            X = ocrDef.SearchRoi.X,
                            Y = Math.Max(0, ocrDef.SearchRoi.Y - 20),
                            Width = ocrDef.SearchRoi.Width,
                            Height = 20,
                            Angle = ocrDef.SearchRoi.Angle,
                            Stroke = brush,
                            Label = $"{ocr.Name}: \"{ocr.RecognizedText}\" ({ocr.Confidence:P0})"
                        });
                    }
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

        private OverlayRectItem CreateRotatedRoiWithPose(Roi roi, System.Windows.Media.Brush? stroke, string? label, DoubleCollection? dashArray = null, bool isCaliperStrip = false, bool isHorizontalStrip = true)
        {
            return CreateRotatedRoiWithPose(new OpenCvSharp.Rect(roi.X, roi.Y, roi.Width, roi.Height), stroke, label, roi.Angle, dashArray, isCaliperStrip, isHorizontalStrip);
        }

        private OverlayRectItem CreateRotatedRoiWithPose(OpenCvSharp.Rect roi, System.Windows.Media.Brush? stroke, string? label, double roiAngle = 0, DoubleCollection? dashArray = null, bool isCaliperStrip = false, bool isHorizontalStrip = true)
        {
            bool isStrip = isCaliperStrip || (!string.IsNullOrWhiteSpace(label) && label.EndsWith(" Cal_Strip", StringComparison.OrdinalIgnoreCase));

            var overlayRun = ActiveOverlayRun;
            if (overlayRun is not null && _config is not null && overlayRun.Origin is not null && (overlayRun.Origin.MatchRect.Width > 0 || overlayRun.Origin.Position.X != 0 || overlayRun.Origin.Position.Y != 0))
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

                var centerTeach = new OpenCvSharp.Point2d(roi.X + roi.Width / 2.0, roi.Y + roi.Height / 2.0);
                var centerFound = TransformPose(centerTeach, originTeach, originFound, angleDeg);

                var finalLabel = label;
                if (!string.IsNullOrWhiteSpace(label) && label.StartsWith("Origin", StringComparison.OrdinalIgnoreCase))
                {
                    var status = overlayRun.Origin.Pass ? "OK" : "NG";
                    finalLabel = $"{label} [{status}] Score: {overlayRun.Origin.Score:0.00} (Thr: {overlayRun.Origin.Threshold:0.00}) Ang: {overlayRun.Origin.AngleDeg:0.0}°";
                }

                return new OverlayRectItem
                {
                    X = (int)Math.Round(centerFound.X - roi.Width / 2.0),
                    Y = (int)Math.Round(centerFound.Y - roi.Height / 2.0),
                    Width = roi.Width,
                    Height = roi.Height,
                    Angle = roiAngle + angleDeg,
                    Stroke = overlayRun.Origin.Pass ? stroke : System.Windows.Media.Brushes.Red,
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
