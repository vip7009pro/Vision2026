using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public sealed record SpecResultRow(
            string Tool,
            string Name,
            string RefA,
            string RefB,
            double Value,
            double Nominal,
            double TolPlus,
            double TolMinus,
            bool Pass,
            string Unit = "mm");

        public sealed record CodeDetectionRow(
            string Name,
            bool Found,
            string Text,
            bool Pass = true,
            string ExpectedSpec = "")
        {
            public string StatusText => Pass ? "PASS" : "NG";
            public Brush StatusBrush => Pass ? Brushes.ForestGreen : Brushes.Crimson;
            public Brush StatusBgBrush => Pass ? FrozenBrush(0xDC, 0xED, 0xC8) : FrozenBrush(0xFF, 0xCD, 0xD2);
            public string DetailText => !Found
                ? "⚠️ Không đọc được mã"
                : (!Pass && !string.IsNullOrWhiteSpace(ExpectedSpec) ? $"⚠️ Không khớp Spec: '{ExpectedSpec}'" : (string.IsNullOrWhiteSpace(ExpectedSpec) ? "Đọc thành công" : $"Khớp Spec: '{ExpectedSpec}'"));
        }
        public sealed record OcrResultRow(string Name, bool Pass, string Text, double Confidence);

        public bool ShowCodeDetectionSection => IsCodeDetectionNode || CodeDetectionResults.Count > 0;

        public sealed record SurfaceCompareDebugPick(int Index, string DisplayName);
        public sealed record ContourCompareDebugPick(int Index, string DisplayName);

        public sealed record ToolTimingRow(string Name, int TimeMs);

        /// <summary>
        /// Một ô trong "Phân bổ thời gian" (timing breakdown): 1 ô cho TỔNG, các ô cho pha
        /// không thuộc tool nào (hiệu chuẩn/undistort, preprocess), và 1 ô cho MỖI TOOL CÓ TRÊN CANVAS.
        /// </summary>
        public sealed record TimingChipRow(string Label, string ValueText, Brush ChipBrush, string ToolTip);

        public ObservableCollection<TimingChipRow> TimingBreakdown { get; } = new();

        /// <summary>True khi dải phân bổ thời gian có ô "nằm ngoài tổng" (thời gian chụp/đọc ảnh nguồn).</summary>
        [ObservableProperty]
        private bool _hasOutOfTotalTimingChip;

        public ObservableCollection<SpecResultRow> SpecResults { get; } = new();

        public ObservableCollection<CodeDetectionRow> CodeDetectionResults { get; } = new();
        public ObservableCollection<OcrResultRow> OcrResults { get; } = new();

        public ObservableCollection<SurfaceCompareDebugPick> SurfaceCompareDebugItems { get; } = new();
        public ObservableCollection<ContourCompareDebugPick> ContourCompareDebugItems { get; } = new();

        public ObservableCollection<ToolTimingRow> ToolTimings { get; } = new();

        private InspectionResult? _lastResult;
        public InspectionResult? LastResult
        {
            get => _lastResult;
            set
            {
                _lastResult = value;
                OnPropertyChanged(nameof(LastResult));
                OnLastResultChanged(value);
            }
        }

        private string _resultStatusText = "Chờ kiểm tra";
        public string ResultStatusText
        {
            get => _resultStatusText;
            set => SetProperty(ref _resultStatusText, value);
        }

        private Brush _resultBackgroundBrush = new SolidColorBrush(Color.FromRgb(240, 240, 240));
        public Brush ResultBackgroundBrush
        {
            get => _resultBackgroundBrush;
            set => SetProperty(ref _resultBackgroundBrush, value);
        }

        private Brush _resultBorderBrush = new SolidColorBrush(Color.FromRgb(220, 220, 220));
        public Brush ResultBorderBrush
        {
            get => _resultBorderBrush;
            set => SetProperty(ref _resultBorderBrush, value);
        }

        private Brush _resultForegroundBrush = Brushes.Gray;
        public Brush ResultForegroundBrush
        {
            get => _resultForegroundBrush;
            set => SetProperty(ref _resultForegroundBrush, value);
        }

        private string _ngReasonsText = "";
        public string NgReasonsText
        {
            get => _ngReasonsText;
            set => SetProperty(ref _ngReasonsText, value);
        }

        private bool _isNg = false;
        public bool IsNg
        {
            get => _isNg;
            set => SetProperty(ref _isNg, value);
        }

        private string _originScoreText = "";
        public string OriginScoreText
        {
            get => _originScoreText;
            set => SetProperty(ref _originScoreText, value);
        }

        private SurfaceCompareDebugPick? _selectedSurfaceCompareDebugPick;
        public SurfaceCompareDebugPick? SelectedSurfaceCompareDebugPick
        {
            get => _selectedSurfaceCompareDebugPick;
            set
            {
                if (SetProperty(ref _selectedSurfaceCompareDebugPick, value))
                {
                    if (!_surfaceCompareDebugRebuildInProgress)
                    {
                        UpdateSurfaceCompareDebugImages();
                    }
                }
            }
        }

        private ImageSource? _debugTemplate;
        public ImageSource? DebugTemplate
        {
            get => _debugTemplate;
            set => SetProperty(ref _debugTemplate, value);
        }

        private ImageSource? _debugCurrent;
        public ImageSource? DebugCurrent
        {
            get => _debugCurrent;
            set => SetProperty(ref _debugCurrent, value);
        }

        private ImageSource? _debugBinary;
        public ImageSource? DebugBinary
        {
            get => _debugBinary;
            set => SetProperty(ref _debugBinary, value);
        }

        private ImageSource? _debugDiff;
        public ImageSource? DebugDiff
        {
            get => _debugDiff;
            set => SetProperty(ref _debugDiff, value);
        }

        private string _debugBinaryCaption = "Diff Thô";
        public string DebugBinaryCaption
        {
            get => _debugBinaryCaption;
            set => SetProperty(ref _debugBinaryCaption, value);
        }

        private string _debugDiffCaption = "Diff Morphed";
        public string DebugDiffCaption
        {
            get => _debugDiffCaption;
            set => SetProperty(ref _debugDiffCaption, value);
        }

        private bool _surfaceCompareDebugRebuildInProgress;

        private ContourCompareDebugPick? _selectedContourCompareDebugPick;
        public ContourCompareDebugPick? SelectedContourCompareDebugPick
        {
            get => _selectedContourCompareDebugPick;
            set
            {
                if (SetProperty(ref _selectedContourCompareDebugPick, value))
                {
                    if (!_contourCompareDebugRebuildInProgress)
                    {
                        UpdateContourCompareDebugImages();
                    }
                }
            }
        }

        private ImageSource? _contourCompareDebugTemplate;
        public ImageSource? ContourCompare_DebugTemplate
        {
            get => _contourCompareDebugTemplate;
            set => SetProperty(ref _contourCompareDebugTemplate, value);
        }

        private ImageSource? _contourCompareDebugCurrent;
        public ImageSource? ContourCompare_DebugCurrent
        {
            get => _contourCompareDebugCurrent;
            set => SetProperty(ref _contourCompareDebugCurrent, value);
        }

        private ImageSource? _contourCompareDebugEdges;
        public ImageSource? ContourCompare_DebugEdges
        {
            get => _contourCompareDebugEdges;
            set => SetProperty(ref _contourCompareDebugEdges, value);
        }

        private ImageSource? _contourCompareDebugOverlay;
        public ImageSource? ContourCompare_DebugOverlay
        {
            get => _contourCompareDebugOverlay;
            set => SetProperty(ref _contourCompareDebugOverlay, value);
        }

        private string _contourCompareDebugInfoText = "Chạy kiểm tra (Run Once) để xem ảnh debug";
        public string ContourCompare_DebugInfoText
        {
            get => _contourCompareDebugInfoText;
            set => SetProperty(ref _contourCompareDebugInfoText, value);
        }

        private bool _contourCompareDebugRebuildInProgress;

        public event Func<InspectionResult, VisionConfig, Task>? InspectionCompletedAsync;

        private void OnLastResultChanged(InspectionResult? value)
        {
            RefreshInspectionDashboard(value);

            if (value != null && _config != null && InspectionCompletedAsync != null)
            {
                _ = InspectionCompletedAsync.Invoke(value, _config);
            }

            // Kích hoạt kịch bản nháy đèn cảnh báo NG nếu phát hiện lỗi
            if (value != null && !value.Pass)
            {
                try
                {
                    var patternService = _serviceProvider?.GetService(typeof(VisionInspectionApp.Application.LightingController.LightingPatternService)) as VisionInspectionApp.Application.LightingController.LightingPatternService;
                    var settingsService = _serviceProvider?.GetService(typeof(VisionInspectionApp.UI.Services.GlobalAppSettingsService)) as VisionInspectionApp.UI.Services.GlobalAppSettingsService;
                    var lSettings = settingsService?.Settings?.Lighting;
                    if (patternService != null && lSettings != null && lSettings.EnableNgPattern)
                    {
                        _ = patternService.PlayNgPatternAsync(
                            lSettings.EnableNgPattern,
                            lSettings.NgPatternId,
                            lSettings.Patterns,
                            lSettings.ChannelCount);
                    }
                }
                catch { }
            }
        }

        private void RefreshInspectionDashboard(InspectionResult? res)
        {
            if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
            {
                System.Windows.Application.Current.Dispatcher.Invoke(() => RefreshInspectionDashboard(res));
                return;
            }

            RefreshSpecResults(res);
            RefreshCodeDetectionResults(res);
            RefreshOcrResults(res);
            RefreshTimings(res);
            RefreshTimingBreakdown(res);
            RebuildSurfaceCompareDebugSelector(res);
            RebuildContourCompareDebugSelector(res);
            UpdateResultSummary(res);
        }

        private void RefreshTimings(InspectionResult? res)
        {
            ToolTimings.Clear();
            foreach (var row in InspectionResultSummaryBuilder.BuildToolTimingRows(res))
            {
                ToolTimings.Add(row);
            }
        }

        private static Brush FrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void RefreshTimingBreakdown(InspectionResult? res)
        {
            TimingBreakdown.Clear();
            var chips = InspectionResultSummaryBuilder.BuildTimingBreakdownChips(res, _config, out var hasOutOfTotal);
            foreach (var chip in chips)
            {
                TimingBreakdown.Add(chip);
            }
            HasOutOfTotalTimingChip = hasOutOfTotal;
        }

        private void UpdateResultSummary(InspectionResult? res)
        {
            if (res is null)
            {
                ResultStatusText = "Chờ kiểm tra";
                ResultBackgroundBrush = new SolidColorBrush(Color.FromRgb(240, 240, 240));
                ResultBorderBrush = new SolidColorBrush(Color.FromRgb(220, 220, 220));
                ResultForegroundBrush = Brushes.Gray;
                NgReasonsText = "";
                IsNg = false;
                OriginScoreText = "";
                return;
            }

            OriginScoreText = InspectionResultSummaryBuilder.BuildOriginScoreText(res);

            if (res.Pass)
            {
                ResultStatusText = "OK";
                ResultBackgroundBrush = new SolidColorBrush(Color.FromRgb(232, 245, 233));
                ResultBorderBrush = new SolidColorBrush(Color.FromRgb(76, 175, 80));
                ResultForegroundBrush = new SolidColorBrush(Color.FromRgb(46, 125, 50));
                NgReasonsText = "";
                IsNg = false;
            }
            else
            {
                ResultStatusText = "NG";
                ResultBackgroundBrush = new SolidColorBrush(Color.FromRgb(255, 235, 238));
                ResultBorderBrush = new SolidColorBrush(Color.FromRgb(239, 83, 80));
                ResultForegroundBrush = new SolidColorBrush(Color.FromRgb(198, 40, 40));
                IsNg = true;

                NgReasonsText = InspectionResultSummaryBuilder.BuildNgReasonsText(res);
            }

            // ⚠️ KHÔNG đẩy vào thanh "20 con hàng gần nhất" ở đây nữa!
            // UpdateResultSummary() là hàm RENDER, được gọi từ RefreshInspectionDashboard(), mà hàm này
            // lại chạy 2 lần cho mỗi lần kiểm tra (1 lần trực tiếp + 1 lần qua setter LastResult)
            // => thanh 20 nấc bị nhảy 2 nấc mỗi lần Run Once.
            // Việc đẩy lịch sử nay do PublishInspectionResult() đảm nhiệm, gọi ĐÚNG 1 LẦN cho mỗi kết quả.
        }

        public string SpecResultsValueHeader => InspectionResultSummaryBuilder.IsConfigCalibrated(_config) ? "Value (mm)" : "Value (px)";

        private void RefreshSpecResults(InspectionResult? res)
        {
            SpecResults.Clear();
            OnPropertyChanged(nameof(SpecResultsValueHeader));
            foreach (var row in InspectionResultSummaryBuilder.BuildSpecResultRows(res, _config, Blob_DistanceUnitText, includeAllTools: false))
            {
                SpecResults.Add(row);
            }
        }

        private void RefreshCodeDetectionResults(InspectionResult? res)
        {
            CodeDetectionResults.Clear();
            foreach (var row in InspectionResultSummaryBuilder.BuildCodeDetectionRows(res))
            {
                CodeDetectionResults.Add(row);
            }
            OnPropertyChanged(nameof(ShowCodeDetectionSection));
        }

        private void RefreshOcrResults(InspectionResult? res)
        {
            OcrResults.Clear();
            foreach (var row in InspectionResultSummaryBuilder.BuildOcrRows(res))
            {
                OcrResults.Add(row);
            }
        }

        private void RebuildSurfaceCompareDebugSelector(InspectionResult? res)
        {
            _surfaceCompareDebugRebuildInProgress = true;
            try
            {
                SurfaceCompareDebugItems.Clear();
                if (res?.SurfaceCompares is not null)
                {
                    int index = 0;
                    foreach (var sc in res.SurfaceCompares)
                    {
                        SurfaceCompareDebugItems.Add(new SurfaceCompareDebugPick(index, sc.Name));
                        index++;
                    }
                }

                SelectedSurfaceCompareDebugPick = null;
            }
            finally
            {
                _surfaceCompareDebugRebuildInProgress = false;
            }
            SelectSurfaceCompareDebugNode(SelectedNode);
            UpdateSurfaceCompareDebugImages();
        }

        private void UpdateSurfaceCompareDebugImages()
        {
            var pick = SelectedSurfaceCompareDebugPick;
            var list = _lastResult?.SurfaceCompares;
            if (pick is null || list is null || pick.Index < 0 || pick.Index >= list.Count)
            {
                DebugTemplate = null;
                DebugCurrent = null;
                DebugBinary = null;
                DebugDiff = null;
                DebugBinaryCaption = "Diff Thô";
                DebugDiffCaption = "Diff Morphed";
                return;
            }

            var item = list[pick.Index];
            DebugTemplate = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.TemplateImage);
            DebugCurrent = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.CurrentImage);
            DebugBinary = SurfaceCompareDebugImageHelper.BuildBinaryMaskThumbnail(item.BinaryImage, isMorphedDiff: false, out int rawWhitePx);
            DebugDiff = SurfaceCompareDebugImageHelper.BuildBinaryMaskThumbnail(item.DiffImage, isMorphedDiff: true, out int morphWhitePx);
            DebugBinaryCaption = $"Diff Thô ({rawWhitePx:N0} px)";
            DebugDiffCaption = $"Diff Morphed ({morphWhitePx:N0} px · {item.Count} lỗi)";
        }

        public void OpenSurfaceCompareDebugPopup(string kind)
        {
            var pick = SelectedSurfaceCompareDebugPick;
            var list = _lastResult?.SurfaceCompares;
            if (pick is null || list is null || pick.Index < 0 || pick.Index >= list.Count)
            {
                return;
            }

            var item = list[pick.Index];
            switch (kind)
            {
                case "Template":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("Template", $"{item.Name} — Template", item.TemplateImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
                case "Current":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("Current", $"{item.Name} — Current", item.CurrentImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
                case "Binary":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("Binary", $"{item.Name} — Diff Thô", item.BinaryImage, isBinaryMask: true, isMorphedDiff: false);
                    break;
                case "Diff":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("Diff", $"{item.Name} — Diff Morphed ({item.Count} lỗi)", item.DiffImage, isBinaryMask: true, isMorphedDiff: true);
                    break;
            }
        }

        private void SelectSurfaceCompareDebugNode(ToolGraphNodeViewModel? node)
        {
            SelectedSurfaceCompareDebugPick = node is not null && string.Equals(node.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase)
                ? SurfaceCompareDebugItems.FirstOrDefault(item => string.Equals(item.DisplayName, node.RefName, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        private void RebuildContourCompareDebugSelector(InspectionResult? res)
        {
            _contourCompareDebugRebuildInProgress = true;
            try
            {
                ContourCompareDebugItems.Clear();
                if (res?.ContourCompares is not null)
                {
                    int index = 0;
                    foreach (var cc in res.ContourCompares)
                    {
                        ContourCompareDebugItems.Add(new ContourCompareDebugPick(index, cc.Name));
                        index++;
                    }
                }

                SelectedContourCompareDebugPick = null;
            }
            finally
            {
                _contourCompareDebugRebuildInProgress = false;
            }
            SelectContourCompareDebugNode(SelectedNode);
            UpdateContourCompareDebugImages();
        }

        private void UpdateContourCompareDebugImages()
        {
            var pick = SelectedContourCompareDebugPick;
            var list = _lastResult?.ContourCompares;
            if (pick is null || list is null || pick.Index < 0 || pick.Index >= list.Count)
            {
                ContourCompare_DebugTemplate = null;
                ContourCompare_DebugCurrent = null;
                ContourCompare_DebugEdges = null;
                ContourCompare_DebugOverlay = null;
                ContourCompare_DebugInfoText = "Chạy kiểm tra (Run Once) để xem ảnh so sánh 2 contour";
                return;
            }

            var item = list[pick.Index];
            ContourCompare_DebugTemplate = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.DebugTemplateImage);
            ContourCompare_DebugCurrent = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.DebugCurrentImage);
            ContourCompare_DebugEdges = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.DebugEdgesImage);
            ContourCompare_DebugOverlay = SurfaceCompareDebugImageHelper.ByteToBitmapSource(item.DebugOverlayImage);

            if (item.DebugTemplateImage is null && item.DebugCurrentImage is null && item.DebugEdgesImage is null && item.DebugOverlayImage is null)
            {
                ContourCompare_DebugInfoText = $"{item.Name} — Không tạo ảnh debug khi chạy liên tục";
                return;
            }

            string status = item.Pass ? "OK" : "NG";
            string alignSummary = $"dx={item.AlignedDx:0.##}, dy={item.AlignedDy:0.##}, Δθ={item.AlignedAngleDeg:0.##}°";
            ContourCompare_DebugInfoText = string.IsNullOrWhiteSpace(item.DiagnosticMessage)
                ? $"{item.Name} [{status}] | {alignSummary}"
                : $"{item.Name} [{status}] | {alignSummary} — {item.DiagnosticMessage}";
        }

        public void OpenContourCompareDebugPopup(string kind)
        {
            var pick = SelectedContourCompareDebugPick;
            var list = _lastResult?.ContourCompares;
            if (pick is null || list is null || pick.Index < 0 || pick.Index >= list.Count)
            {
                return;
            }

            var item = list[pick.Index];
            switch (kind)
            {
                case "Template":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("CC_Template", $"{item.Name} — Template Contour (Vàng)", item.DebugTemplateImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
                case "Current":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("CC_Current", $"{item.Name} — Current Aligned (Cyan)", item.DebugCurrentImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
                case "Edges":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("CC_Edges", $"{item.Name} — Edge Compare (Vàng=Mẫu, Cyan=Thực tế, Xanh=Khớp)", item.DebugEdgesImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
                case "Overlay":
                    SurfaceCompareDebugImageHelper.ShowFullResolutionPopup("CC_Overlay", $"{item.Name} — Overlay (Xanh=Đạt, Đỏ=Lỗi, MaxDist={item.MaxDistancePx:0.##}px)", item.DebugOverlayImage, isBinaryMask: false, isMorphedDiff: false);
                    break;
            }
        }

        private void SelectContourCompareDebugNode(ToolGraphNodeViewModel? node)
        {
            SelectedContourCompareDebugPick = node is not null && string.Equals(node.Type, "ContourCompare", StringComparison.OrdinalIgnoreCase)
                ? ContourCompareDebugItems.FirstOrDefault(item => string.Equals(item.DisplayName, node.RefName, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        private static ImageSource? ByteToBitmapSource(byte[]? bytes)
        {
            if (bytes is null || bytes.Length == 0) return null;
            try
            {
                using var stream = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }
    }
}
