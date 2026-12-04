using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public ObservableCollection<OriginAlgorithm> AvailableOriginAlgorithms { get; } = new ObservableCollection<OriginAlgorithm>((OriginAlgorithm[])Enum.GetValues(typeof(OriginAlgorithm)));

        public OriginAlgorithm Origin_Algorithm
        {
            get => _config?.Origin?.OriginAlgorithm ?? OriginAlgorithm.MvpShapeMatch2;
            set
            {
                if (_config?.Origin != null)
                {
                    if (_config.Origin.OriginAlgorithm == value) return;
                    _config.Origin.OriginAlgorithm = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsOriginShapePyramid));
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public double Origin_MinScore
        {
            get => _config?.Origin?.MinScore ?? 0.6;
            set
            {
                if (_config?.Origin != null)
                {
                    var v = Math.Clamp(value, 0.0, 1.0);
                    if (Math.Abs(_config.Origin.MinScore - v) < 0.000001) return;
                    _config.Origin.MinScore = v;
                    _config.Origin.MatchScoreThreshold = v;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public double Origin_MinAngle
        {
            get => _config?.Origin?.MinAngle ?? -20.0;
            set
            {
                if (_config?.Origin != null)
                {
                    if (Math.Abs(_config.Origin.MinAngle - value) < 0.000001) return;
                    _config.Origin.MinAngle = value;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public double Origin_MaxAngle
        {
            get => _config?.Origin?.MaxAngle ?? 20.0;
            set
            {
                if (_config?.Origin != null)
                {
                    if (Math.Abs(_config.Origin.MaxAngle - value) < 0.000001) return;
                    _config.Origin.MaxAngle = value;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public double Origin_AngleStep
        {
            get => _config?.Origin?.AngleStep ?? 1.0;
            set
            {
                if (_config?.Origin != null)
                {
                    if (Math.Abs(_config.Origin.AngleStep - value) < 0.000001) return;
                    _config.Origin.AngleStep = value;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public int Origin_EdgeThresholdMin
        {
            get => _config?.Origin?.EdgeThresholdMin ?? 50;
            set
            {
                if (_config?.Origin != null)
                {
                    if (_config.Origin.EdgeThresholdMin == value) return;
                    _config.Origin.EdgeThresholdMin = value;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        public int Origin_EdgeThresholdMax
        {
            get => _config?.Origin?.EdgeThresholdMax ?? 150;
            set
            {
                if (_config?.Origin != null)
                {
                    if (_config.Origin.EdgeThresholdMax == value) return;
                    _config.Origin.EdgeThresholdMax = value;
                    OnPropertyChanged();
                    RefreshPreviews();
                    RequestAutoSave();
                }
            }
        }

        [ObservableProperty]
        private BitmapSource? _origin_TemplatePreviewImage;

        // ===== Cache cho ảnh preview Template Origin =====
        // RefreshOriginTemplatePreview() bị gọi mỗi lần RaiseToolPropertyPanelsChanged() (kể cả MỖI FRAME
        // khi chạy Run Continuous). Trước đây mỗi lần gọi đều resolve đường dẫn (File.Exists/Directory.GetFiles)
        // + Cv2.ImRead (đọc đĩa + decode PNG) + ToBitmapSourceForDisplay => cực kỳ tốn và làm UI giật.
        private string? _originTemplatePreviewSource;
        private string? _originTemplatePreviewPath;
        private DateTime _originTemplatePreviewWriteTimeUtc;
        private long _originTemplatePreviewLength;

        private void InvalidateOriginTemplatePreviewCache()
        {
            _originTemplatePreviewPath = null;
            _originTemplatePreviewSource = null;
            _originTemplatePreviewWriteTimeUtc = default;
            _originTemplatePreviewLength = 0;
        }

        public void RefreshOriginTemplatePreview()
        {
            var origin = _config?.Origin;
            if (origin == null)
            {
                InvalidateOriginTemplatePreviewCache();
                if (Origin_TemplatePreviewImage is not null)
                {
                    Origin_TemplatePreviewImage = null;
                    OnPropertyChanged(nameof(Origin_TemplatePreviewImage));
                }
                return;
            }

            // ✅ FAST-PATH: config không đổi + file template không đổi => dùng lại ảnh đã cache,
            // bỏ qua toàn bộ việc resolve đường dẫn, đọc đĩa và giải mã PNG.
            if (Origin_TemplatePreviewImage is not null
                && !string.IsNullOrWhiteSpace(_originTemplatePreviewPath)
                && string.Equals(_originTemplatePreviewSource, origin.TemplateImageFile, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var cachedInfo = new FileInfo(_originTemplatePreviewPath!);
                    if (cachedInfo.Exists
                        && cachedInfo.LastWriteTimeUtc == _originTemplatePreviewWriteTimeUtc
                        && cachedInfo.Length == _originTemplatePreviewLength)
                    {
                        return;
                    }
                }
                catch
                {
                    // Đọc metadata lỗi => rơi xuống slow-path bên dưới.
                }
            }

            try
            {
                var resolvedFile = ResolveTemplatePath(origin.TemplateImageFile, "origin.png", "origin*.png");
                if (!string.IsNullOrWhiteSpace(resolvedFile) && File.Exists(resolvedFile))
                {
                    origin.TemplateImageFile = resolvedFile;
                    using var mat = Cv2.ImRead(resolvedFile, ImreadModes.Color);
                    if (mat != null && !mat.Empty())
                    {
                        Origin_TemplatePreviewImage = mat.ToBitmapSourceForDisplay();

                        var info = new FileInfo(resolvedFile);
                        _originTemplatePreviewSource = origin.TemplateImageFile;
                        _originTemplatePreviewPath = resolvedFile;
                        _originTemplatePreviewWriteTimeUtc = info.LastWriteTimeUtc;
                        _originTemplatePreviewLength = info.Length;

                        OnPropertyChanged(nameof(Origin_TemplatePreviewImage));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RefreshOriginTemplatePreview] Exception: {ex.Message}");
            }

            InvalidateOriginTemplatePreviewCache();
            if (Origin_TemplatePreviewImage is not null)
            {
                Origin_TemplatePreviewImage = null;
                OnPropertyChanged(nameof(Origin_TemplatePreviewImage));
            }
        }

        public ICommand? Origin_TeachTemplateCommand { get; internal set; }
        public ICommand? Origin_OpenTrainWindowCommand { get; internal set; }

        public void Origin_TeachTemplate()
        {
            if (_config?.Origin == null) return;
            var roi = _config.Origin.TemplateRoi;
            if (roi.Width <= 0 || roi.Height <= 0) return;

            _config.Origin.WorldPosition = RoiCenterToWorld(roi);
            TrySaveTemplateImage("origin", roi, isOrigin: true, pointName: null);

            // Origin mới đã thay đổi => xóa _lastRun cũ để CreateRotatedRoi không áp độ lệch cũ gây xê dịch ROI hiển thị
            _lastRun = null;
            UpdateNodeExecutionTimes();

            InvalidateOriginTemplatePreviewCache();
            RefreshOriginTemplatePreview();
            RefreshPreviews();
            RequestAutoSave();
        }

        private Mat GetCurrentWorkingImageSnapshot()
        {
            var rawSnap = _sharedImage.GetSnapshot();
            if (rawSnap != null && !rawSnap.Empty())
            {
                return rawSnap;
            }

            if (_config != null && _config.ImageSources.Count > 0)
            {
                var imgSourceNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "ImageSource", StringComparison.OrdinalIgnoreCase));
                var imgSourceDef = _config.ImageSources.FirstOrDefault(x => string.Equals(x.Name, imgSourceNode?.RefName, StringComparison.OrdinalIgnoreCase)) ?? _config.ImageSources.FirstOrDefault();
                if (imgSourceDef != null)
                {
                    var cached = GetImageSourceCache(imgSourceDef.Name);
                    if (cached != null && !cached.Empty())
                    {
                        using (cached)
                        {
                            var displayMat = PrepareDisplayImageForSharedContext(cached, imgSourceDef);
                            _sharedImage.SetImage(displayMat);
                            return displayMat;
                        }
                    }

                    var loaded = LoadImageFromSourceForPreview(imgSourceDef);
                    if (loaded != null && !loaded.Empty())
                    {
                        using (loaded)
                        {
                            var displayMat = PrepareDisplayImageForSharedContext(loaded, imgSourceDef);
                            _sharedImage.SetImage(displayMat);
                            return displayMat;
                        }
                    }
                }
            }

            return new Mat(480, 640, MatType.CV_8UC1, Scalar.All(128));
        }

        public void OpenTrainTemplateWindow()
        {
            if (_config?.Origin == null) return;

            using var snap = GetCurrentWorkingImageSnapshot();
            var toolNode = Nodes.FirstOrDefault(n => string.Equals(n.Type, "Origin", StringComparison.OrdinalIgnoreCase));
            using var prepSnap = toolNode != null ? ResolveToolImageForPreview(snap, toolNode) : snap.Clone();
            using var globalPrepSnap = prepSnap.Clone();

            // Lấy pose thực tế của Origin trên ảnh hiện tại từ lần Run gần nhất (nếu có và đạt PASS)
            (double X, double Y, double PoseAngleDeg)? currentFoundOriginPose = null;
            if (_lastRun?.Origin is { Pass: true } lastOri &&
                (lastOri.MatchRect.Width > 0 || Math.Abs(lastOri.Position.X) > 1e-6 || Math.Abs(lastOri.Position.Y) > 1e-6))
            {
                var foundX = lastOri.MatchRect.Width > 0
                    ? lastOri.MatchRect.X + lastOri.MatchRect.Width / 2.0
                    : lastOri.Position.X;
                var foundY = lastOri.MatchRect.Height > 0
                    ? lastOri.MatchRect.Y + lastOri.MatchRect.Height / 2.0
                    : lastOri.Position.Y;
                currentFoundOriginPose = (foundX, foundY, lastOri.AngleDeg);
            }

            var workingDir = EnsureCurrentTempWorkingDir();
            var vm = new OriginTrainViewModel(prepSnap, globalPrepSnap, _config.Origin, workingDir, () =>
            {
                using var freshSnap = GetCurrentWorkingImageSnapshot();
                return toolNode != null ? ResolveToolImageForPreview(freshSnap, toolNode) : freshSnap.Clone();
            }, _config, currentFoundOriginPose);
            var win = new Views.OriginTrainWindow(vm);
            var mainWin = System.Windows.Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault()
                          ?? System.Windows.Application.Current?.MainWindow;
            if (mainWin != null && mainWin != win && mainWin.IsLoaded)
            {
                win.Owner = mainWin;
            }

            win.ShowDialog();

            if (vm.WasSaved)
            {
                // Origin đã được huấn luyện lại => xóa kết quả _lastRun cũ (vốn thuộc Origin cũ)
                // để CreateRotatedRoi không cộng sai lệch (oldFound - newOriginTeach) làm nhảy ROI các tool khác trên Preview.
                _lastRun = null;
                UpdateNodeExecutionTimes();

                InvalidateOriginTemplatePreviewCache();
                OnPropertyChanged(nameof(Origin_Algorithm));
                OnPropertyChanged(nameof(IsOriginShapePyramid));
                OnPropertyChanged(nameof(Origin_MinScore));
                OnPropertyChanged(nameof(Origin_MinAngle));
                OnPropertyChanged(nameof(Origin_MaxAngle));
                OnPropertyChanged(nameof(Origin_AngleStep));
                RefreshOriginTemplatePreview();
                RaiseToolPropertyPanelsChanged();
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool IsOriginShapePyramid => Origin_Algorithm == OriginAlgorithm.ShapePyramid 
            || Origin_Algorithm == OriginAlgorithm.MvpShapeMatch 
            || Origin_Algorithm == OriginAlgorithm.MvpShapeMatch2 
            || Origin_Algorithm == OriginAlgorithm.MvpShapeMatch3 
            || Origin_Algorithm == OriginAlgorithm.MvpShapeMatchInt8;
    }
}
