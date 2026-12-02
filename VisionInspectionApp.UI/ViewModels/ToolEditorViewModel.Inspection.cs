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
            UpdateResultSummary(res);
        }

        private void RefreshTimings(InspectionResult? res)
        {
            ToolTimings.Clear();
            if (res?.Timings?.NodeTimings is null) return;

            foreach (var kvp in res.Timings.NodeTimings.OrderByDescending(x => x.Value))
            {
                ToolTimings.Add(new ToolTimingRow(kvp.Key, kvp.Value));
            }
        }

        private static readonly Brush TimingTotalBrush = FrozenBrush(0x4C, 0xAF, 0x50);
        private static readonly Brush TimingPhaseBrush = FrozenBrush(0x29, 0xB6, 0xF6);
        private static readonly Brush TimingToolBrush = FrozenBrush(0xCE, 0x93, 0xD8);
        private static readonly Brush TimingSourceBrush = FrozenBrush(0xFF, 0xB7, 0x4D);

        private static Brush FrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Dựng dải "PHÂN BỔ THỜI GIAN" ĐỘNG theo đúng các tool CÓ TRÊN CANVAS
        /// (trước đây là 7 ô cố định: Total/Origin/Point/Line/Distance/Condition/Defect
        /// nên thiếu rất nhiều tool và không khớp với tổng thời gian).
        ///
        /// Nguyên tắc kế toán thời gian:
        ///   TotalMs (engine) = Hiệu chuẩn/Undistort + Preprocess toàn ảnh + Σ(tool trong engine) + Khác
        ///   Thời gian ảnh nguồn (chụp/đọc ảnh) do UI đo và NẰM NGOÀI TotalMs → hiển thị riêng.
        /// </summary>
        private void RefreshTimingBreakdown(InspectionResult? res)
        {
            TimingBreakdown.Clear();

            var timings = res?.Timings;
            if (timings is null) return;

            // 1) TỔNG thời gian engine (đúng bằng giá trị chip "TỔNG (ms)" ở thẻ kết quả).
            TimingBreakdown.Add(new TimingChipRow(
                "TỔNG",
                $"{timings.TotalMs:0.0}",
                TimingTotalBrush,
                $"Tổng thời gian engine chạy flow (InspectionService.Inspect): {timings.TotalMs} ms.\n" +
                "KHÔNG bao gồm thời gian chụp/đọc ảnh nguồn (đo ở tầng UI)."));

            // 2) Từng pha "khung" nằm trong TotalMs nhưng không thuộc tool nào — TƯỜNG MINH từng pha.
            AddTimingPhaseChip("Khởi tạo", timings.FrameworkSetupMs,
                "Dựng chỉ mục node/edge, dictionary tra cứu, Lazy/cache và khai báo local function.");

            AddTimingPhaseChip("Hiệu chuẩn", timings.CalibrationUndistortMs,
                "EnsureCalibration + Undistort ảnh full-size (20MP).");

            AddTimingPhaseChip("Tải template", timings.OriginTemplateLoadMs,
                "Nạp file ảnh template của tool Origin + chuyển sang ảnh gray.");

            AddTimingPhaseChip("Chờ slot tool", timings.ToolQueueWaitMs,
                "Tổng thời gian các heavy tool phải CHỜ slot chạy (semaphore) + độ trễ scheduling.\n" +
                "Đây là thời gian xếp hàng, KHÔNG phải thời gian tính toán của tool.");

            AddTimingPhaseChip("Preprocess", timings.GlobalPreprocessMs,
                "Preprocess toàn ảnh (global preprocess) dùng chung cho nhiều tool — không thuộc riêng tool nào.");

            // 3) Một ô cho MỖI TOOL CÓ TRÊN CANVAS, theo đúng thứ tự trong ToolGraph.
            //    Node nguồn ảnh (ImageSource) được đo ở UI nên xếp cuối và ghi rõ "ngoài tổng".
            var sourceNodes = new List<(string Name, int Ms)>();
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var graphNodes = _config?.ToolGraph?.Nodes;
            if (graphNodes is not null)
            {
                foreach (var node in graphNodes)
                {
                    var name = node?.RefName;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    if (!timings.NodeTimings.TryGetValue(name, out var ms)) continue;
                    if (!placed.Add(name)) continue;

                    if (timings.SourceNodeNames.Contains(name))
                    {
                        sourceNodes.Add((name, ms));
                        continue;
                    }

                    TimingBreakdown.Add(new TimingChipRow(
                        ShortChipLabel(name),
                        $"{ms:0.0}",
                        TimingToolBrush,
                        $"{name} ({node!.Type}): {ms} ms — nằm trong TỔNG."));
                }
            }

            // 3b) Các node khác đã chạy nhưng không (còn) nằm trong ToolGraph
            //     (node PLC/DB, node thuộc nhánh đã đổi...). Vẫn hiển thị để không mất dữ liệu.
            foreach (var kvp in timings.NodeTimings)
            {
                if (placed.Contains(kvp.Key)) continue;
                if (timings.SourceNodeNames.Contains(kvp.Key)) continue;
                placed.Add(kvp.Key);

                TimingBreakdown.Add(new TimingChipRow(
                    ShortChipLabel(kvp.Key),
                    $"{kvp.Value:0.0}",
                    TimingToolBrush,
                    $"{kvp.Key}: {kvp.Value} ms — nằm trong TỔNG."));
            }

            // 4) Hai khối đánh giá gộp (mỗi khối không có node riêng để đo).
            AddTimingPhaseChip("Điều kiện", timings.ConditionsMs,
                "Đánh giá toàn bộ biểu thức điều kiện logic (Conditions) của job.");

            AddTimingPhaseChip("Defect", timings.DefectsNetMs,
                $"Phát hiện khuyết tật (defect detection): {timings.DefectsNetMs} ms.\n" +
                $"Đã trừ {timings.GlobalPreprocessMs} ms preprocess toàn ảnh dùng chung (hiển thị riêng).");

            // 5) Phần còn lại — chỉ còn là ghép kết quả + sai số làm tròn ms.
            AddTimingPhaseChip("Ghép KQ & làm tròn", timings.ResultAssemblyMs,
                $"Phần còn lại của TỔNG sau khi trừ HẾT mọi pha đo được: {timings.ResultAssemblyMs} ms.\n" +
                "Bao gồm: ghép/khởi tạo đối tượng kết quả, cập nhật tracking sản phẩm,\n" +
                "và sai số làm tròn (mỗi tool/node được làm tròn XUỐNG theo ms).\n" +
                "Con số này LUÔN nhỏ; nếu phình to nghĩa là có pha chưa được đo.");

            // 6) Thời gian ảnh nguồn — NẰM NGOÀI TỔNG, hiển thị riêng để không gây nhầm lẫn.
            foreach (var (name, ms) in sourceNodes)
            {
                TimingBreakdown.Add(new TimingChipRow(
                    ShortChipLabel(name),
                    $"{ms:0.0}",
                    TimingSourceBrush,
                    $"{name} (nguồn ảnh: chụp camera / đọc file): {ms} ms.\n" +
                    "⚠️ NẰM NGOÀI TỔNG — thời gian này được đo ở tầng UI trước khi gọi engine."));
            }

            if (timings.SourceCaptureMs > 0 && sourceNodes.Count == 0)
            {
                TimingBreakdown.Add(new TimingChipRow(
                    "Chụp ảnh",
                    $"{timings.SourceCaptureMs:0.0}",
                    TimingSourceBrush,
                    $"Chuẩn bị ảnh nguồn: {timings.SourceCaptureMs} ms.\n⚠️ NẰM NGOÀI TỔNG."));
            }

            HasOutOfTotalTimingChip = sourceNodes.Count > 0 || timings.SourceCaptureMs > 0;
        }

        /// <summary>Thêm 1 ô thời gian cho một pha (bỏ qua nếu pha không tốn thời gian).</summary>
        private void AddTimingPhaseChip(string label, int ms, string toolTip)
        {
            if (ms <= 0) return;

            TimingBreakdown.Add(new TimingChipRow(label, $"{ms:0.0}", TimingPhaseBrush, $"{label}: {ms} ms — nằm trong TỔNG.\n{toolTip}"));
        }

        /// <summary>Rút ngắn nhãn ô thời gian cho vừa (giữ tối đa 10 ký tự).</summary>
        private static string ShortChipLabel(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "-";
            var trimmed = name.Trim();
            return trimmed.Length <= 10 ? trimmed : trimmed[..9] + "…";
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

            if (res.Origin is not null)
            {
                OriginScoreText = $"Origin Score: {res.Origin.Score:F3} (Min: {res.Origin.Threshold:F2}) -> {(res.Origin.Pass ? "PASS" : "FAIL")}";
            }
            else
            {
                OriginScoreText = "Origin: N/A";
            }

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

                var reasons = new List<string>();
                if (res.Origin is not null && !res.Origin.Pass)
                {
                    reasons.Add($"• Lỗi Origin '{res.Origin.Name}': Score {res.Origin.Score:F3} < Ngưỡng {res.Origin.Threshold:F2}");
                }

                if (res.Points is not null)
                {
                    foreach (var p in res.Points.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi Point '{p.Name}': Score {p.Score:F3} < Ngưỡng {p.Threshold:F2}");
                    }
                }

                if (res.Lines is not null)
                {
                    foreach (var l in res.Lines.Where(x => !x.Found))
                    {
                        reasons.Add($"• Lỗi Line '{l.Name}': Không tìm thấy đủ cạnh");
                    }
                }

                if (res.Distances is not null)
                {
                    foreach (var d in res.Distances.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi Distance '{d.Name}': Giá trị {d.Value:F3}mm nằm ngoài khoảng [{d.Nominal + d.TolMinus:F3}, {d.Nominal + d.TolPlus:F3}]");
                    }
                }

                if (res.LineToLineDistances is not null)
                {
                    foreach (var l2l in res.LineToLineDistances.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi LineLineDist '{l2l.Name}': Giá trị {l2l.Value:F3}mm nằm ngoài khoảng [{l2l.Nominal + l2l.TolMinus:F3}, {l2l.Nominal + l2l.TolPlus:F3}]");
                    }
                }

                if (res.PointToLineDistances is not null)
                {
                    foreach (var p2l in res.PointToLineDistances.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi PointLineDist '{p2l.Name}': Giá trị {p2l.Value:F3}mm nằm ngoài khoảng [{p2l.Nominal + p2l.TolMinus:F3}, {p2l.Nominal + p2l.TolPlus:F3}]");
                    }
                }

                if (res.SegmentLineDistances is not null)
                {
                    foreach (var sld in res.SegmentLineDistances.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi SegmentLineDist '{sld.Name}': Giá trị {sld.Value:F3}mm nằm ngoài khoảng [{sld.Nominal + sld.TolMinus:F3}, {sld.Nominal + sld.TolPlus:F3}]");
                    }
                }

                if (res.Angles is not null)
                {
                    foreach (var a in res.Angles.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi Angle '{a.Name}': Giá trị {a.ValueDeg:F3}° nằm ngoài khoảng [{a.Nominal + a.TolMinus:F3}, {a.Nominal + a.TolPlus:F3}]");
                    }
                }

                if (res.EdgePairs is not null)
                {
                    foreach (var ep in res.EdgePairs.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi EdgePair '{ep.Name}': Giá trị {ep.Value:F3}mm nằm ngoài khoảng [{ep.Nominal + ep.TolMinus:F3}, {ep.Nominal + ep.TolPlus:F3}]");
                    }
                }

                if (res.EdgePairDetections is not null)
                {
                    foreach (var epd in res.EdgePairDetections.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi EdgePairDetect '{epd.Name}': Giá trị {epd.Value:F3}mm nằm ngoài khoảng [{epd.Nominal + epd.TolMinus:F3}, {epd.Nominal + epd.TolPlus:F3}]");
                    }
                }

                if (res.LinePairDetections is not null)
                {
                    foreach (var lpd in res.LinePairDetections.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi LinePairDetect '{lpd.Name}': Giá trị {lpd.Value:F3}mm nằm ngoài khoảng [{lpd.Nominal + lpd.TolMinus:F3}, {lpd.Nominal + lpd.TolPlus:F3}]");
                    }
                }

                if (res.Diameters is not null)
                {
                    foreach (var dia in res.Diameters.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi Diameter '{dia.Name}': Giá trị {dia.Value:F3}mm nằm ngoài khoảng [{dia.Nominal + dia.TolMinus:F3}, {dia.Nominal + dia.TolPlus:F3}]");
                    }
                }

                if (res.Conditions is not null)
                {
                    foreach (var c in res.Conditions.Where(x => !x.Pass))
                    {
                        var errStr = string.IsNullOrWhiteSpace(c.Error) ? "" : $" ({c.Error})";
                        reasons.Add($"• Lỗi Condition '{c.Name}': Biểu thức [{c.Expression}] sai{errStr}");
                    }
                }

                if (res.SurfaceCompares is not null)
                {
                    foreach (var sc in res.SurfaceCompares.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi SurfaceCompare '{sc.Name}': Phát hiện {sc.Count} điểm lỗi (Diện tích tối đa: {sc.MaxArea} px)");
                    }
                }

                if (res.CodeDetections is not null)
                {
                    foreach (var cd in res.CodeDetections.Where(x => !x.Pass))
                    {
                        if (!cd.Found)
                        {
                            reasons.Add($"• Lỗi CodeDetection '{cd.Name}': Không đọc được mã (Barcode/QR)");
                        }
                        else
                        {
                            reasons.Add($"• Lỗi CodeDetection '{cd.Name}': Mã đọc được '{cd.Text}' không khớp tiêu chuẩn '{cd.ExpectedSpec}'");
                        }
                    }
                }

                if (res.Ocrs is not null)
                {
                    foreach (var ocr in res.Ocrs.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi OCR '{ocr.Name}': '{(ocr.Found ? ocr.RecognizedText : "Không đọc được ký tự")}' (Tiêu chuẩn: '{ocr.ExpectedSpec}')");
                    }
                }

                if (res.ColorDiffs is not null)
                {
                    foreach (var cd in res.ColorDiffs.Where(x => !x.Pass))
                    {
                        reasons.Add($"• Lỗi ColorDiff '{cd.Name}': ΔE = {cd.DeltaE:F2} > Ngưỡng tối đa {cd.MaxDeltaE:F2}");
                    }
                }

                if (reasons.Count == 0)
                {
                    reasons.Add("• Không đạt tiêu chí đánh giá chung (Một hoặc nhiều tool/điều kiện trong Flow bị NG).");
                }

                NgReasonsText = string.Join("\n", reasons);
            }

            // ⚠️ KHÔNG đẩy vào thanh "20 con hàng gần nhất" ở đây nữa!
            // UpdateResultSummary() là hàm RENDER, được gọi từ RefreshInspectionDashboard(), mà hàm này
            // lại chạy 2 lần cho mỗi lần kiểm tra (1 lần trực tiếp + 1 lần qua setter LastResult)
            // => thanh 20 nấc bị nhảy 2 nấc mỗi lần Run Once.
            // Việc đẩy lịch sử nay do PublishInspectionResult() đảm nhiệm, gọi ĐÚNG 1 LẦN cho mỗi kết quả.
        }

        public string SpecResultsValueHeader => (_config is not null && _config.PixelsPerMm > 0 && Math.Abs(_config.PixelsPerMm - 1.0) > 1e-6) ? "Value (mm)" : "Value (px)";

        private void RefreshSpecResults(InspectionResult? res)
        {
            SpecResults.Clear();
            OnPropertyChanged(nameof(SpecResultsValueHeader));
            if (res is null) return;

            var isCalibrated = _config is not null && _config.PixelsPerMm > 0 && Math.Abs(_config.PixelsPerMm - 1.0) > 1e-6;
            var distUnit = isCalibrated ? "mm" : "px";

            if (res.Distances is not null)
            {
                foreach (var d in res.Distances)
                {
                    SpecResults.Add(new SpecResultRow(
                        "Distance",
                        d.Name,
                        d.PointA,
                        d.PointB,
                        d.Value,
                        d.Nominal,
                        d.TolPlus,
                        d.TolMinus,
                        d.Pass,
                        distUnit));
                }
            }

            if (res.LineToLineDistances is not null)
            {
                foreach (var l2l in res.LineToLineDistances)
                {
                    SpecResults.Add(new SpecResultRow(
                        "LineLineDist",
                        l2l.Name,
                        l2l.RefA,
                        l2l.RefB,
                        l2l.Value,
                        l2l.Nominal,
                        l2l.TolPlus,
                        l2l.TolMinus,
                        l2l.Pass,
                        distUnit));
                }
            }

            if (res.PointToLineDistances is not null)
            {
                foreach (var p2l in res.PointToLineDistances)
                {
                    SpecResults.Add(new SpecResultRow(
                        "PointLineDist",
                        p2l.Name,
                        p2l.RefA,
                        p2l.RefB,
                        p2l.Value,
                        p2l.Nominal,
                        p2l.TolPlus,
                        p2l.TolMinus,
                        p2l.Pass,
                        distUnit));
                }
            }

            if (res.SegmentLineDistances is not null)
            {
                foreach (var sld in res.SegmentLineDistances)
                {
                    SpecResults.Add(new SpecResultRow(
                        "SegmentLineDist",
                        sld.Name,
                        sld.RefA,
                        sld.RefB,
                        sld.Value,
                        sld.Nominal,
                        sld.TolPlus,
                        sld.TolMinus,
                        sld.Pass,
                        distUnit));
                }
            }

            if (res.Angles is not null)
            {
                foreach (var ang in res.Angles)
                {
                    SpecResults.Add(new SpecResultRow(
                        "Angle",
                        ang.Name,
                        ang.LineA,
                        ang.LineB,
                        ang.ValueDeg,
                        ang.Nominal,
                        ang.TolPlus,
                        ang.TolMinus,
                        ang.Pass,
                        "°"));
                }
            }

            if (res.EdgePairs is not null)
            {
                foreach (var ep in res.EdgePairs)
                {
                    SpecResults.Add(new SpecResultRow(
                        "EdgePair",
                        ep.Name,
                        ep.RefA,
                        ep.RefB,
                        ep.Value,
                        ep.Nominal,
                        ep.TolPlus,
                        ep.TolMinus,
                        ep.Pass,
                        distUnit));
                }
            }

            if (res.EdgePairDetections is not null)
            {
                foreach (var epd in res.EdgePairDetections)
                {
                    SpecResults.Add(new SpecResultRow(
                        "EdgePairDetect",
                        epd.Name,
                        "-",
                        "-",
                        epd.Value,
                        epd.Nominal,
                        epd.TolPlus,
                        epd.TolMinus,
                        epd.Pass,
                        distUnit));
                }
            }

            if (res.LinePairDetections is not null)
            {
                foreach (var lpd in res.LinePairDetections)
                {
                    SpecResults.Add(new SpecResultRow(
                        "LinePairDetect",
                        lpd.Name,
                        "-",
                        "-",
                        lpd.Value,
                        lpd.Nominal,
                        lpd.TolPlus,
                        lpd.TolMinus,
                        lpd.Pass,
                        distUnit));
                }
            }

            if (res.Diameters is not null)
            {
                foreach (var dia in res.Diameters)
                {
                    SpecResults.Add(new SpecResultRow(
                        "Diameter",
                        dia.Name,
                        dia.CircleRef,
                        "-",
                        dia.Value,
                        dia.Nominal,
                        dia.TolPlus,
                        dia.TolMinus,
                        dia.Pass,
                        distUnit));
                }
            }

            if (res.ColorDiffs is not null)
            {
                foreach (var cd in res.ColorDiffs)
                {
                    SpecResults.Add(new SpecResultRow(
                        "ColorDiff",
                        cd.Name,
                        "Sample",
                        "Ref",
                        cd.DeltaE,
                        0.0,
                        cd.MaxDeltaE,
                        0.0,
                        cd.Pass,
                        "ΔE"));
                }
            }

            if (res.BlobDetections is not null)
            {
                foreach (var bd in res.BlobDetections)
                {
                    SpecResults.Add(new SpecResultRow(
                        "BlobDetection",
                        bd.Name,
                        "-",
                        "-",
                        bd.Count,
                        bd.MaxAllowedBlobs,
                        0.0,
                        bd.MaxAllowedBlobs,
                        bd.Pass,
                        "blobs"));

                    if (bd.MinBlobDistance > 0)
                    {
                        var distPass = !bd.MeasuredMinDistance.HasValue || bd.MeasuredMinDistance.Value >= bd.MinBlobDistance;
                        SpecResults.Add(new SpecResultRow(
                            "BlobDist",
                            $"{bd.Name}.MinDist",
                            "-",
                            "-",
                            bd.MeasuredMinDistance ?? 0.0,
                            bd.MinBlobDistance,
                            bd.MinBlobDistance,
                            999999.0,
                            distPass,
                            Blob_DistanceUnitText));
                    }

                    if (bd.SpecMode == BlobSpecMode.Millimeter && (bd.MaxBlobWidth > 0 || bd.MaxBlobLength > 0))
                    {
                        var sizePass = bd.InvalidSizeBlobIndices == null || bd.InvalidSizeBlobIndices.Count == 0;
                        var maxDimFound = Math.Max(bd.MeasuredMaxWidth ?? 0.0, bd.MeasuredMaxLength ?? 0.0);
                        var specMaxDim = Math.Max(bd.MaxBlobWidth, bd.MaxBlobLength);
                        SpecResults.Add(new SpecResultRow(
                            "BlobSize",
                            $"{bd.Name}.MaxSize",
                            "-",
                            "-",
                            maxDimFound,
                            specMaxDim,
                            0.0,
                            specMaxDim,
                            sizePass,
                            "mm"));
                    }
                }
            }

            if (res.ContourCompares != null)
            {
                foreach (var cc in res.ContourCompares)
                {
                    var def = _config?.ContourCompares?.FirstOrDefault(x => string.Equals(x.Name, cc.Name, StringComparison.OrdinalIgnoreCase));
                    var method = def?.MatchMethod ?? ContourMatchMethod.HuMoments;

                    if (method == ContourMatchMethod.HausdorffDistance)
                    {
                        var tol = def?.MaxHausdorffDistPx ?? 4.0;
                        SpecResults.Add(new SpecResultRow(
                            "ContourCompare",
                            $"{cc.Name}.MaxDist",
                            "-",
                            "-",
                            cc.MaxDistancePx,
                            0.0,
                            tol,
                            0.0,
                            cc.Pass,
                            "px"));
                    }
                    else if (method == ContourMatchMethod.AreaPerimeterDiff)
                    {
                        var tol = def?.MaxAreaDiffPercent ?? 5.0;
                        SpecResults.Add(new SpecResultRow(
                            "ContourCompare",
                            $"{cc.Name}.AreaDiff",
                            "-",
                            "-",
                            cc.AreaDiffPercent,
                            0.0,
                            tol,
                            0.0,
                            cc.Pass,
                            "%"));
                    }
                    else
                    {
                        var tol = def?.MaxShapeMatchScore ?? 0.10;
                        SpecResults.Add(new SpecResultRow(
                            "ContourCompare",
                            $"{cc.Name}.Score",
                            "-",
                            "-",
                            cc.MatchScore,
                            0.0,
                            tol,
                            0.0,
                            cc.Pass,
                            "score"));
                    }
                }
            }

            if (res.ObjectCountings is not null)
            {
                foreach (var oc in res.ObjectCountings)
                {
                    SpecResults.Add(new SpecResultRow(
                        "ObjectCounting",
                        oc.Name,
                        $"Nominal: {oc.NominalCount}",
                        $"Tol: -{oc.ToleranceMinus}/+{oc.TolerancePlus}",
                        oc.FoundCount,
                        oc.NominalCount,
                        oc.TolerancePlus,
                        oc.ToleranceMinus,
                        oc.Pass,
                        "pcs"));
                }
            }

            if (res.CodeDetections is not null)
            {
                foreach (var cd in res.CodeDetections)
                {
                    SpecResults.Add(new SpecResultRow(
                        "CodeDetection",
                        cd.Name,
                        cd.Found ? (string.IsNullOrEmpty(cd.Text) ? "(Empty)" : cd.Text) : "(Not Found)",
                        string.IsNullOrWhiteSpace(cd.ExpectedSpec) ? "(Any)" : cd.ExpectedSpec,
                        cd.Found ? 1.0 : 0.0,
                        1.0,
                        0.0,
                        0.0,
                        cd.Pass,
                        "code"));
                }
            }
        }

        private void RefreshCodeDetectionResults(InspectionResult? res)
        {
            CodeDetectionResults.Clear();
            if (res?.CodeDetections is null)
            {
                OnPropertyChanged(nameof(ShowCodeDetectionSection));
                return;
            }

            foreach (var item in res.CodeDetections)
            {
                CodeDetectionResults.Add(new CodeDetectionRow(
                    item.Name,
                    item.Found,
                    item.Text ?? "-",
                    item.Pass,
                    item.ExpectedSpec ?? ""));
            }
            OnPropertyChanged(nameof(ShowCodeDetectionSection));
        }

        private void RefreshOcrResults(InspectionResult? res)
        {
            OcrResults.Clear();
            if (res?.Ocrs is null) return;

            foreach (var item in res.Ocrs)
            {
                OcrResults.Add(new OcrResultRow(item.Name, item.Pass, item.RecognizedText ?? "-", item.Confidence));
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
