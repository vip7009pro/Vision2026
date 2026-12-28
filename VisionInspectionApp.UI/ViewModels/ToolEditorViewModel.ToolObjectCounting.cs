using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public ObservableCollection<ObjectCountingAlgorithm> AvailableObjectCountingAlgorithms { get; } =
            new ObservableCollection<ObjectCountingAlgorithm>((ObjectCountingAlgorithm[])Enum.GetValues(typeof(ObjectCountingAlgorithm)));

        public IReadOnlyList<ObjectCountingModelPreset> AvailableObjectCountingAiModelPresets => ObjectCountingModelCatalog.Presets;

        public ICommand ObjectCounting_SetSearchRoiCommand { get; private set; } = null!;
        public ICommand ObjectCounting_SetTemplateRoiCommand { get; private set; } = null!;
        public ICommand ObjectCounting_SetTemplateCommand { get; private set; } = null!;
        public ICommand ObjectCounting_DownloadAiModelCommand { get; private set; } = null!;
        public ICommand ObjectCounting_BrowseOnnxModelCommand { get; private set; } = null!;
        public ICommand ObjectCounting_OpenModelFolderCommand { get; private set; } = null!;

        private BitmapSource? _objectCountingTemplatePreviewImage;
        public BitmapSource? ObjectCounting_TemplatePreviewImage
        {
            get => _objectCountingTemplatePreviewImage;
            private set => SetProperty(ref _objectCountingTemplatePreviewImage, value);
        }

        private string _objectCountingTemplateInfoText = string.Empty;
        public string ObjectCounting_TemplateInfoText
        {
            get => _objectCountingTemplateInfoText;
            private set => SetProperty(ref _objectCountingTemplateInfoText, value);
        }

        private ObjectCountingModelPreset? _objectCountingSelectedAiModelPreset;
        public ObjectCountingModelPreset? ObjectCounting_SelectedAiModelPreset
        {
            get => _objectCountingSelectedAiModelPreset ??= ObjectCountingModelCatalog.Presets.FirstOrDefault(p => p.IsRecommended) ?? ObjectCountingModelCatalog.Presets.FirstOrDefault();
            set => SetProperty(ref _objectCountingSelectedAiModelPreset, value);
        }

        private string _objectCountingModelDownloadStatus = string.Empty;
        public string ObjectCounting_ModelDownloadStatus
        {
            get => _objectCountingModelDownloadStatus;
            private set => SetProperty(ref _objectCountingModelDownloadStatus, value);
        }

        private bool _objectCountingIsDownloadingModel;
        public bool ObjectCounting_IsDownloadingModel
        {
            get => _objectCountingIsDownloadingModel;
            private set
            {
                if (SetProperty(ref _objectCountingIsDownloadingModel, value))
                {
                    (ObjectCounting_DownloadAiModelCommand as IRelayCommand)?.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsObjectCountingNode => SelectedNode is not null &&
            (string.Equals(SelectedNode.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(SelectedNode.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase));

        public bool ObjectCounting_IsAiAlgorithm => ObjectCounting_Algorithm == ObjectCountingAlgorithm.AiHybridMatching;

        private void InitializeObjectCountingCommands()
        {
            ObjectCounting_SetSearchRoiCommand = new RelayCommand(ObjectCounting_SetSearchRoi);
            ObjectCounting_SetTemplateRoiCommand = new RelayCommand(ObjectCounting_SetTemplateRoi);
            ObjectCounting_SetTemplateCommand = new RelayCommand(ObjectCounting_SetTemplate);
            ObjectCounting_DownloadAiModelCommand = new AsyncRelayCommand(ObjectCounting_DownloadAiModelAsync, () => !ObjectCounting_IsDownloadingModel);
            ObjectCounting_BrowseOnnxModelCommand = new RelayCommand(ObjectCounting_BrowseOnnxModel);
            ObjectCounting_OpenModelFolderCommand = new RelayCommand(ObjectCounting_OpenModelFolder);
        }

        private ObjectCountingDefinition? SelectedObjectCountingDef()
        {
            if (_config is null || SelectedNode is null)
                return null;
            if (!IsObjectCountingNode)
                return null;
            return _config.ObjectCountings.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
        }

        private void ObjectCounting_SetSearchRoi()
        {
            if (!IsObjectCountingNode || SelectedNode is null) return;
            ActiveRoiLabel = $"{SelectedNode.RefName} OC";
        }

        private void ObjectCounting_SetTemplateRoi()
        {
            if (!IsObjectCountingNode || SelectedNode is null) return;
            ActiveRoiLabel = $"{SelectedNode.RefName} OCT";
        }

        private void ObjectCounting_SetTemplate()
        {
            if (!IsObjectCountingNode || SelectedNode is null) return;
            var def = SelectedObjectCountingDef();
            if (def is null) return;

            if (def.TemplateRoi.Width <= 0 || def.TemplateRoi.Height <= 0)
            {
                if (def.SearchRoi.Width > 0 && def.SearchRoi.Height > 0)
                {
                    def.TemplateRoi = new Roi
                    {
                        X = def.SearchRoi.X + def.SearchRoi.Width / 4,
                        Y = def.SearchRoi.Y + def.SearchRoi.Height / 4,
                        Width = Math.Max(20, def.SearchRoi.Width / 2),
                        Height = Math.Max(20, def.SearchRoi.Height / 2)
                    };
                }
                else
                {
                    StatusBarText = $"Vui lòng vẽ vùng Template ROI (dạy mẫu) cho {def.Name} trước.";
                    return;
                }
            }

            TrySaveObjectCountingTemplateImage(def.Name, def.TemplateRoi);
            RefreshPreviews();
            RefreshObjectCountingTemplatePreview();
            RaiseToolPropertyPanelsChanged();
            RequestAutoSave();
            StatusBarText = $"Đã chốt dạy mẫu (teaching) cho {def.Name} thành công ({def.TemplateRoi.Width}x{def.TemplateRoi.Height} px)";
        }

        private async Task ObjectCounting_DownloadAiModelAsync()
        {
            var preset = ObjectCounting_SelectedAiModelPreset;
            if (preset is null)
            {
                ObjectCounting_ModelDownloadStatus = "Vui lòng chọn một model AI preset.";
                return;
            }

            ObjectCounting_IsDownloadingModel = true;
            try
            {
                var progress = new Progress<string>(msg => ObjectCounting_ModelDownloadStatus = msg);
                string savedPath = await ObjectCountingModelCatalog.DownloadModelAsync(preset, progress: progress);

                var def = SelectedObjectCountingDef();
                if (def is not null)
                {
                    def.OnnxModelPath = savedPath;
                    OnPropertyChanged(nameof(ObjectCounting_OnnxModelPath));
                    RequestAutoSave();
                }

                OnPropertyChanged(nameof(ObjectCounting_ActiveModelStatusText));
                StatusBarText = $"Đã tải model AI ObjectCounting: {preset.FileName}";
                RefreshPreviews();
            }
            catch (Exception ex)
            {
                ObjectCounting_ModelDownloadStatus = $"Lỗi tải model: {ex.Message}";
                StatusBarText = $"Tải model AI thất bại: {ex.Message}";
            }
            finally
            {
                ObjectCounting_IsDownloadingModel = false;
            }
        }

        private void ObjectCounting_BrowseOnnxModel()
        {
            var def = SelectedObjectCountingDef();
            if (def is null) return;

            var dlg = new OpenFileDialog
            {
                Title = "Chọn model ONNX cho ObjectCounting",
                Filter = "ONNX Model (*.onnx)|*.onnx|All files (*.*)|*.*"
            };

            string defaultDir = ObjectCountingModelCatalog.GetDefaultModelsDirectory();
            if (Directory.Exists(defaultDir)) dlg.InitialDirectory = defaultDir;

            if (dlg.ShowDialog() == true)
            {
                ObjectCounting_OnnxModelPath = dlg.FileName;
            }
        }

        private void ObjectCounting_OpenModelFolder()
        {
            try
            {
                string modelDir = ObjectCountingModelCatalog.GetDefaultModelsDirectory();
                if (!Directory.Exists(modelDir)) Directory.CreateDirectory(modelDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = modelDir,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        public void RefreshObjectCountingTemplatePreview()
        {
            if (!IsObjectCountingNode)
            {
                if (ObjectCounting_TemplatePreviewImage is not null)
                {
                    ObjectCounting_TemplatePreviewImage = null;
                    ObjectCounting_TemplateInfoText = string.Empty;
                }
                return;
            }

            var def = SelectedObjectCountingDef();
            if (def is null || string.IsNullOrWhiteSpace(def.TemplateImageFile))
            {
                ObjectCounting_TemplatePreviewImage = null;
                ObjectCounting_TemplateInfoText = "Chưa dạy template (Vẽ Template ROI rồi bấm Dạy Mẫu)";
                return;
            }

            try
            {
                var resolved = ResolveTemplatePath(def.TemplateImageFile, $"{def.Name.ToLowerInvariant()}_oc.png", "*_oc.png");
                if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
                {
                    ObjectCounting_TemplatePreviewImage = null;
                    ObjectCounting_TemplateInfoText = "Chưa tìm thấy tệp ảnh template";
                    return;
                }

                def.TemplateImageFile = resolved;
                using var rawMat = Cv2.ImRead(resolved, ImreadModes.Color);
                if (rawMat.Empty())
                {
                    ObjectCounting_TemplatePreviewImage = null;
                    ObjectCounting_TemplateInfoText = "Lỗi đọc tệp template";
                    return;
                }

                var bmp = rawMat.ToBitmapSource();
                bmp.Freeze();
                ObjectCounting_TemplatePreviewImage = bmp;
                ObjectCounting_TemplateInfoText = $"Template: {rawMat.Width} x {rawMat.Height} px (File: {Path.GetFileName(resolved)})";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RefreshObjectCountingTemplatePreview] Error: {ex.Message}");
                ObjectCounting_TemplatePreviewImage = null;
                ObjectCounting_TemplateInfoText = "Lỗi đọc ảnh template";
            }
        }

        public void TrySaveObjectCountingTemplateImage(string toolName, Roi roi, Roi? cropRoi = null)
        {
            if (_config is null) return;

            var toolNode = Nodes.FirstOrDefault(n =>
                (string.Equals(n.Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(n.Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(n.RefName, toolName, StringComparison.OrdinalIgnoreCase));
            using var rawSnap = GetWorkingImageSnapshotForNode(toolNode);
            using var snap = rawSnap ?? new Mat();
            if (snap.Empty()) return;

            var oc = _config.ObjectCountings.FirstOrDefault(x => string.Equals(x.Name, toolName, StringComparison.OrdinalIgnoreCase));
            if (oc is null) return;

            var targetRoi = cropRoi ?? roi;
            if (targetRoi.Width <= 0 || targetRoi.Height <= 0) return;

            using var processedMat = toolNode != null ? ResolveToolImageForPreview(snap, toolNode) : snap.Clone();
            if (processedMat.Empty()) return;

            Point2d originTeach = default;
            Point2d originFound = default;
            double originAngleDeg = 0.0;

            var (branchOriginDef, branchOriginMatch) = ResolveBranchOriginAndMatch(toolNode, ActiveOverlayRun);
            if (branchOriginDef is not null && branchOriginMatch is not null &&
                (branchOriginMatch.MatchRect.Width > 0 || branchOriginMatch.Position.X != 0 || branchOriginMatch.Position.Y != 0))
            {
                originTeach = new Point2d(branchOriginDef.WorldPosition.X, branchOriginDef.WorldPosition.Y);
                if (originTeach.X == 0 && originTeach.Y == 0 && branchOriginDef.TemplateRoi.Width > 0)
                {
                    originTeach = new Point2d(
                        branchOriginDef.TemplateRoi.X + branchOriginDef.TemplateRoi.Width / 2.0,
                        branchOriginDef.TemplateRoi.Y + branchOriginDef.TemplateRoi.Height / 2.0);
                }
                else if (originTeach.X == 0 && originTeach.Y == 0 && branchOriginDef.SearchRoi.Width > 0)
                {
                    originTeach = new Point2d(
                        branchOriginDef.SearchRoi.X + branchOriginDef.SearchRoi.Width / 2.0,
                        branchOriginDef.SearchRoi.Y + branchOriginDef.SearchRoi.Height / 2.0);
                }
                originFound = branchOriginMatch.Position;
                originAngleDeg = branchOriginMatch.AngleDeg;
            }
            else
            {
                GetOriginPose(out originTeach, out originFound, out originAngleDeg);
            }

            using var crop = cropRoi != null
                ? Geometry2D.ExtractStraightRoi(processedMat, cropRoi, default, default, 0, out _)
                : Geometry2D.ExtractStraightRoi(processedMat, targetRoi, originTeach, originFound, originAngleDeg, out _);

            if (crop.Empty() || crop.Width <= 0 || crop.Height <= 0) return;

            // Giữ nguyên ảnh màu BGR (nếu nguồn có màu) để AI ONNX khai thác đặc trưng màu sắc & texture
            using var normalizedOwned = crop.Channels() == 4
                ? crop.CvtColor(ColorConversionCodes.BGRA2BGR)
                : null;
            Mat toSave = normalizedOwned ?? crop;

            var templateDir = Path.Combine(CurrentTempWorkingDir ?? Path.Combine(Path.GetFullPath(_storeOptions.ConfigRootDirectory), ProductCode), "templates");
            Directory.CreateDirectory(templateDir);
            var fileName = Path.Combine(templateDir, $"{toolName.ToLowerInvariant()}_oc.png");

            Cv2.ImWrite(fileName, toSave);
            oc.TemplateImageFile = fileName;
            ObjectCountingEngine.ClearTemplateCache();
            RequestAutoSave();
            RefreshObjectCountingTemplatePreview();
            RaiseToolPropertyPanelsChanged();
        }

        #region Properties Binding Cho ObjectCounting

        public int ObjectCounting_NominalCount
        {
            get => SelectedObjectCountingDef()?.NominalCount ?? 1;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Max(0, value);
                if (def.NominalCount == v) return;
                def.NominalCount = v;
                OnPropertyChanged(nameof(ObjectCounting_NominalCount));
                OnPropertyChanged(nameof(ObjectCounting_MinCount));
                OnPropertyChanged(nameof(ObjectCounting_MaxCount));
                OnPropertyChanged(nameof(ObjectCounting_SpecRangeText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int ObjectCounting_Tolerance
        {
            get => SelectedObjectCountingDef()?.Tolerance ?? 0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Max(0, value);
                if (def.Tolerance == v && def.TolerancePlus == v && def.ToleranceMinus == v) return;
                def.Tolerance = v;
                OnPropertyChanged(nameof(ObjectCounting_Tolerance));
                OnPropertyChanged(nameof(ObjectCounting_TolerancePlus));
                OnPropertyChanged(nameof(ObjectCounting_ToleranceMinus));
                OnPropertyChanged(nameof(ObjectCounting_MinCount));
                OnPropertyChanged(nameof(ObjectCounting_MaxCount));
                OnPropertyChanged(nameof(ObjectCounting_SpecRangeText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int ObjectCounting_TolerancePlus
        {
            get => SelectedObjectCountingDef()?.TolerancePlus ?? 0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Max(0, value);
                if (def.TolerancePlus == v) return;
                def.TolerancePlus = v;
                OnPropertyChanged(nameof(ObjectCounting_TolerancePlus));
                OnPropertyChanged(nameof(ObjectCounting_Tolerance));
                OnPropertyChanged(nameof(ObjectCounting_MinCount));
                OnPropertyChanged(nameof(ObjectCounting_MaxCount));
                OnPropertyChanged(nameof(ObjectCounting_SpecRangeText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int ObjectCounting_ToleranceMinus
        {
            get => SelectedObjectCountingDef()?.ToleranceMinus ?? 0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Max(0, value);
                if (def.ToleranceMinus == v) return;
                def.ToleranceMinus = v;
                OnPropertyChanged(nameof(ObjectCounting_ToleranceMinus));
                OnPropertyChanged(nameof(ObjectCounting_Tolerance));
                OnPropertyChanged(nameof(ObjectCounting_MinCount));
                OnPropertyChanged(nameof(ObjectCounting_MaxCount));
                OnPropertyChanged(nameof(ObjectCounting_SpecRangeText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int ObjectCounting_MinCount => SelectedObjectCountingDef()?.MinCount ?? 0;
        public int ObjectCounting_MaxCount => SelectedObjectCountingDef()?.MaxCount ?? 0;

        public string ObjectCounting_SpecRangeText
        {
            get
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return "Chưa chọn node";
                return $"{def.NominalCount} (±{def.Tolerance}) [Cho phép: {def.MinCount} .. {def.MaxCount}]";
            }
        }

        public double ObjectCounting_MinScore
        {
            get => SelectedObjectCountingDef()?.MinScore ?? 0.65;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.1, 1.0);
                if (Math.Abs(def.MinScore - v) < 1e-4) return;
                def.MinScore = v;
                OnPropertyChanged(nameof(ObjectCounting_MinScore));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double ObjectCounting_MinAngle
        {
            get => SelectedObjectCountingDef()?.MinAngle ?? -180.0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, -360.0, 360.0);
                if (Math.Abs(def.MinAngle - v) < 1e-4) return;
                def.MinAngle = v;
                OnPropertyChanged(nameof(ObjectCounting_MinAngle));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double ObjectCounting_MaxAngle
        {
            get => SelectedObjectCountingDef()?.MaxAngle ?? 180.0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, -360.0, 360.0);
                if (Math.Abs(def.MaxAngle - v) < 1e-4) return;
                def.MaxAngle = v;
                OnPropertyChanged(nameof(ObjectCounting_MaxAngle));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double ObjectCounting_AngleStep
        {
            get => SelectedObjectCountingDef()?.AngleStep ?? 3.0;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.5, 30.0);
                if (Math.Abs(def.AngleStep - v) < 1e-4) return;
                def.AngleStep = v;
                OnPropertyChanged(nameof(ObjectCounting_AngleStep));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double ObjectCounting_MaxOverlap
        {
            get => SelectedObjectCountingDef()?.MaxOverlap ?? 0.30;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.05, 0.95);
                if (Math.Abs(def.MaxOverlap - v) < 1e-4) return;
                def.MaxOverlap = v;
                OnPropertyChanged(nameof(ObjectCounting_MaxOverlap));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public ObjectCountingAlgorithm ObjectCounting_Algorithm
        {
            get => SelectedObjectCountingDef()?.Algorithm ?? ObjectCountingAlgorithm.HybridGradientNcc;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                if (def.Algorithm == value) return;
                def.Algorithm = value;
                OnPropertyChanged(nameof(ObjectCounting_Algorithm));
                OnPropertyChanged(nameof(ObjectCounting_IsAiAlgorithm));
                OnPropertyChanged(nameof(ObjectCounting_ActiveModelStatusText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool ObjectCounting_EnableSubDegreeRefinement
        {
            get => SelectedObjectCountingDef()?.EnableSubDegreeRefinement ?? true;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null || def.EnableSubDegreeRefinement == value) return;
                def.EnableSubDegreeRefinement = value;
                OnPropertyChanged(nameof(ObjectCounting_EnableSubDegreeRefinement));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool ObjectCounting_IgnorePolarity
        {
            get => SelectedObjectCountingDef()?.IgnorePolarity ?? false;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null || def.IgnorePolarity == value) return;
                def.IgnorePolarity = value;
                OnPropertyChanged(nameof(ObjectCounting_IgnorePolarity));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double ObjectCounting_AiWeight
        {
            get => SelectedObjectCountingDef()?.AiWeight ?? 0.45;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.10, 0.85);
                if (Math.Abs(def.AiWeight - v) < 1e-4) return;
                def.AiWeight = v;
                OnPropertyChanged(nameof(ObjectCounting_AiWeight));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public string ObjectCounting_OnnxModelPath
        {
            get => SelectedObjectCountingDef()?.OnnxModelPath ?? string.Empty;
            set
            {
                var def = SelectedObjectCountingDef();
                if (def is null) return;
                var val = value ?? string.Empty;
                if (string.Equals(def.OnnxModelPath, val, StringComparison.Ordinal)) return;
                def.OnnxModelPath = val;
                OnPropertyChanged(nameof(ObjectCounting_OnnxModelPath));
                OnPropertyChanged(nameof(ObjectCounting_ActiveModelStatusText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public string ObjectCounting_ActiveModelStatusText =>
            ObjectCountingModelCatalog.DescribeActiveModelStatus(SelectedObjectCountingDef()?.OnnxModelPath);

        public string ObjectCounting_LastRunEngineInfo
        {
            get
            {
                if (SelectedNode is null || _lastRun is null) return "-";
                var r = _lastRun.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                return string.IsNullOrWhiteSpace(r?.EngineInfo) ? "-" : r!.EngineInfo!;
            }
        }

        public string ObjectCounting_LastRunFoundText
        {
            get
            {
                if (SelectedNode is null || _lastRun is null) return "-";
                var r = _lastRun.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null) return "-";
                return $"{r.FoundCount} vật thể";
            }
        }

        public string ObjectCounting_LastRunStatusText
        {
            get
            {
                if (SelectedNode is null || _lastRun is null) return "-";
                var r = _lastRun.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null) return "-";
                if (r.Pass) return "PASS (ĐẠT)";
                if (r.FoundCount < r.MinCount) return $"NG (Thiếu: {r.FoundCount} < {r.MinCount})";
                return $"NG (Thừa: {r.FoundCount} > {r.MaxCount})";
            }
        }

        public SolidColorBrush ObjectCounting_LastRunStatusBrush
        {
            get
            {
                if (SelectedNode is null || _lastRun is null) return new SolidColorBrush(Colors.Gray);
                var r = _lastRun.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                if (r is null) return new SolidColorBrush(Colors.Gray);
                return r.Pass ? new SolidColorBrush(Color.FromRgb(46, 204, 113)) : new SolidColorBrush(Color.FromRgb(231, 76, 60));
            }
        }

        public string ObjectCounting_LastRunCount => ObjectCounting_LastRunFoundText;
        public string ObjectCounting_PassStatus => ObjectCounting_LastRunStatusText;
        public SolidColorBrush ObjectCounting_PassColor => ObjectCounting_LastRunStatusBrush;

        #endregion
    }
}
