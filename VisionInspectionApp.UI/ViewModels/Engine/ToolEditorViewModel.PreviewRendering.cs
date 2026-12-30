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
        private Mat GetNodeOutputImageForPreview(Mat raw, ToolGraphNodeViewModel node, bool skipPreprocessRoiMask = false)
        {
            return GetNodeOutputImageForPreview(raw, node, skipPreprocessRoiMask, out _);
        }

        private Mat GetNodeOutputImageForPreview(Mat raw, ToolGraphNodeViewModel node, bool skipPreprocessRoiMask, out int[]? preThresholdHistogram)
        {
            preThresholdHistogram = null;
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
                    if (IsMultiCameraJob)
                    {
                        using var ownLoaded = LoadImageFromSourceForPreview(imgSourceDef);
                        if (ownLoaded is not null && !ownLoaded.IsDisposed && !ownLoaded.Empty())
                        {
                            return PrepareDisplayImageForSharedContext(ownLoaded, imgSourceDef);
                        }
                        return new Mat();
                    }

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
                    ? _preprocessor.RunWithPreThresholdHistogram(inputMat, settings, out preThresholdHistogram, skipPreprocessRoiMask ? null : rois, originTeach, originFound, originAngleDeg) 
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

                if (!IsMultiCameraJob && (rawMat == null || rawMat.IsDisposed || rawMat.Empty()))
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
                    if (!IsMultiCameraJob ||
                        string.Equals(ResolveOwningImageSourceForNode(SelectedNode)?.Name, sourceDef.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        SetSharedImageForDisplay(rawMat, sourceDef);
                    }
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
            return RenderSelectedNodePreviewMatWithHistogram(raw, node, out _);
        }

        private Mat RenderSelectedNodePreviewMatWithHistogram(Mat raw, ToolGraphNodeViewModel node, out int[]? preThresholdHistogram)
        {
            if (string.Equals(node.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                return GetNodeOutputImageForPreview(raw, node, skipPreprocessRoiMask: true, out preThresholdHistogram);
            }
            preThresholdHistogram = null;
            return ResolveToolPreprocessForPreview(raw, node);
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
            using var rawSnap = IsMultiCameraJob ? GetWorkingImageSnapshotForNode(SelectedNode) : _sharedImage.GetSnapshot();
            using var snap = rawSnap ?? new Mat();
            _lastPreviewImageWidth = snap.Width;
            _lastPreviewImageHeight = snap.Height;
            UpdateBlobThresholdPreview(snap);
        }
    
        /// <summary>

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

                    using var rawSnap = IsMultiCameraJob ? GetWorkingImageSnapshotForNode(SelectedNode) : _sharedImage.GetSnapshot();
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
                    int[]? histogramBins = null;

                    // Nếu đang chọn node Preprocess cụ thể
                    if (selNode is not null && string.Equals(selNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                    {
                        using var processedSel = RenderSelectedNodePreviewMatWithHistogram(snap, selNode, out histogramBins);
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
                            using var processedFinal = _preprocessor.RunWithPreThresholdHistogram(snap, config.Preprocess, out histogramBins);
                            if (token.IsCancellationRequested) return;

                            finalBmp = processedFinal.Empty() ? null : processedFinal.ToBitmapSourceForDisplay();
                            finalBmp?.Freeze();
                        }
                        else
                        {
                            histogramBins = ImagePreprocessor.ComputeGrayscaleHistogram256(snap);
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

                        if (histogramBins != null)
                        {
                            BinaryThresholdHistogramBins = histogramBins;
                        }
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
                if (IsMultiCameraJob)
                {
                    RefreshMultiCameraPreviewTiles();
                }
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

                // ✅ Multi-Camera: lấy ảnh đúng nhánh của targetNode (hoặc của ImageOutput),
                // TUYỆT ĐỐI không dùng nhầm _sharedImage của camera khác.
                ImageSourceDefinition? owningSource = null;
                Mat snapIO;
                if (IsMultiCameraJob)
                {
                    owningSource = ResolveOwningImageSourceForNode(targetNode) ?? ResolveOwningImageSourceForNode(SelectedNode);
                    if (owningSource is not null)
                    {
                        var branchLoaded = LoadImageFromSourceForPreview(owningSource);
                        if (branchLoaded is not null && !branchLoaded.IsDisposed && !branchLoaded.Empty())
                        {
                            try
                            {
                                snapIO = OwnForPass(PrepareDisplayImageForSharedContext(branchLoaded, owningSource));
                            }
                            finally
                            {
                                branchLoaded.Dispose();
                            }
                        }
                        else
                        {
                            branchLoaded?.Dispose();
                            snapIO = OwnForPass(new Mat());
                        }
                    }
                    else
                    {
                        snapIO = snap ?? OwnForPass(new Mat());
                    }
                }
                else
                {
                    // ✅ PHASE 2: dùng lại snapshot chung của lượt refresh (không clone, không dispose).
                    snapIO = snap ?? OwnForPass(new Mat());
                }

                if (targetNode is null || string.Equals(targetNode.Type, "ResultView", StringComparison.OrdinalIgnoreCase) || IsOriginNodeType(targetNode.Type))
                {
                    if (IsMultiCameraJob && owningSource is not null)
                    {
                        if (!snapIO.IsDisposed && !snapIO.Empty())
                        {
                            if (_config is not null && PreprocessPreviewEnabled && _preprocessor is not null)
                            {
                                using var processedIo = _preprocessor.Run(snapIO, _config.Preprocess);
                                SelectedNodePreviewImage = processedIo.Empty() ? null : processedIo.ToBitmapSourceForDisplay();
                            }
                            else
                            {
                                SelectedNodePreviewImage = snapIO.ToBitmapSourceForDisplay();
                            }
                        }
                        else
                        {
                            SelectedNodePreviewImage = null;
                        }

                        AddBranchScopedOverlays(owningSource.Name, snapIO, newSelectedNodeOverlayItems, includeLiveDesignFallback: true);
                        SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                        return;
                    }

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
                    if (IsMultiCameraJob && owningSource is not null)
                    {
                        AddBranchScopedOverlays(owningSource.Name, snapIO, newSelectedNodeOverlayItems, includeLiveDesignFallback: false);
                        SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                        return;
                    }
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
                var snapSrc = IsMultiCameraJob ? null : snap;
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
                        var passProcessed = (!IsMultiCameraJob && ReferenceEquals(_currentPassSnapshot, snapSrc))
                            ? GetPassPreprocessed()
                            : null;
                        // Chỉ dùng ảnh global-preprocessed khi nó thực sự được tính từ chính snapSrc (và không phải Multi-Camera).
                        if (passProcessed is not null && !passProcessed.Empty())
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

                if (IsMultiCameraJob)
                {
                    AddBranchScopedOverlays(SelectedNode.RefName, snapSrc, newSelectedNodeOverlayItems, includeLiveDesignFallback: false);
                }
                else
                {
                    AddConfigRois(newSelectedNodeOverlayItems);
                    if (_lastRun is not null)
                    {
                        BuildFinalOverlayFromRunWithConfig(_lastRun, newSelectedNodeOverlayItems);
                    }
                }
                SelectedNodeOverlayItems = newSelectedNodeOverlayItems;
                // Node ImageSource không phải BlobDetection => không cần preview nhị phân (tránh cấp phát Mat vô ích).
                BlobThresholdPreviewImage = null;
                return;
            }

            var snapForNode = snap ?? new Mat();
            if (IsMultiCameraJob)
            {
                var owningSource = ResolveOwningImageSourceForNode(SelectedNode);
                if (owningSource is not null)
                {
                    var branchLoaded = LoadImageFromSourceForPreview(owningSource);
                    if (branchLoaded is not null && !branchLoaded.IsDisposed && !branchLoaded.Empty())
                    {
                        try
                        {
                            snapForNode = OwnForPass(PrepareDisplayImageForSharedContext(branchLoaded, owningSource));
                        }
                        finally
                        {
                            branchLoaded.Dispose();
                        }
                    }
                    else
                    {
                        branchLoaded?.Dispose();
                    }
                }
            }

            if (string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsRunningFolderFlow)
                {
                    using var processedSel = RenderSelectedNodePreviewMatWithHistogram(snapForNode, SelectedNode, out var histBins);
                    SelectedNodePreviewImage = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                    if (histBins != null)
                    {
                        BinaryThresholdHistogramBins = histBins;
                    }
                }
                else
                {
                    using var processedSel = RenderSelectedNodePreviewMat(snapForNode, SelectedNode);
                    SelectedNodePreviewImage = processedSel.Empty() ? null : processedSel.ToBitmapSourceForDisplay();
                }
            }
            else if (string.Equals(SelectedNode.Type, "Crop", StringComparison.OrdinalIgnoreCase) ||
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
                    SelectedNodePreviewImage = IsMultiCameraJob ? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay()) : (_cachedFinalPreviewImage ?? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay()));
                }
            }
            else
            {
                SelectedNodePreviewImage = IsMultiCameraJob ? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay()) : (_cachedFinalPreviewImage ?? (snapForNode.Empty() ? null : snapForNode.ToBitmapSourceForDisplay()));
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

    }
}
