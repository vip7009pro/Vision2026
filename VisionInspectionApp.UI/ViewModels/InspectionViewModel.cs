using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using System.Collections.ObjectModel;
using System.Windows.Media;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class InspectionViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly IInspectionService _inspectionService;
    private readonly ConfigStoreOptions _storeOptions;
    private readonly CameraService _cameraService;
    private readonly IJobService _jobService;
    private readonly LightingControllerService? _lightingService;

    private bool _isRunning;

    private Mat? _imageMat;

    private const int MaxBlobOverlayCount = 300;

    public InspectionViewModel(IConfigService configService, IInspectionService inspectionService, ConfigStoreOptions storeOptions, CameraService cameraService, IJobService jobService, LightingControllerService? lightingService = null)
    {
        _configService = configService;
        _inspectionService = inspectionService;
        _storeOptions = storeOptions;
        _cameraService = cameraService;
        _jobService = jobService;
        _lightingService = lightingService;

        LoadImageCommand = new RelayCommand(LoadImage);
        RunInspectionCommand = new AsyncRelayCommand(RunInspectionAsync);
        OpenJobCommand = new RelayCommand(OpenJob);
        CloseJobCommand = new RelayCommand(CloseJob);

        AvailableConfigs = new ObservableCollection<string>();
        SpecResults = new ObservableCollection<SpecResultRow>();
        SurfaceCompareDebugItems = new ObservableCollection<SurfaceCompareDebugPick>();
    }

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
        public Brush StatusBgBrush => Pass ? new SolidColorBrush(Color.FromRgb(0xDC, 0xED, 0xC8)) : new SolidColorBrush(Color.FromRgb(0xFF, 0xCD, 0xD2));
        public string DetailText => !Found
            ? "⚠️ Không đọc được mã"
            : (!Pass && !string.IsNullOrWhiteSpace(ExpectedSpec) ? $"⚠️ Không khớp Spec: '{ExpectedSpec}'" : (string.IsNullOrWhiteSpace(ExpectedSpec) ? "Đọc thành công" : $"Khớp Spec: '{ExpectedSpec}'"));
    }

    /// <summary>Combo item for switching SurfaceCompare debug previews.</summary>
    public sealed record SurfaceCompareDebugPick(int Index, string DisplayName);

    [ObservableProperty]
    private string _productCode = "";

    public ObservableCollection<string> AvailableConfigs { get; }

    [ObservableProperty]
    private string? _currentJobFilePath;

    [ObservableProperty]
    private string? _currentTempWorkingDir;

    [ObservableProperty]
    private string? _selectedConfig;

    partial void OnSelectedConfigChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            ProductCode = value;
            LoadConfig();
        }
        else
        {
            _config = null;
            ProductCode = "";
            OverlayItems.Clear();
            SpecResults.Clear();
            Image = null;
            ResultStatusText = "Chờ kiểm tra";
            ResultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));
            ResultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 220, 220));
            ResultForegroundBrush = System.Windows.Media.Brushes.Gray;
            NgReasonsText = "";
            IsNg = false;
        }
    }

    [ObservableProperty]
    private string _resultStatusText = "Chờ kiểm tra";

    [ObservableProperty]
    private System.Windows.Media.Brush _resultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));

    [ObservableProperty]
    private System.Windows.Media.Brush _resultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 220, 220));

    [ObservableProperty]
    private System.Windows.Media.Brush _resultForegroundBrush = System.Windows.Media.Brushes.Gray;

    [ObservableProperty]
    private string _ngReasonsText = "";

    [ObservableProperty]
    private bool _isNg = false;

    [ObservableProperty]
    private System.Windows.Media.ImageSource? _image;

    [ObservableProperty]
    private System.Windows.Media.ImageSource? _debugTemplate;
    [ObservableProperty]
    private System.Windows.Media.ImageSource? _debugCurrent;
    [ObservableProperty]
    private System.Windows.Media.ImageSource? _debugBinary;
    [ObservableProperty]
    private System.Windows.Media.ImageSource? _debugDiff;

    [ObservableProperty]
    private InspectionResult? _lastResult;

    public ObservableCollection<CodeDetectionRow> CodeDetectionResults { get; } = new();

    public ObservableCollection<SurfaceCompareDebugPick> SurfaceCompareDebugItems { get; }

    [ObservableProperty]
    private SurfaceCompareDebugPick? _selectedSurfaceCompareDebugPick;

    private bool _surfaceCompareDebugRebuildInProgress;

    public event Func<InspectionResult, VisionConfig, Task>? InspectionCompletedAsync;

    public void SetConfig(VisionConfig config)
    {
        _config = config;
        RefreshOverlayItems();
    }

    partial void OnLastResultChanged(InspectionResult? value)
    {
        RefreshSpecResults();
        RefreshCodeDetectionResults();
        RebuildSurfaceCompareDebugSelector();
        UpdateResultSummary(value);

        if (value != null && _config != null && InspectionCompletedAsync != null)
        {
            _ = InspectionCompletedAsync.Invoke(value, _config);
        }
    }

    [ObservableProperty]
    private string _originScoreText = "";

    private void UpdateResultSummary(InspectionResult? result)
    {
        if (result == null)
        {

            ResultStatusText = "Chờ kiểm tra";

            ResultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));

            ResultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 220, 220));

            ResultForegroundBrush = System.Windows.Media.Brushes.Gray;

            NgReasonsText = "";

            IsNg = false;

            OriginScoreText = "";

            return;

        }



        var reasons = new System.Collections.Generic.List<string>();



        // 1. Kiểm tra Origin
        if (_config != null && _config.Origin != null && (_config.Origin.TemplateRoi.Width > 0 || _config.Origin.SearchRoi.Width > 0))
        {
            if (result.Origin != null)
            {
                OriginScoreText = $"Origin Score: {result.Origin.Score:F3} / {result.Origin.Threshold:F2} {(result.Origin.Pass ? "(OK)" : "(NG)")}";
                if (!result.Origin.Pass)
                {
                    reasons.Add($"• Không bắt được origin (Score: {result.Origin.Score:F3} < Yêu cầu: {result.Origin.Threshold:F2})");
                }
            }
            else
            {
                OriginScoreText = "Origin Score: Không bắt được";
                reasons.Add("• Không bắt được origin");
            }
        }
        else
        {
            OriginScoreText = "";
        }

        // 2. Kiểm tra các phép đo trong SpecResults
        foreach (var spec in SpecResults)
        {
            if (!spec.Pass)
            {
                reasons.Add($"• Phép đo NG: {spec.Name} (Giá trị: {spec.Value:F3} mm, Tol: [{spec.TolMinus:F3}, {spec.TolPlus:F3}])");
            }
        }


        // 3. Kiểm tra các điều kiện (Conditions)
        foreach (var cond in result.Conditions)
        {
            if (!cond.Pass)
            {
                reasons.Add($"• Điều kiện NG: {cond.Name}");
            }
        }

        // 4. Kiểm tra SurfaceCompares (ngoại quan)
        foreach (var sc in result.SurfaceCompares)
        {
            if (!sc.Pass)
            {
                reasons.Add($"• Ngoại quan NG: {sc.Name} (Số lỗi: {sc.Count})");
            }
        }

        // 5. Kiểm tra ContourCompares
        foreach (var cc in result.ContourCompares)
        {
            if (!cc.Pass)
            {
                reasons.Add($"• Contour Compare NG: {cc.Name} (MatchScore: {cc.MatchScore:0.####}, MaxDist: {cc.MaxDistancePx:0.##}px)");
            }
        }

        // 6. Kiểm tra CodeDetections
        if (result.CodeDetections != null)
        {
            foreach (var cd in result.CodeDetections.Where(x => !x.Pass))
            {
                if (!cd.Found)
                {
                    reasons.Add($"• CodeDetection NG: {cd.Name} (Không đọc được mã)");
                }
                else
                {
                    reasons.Add($"• CodeDetection NG: {cd.Name} ('{cd.Text}' không khớp tiêu chuẩn '{cd.ExpectedSpec}')");
                }
            }
        }


        if (result.Pass && reasons.Count == 0)

        {

            ResultStatusText = "OK";

            ResultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 245, 230)); // Nhạt xanh lá

            ResultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 200, 100));     // Viền xanh lá

            ResultForegroundBrush = System.Windows.Media.Brushes.ForestGreen;                              // Chữ xanh lá

            NgReasonsText = "";

            IsNg = false;

        }

        else

        {

            ResultStatusText = "NG";

            ResultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 235, 235)); // Nhạt đỏ

            ResultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(230, 100, 100));     // Viền đỏ

            ResultForegroundBrush = System.Windows.Media.Brushes.Crimson;



            if (reasons.Count == 0)

            {

                reasons.Add("• Không đạt tiêu chí đánh giá chung.");

            }

            NgReasonsText = string.Join("\n", reasons);

            IsNg = true;

        }

    }



    partial void OnSelectedSurfaceCompareDebugPickChanged(SurfaceCompareDebugPick? value)
    {
        if (_surfaceCompareDebugRebuildInProgress)
        {
            return;
        }

        if (value is null)
        {
            ClearSurfaceCompareDebugImages();
            return;
        }

        ApplySurfaceCompareDebugAtIndex(value.Index);
    }



    [ObservableProperty]
    private bool _showRois = true;

    [ObservableProperty]
    private bool _isOriginalQualityPreview = MatExtensions.UseOriginalQualityPreview;

    partial void OnIsOriginalQualityPreviewChanged(bool value)
    {
        MatExtensions.UseOriginalQualityPreview = value;
        if (_imageMat != null && !_imageMat.Empty())
        {
            Image = _imageMat.ToBitmapSourceForDisplay();
        }
    }

    [ObservableProperty]
    private bool _showOverlay = true;



    [ObservableProperty]

    private double _originScoreThreshold = 0.8;



    partial void OnOriginScoreThresholdChanged(double value)
    {
        if (_config != null && _config.Origin != null)
        {
            _config.Origin.MatchScoreThreshold = value;
            var code = SelectedConfig ?? ProductCode;
            if (!string.IsNullOrWhiteSpace(code))
            {
                _config.ProductCode = code;
                _configService.SaveConfig(_config);
            }
        }
    }



    partial void OnShowRoisChanged(bool value)

    {

        RefreshOverlayItems();

    }



    partial void OnShowOverlayChanged(bool value)

    {

        RefreshOverlayItems();

    }



    [ObservableProperty]

    private List<OverlayItem> _overlayItems = new();



    public ObservableCollection<SpecResultRow> SpecResults { get; }



    public ICommand LoadImageCommand { get; }



    public ICommand CaptureCameraImageCommand { get; }



    public ICommand OpenJobCommand { get; }



    public ICommand CloseJobCommand { get; }



    public void CloseJob()
    {
        _config = null;
        CurrentJobFilePath = null;
        CurrentTempWorkingDir = null;
        ProductCode = string.Empty;
        OverlayItems.Clear();
        SpecResults.Clear();
        CodeDetectionResults.Clear();
        SurfaceCompareDebugItems.Clear();
        Image = null;
        ResultStatusText = "Chờ kiểm tra";
        ResultBackgroundBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 240, 240));
        ResultBorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 220, 220));
        ResultForegroundBrush = System.Windows.Media.Brushes.Gray;
        NgReasonsText = "";
        IsNg = false;
        OriginScoreText = "";
    }



    private void OpenJob()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Job Files (*.job)|*.job|All Files (*.*)|*.*",
            Title = "Open Vision Job"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var cfg = _jobService.LoadJob(dialog.FileName, out var tempDir);
                CurrentJobFilePath = dialog.FileName;
                System.Windows.Application.Current.MainWindow.Title = "CMS VINA VISION SYSTEM - " + Path.GetFileName(CurrentJobFilePath);
                CurrentTempWorkingDir = tempDir;
                _config = cfg;
                RefreshOverlayItems();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to open job: {ex.Message}", "Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
        }
    }



    public ICommand RefreshConfigsCommand { get; }



    public ICommand LoadConfigCommand { get; }



    public ICommand RunInspectionCommand { get; }



    private VisionConfig? _config;

    private static Point2d Rotate(Point2d p, Point2d origin, double angleDeg)
    {
        if (Math.Abs(angleDeg) < 0.000001)
        {
            return p;
        }

        var a = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);

        var dx = p.X - origin.X;
        var dy = p.Y - origin.Y;
        var x = dx * cos - dy * sin;
        var y = dx * sin + dy * cos;
        return new Point2d(x + origin.X, y + origin.Y);
    }

    private static Point2d TransformPose(Point2d p, Point2d originTeach, Point2d originFound, double angleDeg)

    {

        var pr = Rotate(p, originTeach, angleDeg);

        var dx = originFound.X - originTeach.X;

        var dy = originFound.Y - originTeach.Y;

        return new Point2d(pr.X + dx, pr.Y + dy);

    }



    private static Point2d InverseTransformPose(Point2d pFound, Point2d originTeach, Point2d originFound, double angleDeg)

    {

        var dx = originFound.X - originTeach.X;

        var dy = originFound.Y - originTeach.Y;

        var p = new Point2d(pFound.X - dx, pFound.Y - dy);

        return Rotate(p, originTeach, -angleDeg);

    }



    private void AddRotatedRoiOverlay(Roi roi, string label, Brush stroke, Point2d originTeach, Point2d originFound, double angleDeg)

    {

        if (roi.Width <= 0 || roi.Height <= 0)

        {

            return;

        }



        var p1 = TransformPose(new Point2d(roi.X, roi.Y), originTeach, originFound, angleDeg);
        var p2 = TransformPose(new Point2d(roi.X + roi.Width, roi.Y), originTeach, originFound, angleDeg);
        var p3 = TransformPose(new Point2d(roi.X + roi.Width, roi.Y + roi.Height), originTeach, originFound, angleDeg);
        var p4 = TransformPose(new Point2d(roi.X, roi.Y + roi.Height), originTeach, originFound, angleDeg);

        OverlayItems.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = stroke, Label = label });
        OverlayItems.Add(new OverlayLineItem { X1 = p2.X, Y1 = p2.Y, X2 = p3.X, Y2 = p3.Y, Stroke = stroke });
        OverlayItems.Add(new OverlayLineItem { X1 = p3.X, Y1 = p3.Y, X2 = p4.X, Y2 = p4.Y, Stroke = stroke });
        OverlayItems.Add(new OverlayLineItem { X1 = p4.X, Y1 = p4.Y, X2 = p1.X, Y2 = p1.Y, Stroke = stroke });
    }

    private void AddRotatedCrosshair(Point2d center, double halfW, double halfH, string? label, Brush stroke, double angleDeg)
    {
        halfW = Math.Max(1.0, halfW);
        halfH = Math.Max(1.0, halfH);

        var a = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);

        var hx = new Point2d(halfW * cos, halfW * sin);
        var hy = new Point2d(-halfH * sin, halfH * cos);



        var p1 = new Point2d(center.X - hx.X, center.Y - hx.Y);

        var p2 = new Point2d(center.X + hx.X, center.Y + hx.Y);

        var p3 = new Point2d(center.X - hy.X, center.Y - hy.Y);

        var p4 = new Point2d(center.X + hy.X, center.Y + hy.Y);



        OverlayItems.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = stroke, Label = label });

        OverlayItems.Add(new OverlayLineItem { X1 = p3.X, Y1 = p3.Y, X2 = p4.X, Y2 = p4.Y, Stroke = stroke });
    }

    private void AddRotatedTemplateAtPoint(Point2d center, int width, int height, string label, Brush stroke, double angleDeg)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var hw = width / 2.0;
        var hh = height / 2.0;

        var p1 = new Point2d(center.X - hw, center.Y - hh);
        var p2 = new Point2d(center.X + hw, center.Y - hh);
        var p3 = new Point2d(center.X + hw, center.Y + hh);
        var p4 = new Point2d(center.X - hw, center.Y + hh);

        p1 = Rotate(p1, center, angleDeg);
        p2 = Rotate(p2, center, angleDeg);
        p3 = Rotate(p3, center, angleDeg);
        p4 = Rotate(p4, center, angleDeg);

        OverlayItems.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = stroke, Label = label });
        OverlayItems.Add(new OverlayLineItem { X1 = p2.X, Y1 = p2.Y, X2 = p3.X, Y2 = p3.Y, Stroke = stroke });
        OverlayItems.Add(new OverlayLineItem { X1 = p3.X, Y1 = p3.Y, X2 = p4.X, Y2 = p4.Y, Stroke = stroke });
        OverlayItems.Add(new OverlayLineItem { X1 = p4.X, Y1 = p4.Y, X2 = p1.X, Y2 = p1.Y, Stroke = stroke });
    }



    private void LoadImage()

    {

        var dlg = new OpenFileDialog

        {

            Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp|All Files|*.*"

        };



        if (dlg.ShowDialog() != true)

        {

            return;

        }



        _imageMat?.Dispose();

        _imageMat = Cv2.ImRead(dlg.FileName, ImreadModes.Color);

        Image = _imageMat.ToBitmapSourceForDisplay();

        RefreshOverlayItems();

    }



    private async Task CaptureCameraImageAsync()
    {
        try
        {
            var mat = await _cameraService.CaptureSnapshotAsync();
            if (mat != null && !mat.IsDisposed && !mat.Empty())
            {
                _imageMat?.Dispose();
                _imageMat = mat;
                Image = _imageMat.ToBitmapSourceForDisplay();
                RefreshOverlayItems();
                ResetInspectionTracking();
                await RunInspectionAsync();
            }
            else
            {
                System.Windows.MessageBox.Show("Không thể chụp ảnh từ camera. Vui lòng kiểm tra lại kết nối camera trong tab Live Camera.", "Lỗi camera", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Lỗi chụp ảnh: {ex.Message}", "Lỗi", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void LoadConfig()
    {
        var code = SelectedConfig ?? ProductCode;
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        ProductCode = code;
        _inspectionService.ResetTracking(code);
        _config = _configService.LoadConfig(code);

        if (_config != null)
        {
            if (_config.Origin != null)
            {
                OriginScoreThreshold = _config.Origin.MatchScoreThreshold;
            }

            var imgSourceDef = _config.ImageSources?.FirstOrDefault(x => x.SourceType == ImageSourceType.Camera) ?? _config.ImageSources?.FirstOrDefault();
            if (imgSourceDef?.CameraParams != null)
            {
                _ = _cameraService.ApplyParametersAsync(imgSourceDef.CameraParams);
            }

            if (imgSourceDef?.LightingParams != null && imgSourceDef.LightingParams.Enabled && _lightingService != null && _lightingService.IsConnected)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _lightingService.ApplyJobLightingAsync(imgSourceDef.LightingParams);
                    }
                    catch { }
                });
            }
        }

        LastResult = null;
        OverlayItems.Clear();
        SpecResults.Clear();
        UpdateResultSummary(null);
        RefreshOverlayItems();
    }

    private async Task RunInspectionAsync()
    {
        if (_isRunning)
        {
            return;
        }



        if (_imageMat is null)

        {

            return;

        }



        var code = SelectedConfig ?? ProductCode;

        if (!string.IsNullOrWhiteSpace(code))

        {

            _config = _configService.LoadConfig(code);

        }



        if (_config is null)

        {

            return;

        }



        ResetInspectionTracking();

        _isRunning = true;

        try

        {

            var img = _imageMat;

            var cfg = _config;

            var result = await Task.Run(() => _inspectionService.Inspect(img, cfg)).ConfigureAwait(true);

            LastResult = result;

            RefreshOverlayItems();

        }

        finally

        {

            _isRunning = false;

        }

    }



    private void ResetInspectionTracking()

    {

        var code = SelectedConfig ?? ProductCode;

        _inspectionService.ResetTracking(string.IsNullOrWhiteSpace(code) ? null : code);

    }



    private void RefreshSpecResults()

    {

        SpecResults.Clear();



        if (LastResult is null)

        {

            return;

        }



        var isCalibrated = _config is not null && _config.PixelsPerMm > 0 && Math.Abs(_config.PixelsPerMm - 1.0) > 1e-6;

        var distUnit = isCalibrated ? "mm" : "px";



        foreach (var d in LastResult.Distances)

        {

            SpecResults.Add(new SpecResultRow("Distance", d.Name, d.PointA, d.PointB, d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }



        foreach (var d in LastResult.LineToLineDistances)

        {

            SpecResults.Add(new SpecResultRow("LLD", d.Name, d.RefA, d.RefB, d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }



        foreach (var d in LastResult.PointToLineDistances)

        {

            SpecResults.Add(new SpecResultRow("PLD", d.Name, d.RefA, d.RefB, d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }



        foreach (var d in LastResult.SegmentLineDistances)

        {

            SpecResults.Add(new SpecResultRow("SegmentLineDist", d.Name, d.RefA, d.RefB, d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }



        foreach (var a in LastResult.Angles)

        {

            SpecResults.Add(new SpecResultRow("Angle", a.Name, a.LineA, a.LineB, a.ValueDeg, a.Nominal, a.TolPlus, a.TolMinus, a.Pass, "°"));

        }



        foreach (var d in LastResult.LinePairDetections)

        {

            SpecResults.Add(new SpecResultRow("LPD", d.Name, "L1", "L2", d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }



        foreach (var ep in LastResult.EdgePairs)

        {

            SpecResults.Add(new SpecResultRow("EdgePair", ep.Name, ep.RefA, ep.RefB, ep.Value, ep.Nominal, ep.TolPlus, ep.TolMinus, ep.Pass, distUnit));

        }



        foreach (var epd in LastResult.EdgePairDetections)

        {

            SpecResults.Add(new SpecResultRow("EdgePairDetect", epd.Name, "E1", "E2", epd.Value, epd.Nominal, epd.TolPlus, epd.TolMinus, epd.Pass, distUnit));

        }



        foreach (var d in LastResult.Diameters)

        {

            SpecResults.Add(new SpecResultRow("Diameter", d.Name, d.CircleRef, string.Empty, d.Value, d.Nominal, d.TolPlus, d.TolMinus, d.Pass, distUnit));

        }

        foreach (var bd in LastResult.BlobDetections)
        {
            SpecResults.Add(new SpecResultRow("BlobDetection", bd.Name, "-", "-", bd.Count, bd.MaxAllowedBlobs, 0.0, bd.MaxAllowedBlobs, bd.Pass, "blobs"));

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
                    distUnit));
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

        if (LastResult?.ContourCompares != null)
        {
            foreach (var cc in LastResult.ContourCompares)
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

        if (LastResult.ObjectCountings is not null)
        {
            foreach (var oc in LastResult.ObjectCountings)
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

        if (LastResult.CodeDetections != null)
        {
            foreach (var cd in LastResult.CodeDetections)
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



    private void RefreshCodeDetectionResults()

    {

        CodeDetectionResults.Clear();



        if (LastResult?.CodeDetections is null)

        {

            return;

        }



        foreach (var cdt in LastResult.CodeDetections)
        {
            CodeDetectionResults.Add(new CodeDetectionRow(cdt.Name, cdt.Found, cdt.Text, cdt.Pass, cdt.ExpectedSpec));
        }

    }



    private void RebuildSurfaceCompareDebugSelector()

    {

        _surfaceCompareDebugRebuildInProgress = true;

        try

        {

            SurfaceCompareDebugItems.Clear();



            if (LastResult?.SurfaceCompares is null || LastResult.SurfaceCompares.Count == 0)

            {

                SelectedSurfaceCompareDebugPick = null;

                ClearSurfaceCompareDebugImages();

                return;

            }



            var list = LastResult.SurfaceCompares;

            for (var i = 0; i < list.Count; i++)

            {

                var sc = list[i];

                var baseName = string.IsNullOrWhiteSpace(sc.Name) ? "SurfaceCompare" : sc.Name.Trim();

                var display = list.Count == 1 ? baseName : $"{baseName} ({i + 1})";

                SurfaceCompareDebugItems.Add(new SurfaceCompareDebugPick(i, display));

            }



            SelectedSurfaceCompareDebugPick = SurfaceCompareDebugItems[0];

            ApplySurfaceCompareDebugAtIndex(SelectedSurfaceCompareDebugPick.Index);

        }

        finally

        {

            _surfaceCompareDebugRebuildInProgress = false;

        }

    }



    private void ApplySurfaceCompareDebugAtIndex(int index)

    {

        if (LastResult?.SurfaceCompares is null || index < 0 || index >= LastResult.SurfaceCompares.Count)

        {

            ClearSurfaceCompareDebugImages();

            return;

        }



        var sc = LastResult.SurfaceCompares[index];

        DebugTemplate = ByteArrayToImageSource(sc.TemplateImage);

        DebugCurrent = ByteArrayToImageSource(sc.CurrentImage);

        DebugBinary = SurfaceCompareDebugImageHelper.BuildBinaryMaskThumbnail(sc.BinaryImage, isMorphedDiff: false, out _);

        DebugDiff = SurfaceCompareDebugImageHelper.BuildBinaryMaskThumbnail(sc.DiffImage, isMorphedDiff: true, out _);

    }



    private void ClearSurfaceCompareDebugImages()

    {

        DebugTemplate = null;

        DebugCurrent = null;

        DebugBinary = null;

        DebugDiff = null;

    }



    private System.Windows.Media.ImageSource? ByteArrayToImageSource(byte[]? data)

    {

        if (data is null || data.Length == 0) return null;

        try

        {

            using var ms = new System.IO.MemoryStream(data);

            var image = new System.Windows.Media.Imaging.BitmapImage();

            image.BeginInit();

            image.StreamSource = ms;

            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;

            image.EndInit();

            image.Freeze();

            return image;

        }

        catch

        {

            return null;

        }

    }



    private void RefreshOverlayItems()
    {
        OverlayItems.Clear();
        RefreshOverlayItemsCore();
        OverlayItems = new List<OverlayItem>(OverlayItems);
    }

    private void RefreshOverlayItemsCore()
    {
        OverlayItems.Clear();



        if (!ShowOverlay)

        {

            return;

        }



        var showRois = ShowRois;



        var hasPose = _config is not null && LastResult?.Origin is not null;

        var originTeach = _config is null

            ? new Point2d(0, 0)

            : new Point2d(_config.Origin.WorldPosition.X, _config.Origin.WorldPosition.Y);

        var originFound = LastResult?.Origin?.Position ?? new Point2d(0, 0);

        var angleDeg = LastResult?.Origin?.AngleDeg ?? 0.0;



        var detectedPointMap = LastResult is null

            ? new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase)

            : LastResult.Points.ToDictionary(x => x.Name, x => x.Position, StringComparer.OrdinalIgnoreCase);



        if (_config is not null && showRois)

        {

            if (hasPose)
            {
                if (_config.Origin.SearchRoi.Width > 0 && _config.Origin.SearchRoi.Height > 0)
                {
                    OverlayItems.Add(new OverlayRectItem
                    {
                        X = _config.Origin.SearchRoi.X,
                        Y = _config.Origin.SearchRoi.Y,
                        Width = _config.Origin.SearchRoi.Width,
                        Height = _config.Origin.SearchRoi.Height,
                        Stroke = Brushes.Lime,
                        Label = "Origin S"
                    });
                }

                if (LastResult?.Origin is not null && _config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)

                {

                    var originPosForTemplate = LastResult.Origin.Position;

                    var mr = LastResult.Origin.MatchRect;

                    if (mr.Width > 0 && mr.Height > 0)

                    {

                        originPosForTemplate = new Point2d(mr.X + mr.Width / 2.0, mr.Y + mr.Height / 2.0);

                    }



                    AddRotatedTemplateAtPoint(originPosForTemplate, _config.Origin.TemplateRoi.Width, _config.Origin.TemplateRoi.Height, "Origin T", Brushes.Yellow, angleDeg + _config.Origin.TemplateRoi.Angle);
                }
            }
            else
            {
                if (_config.Origin.SearchRoi.Width > 0 && _config.Origin.SearchRoi.Height > 0)
                {
                    OverlayItems.Add(new OverlayRectItem
                    {
                        X = _config.Origin.SearchRoi.X,
                        Y = _config.Origin.SearchRoi.Y,
                        Width = _config.Origin.SearchRoi.Width,
                        Height = _config.Origin.SearchRoi.Height,
                        Stroke = Brushes.Lime,
                        Label = "Origin S"
                    });
                }

                if (_config.Origin.TemplateRoi.Width > 0 && _config.Origin.TemplateRoi.Height > 0)
                {
                    OverlayItems.Add(new OverlayRectItem
                    {
                        X = _config.Origin.TemplateRoi.X,
                        Y = _config.Origin.TemplateRoi.Y,
                        Width = _config.Origin.TemplateRoi.Width,
                        Height = _config.Origin.TemplateRoi.Height,
                        Angle = _config.Origin.TemplateRoi.Angle,
                        Stroke = Brushes.Yellow,
                        Label = "Origin T"
                    });
                }

            }



            foreach (var sc in _config.SurfaceCompares)

            {

                if (sc.InspectRoi.Width > 0 && sc.InspectRoi.Height > 0)

                {

                    if (hasPose)

                    {

                        AddRotatedRoiOverlay(sc.InspectRoi, $"{sc.Name} SC", Brushes.DeepSkyBlue, originTeach, originFound, angleDeg);

                        AddRotatedRoiOverlay(sc.TemplateRoi, $"{sc.Name} SCT", Brushes.DeepSkyBlue, originTeach, originFound, angleDeg);

                    }

                    else

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = sc.InspectRoi.X,

                            Y = sc.InspectRoi.Y,

                            Width = sc.InspectRoi.Width,

                            Height = sc.InspectRoi.Height,

                            Stroke = Brushes.DeepSkyBlue,

                            Label = $"{sc.Name} SC"

                        });



                        if (sc.TemplateRoi.Width > 0 && sc.TemplateRoi.Height > 0)

                        {

                            OverlayItems.Add(new OverlayRectItem

                            {

                                X = sc.TemplateRoi.X,

                                Y = sc.TemplateRoi.Y,

                                Width = sc.TemplateRoi.Width,

                                Height = sc.TemplateRoi.Height,

                                Stroke = Brushes.DeepSkyBlue,

                                Label = $"{sc.Name} SCT"

                            });

                        }

                    }

                }



                if (sc.Rois is null || sc.Rois.Count == 0)

                {

                    continue;

                }



                var includeIdx = 0;

                var excludeIdx = 0;

                foreach (var rr in sc.Rois)

                {

                    var isExclude = rr.Mode == BlobRoiMode.Exclude;

                    var idx = isExclude ? ++excludeIdx : ++includeIdx;

                    var label = isExclude ? $"{sc.Name} SCX{idx}" : $"{sc.Name} SC{idx}";

                    var stroke = isExclude ? Brushes.Red : Brushes.DeepSkyBlue;



                    if (hasPose)

                    {

                        AddRotatedRoiOverlay(rr.Roi, label, stroke, originTeach, originFound, angleDeg);

                    }

                    else if (rr.Roi.Width > 0 && rr.Roi.Height > 0)

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = rr.Roi.X,

                            Y = rr.Roi.Y,

                            Width = rr.Roi.Width,

                            Height = rr.Roi.Height,

                            Stroke = stroke,

                            Label = label

                        });

                    }

                }

            }



            foreach (var cir in _config.CircleFinders)

            {

                if (cir.SearchRoi.Width <= 0 || cir.SearchRoi.Height <= 0)

                {

                    continue;

                }



                if (hasPose)

                {

                    AddRotatedRoiOverlay(cir.SearchRoi, $"{cir.Name} CIR", Brushes.MediumPurple, originTeach, originFound, angleDeg);

                }

                else

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = cir.SearchRoi.X,

                        Y = cir.SearchRoi.Y,

                        Width = cir.SearchRoi.Width,

                        Height = cir.SearchRoi.Height,

                        Stroke = Brushes.MediumPurple,

                        Label = $"{cir.Name} CIR"

                    });

                }

            }



            foreach (var epd in _config.EdgePairDetections)

            {

                if (epd.SearchRoi.Width <= 0 || epd.SearchRoi.Height <= 0)

                {

                    continue;

                }



                if (hasPose)

                {

                    AddRotatedRoiOverlay(epd.SearchRoi, $"{epd.Name} EPD", Brushes.MediumPurple, originTeach, originFound, angleDeg);

                }

                else

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = epd.SearchRoi.X,

                        Y = epd.SearchRoi.Y,

                        Width = epd.SearchRoi.Width,

                        Height = epd.SearchRoi.Height,

                        Stroke = Brushes.MediumPurple,

                        Label = $"{epd.Name} EPD"

                    });

                }

            }



            foreach (var l in _config.Lines)

            {

                if (hasPose)

                {

                    AddRotatedRoiOverlay(l.SearchRoi, $"{l.Name} L", Brushes.MediumPurple, originTeach, originFound, angleDeg);

                }

                else if (l.SearchRoi.Width > 0 && l.SearchRoi.Height > 0)

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = l.SearchRoi.X,

                        Y = l.SearchRoi.Y,

                        Width = l.SearchRoi.Width,

                        Height = l.SearchRoi.Height,

                        Stroke = Brushes.MediumPurple,

                        Label = $"{l.Name} L"

                    });

                }

            }



            foreach (var cal in _config.Calipers)

            {

                if (cal.SearchRoi.Width <= 0 || cal.SearchRoi.Height <= 0)

                {

                    continue;

                }



                if (hasPose)

                {

                    AddRotatedRoiOverlay(cal.SearchRoi, $"{cal.Name} Cal", Brushes.Lime, originTeach, originFound, angleDeg);

                }

                else

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = cal.SearchRoi.X,

                        Y = cal.SearchRoi.Y,

                        Width = cal.SearchRoi.Width,

                        Height = cal.SearchRoi.Height,

                        Stroke = Brushes.Lime,

                        Label = $"{cal.Name} Cal"

                    });

                }



                var stripCount = Math.Clamp(cal.StripCount, 1, 100);

                var stripLength = Math.Max(3, cal.StripLength);



                if (cal.Orientation == CaliperOrientation.Vertical)

                {

                    var y1 = cal.SearchRoi.Y + (cal.SearchRoi.Height - stripLength) / 2.0;

                    var y2 = y1 + stripLength;

                    for (var i = 0; i < stripCount; i++)

                    {

                        var x = cal.SearchRoi.X + (i + 0.5) * cal.SearchRoi.Width / stripCount;

                        var p1 = new Point2d(x, y1);

                        var p2 = new Point2d(x, y2);

                        if (hasPose)

                        {

                            p1 = TransformPose(p1, originTeach, originFound, angleDeg);

                            p2 = TransformPose(p2, originTeach, originFound, angleDeg);

                        }

                        OverlayItems.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = Brushes.Lime, StrokeThickness = 1.0 });

                    }

                }

                else

                {

                    var x1 = cal.SearchRoi.X + (cal.SearchRoi.Width - stripLength) / 2.0;

                    var x2 = x1 + stripLength;

                    for (var i = 0; i < stripCount; i++)

                    {

                        var y = cal.SearchRoi.Y + (i + 0.5) * cal.SearchRoi.Height / stripCount;

                        var p1 = new Point2d(x1, y);

                        var p2 = new Point2d(x2, y);

                        if (hasPose)

                        {

                            p1 = TransformPose(p1, originTeach, originFound, angleDeg);

                            p2 = TransformPose(p2, originTeach, originFound, angleDeg);

                        }

                        OverlayItems.Add(new OverlayLineItem { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = Brushes.Lime, StrokeThickness = 1.0 });

                    }

                }

            }



            foreach (var p in _config.Points)

            {

                if (hasPose)

                {

                    AddRotatedRoiOverlay(p.SearchRoi, $"{p.Name} S", Brushes.DeepSkyBlue, originTeach, originFound, angleDeg);



                    if (detectedPointMap.TryGetValue(p.Name, out var found) && p.TemplateRoi.Width > 0 && p.TemplateRoi.Height > 0)

                    {

                        AddRotatedTemplateAtPoint(found, p.TemplateRoi.Width, p.TemplateRoi.Height, $"{p.Name} T", Brushes.Yellow, angleDeg);

                    }

                    else

                    {

                        AddRotatedRoiOverlay(p.TemplateRoi, $"{p.Name} T", Brushes.Yellow, originTeach, originFound, angleDeg);

                    }

                }

                else

                {

                    if (p.SearchRoi.Width > 0 && p.SearchRoi.Height > 0)

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = p.SearchRoi.X,

                            Y = p.SearchRoi.Y,

                            Width = p.SearchRoi.Width,

                            Height = p.SearchRoi.Height,

                            Stroke = Brushes.DeepSkyBlue,

                            Label = $"{p.Name} S"

                        });

                    }



                    if (p.TemplateRoi.Width > 0 && p.TemplateRoi.Height > 0)

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = p.TemplateRoi.X,

                            Y = p.TemplateRoi.Y,

                            Width = p.TemplateRoi.Width,

                            Height = p.TemplateRoi.Height,

                            Stroke = Brushes.Yellow,

                            Label = $"{p.Name} T"

                        });

                    }

                }

            }



            if (hasPose)

            {

                AddRotatedRoiOverlay(_config.DefectConfig.InspectRoi, "DefectROI", Brushes.Orange, originTeach, originFound, angleDeg);

            }

            else if (_config.DefectConfig.InspectRoi.Width > 0 && _config.DefectConfig.InspectRoi.Height > 0)

            {

                OverlayItems.Add(new OverlayRectItem

                {

                    X = _config.DefectConfig.InspectRoi.X,

                    Y = _config.DefectConfig.InspectRoi.Y,

                    Width = _config.DefectConfig.InspectRoi.Width,

                    Height = _config.DefectConfig.InspectRoi.Height,

                    Stroke = Brushes.Orange,

                    Label = "DefectROI"

                });

            }



            foreach (var b in _config.BlobDetections)

            {

                if (b.InspectRoi.Width > 0 && b.InspectRoi.Height > 0)

                {

                    if (hasPose)

                    {

                        AddRotatedRoiOverlay(b.InspectRoi, $"{b.Name} B", Brushes.Gold, originTeach, originFound, angleDeg);

                    }

                    else

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = b.InspectRoi.X,

                            Y = b.InspectRoi.Y,

                            Width = b.InspectRoi.Width,

                            Height = b.InspectRoi.Height,

                            Stroke = Brushes.Gold,

                            Label = $"{b.Name} B"

                        });

                    }

                }



                if (b.Rois is null || b.Rois.Count == 0)

                {

                    continue;

                }



                var includeIdx = 0;

                var excludeIdx = 0;

                foreach (var rr in b.Rois)

                {

                    var isExclude = rr.Mode == BlobRoiMode.Exclude;

                    var idx = isExclude ? ++excludeIdx : ++includeIdx;

                    var label = isExclude ? $"{b.Name} BX{idx}" : $"{b.Name} B{idx}";

                    var stroke = isExclude ? Brushes.Red : Brushes.Gold;



                    if (hasPose)

                    {

                        AddRotatedRoiOverlay(rr.Roi, label, stroke, originTeach, originFound, angleDeg);

                    }

                    else if (rr.Roi.Width > 0 && rr.Roi.Height > 0)

                    {

                        OverlayItems.Add(new OverlayRectItem

                        {

                            X = rr.Roi.X,

                            Y = rr.Roi.Y,

                            Width = rr.Roi.Width,

                            Height = rr.Roi.Height,

                            Stroke = stroke,

                            Label = label

                        });

                    }

                }

            }



            foreach (var lpd in _config.LinePairDetections)

            {

                if (lpd.SearchRoi.Width <= 0 || lpd.SearchRoi.Height <= 0)

                {

                    continue;

                }



                if (hasPose)

                {

                    AddRotatedRoiOverlay(lpd.SearchRoi, $"{lpd.Name} LP", Brushes.MediumPurple, originTeach, originFound, angleDeg);

                }

                else

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = lpd.SearchRoi.X,

                        Y = lpd.SearchRoi.Y,

                        Width = lpd.SearchRoi.Width,

                        Height = lpd.SearchRoi.Height,

                        Stroke = Brushes.MediumPurple,

                        Label = $"{lpd.Name} LP"

                    });

                }

            }



            foreach (var cdt in _config.CodeDetections)

            {

                if (cdt.SearchRoi.Width <= 0 || cdt.SearchRoi.Height <= 0)

                {

                    continue;

                }



                if (hasPose)

                {

                    AddRotatedRoiOverlay(cdt.SearchRoi, $"{cdt.Name} C", Brushes.Lime, originTeach, originFound, angleDeg);

                }

                else

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = cdt.SearchRoi.X,

                        Y = cdt.SearchRoi.Y,

                        Width = cdt.SearchRoi.Width,

                        Height = cdt.SearchRoi.Height,

                        Stroke = Brushes.Lime,

                        Label = $"{cdt.Name} C"

                    });

                }

            }



            if (LastResult is not null)

            {

                foreach (var cir in LastResult.CircleFinders)

                {

                    if (!cir.Found || cir.RadiusPx <= 0)

                    {

                        continue;

                    }



                    AddCircle(OverlayItems, cir.Center.X, cir.Center.Y, cir.RadiusPx, stroke: Brushes.MediumPurple, strokeThickness: 2.0);

                    AddCross(OverlayItems, cir.Center.X, cir.Center.Y, size: 12.0, stroke: Brushes.MediumPurple, strokeThickness: 2.0);

                    OverlayItems.Add(new OverlayPointItem { X = cir.Center.X, Y = cir.Center.Y, Radius = 1.0, Stroke = Brushes.MediumPurple, Label = cir.Name });

                }



                foreach (var dia in LastResult.Diameters)

                {

                    if (!dia.Found || double.IsNaN(dia.Value) || dia.RadiusPx <= 0)

                    {

                        continue;

                    }



                    var stroke = dia.Pass ? Brushes.Lime : Brushes.Red;

                    AddCircle(OverlayItems, dia.Center.X, dia.Center.Y, dia.RadiusPx, stroke: stroke, strokeThickness: 2.0);

                    AddCross(OverlayItems, dia.Center.X, dia.Center.Y, size: 12.0, stroke: stroke, strokeThickness: 2.0);

                    OverlayItems.Add(new OverlayPointItem { X = dia.Center.X, Y = dia.Center.Y, Radius = 1.0, Stroke = stroke, Label = $"{dia.Name}: {dia.Value:0.###} mm" });
                }

                if (LastResult.ObjectCountings is not null)
                {
                    foreach (var oc in LastResult.ObjectCountings)
                    {
                        var ocDef = _config?.ObjectCountings?.FirstOrDefault(x => string.Equals(x.Name, oc.Name, StringComparison.OrdinalIgnoreCase));
                        var stroke = oc.Pass ? Brushes.LimeGreen : Brushes.Crimson;
                        if (oc.Objects is not null)
                        {
                            for (int i = 0; i < oc.Objects.Count; i++)
                            {
                                var obj = oc.Objects[i];
                                var bb = obj.BoundingBox;
                                if (bb.Width > 0 && bb.Height > 0)
                                {
                                    OverlayItems.Add(new OverlayRectItem
                                    {
                                        X = bb.X,
                                        Y = bb.Y,
                                        Width = bb.Width,
                                        Height = bb.Height,
                                        Angle = obj.Angle,
                                        Stroke = stroke,
                                        StrokeThickness = 2.0,
                                        Label = $"#{i + 1} ({obj.Score:P0}, {obj.Angle:0.#}°)"
                                    });

                                    double arrowLen = Math.Max(8.0, Math.Min(bb.Width, bb.Height) * 0.35);
                                    double rad = obj.Angle * Math.PI / 180.0;
                                    OverlayItems.Add(new OverlayLineItem
                                    {
                                        X1 = obj.Center.X,
                                        Y1 = obj.Center.Y,
                                        X2 = obj.Center.X + arrowLen * Math.Cos(rad),
                                        Y2 = obj.Center.Y + arrowLen * Math.Sin(rad),
                                        Stroke = Brushes.Gold,
                                        StrokeThickness = 2.0
                                    });
                                }

                                OverlayItems.Add(new OverlayPointItem
                                {
                                    X = obj.Center.X,
                                    Y = obj.Center.Y,
                                    Radius = 3.0,
                                    Stroke = stroke
                                });
                            }
                        }

                        double lx = ocDef is not null && ocDef.SearchRoi.Width > 0 ? ocDef.SearchRoi.X + 4 : 12.0;
                        double ly = ocDef is not null && ocDef.SearchRoi.Height > 0 ? ocDef.SearchRoi.Y + 4 : 12.0;
                        OverlayItems.Add(new OverlayTextItem
                        {
                            X = lx,
                            Y = ly,
                            Text = $"{oc.Name} [{(oc.Pass ? "OK" : "NG")}]: {oc.Count}/{oc.NominalCount}",
                            Foreground = stroke,
                            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0))
                        });
                    }
                }
            }

        }



        if (LastResult?.Origin is not null)

        {

            var originPos = LastResult.Origin.Position;

            var angle = LastResult.Origin.AngleDeg;



            var mr = LastResult.Origin.MatchRect;

            if (mr.Width > 0 && mr.Height > 0)

            {

                var cx = mr.X + mr.Width / 2.0;

                var cy = mr.Y + mr.Height / 2.0;

                originPos = new Point2d(cx, cy);



                var a = angle * Math.PI / 180.0;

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



                OverlayItems.Add(new OverlayLineItem { X1 = cp1.X, Y1 = cp1.Y, X2 = cp2.X, Y2 = cp2.Y, Stroke = LastResult.Origin.Pass ? Brushes.Lime : Brushes.Red });

                OverlayItems.Add(new OverlayLineItem { X1 = cp3.X, Y1 = cp3.Y, X2 = cp4.X, Y2 = cp4.Y, Stroke = LastResult.Origin.Pass ? Brushes.Lime : Brushes.Red });

            }



            OverlayItems.Add(new OverlayPointItem

            {

                X = originPos.X,

                Y = originPos.Y,

                Stroke = LastResult.Origin.Pass ? Brushes.Lime : Brushes.Red,

                Label = $"Origin ({angle:0.00}°)"

            });



            if (LastResult.Origin.FeaturePoints != null && LastResult.Origin.Pass)

            {

                var ptBrush = System.Windows.Media.Brushes.LawnGreen;

                foreach (var fp in LastResult.Origin.FeaturePoints)

                {

                    OverlayItems.Add(new OverlayPointItem

                    {

                        X = fp.X,

                        Y = fp.Y,

                        Radius = 1.0,

                        Stroke = ptBrush,

                        StrokeThickness = 1.0,

                        Label = string.Empty

                    });

                }

            }

        }



        if (LastResult is not null)

        {

            foreach (var l in LastResult.Lines)

            {

                if (!l.Found)

                {

                    continue;

                }



                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = l.P1.X,

                    Y1 = l.P1.Y,

                    X2 = l.P2.X,

                    Y2 = l.P2.Y,

                    Stroke = Brushes.MediumPurple,

                    Label = l.Name

                });

            }



            foreach (var p in LastResult.Points)

            {

                var mr = p.MatchRect;

                var pos = p.Position;

                if (mr.Width > 0 && mr.Height > 0)

                {

                    var halfW = mr.Width / 2.0;

                    var halfH = mr.Height / 2.0;

                    AddRotatedCrosshair(pos, halfW, halfH, label: null, p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, angleDeg);

                }

                else

                {

                    AddRotatedCrosshair(pos, 14.0, 14.0, label: null, p.Pass ? Brushes.DeepSkyBlue : Brushes.Red, angleDeg);

                }



                var pTeach = hasPose

                    ? InverseTransformPose(pos, originTeach, originFound, angleDeg)

                    : new Point2d(double.NaN, double.NaN);



                OverlayItems.Add(new OverlayPointItem

                {

                    X = pos.X,

                    Y = pos.Y,

                    Stroke = p.Pass ? Brushes.DeepSkyBlue : Brushes.Red,

                    Label = hasPose

                        ? $"{p.Name} ({pos.X:0},{pos.Y:0})  w({pTeach.X:0},{pTeach.Y:0})"

                        : $"{p.Name} ({pos.X:0},{pos.Y:0})"

                });

            }



            var distanceAnchorMap = new Dictionary<string, Point2d>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in LastResult.Points)

            {

                distanceAnchorMap[p.Name] = p.Position;

            }

            foreach (var c in LastResult.CircleFinders)

            {

                if (c.Found)

                {

                    distanceAnchorMap[c.Name] = c.Center;

                }

            }

            foreach (var d2 in LastResult.Diameters)

            {

                if (d2.Found)

                {

                    distanceAnchorMap[d2.Name] = d2.Center;

                }

            }

            foreach (var d in LastResult.Distances)

            {

                if (!distanceAnchorMap.TryGetValue(d.PointA, out var a) || !distanceAnchorMap.TryGetValue(d.PointB, out var b))

                {

                    continue;

                }



                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = a.X,

                    Y1 = a.Y,

                    X2 = b.X,

                    Y2 = b.Y,

                    Stroke = d.Pass ? Brushes.Lime : Brushes.Red,

                    Label = _config?.PixelsPerMm > 0

                        ? $"{d.Name}: {d.Value:0.00} mm ({d.Value * _config.PixelsPerMm:0.0} px)"

                        : $"{d.Name}: {d.Value:0.00}"

                });

            }



            if (LastResult.Defects is not null)

            {

                foreach (var def in LastResult.Defects.Defects)

                {

                    OverlayItems.Add(new OverlayRectItem

                    {

                        X = def.BoundingBox.X,

                        Y = def.BoundingBox.Y,

                        Width = def.BoundingBox.Width,

                        Height = def.BoundingBox.Height,

                        Stroke = Brushes.OrangeRed,

                        Label = def.Type

                    });

                }

            }



            if (LastResult.BlobDetections is not null)

            {

                foreach (var bd in LastResult.BlobDetections)

                {

                    if (bd.Blobs is null || bd.Blobs.Count == 0)

                    {

                        continue;

                    }



                    var n = Math.Min(bd.Blobs.Count, MaxBlobOverlayCount);

                    for (var i = 0; i < n; i++)

                    {

                        var bi = bd.Blobs[i];

                        var br = bi.BoundingBox;

                        if (br.Width > 0 && br.Height > 0)

                        {

                            OverlayItems.Add(new OverlayRectItem

                            {

                                X = br.X,

                                Y = br.Y,

                                Width = br.Width,

                                Height = br.Height,

                                Angle = bi.Angle,

                                Stroke = Brushes.Gold,

                                Label = string.Empty

                            });

                        }



                        OverlayItems.Add(new OverlayPointItem

                        {

                            X = bi.Centroid.X,

                            Y = bi.Centroid.Y,

                            Radius = 3.0,

                            Stroke = Brushes.Gold,

                            Label = string.Empty

                        });

                    }

                }

            }



            if (LastResult.SurfaceCompares is not null)

            {

                foreach (var sc in LastResult.SurfaceCompares)

                {

                    var scDef = _config?.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, sc.Name, StringComparison.OrdinalIgnoreCase));

                    var stroke = sc.Pass ? Brushes.Lime : Brushes.Red;

                    var status = sc.Pass ? "OK" : "NG";



                    if (sc.Defects is not null && sc.Defects.Count > 0)

                    {

                        var n = Math.Min(sc.Defects.Count, MaxBlobOverlayCount);

                        for (var i = 0; i < n; i++)

                        {

                            var d = sc.Defects[i];

                            var r = d.BoundingBox;

                            if (r.Width > 0 && r.Height > 0)

                            {

                                OverlayItems.Add(new OverlayRectItem

                                {

                                    X = r.X,

                                    Y = r.Y,

                                    Width = r.Width,

                                    Height = r.Height,

                                    Stroke = stroke,
                                    Angle = d.Angle,
                                    StrokeThickness = 2.0,
                                    Label = string.Empty

                                });

                            }

                        }

                    }



                    // Position label at the transformed Search ROI if available.

                    double lx = 2, ly = 16;

                    if (scDef is not null)

                    {

                        var tr = TransformPose(new Point2d(scDef.InspectRoi.X, scDef.InspectRoi.Y), originTeach, originFound, angleDeg);

                        lx = tr.X + 2;

                        ly = tr.Y + 2;

                    }



                    OverlayItems.Add(new OverlayPointItem

                    {

                        X = lx,

                        Y = ly,

                        Radius = 1.0,

                        Stroke = stroke,

                        Label = $"{sc.Name} [{status}]: Số lỗi: {sc.Count}, S.Lớn nhất: {sc.MaxArea:0}"

                    });



                    if (sc.Defects is not null && sc.Defects.Count > MaxBlobOverlayCount)

                    {

                        OverlayItems.Add(new OverlayPointItem

                        {

                            X = lx,

                            Y = ly + 14,

                            Radius = 1.0,

                            Stroke = stroke,

                            Label = $"+{sc.Defects.Count - MaxBlobOverlayCount}"

                        });

                    }

                }

            }

        }



        if (LastResult is not null)

        {

            foreach (var l in LastResult.Lines)

            {

                if (!l.Found) continue;

                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = l.P1.X,

                    Y1 = l.P1.Y,

                    X2 = l.P2.X,

                    Y2 = l.P2.Y,

                    Stroke = Brushes.MediumPurple,

                    Label = l.Name

                });

            }



            foreach (var d in LastResult.LineToLineDistances)

            {

                if (double.IsNaN(d.Value)) continue;

                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = d.ClosestA.X,

                    Y1 = d.ClosestA.Y,

                    X2 = d.ClosestB.X,

                    Y2 = d.ClosestB.Y,

                    Stroke = d.Pass ? Brushes.Lime : Brushes.Red,

                    Label = $"{d.Name}: {d.Value:0.00} mm"

                });

            }



            foreach (var d in LastResult.PointToLineDistances)

            {

                if (double.IsNaN(d.Value)) continue;

                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = d.ClosestA.X,

                    Y1 = d.ClosestA.Y,

                    X2 = d.ClosestB.X,

                    Y2 = d.ClosestB.Y,

                    Stroke = d.Pass ? Brushes.Lime : Brushes.Red,

                    Label = $"{d.Name}: {d.Value:0.00} mm"

                });

            }



            foreach (var a in LastResult.Angles)

            {

                if (double.IsNaN(a.ValueDeg)) continue;



                if (a.Found)

                {

                    var bmp = Image as System.Windows.Media.Imaging.BitmapSource;

                    int imgW = 0;
                    int imgH = 0;
                    if (bmp != null)
                    {
                        bmp.TryGetSourcePixelSize(out imgW, out imgH);
                    }



                    var ip = new System.Windows.Point(a.Intersection.X, a.Intersection.Y);

                    var aDir = new System.Windows.Point(a.ADir.X, a.ADir.Y);

                    var bDir = new System.Windows.Point(a.BDir.X, a.BDir.Y);



                    if (TryClipInfiniteLineToImage(ip, aDir, imgW, imgH, out var a1, out var a2))

                    {

                        OverlayItems.Add(new OverlayLineItem { X1 = a1.X, Y1 = a1.Y, X2 = a2.X, Y2 = a2.Y, Stroke = Brushes.MediumPurple, Label = a.LineA });

                    }

                    else

                    {

                        var len = 60.0;

                        OverlayItems.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.ADir.X * len, Y2 = a.Intersection.Y + a.ADir.Y * len, Stroke = Brushes.MediumPurple, Label = a.LineA });

                    }



                    if (TryClipInfiniteLineToImage(ip, bDir, imgW, imgH, out var b1, out var b2))

                    {

                        OverlayItems.Add(new OverlayLineItem { X1 = b1.X, Y1 = b1.Y, X2 = b2.X, Y2 = b2.Y, Stroke = Brushes.Gold, Label = a.LineB });

                    }

                    else

                    {

                        var len = 60.0;

                        OverlayItems.Add(new OverlayLineItem { X1 = a.Intersection.X, Y1 = a.Intersection.Y, X2 = a.Intersection.X + a.BDir.X * len, Y2 = a.Intersection.Y + a.BDir.Y * len, Stroke = Brushes.Gold, Label = a.LineB });

                    }



                    AddAngleArc(OverlayItems, a.Intersection.X, a.Intersection.Y, a.ADir.X, a.ADir.Y, a.BDir.X, a.BDir.Y, radius: 35.0, stroke: a.Pass ? Brushes.Lime : Brushes.Red);

                    OverlayItems.Add(new OverlayPointItem { X = a.Intersection.X, Y = a.Intersection.Y, Radius = 3.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });

                }

                else

                {

                    OverlayItems.Add(new OverlayPointItem { X = 12, Y = 12, Radius = 1.0, Stroke = a.Pass ? Brushes.Lime : Brushes.Red, Label = $"{a.Name}: {a.ValueDeg:0.###}°" });

                }

            }

        }



        if (LastResult is not null)

        {

            foreach (var dd in LastResult.PointToLineDistances)

            {

                OverlayItems.Add(new OverlayLineItem

                {

                    X1 = dd.ClosestA.X,

                    Y1 = dd.ClosestA.Y,

                    X2 = dd.ClosestB.X,

                    Y2 = dd.ClosestB.Y,

                    Stroke = dd.Pass ? Brushes.Lime : Brushes.Red,

                    Label = $"{dd.Name}: {dd.Value:0.00} mm"

                });

            }



            foreach (var epd in LastResult.EdgePairDetections)

            {

                if (!epd.Found || double.IsNaN(epd.Value))

                {

                    continue;

                }



                OverlayItems.Add(new OverlayLineItem { X1 = epd.L1P1.X, Y1 = epd.L1P1.Y, X2 = epd.L1P2.X, Y2 = epd.L1P2.Y, Stroke = Brushes.MediumPurple, Label = $"{epd.Name} E1" });

                OverlayItems.Add(new OverlayLineItem { X1 = epd.L2P1.X, Y1 = epd.L2P1.Y, X2 = epd.L2P2.X, Y2 = epd.L2P2.Y, Stroke = Brushes.MediumPurple, Label = $"{epd.Name} E2" });

                OverlayItems.Add(new OverlayLineItem { X1 = epd.ClosestA.X, Y1 = epd.ClosestA.Y, X2 = epd.ClosestB.X, Y2 = epd.ClosestB.Y, Stroke = epd.Pass ? Brushes.Lime : Brushes.Red, Label = $"{epd.Name}: {epd.Value:0.###}" });

            }



            foreach (var c in LastResult.Calipers)

            {

                if (c.Found)

                {

                    OverlayItems.Add(new OverlayLineItem { X1 = c.LineP1.X, Y1 = c.LineP1.Y, X2 = c.LineP2.X, Y2 = c.LineP2.Y, Stroke = Brushes.Gold, StrokeThickness = 2.0, Label = c.Name });

                }



                if (c.Points is not null)

                {

                    var n = Math.Min(c.Points.Count, 80);

                    for (var i = 0; i < n; i++)

                    {

                        var p = c.Points[i];

                        OverlayItems.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 2.0, Stroke = Brushes.Gold, Label = string.Empty });

                    }

                }

            }

        }



        if (LastResult is not null)

        {

            foreach (var c in LastResult.Calipers)

            {

                if (c.Found)

                {

                    OverlayItems.Add(new OverlayLineItem

                    {

                        X1 = c.LineP1.X,

                        Y1 = c.LineP1.Y,

                        X2 = c.LineP2.X,

                        Y2 = c.LineP2.Y,

                        Stroke = Brushes.Gold,

                        StrokeThickness = 2.0,

                        Label = c.Name

                    });

                }



                if (c.Points is not null)

                {

                    var n = Math.Min(c.Points.Count, 80);

                    for (var i = 0; i < n; i++)
                    {
                        var p = c.Points[i];
                        OverlayItems.Add(new OverlayPointItem { X = p.X, Y = p.Y, Radius = 2.0, Stroke = Brushes.Gold, Label = string.Empty });
                    }
                }
            }
        }

        if (LastResult?.CodeDetections is not null)
        {
                foreach (var cdt in LastResult.CodeDetections)
                {
                    if (!cdt.Found) continue;
                    var bb = cdt.BoundingBox;
                if (bb.Width > 0 && bb.Height > 0)
                {
                    OverlayItems.Add(new OverlayRectItem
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
        }

        if (LastResult?.Ocrs is not null)
        {
            foreach (var ocr in LastResult.Ocrs)
            {
                if (!ocr.Found) continue;
                var brush = ocr.Pass ? Brushes.Lime : Brushes.OrangeRed;
                if (ocr.BoundingBoxes != null)
                {
                    foreach (var b in ocr.BoundingBoxes)
                    {
                        OverlayItems.Add(new OverlayRectItem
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

                var ocrDef = _config?.Ocrs?.FirstOrDefault(x => string.Equals(x.Name, ocr.Name, StringComparison.OrdinalIgnoreCase));
                if (ocrDef != null && ocrDef.SearchRoi.Width > 0 && ocrDef.SearchRoi.Height > 0)
                {
                    OverlayItems.Add(new OverlayRectItem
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

        // TextNode overlays

        if (_config?.TextNodes is not null && _config.TextNodes.Count > 0 && LastResult is not null)

        {

            Dictionary<string, ConditionEvaluator.Variable>? vars = null;

            try { vars = ConditionEvaluator.BuildVariableMap(LastResult, _config); } catch { vars = null; }



            foreach (var t in _config.TextNodes)

            {

                if (t is null || string.IsNullOrWhiteSpace(t.Name)) continue;



                var text = ToolEditorViewModel.EvaluateTextTemplate(t.Text ?? string.Empty, vars);



                var brush = ToolEditorViewModel.TryParseHexBrush(t.DefaultColor) ?? Brushes.White;

                if (vars is not null && t.Conditions is not null)

                {

                    foreach (var c in t.Conditions)

                    {

                        if (c is null || string.IsNullOrWhiteSpace(c.Expression)) continue;

                        try

                        {

                            if (ConditionEvaluator.Evaluate(c.Expression, vars))

                            {

                                brush = ToolEditorViewModel.TryParseHexBrush(c.Color) ?? brush;

                                break;

                            }

                        }

                        catch { /* ignore bad expressions */ }

                    }

                }



                OverlayItems.Add(new OverlayTextItem

                {

                    X = t.X,

                    Y = t.Y,

                    Text = text,

                    Foreground = brush,

                    Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(80, 0, 0, 0))

                });

            }

        }

    }



    private static bool TryClipInfiniteLineToImage(System.Windows.Point p, System.Windows.Point dir, int width, int height, out System.Windows.Point p1, out System.Windows.Point p2)

    {

        p1 = default;

        p2 = default;



        if (width <= 0 || height <= 0)

        {

            return false;

        }



        var dx = dir.X;

        var dy = dir.Y;

        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9)

        {

            return false;

        }



        var ts = new List<double>(4);



        if (Math.Abs(dx) > 1e-9)

        {

            var t = (0.0 - p.X) / dx;

            var y = p.Y + t * dy;

            if (y >= 0 && y <= height) ts.Add(t);



            t = (width - p.X) / dx;

            y = p.Y + t * dy;

            if (y >= 0 && y <= height) ts.Add(t);

        }



        if (Math.Abs(dy) > 1e-9)

        {

            var t = (0.0 - p.Y) / dy;

            var x = p.X + t * dx;

            if (x >= 0 && x <= width) ts.Add(t);



            t = (height - p.Y) / dy;

            x = p.X + t * dx;

            if (x >= 0 && x <= width) ts.Add(t);

        }



        if (ts.Count < 2)

        {

            return false;

        }



        ts.Sort();

        var t1 = ts.First();

        var t2 = ts.Last();



        p1 = new System.Windows.Point(p.X + t1 * dx, p.Y + t1 * dy);

        p2 = new System.Windows.Point(p.X + t2 * dx, p.Y + t2 * dy);

        return true;

    }



    private static void AddAngleArc(List<OverlayItem> dst, double cx, double cy, double ax, double ay, double bx, double by, double radius, System.Windows.Media.Brush stroke)

    {

        var a0 = Math.Atan2(ay, ax);

        var a1 = Math.Atan2(by, bx);

        var d = a1 - a0;

        while (d <= -Math.PI) d += 2 * Math.PI;

        while (d > Math.PI) d -= 2 * Math.PI;



        var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(d) / (Math.PI / 18.0)), 4, 36);

        var prevX = cx + Math.Cos(a0) * radius;

        var prevY = cy + Math.Sin(a0) * radius;

        for (var i = 1; i <= steps; i++)

        {

            var t = (double)i / steps;

            var aa = a0 + d * t;

            var x = cx + Math.Cos(aa) * radius;

            var y = cy + Math.Sin(aa) * radius;

            dst.Add(new OverlayLineItem { X1 = prevX, Y1 = prevY, X2 = x, Y2 = y, Stroke = stroke, StrokeThickness = 2.0, Label = string.Empty });

            prevX = x;

            prevY = y;

        }

    }



    private static void AddCircle(List<OverlayItem> dst, double cx, double cy, double radius, Brush stroke, double strokeThickness)

    {

        if (radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius))

        {

            return;

        }



        var steps = Math.Clamp((int)Math.Ceiling(2.0 * Math.PI * radius / 12.0), 24, 240);

        var prevX = cx + radius;

        var prevY = cy;

        for (var i = 1; i <= steps; i++)

        {

            var a = (double)i / steps * 2.0 * Math.PI;

            var x = cx + Math.Cos(a) * radius;

            var y = cy + Math.Sin(a) * radius;

            dst.Add(new OverlayLineItem { X1 = prevX, Y1 = prevY, X2 = x, Y2 = y, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });

            prevX = x;

            prevY = y;

        }

    }



    private static void AddCross(List<OverlayItem> dst, double cx, double cy, double size, Brush stroke, double strokeThickness)

    {

        var s = Math.Max(1.0, size);

        dst.Add(new OverlayLineItem { X1 = cx - s, Y1 = cy, X2 = cx + s, Y2 = cy, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });

        dst.Add(new OverlayLineItem { X1 = cx, Y1 = cy - s, X2 = cx, Y2 = cy + s, Stroke = stroke, StrokeThickness = strokeThickness, Label = string.Empty });

    }

}

