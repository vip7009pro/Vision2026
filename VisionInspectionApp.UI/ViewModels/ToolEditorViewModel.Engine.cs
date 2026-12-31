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

            if (IsMultiCameraJob)
            {
                var srcDef = _config?.ImageSources?.FirstOrDefault(s => string.Equals(s.Name, nodeName, StringComparison.OrdinalIgnoreCase));
                UpdateMultiCameraTileFromMat(nodeName, mat, srcDef);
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

        private Mat? GetImageSourceCache(string? nodeName, string? expectedSourcePath = null)
        {
            if (string.IsNullOrWhiteSpace(nodeName)) return null;

            lock (_cacheLock)
            {
                if (_imageSourcePreviewCache.TryGetValue(nodeName, out var cached))
                {
                    if (expectedSourcePath is not null &&
                        !string.Equals(cached.SourcePath, expectedSourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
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
        private long _continuousStartGeneration;
        private Task _pendingStopCameraTask = Task.CompletedTask;
        private Task _pendingStopHandshakeTask = Task.CompletedTask;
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
                        if (IsAiAssistantOpen)
                        {
                            IsAiAssistantOpen = false;
                        }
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
                        StartPlcSessionTiming();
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
                        Interlocked.Exchange(ref _slotPreviewDirtyPending, 0);
                        _plcManagerService?.ReleasePollingLock("RunContinuousMode");
                        _continuousStopwatch.Reset();
                        StopPlcSessionTiming();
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

            if (_config is not null && _config.IsMultiCameraJob)
            {
                StartMultiCameraContinuousFlow();
                return;
            }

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
                RegisterExpectedImageOutputFolderForCurrentSession();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[EnsureInspectionLogSession] {ex.Message}");
            }
        }

        private void RegisterExpectedImageOutputFolderForCurrentSession()
        {
            try
            {
                var session = _inspectionLogService?.CurrentSession;
                if (session is null || _config is null) return;
                var expectedDir = ImageOutputPathHelper.ResolvePrimaryExpectedFolderForSession(_config, session);
                if (!string.IsNullOrWhiteSpace(expectedDir))
                {
                    _inspectionLogService?.RegisterCurrentSessionImageOutputFolder(expectedDir);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RegisterExpectedImageOutputFolder] {ex.Message}");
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
        private void PublishInspectionResult(
            InspectionResult? result,
            OpenCvSharp.Mat? currentFrame = null,
            string? sourceImageFilePath = null,
            System.Collections.Generic.IReadOnlyDictionary<string, OpenCvSharp.Mat>? framesByCamera = null)
        {
            if (result is null) return;

            int frameW = 0;
            int frameH = 0;
            if (currentFrame != null && !currentFrame.IsDisposed && !currentFrame.Empty())
            {
                frameW = currentFrame.Width;
                frameH = currentFrame.Height;
            }
            else if (framesByCamera != null)
            {
                foreach (var kv in framesByCamera)
                {
                    if (kv.Value != null && !kv.Value.IsDisposed && !kv.Value.Empty())
                    {
                        frameW = kv.Value.Width;
                        frameH = kv.Value.Height;
                        break;
                    }
                }
            }

            _rollDefectManager.EnsureJobName(GetEffectiveProductName());
            _rollDefectManager.RecordInspectionPart(result, result.Metadata, frameW, frameH);

            LogInspectionResultToHistory(result);
            PushRecentPartInspectionResult(result, currentFrame, sourceImageFilePath, framesByCamera);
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

            if (_handshakeStateMachine != null)
            {
                await _handshakeStateMachine.ClearDelayedQueueAndWaitAsync(300);
            }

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

        internal void AbortPendingContinuousFramesAndHandshakeForReset()
        {
            lock (_continuousCommitResetLock)
            {
                AbortPendingContinuousFramesAndHandshakeForReset_Locked();
            }
        }

        private void AbortPendingContinuousFramesAndHandshakeForReset_Locked()
        {
            try
            {
                _orderedContinuousReassembler?.ResetEpoch();
                var channel = _industrialCameraFrameChannel;
                if (channel is not null)
                {
                    // Đọc & Dispose từng envelope để KHÔNG rò rỉ Mat native của các frame bị bỏ.
                    while (channel.Reader.TryRead(out var pendingEnvelope))
                    {
                        _orderedContinuousReassembler?.Skip(pendingEnvelope.SequenceId, pendingEnvelope.Epoch);
                        pendingEnvelope.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AbortPendingContinuousFramesAndHandshakeForReset] Xả hàng đợi: {ex.Message}");
            }

            _handshakeStateMachine?.ClearDelayedQueue();
        }

        /// <summary>
        /// Xả sạch hàng đợi frame đang chờ + đưa mọi bộ đếm/thanh trạng thái về 0.
        /// Có thể gọi trực tiếp (không hỏi xác nhận) từ code hoặc test.
        /// </summary>
        public void ResetQueueAndCounters()
        {
            lock (_continuousCommitResetLock)
            {
                AbortPendingContinuousFramesAndHandshakeForReset_Locked();
                ResetRecentPartsHistory();
            }

            Interlocked.Exchange(ref _droppedContinuousFramesCount, 0);
            ResetContinuousCounters();
            ResetStopEaCycleState();
            QueueCurrentCount = 0;
            UpdateQueueVisuals();
            if (IsRunningContinuous)
            {
                SelectJobStopPointSlotForContinuousPreview(autoFit: false);
                FitAllImagePreviews();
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

                FlushFinalPlcTimingToInspectionLog();
                await _inspectionLogService.EndSessionAsync();
                await _inspectionLogService.StartSessionAsync(GetEffectiveProductName(), CurrentJobFilePath, "-");
                RegisterExpectedImageOutputFolderForCurrentSession();
                ResetLogSessionPlcTimingBaseline(useCurrentSnapshot: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RestartInspectionLogSessionAsync] {ex.Message}");
            }
        }

        private bool IsContinuousStartStillActive(long expectedGeneration, CancellationToken token)
        {
            return !token.IsCancellationRequested
                   && IsRunningFolderFlow
                   && Volatile.Read(ref _continuousStartGeneration) == expectedGeneration;
        }

        private static async Task WaitPendingTaskSafeAsync(Task task, CancellationToken ct)
        {
            if (task == null || task.IsCompleted)
            {
                return;
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(1500);
                await task.WaitAsync(timeoutCts.Token);
            }
            catch { }
        }

        private async Task PrepareHandshakeForContinuousStartAsync(long startGen, CancellationToken token)
        {
            try
            {
                await WaitPendingTaskSafeAsync(_pendingStopHandshakeTask, token);
                if (!IsContinuousStartStillActive(startGen, token))
                {
                    return;
                }

                await SendJobRunParametersToPlcAsync(token);
                if (!IsContinuousStartStillActive(startGen, token))
                {
                    return;
                }

                if (_handshakeStateMachine != null)
                {
                    _handshakeStateMachine.NonBlockingMode = true;
                    await _handshakeStateMachine.SetReadyAsync(token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ContinuousStart] PrepareHandshake warning: {ex.Message}");
            }
        }

        private async Task StartContinuousCameraFlow(ImageSourceDefinition sourceDef)
        {
            StopContinuousFlow();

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

            // Chờ tác vụ dừng camera của phiên trước hoàn tất để tránh ghi đè ngược TriggerMode=Off
            await WaitPendingTaskSafeAsync(_pendingStopCameraTask, token);
            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // 1. Khởi động Camera stream/grabbing nếu chưa chạy (MỞ TRƯỚC với TriggerMode = On)
            var continuousTriggerParams = (_cameraService?.CurrentParameters ?? new CameraParameters()).Clone();
            continuousTriggerParams.TriggerMode = CameraTriggerMode.On;
            continuousTriggerParams.TriggerSource = sourceDef.TriggerMode == ImageSourceTriggerMode.LineTrigger
                ? CameraTriggerSource.Line0
                : CameraTriggerSource.Software;
            continuousTriggerParams.IsLiveViewEnabled = false;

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

                await _cameraService.StartDriverCameraAsync(targetDevice, continuousTriggerParams);
            }

            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // 2. Khóa quyền ưu tiên TriggerMode = On và dừng Free-Run TRƯỚC khi StartGrabbing
            if (_cameraService != null)
            {
                await _cameraService.PrepareContinuousTriggerCaptureAsync(continuousTriggerParams);
            }

            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // Chờ tác vụ SetIdleAsync của lần dừng trước hoàn tất trước khi gửi tham số Job và bật Vision Ready
            await WaitPendingTaskSafeAsync(_pendingStopHandshakeTask, token);
            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // Truyền một lần tham số Điểm dừng & Bước nhảy theo Job xuống PLC trước khi bật Vision Ready
            await SendJobRunParametersToPlcAsync(token);
            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // Đưa máy trạng thái Handshake vào trạng thái sẵn sàng nhận Trigger từ PLC (Y1 = 1)
            if (_handshakeStateMachine != null)
            {
                // Trong chế độ Run Continuous có hàng đợi BoundedChannel (Pipelined Conveyor),
                // Handshake bắt buộc phải Non-blocking để giải phóng ngay kết quả (<2ms),
                // tuyệt đối không chờ PLC Ack làm chậm trễ hàng đợi 16 nấc.
                _handshakeStateMachine.NonBlockingMode = true;
                await _handshakeStateMachine.SetReadyAsync(token);
            }

            if (!IsContinuousStartStillActive(myGen, token))
            {
                return;
            }

            // 3. Khởi tạo Pipeline Hàng Đợi (Bounded Channel) Thống Nhất + Multi-Worker + Ordered FIFO Reassembler
            int camImgWidth = 0;
            int camImgHeight = 0;
            if (_cameraService?.TryGetSensorMaxSize(out int sensorW, out int sensorH) == true)
            {
                camImgWidth = sensorW;
                camImgHeight = sensorH;
                var curParams = _cameraService.CurrentParameters;
                if (curParams != null && curParams.EnableHardwareRoi && curParams.RoiWidth > 0 && curParams.RoiHeight > 0)
                {
                    camImgWidth = Math.Min(sensorW, curParams.RoiWidth);
                    camImgHeight = Math.Min(sensorH, curParams.RoiHeight);
                }
            }
            else
            {
                using var snapSize = _sharedImage.GetSnapshot();
                if (snapSize != null && !snapSize.IsDisposed && !snapSize.Empty())
                {
                    camImgWidth = snapSize.Width;
                    camImgHeight = snapSize.Height;
                }
            }

            var pipeline = InitializeMultiWorkerContinuousPipeline(sourceDef.Name, camImgWidth, camImgHeight, token);
            var channel = pipeline.Channel;
            var reassembler = pipeline.Reassembler;

            EventHandler<Mat> frameHandler = (sender, frame) =>
            {
                if (token.IsCancellationRequested || !IsRunningFolderFlow || frame == null || frame.IsDisposed || frame.Empty())
                    return;

                // 1. Drop-Before-Clone: Nếu hàng đợi đầy, chủ động lấy frame cũ ra, Skip sequence và Dispose() TRƯỚC
                // để giải phóng bộ nhớ cũ trước khi clone frame mới (tránh giữ 17 ảnh full-size cùng lúc).
                while (channel.Reader.Count >= QueueCapacity)
                {
                    if (channel.Reader.TryRead(out var droppedEnvelope))
                    {
                        reassembler.Skip(droppedEnvelope.SequenceId, droppedEnvelope.Epoch);
                        droppedEnvelope.Dispose();
                        Interlocked.Increment(ref _droppedContinuousFramesCount);
                    }
                    else
                    {
                        break;
                    }
                }

                // 2. Clone frame duy nhất và cấp SequenceId + Epoch ngay tại thời điểm nhận frame
                var frameClone = frame.Clone();
                var meta = _motionSyncService.CreateFrameMetadata(ProcessedImageCount);
                long seqId = reassembler.AllocateSequence(out long epoch);
                var envelope = new ContinuousFrameEnvelope
                {
                    Frame = frameClone,
                    Metadata = meta,
                    SequenceId = seqId,
                    Epoch = epoch
                };

                if (!channel.Writer.TryWrite(envelope))
                {
                    reassembler.Skip(seqId, epoch);
                    envelope.Dispose();
                    Interlocked.Increment(ref _droppedContinuousFramesCount);
                }

                UpdateQueueCountFromWorker(channel.Reader.Count);
            };

            lock (_continuousCommitResetLock)
            {
                if (!IsContinuousStartStillActive(myGen, token))
                {
                    return;
                }

                _continuousFrameHandler = frameHandler;
                if (_cameraService != null)
                {
                    _cameraService.FrameCaptured += _continuousFrameHandler;
                }
            }

            // 4. Chỉ bật grabbing SAU KHI đã đặt TriggerMode = On và gắn handler pipeline
            if (_cameraService != null)
            {
                await _cameraService.EnsureActiveDriverGrabbingAsync();
            }

            if (!IsContinuousStartStillActive(myGen, token))
            {
                lock (_continuousCommitResetLock)
                {
                    if (_continuousFrameHandler != null && _cameraService != null)
                    {
                        _cameraService.FrameCaptured -= _continuousFrameHandler;
                        _continuousFrameHandler = null;
                    }
                }
                return;
            }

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
                                // Khi hàng đợi còn chỗ trống: KHÔNG dùng Task.Delay(1) (bị Windows làm tròn thành 15.7ms -> chặn trần ~63 pcs/s)
                                if (channel.Reader.Count >= QueueCapacity)
                                {
                                    try
                                    {
                                        await channel.Writer.WaitToWriteAsync(token);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        break;
                                    }
                                }
                                else
                                {
                                    await Task.Yield();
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
            if (frameMat == null || frameMat.IsDisposed || frameMat.Empty() || _config == null || !IsRunningFolderFlow)
                return;

            var perfSettings = GetEffectivePerformanceSettings();
            var options = BuildContinuousInspectionOptions(perfSettings, workerCount: 1);
            var configCopy = _config;
            _lastRunError = null;

            var completed = await Task.Run(
                () => InspectContinuousFrameOnWorker(envelope, sourceNodeName, configCopy, options, workerCount: 1, token),
                token);

            CommitContinuousFrameOrdered(
                completed,
                runDeferredPostFlowSideEffects: false,
                disposeEnvelopeOnCommit: false,
                token);
        }

        private void StartUsbCameraContinuousFlow(ImageSourceDefinition sourceDef)
        {
            _ = StartContinuousCameraFlow(sourceDef);
        }

        private void StartFileContinuousFlow(ImageSourceDefinition sourceDef)
        {
            if (sourceDef.SourceType == ImageSourceType.File &&
                !string.IsNullOrWhiteSpace(sourceDef.FilePath) &&
                File.Exists(sourceDef.FilePath))
            {
                StartFileContinuousPipelineCore(sourceDef);
                return;
            }

            StopContinuousFlow();

            long myGen = Interlocked.Increment(ref _continuousStartGeneration);
            _folderFlowCts = new CancellationTokenSource();
            IsRunningFolderFlow = true;
            // ✅ FIX: tạo phiên Lịch sử kiểm tra cho nguồn File / URL (trước đây chỉ Camera mới có)
            EnsureInspectionLogSession();

            var token = _folderFlowCts.Token;
            _ = PrepareHandshakeForContinuousStartAsync(myGen, token);
            Task.Run(async () =>
            {
                int interval = Math.Max(0, sourceDef.FolderIntervalMs);

                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var dispatchOp = System.Windows.Application.Current?.Dispatcher?.InvokeAsync(async () =>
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
                        if (dispatchOp != null)
                        {
                            await await dispatchOp.Task;
                        }
                        else
                        {
                            await RunFlowAsync();
                        }

                        if (interval > 0)
                        {
                            try
                            {
                                await Task.Delay(interval, token);
                            }
                            catch (TaskCanceledException)
                            {
                                break;
                            }
                        }
                        else
                        {
                            await Task.Yield();
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"StartFileContinuousFlow exception: {ex.Message}");
                }
                finally
                {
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
                    // Chỉ kích khi có sườn 0 -> 1 thực sự; tránh kích chụp giả nếu bit đã ở mức 1 ở mẫu đầu tiên
                    isTriggered = e.OldValue != null && !oldBoolRising && newBoolRising;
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
            StartFolderContinuousPipelineCore(sourceDef, imageFiles);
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
                _config.StopEa = JobStopEa;
            }

            if (_handshakeStateMachine == null)
            {
                return false;
            }

            return await _handshakeStateMachine.WriteJobRunParametersAsync(JobStopPoint, JobStepSize, ct);
        }

        private void StopContinuousFlow()
        {
            Interlocked.Increment(ref _continuousStartGeneration);
            ResetStopEaCycleState();
            FlushFinalPlcTimingToInspectionLog();

            try
            {
                _folderFlowCts?.Cancel();
            }
            catch { }

            IsRunningFolderFlow = false;

            // ✅ Dọn hàng đợi Shift Register (Reject tracking). Nếu Encoder không tiến (PLC offline /
            // sai MmPerPixel) thì các item chờ sẽ không bao giờ được dequeue => phình bộ nhớ vô hạn.
            try { _shiftRegisterTracker.Reset(); } catch { }

            if (_inspectionLogService != null)
            {
                _ = _inspectionLogService.EndSessionAsync();
            }

            lock (_continuousCommitResetLock)
            {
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
                        _orderedContinuousReassembler?.Skip(leftover.SequenceId, leftover.Epoch);
                        leftover.Dispose();
                    }
                    _industrialCameraFrameChannel = null;
                }

                if (_orderedContinuousReassembler != null)
                {
                    _orderedContinuousReassembler.ResetEpoch();
                    _orderedContinuousReassembler.Dispose();
                    _orderedContinuousReassembler = null;
                }

                _handshakeStateMachine?.ClearDelayedQueue();
            }
            RestoreOpenCvThreadBudget();

            QueueCurrentCount = 0;
            UpdateQueueVisuals();

            if (_handshakeStateMachine != null)
            {
                _pendingStopHandshakeTask = _handshakeStateMachine.SetIdleAsync();
            }

            try
            {
                _folderFlowCts?.Dispose();
            }
            catch { }
            finally
            {
                _folderFlowCts = null;
            }

            if (_cameraService != null && (_cameraService.IsContinuousCaptureActive || (_cameraService.ActiveDriver != null && _cameraService.ActiveDriver.IsOpened)))
            {
                _pendingStopCameraTask = _cameraService.StopContinuousCaptureAsync();
            }

            _continuousStopwatch.Reset();
            StopPlcSessionTiming();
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
                EnsureInspectionLogSession();
                var singleRunOptions = new InspectionExecutionOptions
                {
                    SessionContext = GetCurrentImageOutputSessionContext()
                };
                // mat is owned by this method and remains read-only during inspection.
                // Passing it directly removes one full-resolution clone per file run.
                inspectionResult = await Task.Run(() => _inspectionService.Inspect(mat, configCopy, _dbManagerService, singleRunOptions));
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
                    if (IsMultiCameraJob)
                    {
                        var camSrc = _config?.ImageSources?.FirstOrDefault(s => s != null && s.IsEnabled && s.SourceType == ImageSourceType.Camera);
                        if (camSrc != null)
                        {
                            SetImageSourceCache(camSrc.Name, "camera", frame);
                            if (string.Equals(ResolveOwningImageSourceForNode(SelectedNode)?.Name, camSrc.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                SetSharedImageForDisplay(frame, camSrc);
                            }
                            return;
                        }
                    }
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
                
                if (_config is not null && _config.IsMultiCameraJob)
                {
                    await RunFlowMultiCameraAsync();
                    return;
                }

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
                    EnsureInspectionLogSession();
                    var singleRunOptions = new InspectionExecutionOptions
                    {
                        SessionContext = GetCurrentImageOutputSessionContext()
                    };
                    // snap is owned by this method and is disposed after the read-only inspection.
                    // Do not clone a 20 MP frame solely for the Task boundary.
                    inspectionResult = await Task.Run(() => _inspectionService.Inspect(snap, configCopy, _dbManagerService, singleRunOptions));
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

    
    
    

    


    }
}
