using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.Services.MultiCamera;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolGraphGroupBoxViewModel : ObservableObject
    {
        [ObservableProperty] private string _groupId = string.Empty;
        [ObservableProperty] private string _title = string.Empty;
        [ObservableProperty] private string _accentColor = "#3B82F6";
        [ObservableProperty] private double _x;
        [ObservableProperty] private double _y;
        [ObservableProperty] private double _width = 600;
        [ObservableProperty] private double _height = 220;
        [ObservableProperty] private bool _isCollapsed;
    }

    public sealed partial class CameraPreviewTileViewModel : ObservableObject
    {
        [ObservableProperty] private string _cameraKey = string.Empty;
        [ObservableProperty] private string _cameraSlotId = string.Empty;
        [ObservableProperty] private string _accentHex = "#3B82F6";
        [ObservableProperty] private BitmapSource? _previewBitmap;
        [ObservableProperty] private List<VisionInspectionApp.UI.Controls.OverlayItem> _overlayItems = new();
        [ObservableProperty] private int _originalImageWidth;
        [ObservableProperty] private int _originalImageHeight;
        [ObservableProperty] private bool _isPass = true;
        [ObservableProperty] private bool _hasResult;
        [ObservableProperty] private string _statusText = "IDLE";
        [ObservableProperty] private double _processingMs;
        [ObservableProperty] private bool _isSelected;
        [ObservableProperty] private bool _isProxy;
    }

    public sealed partial class BranchFilterOptionViewModel : ObservableObject
    {
        [ObservableProperty] private string _filterKey = "ALL";
        [ObservableProperty] private string _displayName = "Tất cả";
        [ObservableProperty] private string _accentHex = "#64748B";
        [ObservableProperty] private bool _isActive;
    }

    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public ObservableCollection<ToolGraphGroupBoxViewModel> GraphGroupBoxes { get; } = new();
        public ObservableCollection<BranchFilterOptionViewModel> AvailableBranchFilters { get; } = new();
        public ObservableCollection<CameraPreviewTileViewModel> MultiCameraPreviewTiles { get; } = new();

        private MultiCameraManager? _multiCameraManager;
        public MultiCameraManager MultiCameraManager => _multiCameraManager ??= new MultiCameraManager();

        /// <summary>
        /// Thực thi kiểm tra 1 gói ảnh Multi-Camera đồng bộ và luôn giải phóng Mat 25MP trong finally.
        /// </summary>
        public (InspectionResult Result, PlcHandshakeOutcome HandshakeOutcome) ExecuteMultiCameraBundleInspection(
            MultiCameraFrameBundle bundle,
            VisionConfig config,
            InspectionExecutionOptions? options = null,
            CancellationToken ct = default)
        {
            if (bundle == null) throw new ArgumentNullException(nameof(bundle));
            if (config == null) throw new ArgumentNullException(nameof(config));

            try
            {
                var result = (_inspectionService is InspectionService concrete)
                    ? concrete.Inspect(bundle.FramesByCamera, config, null, options, ct)
                    : new InspectionResult { Pass = false };
                var outcome = BuildPlcHandshakeOutcome(result);
                return (result, outcome);
            }
            finally
            {
                bundle.Dispose();
            }
        }

        /// <summary>
        /// Chính sách giữ ảnh 20-slot tối ưu RAM cho 2×25MP:
        /// chỉ giữ full-res khi sản phẩm NG VÀ chính camera đó bị NG; các trường hợp còn lại giữ proxy 640×360.
        /// </summary>
        public static bool ShouldKeepFullResSnapshot(bool overallPass, bool cameraPass)
            => !overallPass && !cameraPass;

        [ObservableProperty]
        private string _activeBranchFilter = "ALL";

        [ObservableProperty]
        private PreviewLayoutMode _previewLayoutMode = PreviewLayoutMode.Single;

        [ObservableProperty]
        private string _crossCameraWarningBanner = string.Empty;

        [ObservableProperty]
        private bool _hasCrossCameraWarnings;

        public bool IsMultiCameraJob => _config?.IsMultiCameraJob == true;

        public bool IsSinglePreviewLayout => !IsMultiCameraJob || PreviewLayoutMode == PreviewLayoutMode.Single;
        public bool IsGrid1x2PreviewLayout => IsMultiCameraJob && PreviewLayoutMode == PreviewLayoutMode.Grid1x2;
        public bool IsGrid2x2PreviewLayout => IsMultiCameraJob && PreviewLayoutMode == PreviewLayoutMode.Grid2x2;

        public int PreviewGridColumns => PreviewLayoutMode switch
        {
            PreviewLayoutMode.Grid1x2 => 1,
            PreviewLayoutMode.Grid2x2 => 2,
            _ => 1
        };

        public IReadOnlyList<MasterJudgeMode> AvailableMasterJudgeModes { get; } = Enum.GetValues<MasterJudgeMode>();
        public IReadOnlyList<MultiCameraSyncMode> AvailableMultiCameraSyncModes { get; } = Enum.GetValues<MultiCameraSyncMode>();

        partial void OnPreviewLayoutModeChanged(PreviewLayoutMode value)
        {
            OnPropertyChanged(nameof(IsSinglePreviewLayout));
            OnPropertyChanged(nameof(IsGrid1x2PreviewLayout));
            OnPropertyChanged(nameof(IsGrid2x2PreviewLayout));
            OnPropertyChanged(nameof(PreviewGridColumns));
        }

        [RelayCommand]
        private void SetPreviewLayout(string? mode)
        {
            if (Enum.TryParse<PreviewLayoutMode>(mode, ignoreCase: true, out var parsed))
            {
                PreviewLayoutMode = parsed;
                if (IsMultiCameraJob && parsed != PreviewLayoutMode.Single)
                {
                    RefreshMultiCameraPreviewTiles();
                }
                RequestAutoFitImagePreview?.Invoke();
            }
        }

        [RelayCommand]
        private void FocusCameraTile(CameraPreviewTileViewModel? tile)
        {
            if (tile == null) return;
            foreach (var t in MultiCameraPreviewTiles)
            {
                t.IsSelected = ReferenceEquals(t, tile);
            }
            var srcNode = Nodes.FirstOrDefault(n =>
                string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(n.RefName, tile.CameraKey, StringComparison.OrdinalIgnoreCase));
            if (srcNode != null)
            {
                SelectedNode = srcNode;
            }
            if (tile.PreviewBitmap != null)
            {
                SelectedNodePreviewImage = tile.PreviewBitmap;
            }
            PreviewLayoutMode = PreviewLayoutMode.Single;
        }

        /// <summary>
        /// Tìm ImageSource sở hữu node đang chọn trên Graph (dùng cho Preview độc lập từng camera).
        /// </summary>
        public ImageSourceDefinition? ResolveOwningImageSourceForNode(ToolGraphNodeViewModel? node)
        {
            if (_config == null || node == null) return null;
            if (string.Equals(node.Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
            {
                return _config.ImageSources?.FirstOrDefault(s =>
                    s != null && string.Equals(s.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
            }
            if (string.Equals(node.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(node.Type, "OutputImage", StringComparison.OrdinalIgnoreCase))
            {
                var ioDef = _config.ImageOutputs?.FirstOrDefault(x =>
                    x != null && string.Equals(x.Name, node.RefName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(ioDef?.InputNodeName))
                {
                    var inputNode = Nodes.FirstOrDefault(n =>
                        !ReferenceEquals(n, node) &&
                        string.Equals(n.RefName, ioDef!.InputNodeName, StringComparison.OrdinalIgnoreCase));
                    if (inputNode != null)
                    {
                        var fromInput = ResolveOwningImageSourceForNode(inputNode);
                        if (fromInput != null)
                        {
                            return fromInput;
                        }
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(node.BranchId) ||
                string.Equals(node.BranchId, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase))
            {
                RefreshGraphBranchMetadata();
            }
            if (string.IsNullOrWhiteSpace(node.BranchId) ||
                string.Equals(node.BranchId, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return _config.ImageSources?.FirstOrDefault(s =>
                s != null && string.Equals(s.Name, node.BranchId, StringComparison.OrdinalIgnoreCase));
        }

        private void AddBranchScopedOverlays(string? branchSourceName, Mat? branchImage, List<VisionInspectionApp.UI.Controls.OverlayItem> dst, bool includeLiveDesignFallback)
        {
            if (_config is null || string.IsNullOrWhiteSpace(branchSourceName))
            {
                return;
            }

            bool needsMetadata = Nodes.Any(n =>
                n != null &&
                !string.Equals(n.Type, "MasterJudge", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(n.BranchId));
            if (needsMetadata)
            {
                RefreshGraphBranchMetadata();
            }

            bool hasBranchImage = branchImage is not null && !branchImage.IsDisposed && !branchImage.Empty();
            foreach (var n in Nodes)
            {
                if (n is null) continue;
                if (string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Type, "OutputImage", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Type, "ResultView", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.Type, "MasterJudge", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!string.Equals(n.BranchId, branchSourceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_lastRun is not null)
                {
                    AddConfigRoisForNode(n, dst);
                    BuildOverlayForNodeFromRunWithConfig(n, _lastRun, dst);
                }
                else if (includeLiveDesignFallback && hasBranchImage)
                {
                    BuildOverlayForNode(n, branchImage!, dst);
                }
                else
                {
                    AddConfigRoisForNode(n, dst);
                }
            }
        }

        public static bool IsOriginNodeType(string? nodeType)
            => string.Equals(nodeType, "Origin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nodeType, "BranchOrigin", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Phân giải đúng PointDefinition của node Origin đang thao tác (hỗ trợ cả Origin singleton cũ 1-cam
        /// và danh sách Origins độc lập theo từng nhánh camera khi Multi-Camera).
        /// </summary>
        public PointDefinition? ResolveOriginDef(string? refName, bool createIfMissing = false)
        {
            if (_config == null) return null;
            _config.Origins ??= new List<PointDefinition>();

            if (!string.IsNullOrWhiteSpace(refName))
            {
                var inList = _config.Origins.FirstOrDefault(o =>
                    o != null && string.Equals(o.Name, refName, StringComparison.OrdinalIgnoreCase));
                if (inList != null) return inList;

                if (_config.Origin != null &&
                    (string.Equals(_config.Origin.Name, refName, StringComparison.OrdinalIgnoreCase) ||
                     (string.IsNullOrWhiteSpace(_config.Origin.Name) && string.Equals(refName, "Origin", StringComparison.OrdinalIgnoreCase))))
                {
                    return _config.Origin;
                }
            }

            // Fallback tương thích ngược cho job 1 camera (<= 1 node Origin trên canvas)
            int originNodeCount = Nodes.Count(n => IsOriginNodeType(n.Type));
            if (string.IsNullOrWhiteSpace(refName) || (originNodeCount <= 1 && _config.Origins.Count == 0))
            {
                return _config.Origin;
            }

            if (createIfMissing)
            {
                var created = new PointDefinition { Name = refName };
                _config.Origins.Add(created);
                return created;
            }

            return null;
        }

        public PointDefinition? SelectedOriginDef(bool createIfMissing = false)
        {
            if (_config == null) return null;
            if (SelectedNode != null && IsOriginNodeType(SelectedNode.Type))
            {
                return ResolveOriginDef(SelectedNode.RefName, createIfMissing) ?? _config.Origin;
            }
            return _config.Origin;
        }

        public static string BuildOriginTemplateFileName(PointDefinition? originDef, VisionConfig? config)
        {
            if (originDef == null ||
                ReferenceEquals(originDef, config?.Origin) ||
                string.IsNullOrWhiteSpace(originDef.Name) ||
                string.Equals(originDef.Name, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                return "origin.png";
            }

            string safe = MultiCameraPalette.SanitizeCameraFolderName(originDef.Name).ToLowerInvariant();
            return $"origin_{safe}.png";
        }

        /// <summary>
        /// Phân giải cặp (OriginDefinition, PointMatchResult) tương ứng đúng nhánh camera của node đang xét.
        /// Với job 1 camera, fallback về _config.Origin và run.Origin để giữ tương thích ngược.
        /// </summary>
        public (PointDefinition? OriginDef, PointMatchResult? OriginMatch) ResolveBranchOriginAndMatch(
            ToolGraphNodeViewModel? node,
            InspectionResult? run)
        {
            if (_config == null)
            {
                return (null, null);
            }

            if (node != null && IsOriginNodeType(node.Type))
            {
                var def = ResolveOriginDef(node.RefName) ?? _config.Origin;
                var match = run?.GetOriginResult(node.RefName);
                return (def, match);
            }

            if (node != null && IsMultiCameraJob)
            {
                var branchName = ResolveOwningImageSourceForNode(node)?.Name;
                if (!string.IsNullOrWhiteSpace(branchName))
                {
                    var branchOriginNode = Nodes.FirstOrDefault(n =>
                        IsOriginNodeType(n.Type) &&
                        string.Equals(n.BranchId, branchName, StringComparison.OrdinalIgnoreCase));
                    if (branchOriginNode != null)
                    {
                        var def = ResolveOriginDef(branchOriginNode.RefName);
                        var match = run?.GetOriginResult(branchOriginNode.RefName);
                        return (def, match);
                    }
                }
            }

            return (_config.Origin, run?.Origin);
        }

        /// <summary>
        /// Lấy snapshot ảnh làm việc (đã Undistort 1x) ĐÚNG theo nhánh ImageSource sở hữu node.
        /// Với job Multi-Camera, TUYỆT ĐỐI không fallback sang _sharedImage của camera khác.
        /// </summary>
        public Mat GetWorkingImageSnapshotForNode(ToolGraphNodeViewModel? node)
        {
            if (IsMultiCameraJob && node != null)
            {
                var owningSource = ResolveOwningImageSourceForNode(node);
                if (owningSource != null)
                {
                    using var loaded = LoadImageFromSourceForPreview(owningSource);
                    if (loaded != null && !loaded.IsDisposed && !loaded.Empty())
                    {
                        return PrepareDisplayImageForSharedContext(loaded, owningSource);
                    }
                    return new Mat();
                }
            }

            return GetCurrentWorkingImageSnapshot();
        }

        /// <summary>
        /// Cập nhật ảnh thu nhỏ (tối đa 1280px cạnh dài) lên đúng tile của camera trong lưới 1x2 / 2x2.
        /// Thread-safe: tự chuyển sang UI Dispatcher nếu cần.
        /// </summary>
        public void UpdateMultiCameraTileFromMat(string? cameraKey, Mat? rawMat, ImageSourceDefinition? sourceDef = null)
        {
            if (string.IsNullOrWhiteSpace(cameraKey) || rawMat == null || rawMat.IsDisposed || rawMat.Empty())
                return;

            BitmapSource? bmp = null;
            int origW = 0;
            int origH = 0;
            try
            {
                using var display = sourceDef != null ? PrepareDisplayImageForSharedContext(rawMat, sourceDef) : rawMat.Clone();
                if (display.Empty()) return;

                origW = display.Width;
                origH = display.Height;

                const int maxTileEdge = 1280;
                if (!IsOriginalQualityPreview && (display.Width > maxTileEdge || display.Height > maxTileEdge))
                {
                    double scale = Math.Min(maxTileEdge / (double)display.Width, maxTileEdge / (double)display.Height);
                    int tw = Math.Max(1, (int)Math.Round(display.Width * scale));
                    int th = Math.Max(1, (int)Math.Round(display.Height * scale));
                    using var resized = new Mat();
                    Cv2.Resize(display, resized, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
                    bmp = resized.ToBitmapSourceForDisplay();
                    if (bmp != null && (bmp.PixelWidth != origW || bmp.PixelHeight != origH))
                    {
                        bmp.RegisterDisplaySourcePixelSize(origW, origH);
                    }
                }
                else
                {
                    bmp = display.ToBitmapSourceForDisplay(forceOriginalQuality: IsOriginalQualityPreview);
                    if (bmp != null && (bmp.PixelWidth != origW || bmp.PixelHeight != origH))
                    {
                        bmp.RegisterDisplaySourcePixelSize(origW, origH);
                    }
                }

                if (bmp != null && bmp.CanFreeze && !bmp.IsFrozen)
                {
                    bmp.Freeze();
                }
            }
            catch
            {
                return;
            }

            if (bmp == null) return;

            void Apply()
            {
                var tile = MultiCameraPreviewTiles.FirstOrDefault(t =>
                    string.Equals(t.CameraKey, cameraKey, StringComparison.OrdinalIgnoreCase));
                if (tile == null)
                {
                    RefreshGraphBranchMetadata();
                    tile = MultiCameraPreviewTiles.FirstOrDefault(t =>
                        string.Equals(t.CameraKey, cameraKey, StringComparison.OrdinalIgnoreCase));
                }
                if (tile == null) return;
                tile.OriginalImageWidth = origW;
                tile.OriginalImageHeight = origH;
                tile.PreviewBitmap = bmp;
                if (!tile.HasResult)
                {
                    tile.StatusText = sourceDef?.SourceType == ImageSourceType.Camera ? "CAMERA LIVE" : "READY";
                }
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke((Action)Apply);
            }
            else
            {
                Apply();
            }
        }

        private bool _isRefreshingMultiCamTiles;

        /// <summary>
        /// Nạp lại ảnh cho toàn bộ tile trong lưới Multi-Camera (1x2 / 2x2) từ cache/nguồn riêng từng camera.
        /// </summary>
        public void RefreshMultiCameraPreviewTiles()
        {
            if (_isRefreshingMultiCamTiles || _config == null || !_config.IsMultiCameraJob || IsViewingHistoricalRecentPart)
                return;

            _isRefreshingMultiCamTiles = true;
            try
            {
                var enabledSources = (_config.ImageSources ?? new List<ImageSourceDefinition>())
                    .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
                    .ToList();
                if (MultiCameraPreviewTiles.Count != enabledSources.Count)
                {
                    var accentByBranch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var slotByBranch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < enabledSources.Count; i++)
                    {
                        var s = enabledSources[i];
                        accentByBranch[s.Name] = string.IsNullOrWhiteSpace(s.BranchAccentColor) ? MultiCameraPalette.GetAccentColor(i) : s.BranchAccentColor;
                        slotByBranch[s.Name] = string.IsNullOrWhiteSpace(s.CameraSlotId) ? $"CAM{i + 1}" : s.CameraSlotId;
                    }
                    SyncPreviewTiles(enabledSources, slotByBranch, accentByBranch);
                }

                foreach (var src in enabledSources)
                {
                    var tile = MultiCameraPreviewTiles.FirstOrDefault(t =>
                        string.Equals(t.CameraKey, src.Name, StringComparison.OrdinalIgnoreCase));
                    if (tile == null) continue;

                    using var loaded = LoadImageFromSourceForPreview(src);
                    if (loaded != null && !loaded.IsDisposed && !loaded.Empty())
                    {
                        UpdateMultiCameraTileFromMat(src.Name, loaded, src);
                        if (_lastRun == null)
                        {
                            if (ShowRoisInSelectedPreview)
                            {
                                var designOverlays = new List<VisionInspectionApp.UI.Controls.OverlayItem>();
                                AddBranchScopedOverlays(tile.CameraKey, loaded, designOverlays, includeLiveDesignFallback: false);
                                tile.OverlayItems = designOverlays;
                            }
                            else
                            {
                                tile.OverlayItems = new List<VisionInspectionApp.UI.Controls.OverlayItem>();
                            }
                        }
                    }
                    else if (tile.PreviewBitmap == null)
                    {
                        tile.StatusText = src.SourceType == ImageSourceType.Camera || src.SourceType == ImageSourceType.AndroidCamera
                            ? "Đang chụp..."
                            : "Chưa có ảnh";
                    }
                }

                if (_lastRun != null)
                {
                    UpdateMultiCameraPreviewTilesFromResult(_lastRun);
                }
            }
            finally
            {
                _isRefreshingMultiCamTiles = false;
            }
        }

        /// <summary>
        /// Thực thi Run Flow (Chạy 1 lần) cho Job nhiều camera: lấy ảnh riêng cho từng ImageSource,
        /// chạy InspectionService.Inspect đa nhánh, cập nhật lưới Preview 1x2/2x2 và gửi PLC per-camera.
        /// </summary>
        private async Task RunFlowMultiCameraAsync()
        {
            if (_config == null) return;
            var enabledSources = (_config.ImageSources ?? new List<ImageSourceDefinition>())
                .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
                .ToList();

            var framesBySource = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var src in enabledSources)
                {
                    Mat? frame = null;
                    try
                    {
                        if (src.SourceType == ImageSourceType.Camera)
                        {
                            frame = await _cameraService.CaptureSnapshotAsync(
                                src.CameraIndex,
                                string.IsNullOrWhiteSpace(src.RtspUrl) ? null : src.RtspUrl);
                            if (frame != null && !frame.IsDisposed && !frame.Empty())
                            {
                                SetImageSourceCache(src.Name, "camera", frame);
                            }
                        }
                        else if (src.SourceType == ImageSourceType.AndroidCamera)
                        {
                            frame = await CaptureAndroidCameraSnapshotAsync(src);
                            if (frame != null && !frame.IsDisposed && !frame.Empty())
                            {
                                SetImageSourceCache(src.Name, "android_camera", frame);
                            }
                        }
                        else
                        {
                            frame = LoadImageFromSourceForPreview(src);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[RunFlowMultiCam] Error loading '{src.Name}': {ex.Message}");
                    }

                    if (frame != null && !frame.IsDisposed && !frame.Empty())
                    {
                        framesBySource[src.Name] = frame;
                        UpdateMultiCameraTileFromMat(src.Name, frame, src);
                    }
                    else
                    {
                        frame?.Dispose();
                    }
                }

                if (framesBySource.Count == 0)
                {
                    _lastRun = null;
                    _lastRunError = "Không thể lấy ảnh từ bất kỳ nguồn ImageSource nào trong Job Multi-Camera.";
                    UpdateNodeExecutionTimes();
                    RefreshPreviews();
                    return;
                }

                SyncToolGraphToConfig();
                EnsureTemplatePathsAbsolute(_config);

                var configCopy = _config;
                InspectionResult? inspectionResult = null;
                try
                {
                    _lastRunError = null;
                    EnsureInspectionLogSession();
                    var singleRunOptions = new InspectionExecutionOptions
                    {
                        SessionContext = GetCurrentImageOutputSessionContext()
                    };
                    inspectionResult = await Task.Run(() =>
                        (_inspectionService is InspectionService concrete)
                            ? concrete.Inspect(framesBySource, configCopy, _dbManagerService, singleRunOptions)
                            : new InspectionResult { Pass = false });
                }
                catch (Exception ex)
                {
                    inspectionResult = null;
                    _lastRunError = "Lỗi khi chạy Flow Multi-Camera: " + ex.Message;
                }

                _lastRun = inspectionResult;
                if (inspectionResult != null)
                {
                    UpdateMultiCameraPreviewTilesFromResult(inspectionResult);
                    var firstFrame = framesBySource.Values.FirstOrDefault();
                    PublishInspectionResult(inspectionResult, firstFrame, null, framesBySource);
                    if (ShouldSendHandshakeForCurrentRun())
                    {
                        _ = _handshakeStateMachine.CompleteHandshakeAsync(BuildPlcHandshakeOutcome(inspectionResult));
                    }
                }

                UpdateNodeExecutionTimes();
                if (ReferenceEquals(LastResult, _lastRun))
                {
                    RefreshInspectionDashboard(_lastRun);
                }
                RefreshPreviewsNow();
                RaiseToolPropertyPanelsChanged();
                OnPropertyChanged(nameof(PixelsPerMm));
                LastResult = _lastRun;
            }
            finally
            {
                foreach (var m in framesBySource.Values)
                {
                    try { m?.Dispose(); } catch { }
                }
                framesBySource.Clear();
            }
        }

        /// <summary>
        /// Chạy liên tục cho Job Multi-Camera: lấy đồng thời ảnh từng nguồn, chạy Inspect đa nhánh,
        /// đẩy đủ ảnh từng camera vào thanh 20 nấc và cập nhật lưới 1x2 / 2x2 kèm overlay kết quả.
        /// </summary>
        private void StartMultiCameraContinuousFlow()
        {
            if (_config == null) return;
            StopContinuousFlow();

            var enabledSources = (_config.ImageSources ?? new List<ImageSourceDefinition>())
                .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
                .ToList();
            if (enabledSources.Count == 0)
            {
                StatusBarText = "Không có ImageSource nào đang bật cho chế độ Multi-Camera.";
                return;
            }

            long myGen = Interlocked.Increment(ref _continuousStartGeneration);
            _folderFlowCts = new CancellationTokenSource();
            var token = _folderFlowCts.Token;
            IsRunningFolderFlow = true;
            _continuousStopwatch.Restart();
            StartPlcSessionTiming();
            _continuousStatsTimer?.Start();
            ResetContinuousCounters();
            _droppedContinuousFramesCount = 0;
            UpdateContinuousStats();
            EnsureInspectionLogSession();

            SyncToolGraphToConfig();
            EnsureTemplatePathsAbsolute(_config);

            var configCopy = _config;
            var folderFilesBySource = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var folderIndexBySource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in enabledSources.Where(s => s.SourceType == ImageSourceType.Folder && !string.IsNullOrWhiteSpace(s.FolderPath) && System.IO.Directory.Exists(s.FolderPath)))
            {
                var files = System.IO.Directory.GetFiles(src.FolderPath, "*.*", System.IO.SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f).ToArray();
                folderFilesBySource[src.Name] = files;
                folderIndexBySource[src.Name] = 0;
            }

            int intervalMs = enabledSources
                .Select(s => s.FolderIntervalMs)
                .Where(ms => ms > 0)
                .DefaultIfEmpty(100)
                .Min();

            StatusBarText = $"Đang chạy liên tục Multi-Camera ({enabledSources.Count} nguồn • chu kỳ {intervalMs} ms)...";

            _ = Task.Run(async () =>
            {
                var uiThrottleSw = System.Diagnostics.Stopwatch.StartNew();
                int uiRenderInFlight = 0;
                try
                {
                    // Đảm bảo SetReadyAsync() (ghi Idle) hoàn tất TRƯỚC khi chạy lượt kiểm tra đầu tiên
                    await PrepareHandshakeForContinuousStartAsync(myGen, token).ConfigureAwait(false);
                    while (!token.IsCancellationRequested && IsRunningFolderFlow)
                    {
                        var cycleSw = System.Diagnostics.Stopwatch.StartNew();
                        var framesBySource = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            foreach (var src in enabledSources)
                            {
                                if (token.IsCancellationRequested) break;
                                Mat? frame = null;
                                try
                                {
                                    if (src.SourceType == ImageSourceType.Camera)
                                    {
                                        frame = await _cameraService.CaptureSnapshotAsync(
                                            src.CameraIndex,
                                            string.IsNullOrWhiteSpace(src.RtspUrl) ? null : src.RtspUrl).ConfigureAwait(false);
                                        if (frame != null && !frame.IsDisposed && !frame.Empty())
                                        {
                                            SetImageSourceCache(src.Name, "camera", frame);
                                        }
                                    }
                                    else if (src.SourceType == ImageSourceType.AndroidCamera)
                                    {
                                        frame = await CaptureAndroidCameraSnapshotAsync(src).ConfigureAwait(false);
                                        if (frame != null && !frame.IsDisposed && !frame.Empty())
                                        {
                                            SetImageSourceCache(src.Name, "android_camera", frame);
                                        }
                                    }
                                    else if (src.SourceType == ImageSourceType.Folder &&
                                             folderFilesBySource.TryGetValue(src.Name, out var files) &&
                                             files.Length > 0)
                                    {
                                        int idx = folderIndexBySource[src.Name] % files.Length;
                                        folderIndexBySource[src.Name] = idx + 1;
                                        var mat = Cv2.ImRead(files[idx]);
                                        if (mat != null && !mat.IsDisposed && !mat.Empty())
                                        {
                                            frame = mat;
                                            SetImageSourceCache(src.Name, files[idx], mat);
                                        }
                                        else
                                        {
                                            mat?.Dispose();
                                        }
                                    }
                                    else
                                    {
                                        frame = LoadImageFromSourceForPreview(src);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"[MultiCamContinuous] Error capturing '{src.Name}': {ex.Message}");
                                }

                                if (frame != null && !frame.IsDisposed && !frame.Empty())
                                {
                                    framesBySource[src.Name] = frame;
                                }
                                else
                                {
                                    frame?.Dispose();
                                }
                            }

                            if (token.IsCancellationRequested || !IsRunningFolderFlow) break;
                            if (framesBySource.Count == 0)
                            {
                                await Task.Delay(Math.Max(50, intervalMs), token).ConfigureAwait(false);
                                continue;
                            }

                            var opts = new InspectionExecutionOptions
                            {
                                CaptureDebugImages = false,
                                SessionContextProvider = GetCurrentImageOutputSessionContext
                            };

                            InspectionResult inspectionResult;
                            try
                            {
                                inspectionResult = (_inspectionService is InspectionService concrete)
                                    ? concrete.Inspect(framesBySource, configCopy, _dbManagerService, opts, token)
                                    : new InspectionResult { Pass = false };
                            }
                            catch (Exception ex)
                            {
                                _lastRunError = "Lỗi khi chạy liên tục Multi-Camera: " + ex.Message;
                                inspectionResult = new InspectionResult { Pass = false };
                            }

                            if (token.IsCancellationRequested || !IsRunningFolderFlow) break;

                            var firstFrame = framesBySource.Values.FirstOrDefault();
                            lock (_continuousCommitResetLock)
                            {
                                if (!IsRunningFolderFlow || token.IsCancellationRequested) break;
                                PublishInspectionResult(inspectionResult, firstFrame, null, framesBySource);
                                if (_handshakeStateMachine != null && _handshakeStateMachine.IsEnabled)
                                {
                                    _ = _handshakeStateMachine.CompleteHandshakeAsync(BuildPlcHandshakeOutcome(inspectionResult), token);
                                }
                            }

                            RecordContinuousPartCompleted(inspectionResult, updateStatsNow: true);

                            bool shouldRenderUi = !inspectionResult.Pass || uiThrottleSw.ElapsedMilliseconds >= 120;
                            if (shouldRenderUi && Interlocked.CompareExchange(ref uiRenderInFlight, 1, 0) == 0)
                            {
                                uiThrottleSw.Restart();
                                bool renderCanvasNow = EnableCanvasRendering;
                                var snapshotFrames = new List<(string Key, Mat Mat, ImageSourceDefinition? Def)>();
                                if (renderCanvasNow)
                                {
                                    foreach (var kv in framesBySource)
                                    {
                                        var def = enabledSources.FirstOrDefault(s => string.Equals(s.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                                        if (kv.Value != null && !kv.Value.IsDisposed && !kv.Value.Empty())
                                        {
                                            snapshotFrames.Add((kv.Key, kv.Value.Clone(), def));
                                        }
                                    }
                                }

                                void UpdateUi()
                                {
                                    try
                                    {
                                        _lastRun = inspectionResult;
                                        if (renderCanvasNow)
                                        {
                                            foreach (var sf in snapshotFrames)
                                            {
                                                UpdateMultiCameraTileFromMat(sf.Key, sf.Mat, sf.Def);
                                            }
                                            UpdateMultiCameraPreviewTilesFromResult(inspectionResult);
                                            if (ReferenceEquals(LastResult, _lastRun))
                                            {
                                                RefreshInspectionDashboard(_lastRun);
                                            }
                                            LastResult = _lastRun;
                                            UpdateNodeExecutionTimes();
                                            RefreshPreviews();
                                        }
                                        else
                                        {
                                            ApplyContinuousNoRenderPreview();
                                            if (ReferenceEquals(LastResult, _lastRun))
                                            {
                                                RefreshInspectionDashboard(_lastRun);
                                            }
                                            LastResult = _lastRun;
                                            UpdateNodeExecutionTimes();
                                        }
                                    }
                                    finally
                                    {
                                        foreach (var sf in snapshotFrames)
                                        {
                                            try { sf.Mat?.Dispose(); } catch { }
                                        }
                                        Interlocked.Exchange(ref uiRenderInFlight, 0);
                                    }
                                }

                                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                                if (dispatcher != null)
                                {
                                    try
                                    {
                                        _ = dispatcher.BeginInvoke((Action)UpdateUi, System.Windows.Threading.DispatcherPriority.Background);
                                    }
                                    catch
                                    {
                                        foreach (var sf in snapshotFrames)
                                        {
                                            try { sf.Mat?.Dispose(); } catch { }
                                        }
                                        Interlocked.Exchange(ref uiRenderInFlight, 0);
                                    }
                                }
                                else
                                {
                                    UpdateUi();
                                }
                            }
                        }
                        finally
                        {
                            foreach (var m in framesBySource.Values)
                            {
                                try { m?.Dispose(); } catch { }
                            }
                            framesBySource.Clear();
                        }

                        int waitMs = Math.Max(0, intervalMs - (int)cycleSw.ElapsedMilliseconds);
                        if (waitMs > 0)
                        {
                            await Task.Delay(waitMs, token).ConfigureAwait(false);
                        }
                        else
                        {
                            await Task.Yield();
                        }
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher != null)
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            IsRunningFolderFlow = false;
                            UpdateContinuousStats();
                        });
                    }
                    else
                    {
                        IsRunningFolderFlow = false;
                        UpdateContinuousStats();
                    }
                }
            }, token);
        }

        /// <summary>
        /// Tạo payload PlcHandshakeOutcome (Master + từng camera) để gửi Bit/Int16 đồng bộ (Data-Before-Strobe).
        /// </summary>
        public static PlcHandshakeOutcome BuildPlcHandshakeOutcome(InspectionResult result)
        {
            if (result == null) return PlcHandshakeOutcome.FromSingle(false);
            if (result.BranchResults == null || result.BranchResults.Count == 0)
            {
                return PlcHandshakeOutcome.FromSingle(result.Pass);
            }

            var camPassMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            int idx = 1;
            foreach (var kv in result.BranchResults)
            {
                camPassMap[kv.Key] = kv.Value.IsPass;
                if (!string.IsNullOrWhiteSpace(kv.Value.CameraSlotId))
                {
                    camPassMap[kv.Value.CameraSlotId] = kv.Value.IsPass;
                }
                // Tự động bổ sung alias chuẩn để khớp với cấu hình mặc định trong bảng Handshake ("Camera 1" / "CAM1" / "ImageSource1")
                camPassMap.TryAdd($"Camera {idx}", kv.Value.IsPass);
                camPassMap.TryAdd($"Camera{idx}", kv.Value.IsPass);
                camPassMap.TryAdd($"CAM{idx}", kv.Value.IsPass);
                camPassMap.TryAdd($"ImageSource{idx}", kv.Value.IsPass);
                idx++;
            }

            short? overallCodeOverride = result.MasterJudge?.PlcNumericCode;
            return PlcHandshakeOutcome.FromMulti(result.Pass, overallCodeOverride, camPassMap);
        }

        /// <summary>
        /// Cập nhật trạng thái OK/NG và thời gian xử lý lên từng tile Preview của Multi-Camera.
        /// </summary>
        public void UpdateMultiCameraPreviewTilesFromResult(InspectionResult? result)
        {
            if (result == null || MultiCameraPreviewTiles.Count == 0) return;
            foreach (var tile in MultiCameraPreviewTiles)
            {
                if (result.BranchResults.TryGetValue(tile.CameraKey, out var br))
                {
                    tile.HasResult = true;
                    tile.IsPass = br.IsPass;
                    tile.ProcessingMs = br.ProcessingTimeMs;
                    tile.StatusText = br.IsSyncTimeout
                        ? "TIMEOUT"
                        : (br.IsPass ? $"OK ({br.ProcessingTimeMs:0}ms)" : $"NG ({br.ProcessingTimeMs:0}ms)");
                }

                if (ShowResultOverlay)
                {
                    int w = tile.OriginalImageWidth > 0 ? tile.OriginalImageWidth : (tile.PreviewBitmap?.PixelWidth ?? 0);
                    int h = tile.OriginalImageHeight > 0 ? tile.OriginalImageHeight : (tile.PreviewBitmap?.PixelHeight ?? 0);
                    tile.OverlayItems = RecentSlotOverlayBuilder.BuildForBranch(result, _config, tile.CameraKey, w, h);
                }
                else
                {
                    tile.OverlayItems = new List<VisionInspectionApp.UI.Controls.OverlayItem>();
                }
            }
        }

        [RelayCommand]
        private void SelectBranchFilter(string? branchKey)
        {
            ActiveBranchFilter = string.IsNullOrWhiteSpace(branchKey) ? "ALL" : branchKey;
            ApplyBranchFilterToNodes();
        }

        public void ApplyBranchFilterToNodes()
        {
            bool showAll = string.IsNullOrWhiteSpace(ActiveBranchFilter) ||
                           string.Equals(ActiveBranchFilter, "ALL", StringComparison.OrdinalIgnoreCase);

            foreach (var opt in AvailableBranchFilters)
            {
                opt.IsActive = string.Equals(opt.FilterKey, ActiveBranchFilter, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var node in Nodes)
            {
                if (showAll)
                {
                    node.IsVisibleInBranchFilter = true;
                }
                else
                {
                    node.IsVisibleInBranchFilter =
                        string.Equals(node.BranchId, ActiveBranchFilter, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(node.BranchId, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        /// <summary>
        /// Phân giải lại sở hữu nhánh Camera cho toàn bộ node trên Graph Canvas, cập nhật badge màu,
        /// danh sách bộ lọc nhánh, tile preview và cảnh báo nối chéo pixel.
        /// </summary>
        public void RefreshGraphBranchMetadata()
        {
            OnPropertyChanged(nameof(IsMultiCameraJob));
            OnPropertyChanged(nameof(IsSinglePreviewLayout));
            OnPropertyChanged(nameof(IsGrid1x2PreviewLayout));
            OnPropertyChanged(nameof(IsGrid2x2PreviewLayout));
            OnPropertyChanged(nameof(IsRecentSlotSinglePreviewLayout));
            OnPropertyChanged(nameof(RecentSlotPreviewGridColumns));

            if (_config == null)
            {
                GraphGroupBoxes.Clear();
                AvailableBranchFilters.Clear();
                MultiCameraPreviewTiles.Clear();
                HasCrossCameraWarnings = false;
                CrossCameraWarningBanner = string.Empty;
                return;
            }

            // Đồng bộ ToolGraph tạm từ Nodes/Edges để resolver thấy trạng thái mới nhất
            var tempConfig = new VisionConfig
            {
                ImageSources = _config.ImageSources,
                Origins = _config.Origins,
                MasterJudges = _config.MasterJudges,
                ToolGraph = new ToolGraph
                {
                    Nodes = Nodes.Select(n => new ToolGraphNode { Id = n.Id, Type = n.Type, RefName = n.RefName, X = n.X, Y = n.Y, InputCount = n.InputCount }).ToList(),
                    Edges = Edges.Select(e => new ToolGraphEdge { FromNodeId = e.FromNodeId, ToNodeId = e.ToNodeId, FromPort = e.FromPort, ToPort = e.ToPort }).ToList()
                }
            };

            var resolution = ToolGraphBranchResolver.Resolve(tempConfig);
            var enabledSources = (_config.ImageSources ?? new List<ImageSourceDefinition>())
                .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
                .ToList();

            bool isMulti = enabledSources.Count > 1;
            var accentByBranch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var slotByBranch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < enabledSources.Count; i++)
            {
                var src = enabledSources[i];
                var hex = string.IsNullOrWhiteSpace(src.BranchAccentColor)
                    ? MultiCameraPalette.GetAccentColor(i)
                    : src.BranchAccentColor;
                accentByBranch[src.Name] = hex;
                slotByBranch[src.Name] = string.IsNullOrWhiteSpace(src.CameraSlotId) ? $"CAM{i + 1}" : src.CameraSlotId;
            }

            foreach (var node in Nodes)
            {
                resolution.NodeBranchById.TryGetValue(node.Id, out var branchId);
                branchId ??= enabledSources.FirstOrDefault()?.Name ?? "Camera 1";
                node.BranchId = branchId;
                node.ShowBranchBadge = isMulti;

                if (string.Equals(branchId, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase))
                {
                    node.BranchBadgeText = "MASTER";
                    node.BranchAccentHex = MultiCameraPalette.MasterHex;
                }
                else
                {
                    node.BranchBadgeText = slotByBranch.TryGetValue(branchId, out var slot) ? slot : branchId;
                    node.BranchAccentHex = accentByBranch.TryGetValue(branchId, out var hex) ? hex : "#3B82F6";
                }

                var nodeWarn = resolution.CrossCameraViolations
                    .FirstOrDefault(w => w.Contains($"'{node.RefName}'", StringComparison.OrdinalIgnoreCase));
                node.HasCrossCameraWarning = !string.IsNullOrEmpty(nodeWarn);
                node.CrossCameraWarningText = nodeWarn ?? string.Empty;
            }

            HasCrossCameraWarnings = resolution.CrossCameraViolations.Count > 0;
            CrossCameraWarningBanner = HasCrossCameraWarnings
                ? string.Join(" | ", resolution.CrossCameraViolations.Distinct())
                : string.Empty;

            // Cập nhật thanh Quick Filter
            AvailableBranchFilters.Clear();
            if (isMulti)
            {
                AvailableBranchFilters.Add(new BranchFilterOptionViewModel
                {
                    FilterKey = "ALL",
                    DisplayName = "Tất cả",
                    AccentHex = "#64748B",
                    IsActive = string.Equals(ActiveBranchFilter, "ALL", StringComparison.OrdinalIgnoreCase)
                });
                foreach (var src in enabledSources)
                {
                    AvailableBranchFilters.Add(new BranchFilterOptionViewModel
                    {
                        FilterKey = src.Name,
                        DisplayName = slotByBranch[src.Name],
                        AccentHex = accentByBranch[src.Name],
                        IsActive = string.Equals(ActiveBranchFilter, src.Name, StringComparison.OrdinalIgnoreCase)
                    });
                }
                AvailableBranchFilters.Add(new BranchFilterOptionViewModel
                {
                    FilterKey = BranchResolutionResult.MasterBranchKey,
                    DisplayName = "Master",
                    AccentHex = MultiCameraPalette.MasterHex,
                    IsActive = string.Equals(ActiveBranchFilter, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase)
                });
            }

            // Cập nhật MultiCameraPreviewTiles
            SyncPreviewTiles(enabledSources, slotByBranch, accentByBranch);

            // Cập nhật Swimlane GroupBoxes
            RebuildSwimlaneGroupBoxes(enabledSources, slotByBranch, accentByBranch, isMulti);
            ApplyBranchFilterToNodes();
        }

        private void SyncPreviewTiles(
            List<ImageSourceDefinition> enabledSources,
            Dictionary<string, string> slotByBranch,
            Dictionary<string, string> accentByBranch)
        {
            var existingByKey = MultiCameraPreviewTiles.ToDictionary(t => t.CameraKey, StringComparer.OrdinalIgnoreCase);
            var desiredKeys = new HashSet<string>(enabledSources.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

            for (int i = MultiCameraPreviewTiles.Count - 1; i >= 0; i--)
            {
                if (!desiredKeys.Contains(MultiCameraPreviewTiles[i].CameraKey))
                {
                    MultiCameraPreviewTiles.RemoveAt(i);
                }
            }

            foreach (var src in enabledSources)
            {
                if (existingByKey.TryGetValue(src.Name, out var existing))
                {
                    existing.CameraSlotId = slotByBranch[src.Name];
                    existing.AccentHex = accentByBranch[src.Name];
                }
                else
                {
                    MultiCameraPreviewTiles.Add(new CameraPreviewTileViewModel
                    {
                        CameraKey = src.Name,
                        CameraSlotId = slotByBranch[src.Name],
                        AccentHex = accentByBranch[src.Name],
                        StatusText = "IDLE"
                    });
                }
            }
        }

        private void RebuildSwimlaneGroupBoxes(
            List<ImageSourceDefinition> enabledSources,
            Dictionary<string, string> slotByBranch,
            Dictionary<string, string> accentByBranch,
            bool isMulti)
        {
            GraphGroupBoxes.Clear();
            if (!isMulti) return;

            foreach (var src in enabledSources)
            {
                var laneNodes = Nodes
                    .Where(n => string.Equals(n.BranchId, src.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (laneNodes.Count == 0) continue;

                double minX = laneNodes.Min(n => n.X) - 24;
                double minY = laneNodes.Min(n => n.Y) - 40;
                double maxX = laneNodes.Max(n => n.X + ToolGraphNodeViewModel.DefaultNodeWidth) + 24;
                double maxY = laneNodes.Max(n => n.Y + n.NodeHeight) + 24;

                GraphGroupBoxes.Add(new ToolGraphGroupBoxViewModel
                {
                    GroupId = slotByBranch[src.Name],
                    Title = $"{slotByBranch[src.Name]} — {src.Name}",
                    AccentColor = accentByBranch[src.Name],
                    X = minX,
                    Y = minY,
                    Width = Math.Max(260, maxX - minX),
                    Height = Math.Max(180, maxY - minY)
                });
            }
        }

        /// <summary>
        /// Sắp xếp tự động các node trên Canvas thành các làn Swimlane ngang theo từng camera,
        /// và đặt node MasterJudge ở cột cuối chính giữa.
        /// </summary>
        [RelayCommand]
        public void AutoLayoutByCameraBranches()
        {
            if (_config == null || Nodes.Count == 0) return;

            RefreshGraphBranchMetadata();
            var enabledSources = (_config.ImageSources ?? new List<ImageSourceDefinition>())
                .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
                .ToList();
            if (enabledSources.Count == 0) return;

            const double startX = 80;
            const double startY = 80;
            const double colSpacing = 240;
            const double laneSpacing = 280;

            double maxLaneEndX = startX;
            for (int laneIdx = 0; laneIdx < enabledSources.Count; laneIdx++)
            {
                var src = enabledSources[laneIdx];
                var laneNodes = Nodes
                    .Where(n => string.Equals(n.BranchId, src.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(n => VisionToolRegistry.Default.IsSameToolType(n.Type, "ImageSource"))
                    .ThenBy(n => n.X)
                    .ToList();

                double laneY = startY + laneIdx * laneSpacing;
                for (int col = 0; col < laneNodes.Count; col++)
                {
                    laneNodes[col].X = startX + col * colSpacing;
                    laneNodes[col].Y = laneY;
                }
                double endX = startX + Math.Max(1, laneNodes.Count) * colSpacing;
                if (endX > maxLaneEndX) maxLaneEndX = endX;
            }

            var masterNodes = Nodes
                .Where(n => string.Equals(n.BranchId, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase))
                .ToList();
            double midY = startY + ((enabledSources.Count - 1) * laneSpacing) / 2.0;
            for (int i = 0; i < masterNodes.Count; i++)
            {
                masterNodes[i].X = maxLaneEndX + 40 + i * colSpacing;
                masterNodes[i].Y = midY;
            }

            // Lưu lại vị trí mới và cập nhật group boxes
            if (_config.ToolGraph != null)
            {
                foreach (var nVm in Nodes)
                {
                    var model = _config.ToolGraph.Nodes.FirstOrDefault(m => string.Equals(m.Id, nVm.Id, StringComparison.OrdinalIgnoreCase));
                    if (model != null) { model.X = nVm.X; model.Y = nVm.Y; }
                }
            }

            RefreshGraphBranchMetadata();
            if (_config.ToolGraph != null)
            {
                _config.ToolGraph.GroupBoxes = GraphGroupBoxes.Select(g => new ToolGraphGroupBox
                {
                    GroupId = g.GroupId,
                    Title = g.Title,
                    AccentColor = g.AccentColor,
                    X = g.X,
                    Y = g.Y,
                    Width = g.Width,
                    Height = g.Height,
                    IsCollapsed = g.IsCollapsed
                }).ToList();
            }
        }

        // === MasterJudge Property Panel Bindings ===
        private MasterJudgeDefinition? GetSelectedMasterJudge()
        {
            if (_config == null || SelectedNode == null || !IsMasterJudgeNode) return null;
            _config.MasterJudges ??= new List<MasterJudgeDefinition>();
            var existing = _config.MasterJudges.FirstOrDefault(m =>
                string.Equals(m.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new MasterJudgeDefinition { Name = SelectedNode.RefName };
                _config.MasterJudges.Add(existing);
            }
            return existing;
        }

        public MasterJudgeMode MasterJudge_Mode
        {
            get => GetSelectedMasterJudge()?.Mode ?? MasterJudgeMode.AllPass;
            set
            {
                var def = GetSelectedMasterJudge();
                if (def != null && def.Mode != value)
                {
                    def.Mode = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(MasterJudge_IsCustomExpression));
                }
            }
        }

        public bool MasterJudge_IsCustomExpression => MasterJudge_Mode == MasterJudgeMode.CustomExpression;

        public string MasterJudge_CustomExpression
        {
            get => GetSelectedMasterJudge()?.CustomExpression ?? string.Empty;
            set
            {
                var def = GetSelectedMasterJudge();
                if (def != null && def.CustomExpression != value)
                {
                    def.CustomExpression = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        public short MasterJudge_PassPlcCode
        {
            get => GetSelectedMasterJudge()?.PassPlcCode ?? 2;
            set
            {
                var def = GetSelectedMasterJudge();
                if (def != null && def.PassPlcCode != value)
                {
                    def.PassPlcCode = value;
                    OnPropertyChanged();
                }
            }
        }

        public short MasterJudge_NgPlcCode
        {
            get => GetSelectedMasterJudge()?.NgPlcCode ?? 3;
            set
            {
                var def = GetSelectedMasterJudge();
                if (def != null && def.NgPlcCode != value)
                {
                    def.NgPlcCode = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool MasterJudge_EmitPlcNumericCode
        {
            get => GetSelectedMasterJudge()?.EmitPlcNumericCode ?? true;
            set
            {
                var def = GetSelectedMasterJudge();
                if (def != null && def.EmitPlcNumericCode != value)
                {
                    def.EmitPlcNumericCode = value;
                    OnPropertyChanged();
                }
            }
        }
    }
}
