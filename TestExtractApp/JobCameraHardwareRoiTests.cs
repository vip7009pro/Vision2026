using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.ViewModels;

namespace TestExtractApp;

public static class JobCameraHardwareRoiTests
{
    public static void RunAllTests()
    {
        Console.WriteLine("=================================================================");
        Console.WriteLine("  JOB CAMERA HARDWARE ROI (FULL-SIZE VISUAL EDIT) TESTS");
        Console.WriteLine("=================================================================");

        int passed = 0;
        int total = 16;

        RunTest("Test_01_EnableHardwareRoi_OnFullSensor_EntersVisualEditModeWithoutCroppingCamera", () => Test_01().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_02_DragDrawSliderCenterAndExposureChange_WhileEditing_KeepCameraAtFullSize", () => Test_02().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_03_ApplyHardwareRoi_CropsCameraHidesOverlayAndLocksEditing", () => Test_03().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_04_OpenExistingJobWithHardwareRoi_StartsLockedCroppedUntilFullSize", () => Test_04().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_05_SwitchToFullSensorForRoiEdit_RestoresFullFramePreservesOldRoiAndAllowsRedrag", () => Test_05().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_06_SaveWhileEditingOnFullSize_SavesAndAppliesHardwareRoiToCamera", () => Test_06().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_07_CancelOrDisposeWithoutSave_RestoresOriginalCameraParameters", () => Test_07().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_08_XamlBindingsAndOverlayIntegrityCheck", Test_08, ref passed);
        RunTest("Test_09_GenICamIntStepAlignment_And_FloatRangeClamping", Test_09, ref passed);
        RunTest("Test_10_HardwareCapabilitiesSync_AlignsRoiToDriverStep_And_UpdatesGainGammaBounds", () => Test_10().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_11_ApplyHardwareRoi_WhenDriverRejectsRoi_RevertsToEditingAndShowsError", () => Test_11().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_12_XamlGainGammaDynamicRangeBindingsCheck", Test_12, ref passed);
        RunTest("Test_13_PreampGainParsing_StepSelection_And_BayerDetection", Test_13, ref passed);
        RunTest("Test_14_SoftwareGammaLut_ApplySoftwarePostProcessing_BrightensDarkensAndSkipsWhenHardwareApplied", Test_14, ref passed);
        RunTest("Test_15_PreampGainAndHybridBayerGamma_ViewModelSync_And_SwitchPixelFormat", () => Test_15().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_16_XamlPreampGainAndHintWrappingCheck", Test_16, ref passed);

        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine($"  SUMMARY: {passed}/{total} PASSED");
        Console.WriteLine("=================================================================");

        if (passed != total)
        {
            throw new Exception($"JobCameraHardwareRoiTests failed: {passed}/{total} passed.");
        }
    }

    private static void RunTest(string name, Action action, ref int passed)
    {
        Console.Write($"▶ {name}... ");
        action();
        passed++;
        Console.WriteLine("PASSED");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static string CreateTempSensorImage(int width = 1280, int height = 960)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vision_cam_roi_test_{Guid.NewGuid():N}.png");
        using var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(30, 40, 50));
        Cv2.Rectangle(mat, new OpenCvSharp.Rect(100, 100, width - 200, height - 200), new Scalar(0, 200, 255), 4);
        Cv2.ImWrite(path, mat);
        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static Roi MakeRoi(int x, int y, int w, int h) => new()
    {
        X = x,
        Y = y,
        Width = w,
        Height = h
    };

    private static CameraDeviceInfo CreateSimulatorDevice() => new()
    {
        Vendor = CameraVendor.Simulator,
        InterfaceType = CameraInterfaceType.Virtual,
        Index = CameraService.SimulatorCameraIndex,
        ModelName = "Simulator ROI Test"
    };

    private static async Task Test_01()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var initialParams = new CameraParameters
        {
            EnableHardwareRoi = false,
            CustomImagePath = imgPath
        };

        try
        {
            bool started = await camService.StartDriverCameraAsync(simDev, initialParams);
            Assert(started, "Simulator camera must start.");

            using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_01");
            Assert(vm.SensorMaxWidth == 1280 && vm.SensorMaxHeight == 960, $"Expected sensor 1280x960, got {vm.SensorMaxWidth}x{vm.SensorMaxHeight}.");
            Assert(!vm.IsHardwareRoiAppliedToCamera, "Initial state must be Full Sensor.");
            Assert(!vm.CanEditRoiOnPreview, "Cannot edit ROI before EnableHardwareRoi is checked.");
            Assert(vm.OverlayItems.Count == 0, "OverlayItems must be empty when ROI is disabled.");

            vm.EnableHardwareRoi = true;

            Assert(vm.CanEditRoiOnPreview, "CanEditRoiOnPreview must be true once enabled on Full Sensor.");
            Assert(!vm.IsHardwareRoiAppliedToCamera, "Camera must NOT be cropped immediately on checkbox enable.");
            Assert(!camService.CurrentParameters.EnableHardwareRoi, "CameraService must remain at Full Sensor while editing.");

            using var snap = await camService.CaptureSnapshotAsync();
            Assert(snap != null && snap.Width == 1280 && snap.Height == 960, $"Camera frame must stay full size 1280x960, got {snap?.Width}x{snap?.Height}.");

            var rectOverlay = vm.OverlayItems.OfType<OverlayRectItem>().FirstOrDefault(r => r.Label == "CamROI");
            Assert(rectOverlay != null, "CamROI overlay rect must exist.");
            Assert(!rectOverlay!.AllowRotation && rectOverlay.AllowInteriorMove, "CamROI must disable rotation and enable interior move.");
            Assert(vm.OverlayItems.OfType<OverlayMaskRegionItem>().Any(), "Outside darken mask overlay must exist.");
            Assert(vm.OverlayItems.OfType<OverlayTextItem>().Any(), "ROI info label overlay must exist.");
            Assert(rectOverlay.Width < 1280 && rectOverlay.Height < 960, "Initial draft ROI should be smaller than full sensor so user sees it clearly.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_02()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var initialParams = new CameraParameters
        {
            EnableHardwareRoi = false,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, initialParams);
            using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_02");
            vm.EnableHardwareRoi = true;

            // 1. Drag resize/move via RoiEditedCommand
            vm.RoiEditedCommand.Execute(new RoiSelection("CamROI", MakeRoi(101, 101, 403, 303), ModifierKeys.None));
            Assert(vm.RoiOffsetX == 100 && vm.RoiOffsetY == 100 && vm.RoiWidth == 400 && vm.RoiHeight == 302,
                $"Expected aligned ROI (100,100,400,302), got ({vm.RoiOffsetX},{vm.RoiOffsetY},{vm.RoiWidth},{vm.RoiHeight}).");
            Assert(!camService.CurrentParameters.EnableHardwareRoi, "Drag must not crop camera.");

            // 2. Draw new ROI via RoiSelectedCommand (Ctrl+Drag)
            vm.RoiSelectedCommand.Execute(new RoiSelection("CamROI", MakeRoi(200, 150, 500, 400), ModifierKeys.Control));
            Assert(vm.RoiOffsetX == 200 && vm.RoiOffsetY == 150 && vm.RoiWidth == 500 && vm.RoiHeight == 400,
                "RoiSelectedCommand must update ROI.");
            Assert(!camService.CurrentParameters.EnableHardwareRoi, "Draw must not crop camera.");

            // 3. Slider/TextBox updates & Center ROI
            vm.RoiWidth = 640;
            vm.RoiHeight = 480;
            vm.CenterRoiCommand.Execute(null);
            Assert(vm.RoiOffsetX == 320 && vm.RoiOffsetY == 240, $"CenterRoi expected (320,240), got ({vm.RoiOffsetX},{vm.RoiOffsetY}).");

            // 4. Changing another parameter (ExposureTimeUs) while editing must keep camera at Full Sensor
            vm.ExposureTimeUs = 18000f;
            await camService.ApplyParametersAsync(
                typeof(JobCameraSettingsViewModel)
                    .GetMethod("BuildEffectiveParametersForCamera", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(vm, new object[] { false }) as CameraParameters ?? throw new Exception("BuildEffectiveParametersForCamera failed"));

            Assert(!camService.CurrentParameters.EnableHardwareRoi, "Other parameter updates while editing ROI must NOT crop camera.");
            using var snap = await camService.CaptureSnapshotAsync();
            Assert(snap != null && snap.Width == 1280 && snap.Height == 960, "Camera snapshot must still be Full Size 1280x960.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_03()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var initialParams = new CameraParameters
        {
            EnableHardwareRoi = false,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, initialParams);
            using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_03");
            vm.EnableHardwareRoi = true;
            vm.RoiSelectedCommand.Execute(MakeRoi(160, 120, 480, 360));

            await vm.ApplyHardwareRoiCommand.ExecuteAsync(null);

            Assert(vm.IsHardwareRoiAppliedToCamera, "IsHardwareRoiAppliedToCamera must be true after Apply.");
            Assert(!vm.CanEditRoiOnPreview, "CanEditRoiOnPreview must be false after Apply.");
            Assert(vm.OverlayItems.Count == 0, "OverlayItems must be hidden after Apply.");
            Assert(camService.CurrentParameters.EnableHardwareRoi, "CameraService must receive EnableHardwareRoi=true.");

            // Auto-captured cropped preview in standby
            Assert(vm.LiveImage is BitmapSource bmp, "LiveImage should be updated after Apply.");
            var previewBmp = (BitmapSource)vm.LiveImage!;
            previewBmp.TryGetSourcePixelSize(out int previewW, out int previewH);
            Assert(previewW == 480 && previewH == 360, $"Expected cropped preview 480x360, got {previewW}x{previewH}.");

            // Attempt drag/slider while locked -> must ignore
            vm.RoiEditedCommand.Execute(new RoiSelection("CamROI", MakeRoi(0, 0, 200, 200), ModifierKeys.None));
            vm.RoiWidth = 320;
            Assert(vm.RoiOffsetX == 160 && vm.RoiOffsetY == 120 && vm.RoiWidth == 480 && vm.RoiHeight == 360,
                "ROI properties must stay locked when already applied to camera.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_04()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var savedParams = new CameraParameters
        {
            EnableHardwareRoi = true,
            RoiOffsetX = 200,
            RoiOffsetY = 160,
            RoiWidth = 640,
            RoiHeight = 480,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, savedParams);
            using var vm = new JobCameraSettingsViewModel(camService, savedParams, "JobROI_04");

            Assert(vm.IsHardwareRoiAppliedToCamera, "Existing job with Hardware ROI must start in applied/locked mode.");
            Assert(!vm.CanEditRoiOnPreview, "Must lock ROI editing until user switches to Full Size.");
            Assert(vm.OverlayItems.Count == 0, "Overlay must start hidden when cropped.");

            using var snap = await camService.CaptureSnapshotAsync();
            Assert(snap != null && snap.Width == 640 && snap.Height == 480, $"Existing job must capture cropped 640x480, got {snap?.Width}x{snap?.Height}.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_05()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var savedParams = new CameraParameters
        {
            EnableHardwareRoi = true,
            RoiOffsetX = 240,
            RoiOffsetY = 180,
            RoiWidth = 512,
            RoiHeight = 384,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, savedParams);
            using var vm = new JobCameraSettingsViewModel(camService, savedParams, "JobROI_05");

            await vm.SwitchToFullSensorForRoiEditCommand.ExecuteAsync(null);

            Assert(!vm.IsHardwareRoiAppliedToCamera, "Camera must be back at Full Size.");
            Assert(vm.CanEditRoiOnPreview, "Preview ROI editing must now be unlocked.");
            Assert(vm.RoiOffsetX == 240 && vm.RoiOffsetY == 180 && vm.RoiWidth == 512 && vm.RoiHeight == 384,
                "Switching to Full Size must preserve previous ROI coordinates for visual reference/editing.");
            Assert(!camService.CurrentParameters.EnableHardwareRoi, "CameraService must be at Full Sensor.");

            Assert(vm.LiveImage is BitmapSource fullBmp, "LiveImage must refresh to Full Size automatically in Standby.");
            var fullPreviewBmp = (BitmapSource)vm.LiveImage!;
            fullPreviewBmp.TryGetSourcePixelSize(out int fullW, out int fullH);
            Assert(fullW == 1280 && fullH == 960, $"Expected Full Size preview 1280x960, got {fullW}x{fullH}.");

            var rectOverlay = vm.OverlayItems.OfType<OverlayRectItem>().FirstOrDefault(r => r.Label == "CamROI");
            Assert(rectOverlay != null && rectOverlay.X == 240 && rectOverlay.Y == 180 && rectOverlay.Width == 512 && rectOverlay.Height == 384,
                "Overlay must reappear at exact old ROI position on Full Size.");

            // Redrag on full size
            vm.RoiEditedCommand.Execute(new RoiSelection("CamROI", MakeRoi(100, 120, 600, 440), ModifierKeys.None));
            Assert(vm.RoiOffsetX == 100 && vm.RoiOffsetY == 120 && vm.RoiWidth == 600 && vm.RoiHeight == 440,
                "Redragging after switching to Full Size must succeed.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_06()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var initialParams = new CameraParameters
        {
            EnableHardwareRoi = false,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, initialParams);
            CameraParameters? savedOut = null;
            using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_06", p => savedOut = p);

            vm.EnableHardwareRoi = true;
            vm.RoiSelectedCommand.Execute(MakeRoi(80, 60, 400, 300));
            Assert(!camService.CurrentParameters.EnableHardwareRoi, "Camera must remain full sensor before Save/Apply.");

            vm.SaveJobCameraSettingsCommand.Execute(null);
            await Task.Delay(50);

            Assert(savedOut != null && savedOut.EnableHardwareRoi, "Saved parameters must have EnableHardwareRoi=true.");
            Assert(savedOut!.RoiOffsetX == 80 && savedOut.RoiOffsetY == 60 && savedOut.RoiWidth == 400 && savedOut.RoiHeight == 300,
                "Saved parameters must match edited ROI.");
            Assert(camService.CurrentParameters.EnableHardwareRoi, "Saving while editing on Full Size must apply Hardware ROI to camera.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static async Task Test_07()
    {
        string imgPath = CreateTempSensorImage(1280, 960);
        using var camService = new CameraService();
        var simDev = CreateSimulatorDevice();
        var originalParams = new CameraParameters
        {
            EnableHardwareRoi = false,
            ExposureTimeUs = 12345f,
            CustomImagePath = imgPath
        };

        try
        {
            await camService.StartDriverCameraAsync(simDev, originalParams);
            var vm = new JobCameraSettingsViewModel(camService, originalParams, "JobROI_07");
            vm.EnableHardwareRoi = true;
            vm.RoiSelectedCommand.Execute(MakeRoi(100, 100, 320, 240));
            await vm.ApplyHardwareRoiCommand.ExecuteAsync(null);
            Assert(camService.CurrentParameters.EnableHardwareRoi, "Precondition: cropped.");

            vm.CancelCommand.Execute(null);
            vm.Dispose();
            await Task.Delay(50);

            Assert(!camService.CurrentParameters.EnableHardwareRoi, "Cancel/Dispose without Save must restore original EnableHardwareRoi=false.");
            Assert(Math.Abs(camService.CurrentParameters.ExposureTimeUs - 12345f) < 0.1f, "Original exposure must be restored.");
        }
        finally
        {
            TryDeleteFile(imgPath);
        }
    }

    private static void Test_08()
    {
        string xamlPath = Path.GetFullPath(Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..",
            "VisionInspectionApp.UI", "Views", "JobCameraSettingsWindow.xaml"));

        Assert(File.Exists(xamlPath), $"JobCameraSettingsWindow.xaml not found at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);

        Assert(xaml.Contains("EnableRoiEditing=\"{Binding CanEditRoiOnPreview}\""), "ImageViewerControl must bind EnableRoiEditing to CanEditRoiOnPreview.");
        Assert(xaml.Contains("RoiSelectedCommand=\"{Binding RoiSelectedCommand}\""), "ImageViewerControl must bind RoiSelectedCommand.");
        Assert(xaml.Contains("BtnApplyHardwareRoi") && xaml.Contains("ApplyHardwareRoiCommand"), "XAML must expose ApplyHardwareRoi button.");
        Assert(xaml.Contains("BtnSwitchToFullSensorForRoiEdit") && xaml.Contains("SwitchToFullSensorForRoiEditCommand"), "XAML must expose SwitchToFullSensorForRoiEdit button.");
        Assert(xaml.Contains("ShowCrosshair=\"{Binding ShowCrosshair}\""), "Crosshair binding must stay intact.");
        Assert(xaml.Contains("UpdateSourceTrigger=LostFocus") && xaml.Contains("OnRoiTextBoxKeyDown"), "ROI TextBoxes must use LostFocus + Enter commit.");
    }

    private static void Test_09()
    {
        // Camera 25MP giả định: WidthMin=64, WidthInc=32, OffsetXInc=16, HeightMin=32, HeightInc=8
        Assert(CameraHardwareCapabilities.AlignIntToGenICamStep(1000, 64, 5120, 32) == 992,
            "1000 aligned to min=64, inc=32 must be 992 (64 + 29*32).");
        Assert(CameraHardwareCapabilities.AlignIntToGenICamStep(10, 64, 5120, 32) == 64,
            "Values below min must clamp to min=64.");
        Assert(CameraHardwareCapabilities.AlignIntToGenICamStep(5200, 64, 5120, 32) == 5120,
            "Values above max=5120 (exact multiple 64+158*32=5120) must clamp to 5120.");
        Assert(CameraHardwareCapabilities.AlignIntToGenICamStep(5110, 64, 5120, 32) == 5088,
            "5110 aligned to min=64, inc=32 must align down to 64+157*32=5088.");
        Assert(CameraHardwareCapabilities.AlignIntToGenICamStep(125, 0, 4128, 16) == 112,
            "OffsetX=125 with min=0, inc=16 must align to 112.");

        // Gain & Gamma float clamping
        Assert(Math.Abs(CameraHardwareCapabilities.ClampFloatToRange(0.0f, 7.97f, 13.99f) - 7.97f) < 0.001f,
            "Gain below fMin must clamp to 7.97 dB.");
        Assert(Math.Abs(CameraHardwareCapabilities.ClampFloatToRange(24.0f, 7.97f, 13.99f) - 13.99f) < 0.001f,
            "Gain above fMax must clamp to 13.99 dB.");
        Assert(Math.Abs(CameraHardwareCapabilities.ClampFloatToRange(float.NaN, 0.2f, 3.5f) - 0.2f) < 0.001f,
            "NaN float must safely fallback to min.");
    }

    private sealed class FakeGenICamDriver : CameraDriverBase
    {
        private readonly CameraHardwareCapabilities _caps;
        public bool RejectRoi { get; set; }

        public FakeGenICamDriver(CameraHardwareCapabilities caps)
        {
            _caps = caps.Clone();
            _isOpened = true;
        }

        public override bool TryGetSensorMaxSize(out int width, out int height)
        {
            width = _caps.SensorMaxWidth;
            height = _caps.SensorMaxHeight;
            return width > 0 && height > 0;
        }

        public override bool TryGetHardwareCapabilities(out CameraHardwareCapabilities capabilities)
        {
            capabilities = _caps.Clone();
            return true;
        }

        public override Task<bool> OpenAsync(CameraDeviceInfo device)
        {
            _deviceInfo = device;
            _isOpened = true;
            return Task.FromResult(true);
        }

        public override Task CloseAsync()
        {
            _isOpened = false;
            return Task.CompletedTask;
        }

        public override Task<bool> StartGrabbingAsync()
        {
            _isGrabbing = true;
            return Task.FromResult(true);
        }

        public override Task StopGrabbingAsync()
        {
            _isGrabbing = false;
            return Task.CompletedTask;
        }

        public override Task<Mat?> GrabFrameAsync(int timeoutMs = 1000)
        {
            int w = (_parameters.EnableHardwareRoi && !RejectRoi && _parameters.RoiWidth > 0)
                ? _parameters.RoiWidth
                : _caps.SensorMaxWidth;
            int h = (_parameters.EnableHardwareRoi && !RejectRoi && _parameters.RoiHeight > 0)
                ? _parameters.RoiHeight
                : _caps.SensorMaxHeight;
            return Task.FromResult<Mat?>(new Mat(h, w, MatType.CV_8UC3, new Scalar(20, 30, 40)));
        }

        public override Task<bool> ExecuteSoftwareTriggerAsync() => Task.FromResult(true);

        public override async Task ApplyParametersAsync(CameraParameters parameters)
        {
            await base.ApplyParametersAsync(parameters);

            float clampedGain = CameraHardwareCapabilities.ClampFloatToRange(parameters.GainDb, _caps.GainMinDb, _caps.GainMaxDb);
            float clampedGamma = CameraHardwareCapabilities.ClampFloatToRange(parameters.Gamma, _caps.GammaMin, _caps.GammaMax);

            var report = new CameraParameterApplyReport
            {
                RoiRequested = parameters.EnableHardwareRoi,
                GainApplied = true,
                AppliedGainDb = clampedGain,
                GammaApplied = true,
                AppliedGamma = clampedGamma
            };

            if (parameters.EnableHardwareRoi)
            {
                if (RejectRoi)
                {
                    report.RoiApplied = false;
                    report.AppliedRoiWidth = _caps.SensorMaxWidth;
                    report.AppliedRoiHeight = _caps.SensorMaxHeight;
                    report.AppliedRoiOffsetX = 0;
                    report.AppliedRoiOffsetY = 0;
                    report.RoiMessage = $"Camera giữ {_caps.SensorMaxWidth}×{_caps.SensorMaxHeight} @ (0,0) (W=0x80000004)";
                }
                else
                {
                    int w = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiWidth, _caps.RoiWidthMin, _caps.SensorMaxWidth, _caps.RoiWidthInc);
                    int h = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiHeight, _caps.RoiHeightMin, _caps.SensorMaxHeight, _caps.RoiHeightInc);
                    int ox = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetX, 0, _caps.SensorMaxWidth - w, _caps.RoiOffsetXInc);
                    int oy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetY, 0, _caps.SensorMaxHeight - h, _caps.RoiOffsetYInc);

                    lock (_lock)
                    {
                        _parameters.RoiWidth = w;
                        _parameters.RoiHeight = h;
                        _parameters.RoiOffsetX = ox;
                        _parameters.RoiOffsetY = oy;
                    }

                    report.RoiApplied = true;
                    report.AppliedRoiWidth = w;
                    report.AppliedRoiHeight = h;
                    report.AppliedRoiOffsetX = ox;
                    report.AppliedRoiOffsetY = oy;
                }
            }
            else
            {
                report.RoiApplied = true;
                report.AppliedRoiWidth = _caps.SensorMaxWidth;
                report.AppliedRoiHeight = _caps.SensorMaxHeight;
                report.AppliedRoiOffsetX = 0;
                report.AppliedRoiOffsetY = 0;
            }

            lock (_lock)
            {
                _lastApplyReport = report;
            }
        }
    }

    private static async Task Test_10()
    {
        var caps = new CameraHardwareCapabilities
        {
            SensorMaxWidth = 5120,
            SensorMaxHeight = 5120,
            RoiWidthMin = 64,
            RoiWidthInc = 32,
            RoiHeightMin = 32,
            RoiHeightInc = 8,
            RoiOffsetXInc = 16,
            RoiOffsetYInc = 4,
            HasGainRange = true,
            GainMinDb = 7.97f,
            GainMaxDb = 13.99f,
            HasGammaRange = true,
            GammaMin = 0.2f,
            GammaMax = 3.5f,
            IsGammaSupported = true
        };

        using var fakeDriver = new FakeGenICamDriver(caps);
        using var camService = new CameraService();
        var initialParams = new CameraParameters { EnableHardwareRoi = false, GainDb = 0.0f, Gamma = 1.0f };
        camService.AttachTestDriver(fakeDriver, new CameraDeviceInfo
        {
            Vendor = CameraVendor.Hikrobot,
            InterfaceType = CameraInterfaceType.GigE,
            ModelName = "MV-CH250-90GC Test"
        }, initialParams);

        using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_25MP");
        await Task.Delay(50);

        Assert(vm.SensorMaxWidth == 5120 && vm.SensorMaxHeight == 5120, "Sensor max must sync to 5120x5120.");
        Assert(vm.RoiWidthMin == 64 && vm.RoiWidthStep == 32, "ROI Width min/step must sync to 64/32.");
        Assert(vm.RoiHeightMin == 32 && vm.RoiHeightStep == 8, "ROI Height min/step must sync to 32/8.");
        Assert(vm.RoiOffsetXStep == 16 && vm.RoiOffsetYStep == 4, "ROI Offset step must sync to 16/4.");
        Assert(Math.Abs(vm.GainMinDb - 7.97f) < 0.01f && Math.Abs(vm.GainMaxDb - 13.99f) < 0.01f, "Gain slider range must sync to 7.97..13.99.");
        Assert(Math.Abs(vm.GammaMin - 0.2f) < 0.01f && Math.Abs(vm.GammaMax - 3.5f) < 0.01f, "Gamma slider range must sync to 0.2..3.5.");
        Assert(Math.Abs(vm.GainDb - 7.97f) < 0.05f, $"Initial out-of-range GainDb=0 must clamp to hardware min 7.97, got {vm.GainDb}.");

        vm.EnableHardwareRoi = true;
        vm.RoiSelectedCommand.Execute(MakeRoi(105, 103, 1005, 805));
        // Expected alignment: W: 64 + ((1005-64)/32)*32 = 992; H: 32 + ((805-32)/8)*8 = 800; OX: (105/16)*16 = 96; OY: (103/4)*4 = 100
        Assert(vm.RoiWidth == 992 && vm.RoiHeight == 800 && vm.RoiOffsetX == 96 && vm.RoiOffsetY == 100,
            $"Expected aligned (96,100,992,800), got ({vm.RoiOffsetX},{vm.RoiOffsetY},{vm.RoiWidth},{vm.RoiHeight}).");

        await vm.ApplyHardwareRoiCommand.ExecuteAsync(null);
        Assert(vm.IsHardwareRoiAppliedToCamera, "Hardware ROI must mark applied when driver confirms.");
        Assert(camService.LastApplyReport?.AppliedRoiWidth == 992 && camService.LastApplyReport?.AppliedRoiHeight == 800,
            "LastApplyReport must record applied 992x800.");
    }

    private static async Task Test_11()
    {
        var caps = new CameraHardwareCapabilities
        {
            SensorMaxWidth = 5120,
            SensorMaxHeight = 5120,
            RoiWidthMin = 64,
            RoiWidthInc = 32,
            RoiHeightMin = 32,
            RoiHeightInc = 8,
            RoiOffsetXInc = 16,
            RoiOffsetYInc = 4
        };

        using var fakeDriver = new FakeGenICamDriver(caps) { RejectRoi = true };
        using var camService = new CameraService();
        var initialParams = new CameraParameters { EnableHardwareRoi = false };
        camService.AttachTestDriver(fakeDriver, new CameraDeviceInfo
        {
            Vendor = CameraVendor.Hikrobot,
            InterfaceType = CameraInterfaceType.GigE,
            ModelName = "MV-CH250-90GC RejectTest"
        }, initialParams);

        using var vm = new JobCameraSettingsViewModel(camService, initialParams, "JobROI_Reject");
        await Task.Delay(30);

        vm.EnableHardwareRoi = true;
        vm.RoiSelectedCommand.Execute(MakeRoi(160, 120, 1024, 768));
        await vm.ApplyHardwareRoiCommand.ExecuteAsync(null);

        Assert(!vm.IsHardwareRoiAppliedToCamera, "When driver rejects ROI, IsHardwareRoiAppliedToCamera must revert to false.");
        Assert(vm.CanEditRoiOnPreview, "Preview ROI editing must remain unlocked after rejection.");
        Assert(vm.OverlayItems.Any(o => o is OverlayRectItem r && r.Label == "CamROI"), "CamROI overlay must stay visible after rejection.");
        Assert(vm.StatusMessage.Contains("Không thể áp dụng Hardware ROI"), $"Expected failure StatusMessage, got '{vm.StatusMessage}'.");
    }

    private static void Test_12()
    {
        string xamlPath = Path.GetFullPath(Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..",
            "VisionInspectionApp.UI", "Views", "JobCameraSettingsWindow.xaml"));

        Assert(File.Exists(xamlPath), $"JobCameraSettingsWindow.xaml not found at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);

        Assert(xaml.Contains("Minimum=\"{Binding GainMinDb}\"") && xaml.Contains("Maximum=\"{Binding GainMaxDb}\""),
            "Gain slider must bind dynamically to GainMinDb/GainMaxDb.");
        Assert(xaml.Contains("Minimum=\"{Binding GammaMin}\"") && xaml.Contains("Maximum=\"{Binding GammaMax}\""),
            "Gamma slider must bind dynamically to GammaMin/GammaMax.");
        Assert(xaml.Contains("Minimum=\"{Binding RoiWidthMin}\"") && xaml.Contains("Minimum=\"{Binding RoiHeightMin}\""),
            "ROI Width/Height sliders must bind dynamically to RoiWidthMin/RoiHeightMin.");
        Assert(xaml.Contains("GainDb, StringFormat='{}{0:F1}', UpdateSourceTrigger=LostFocus"),
            "Gain TextBox must use LostFocus + Enter commit.");
        Assert(xaml.Contains("Gamma, StringFormat='{}{0:F2}', UpdateSourceTrigger=LostFocus"),
            "Gamma TextBox must use LostFocus + Enter commit.");
    }

    private static void Test_13()
    {
        var s20 = CameraHardwareCapabilities.BuildPreampGainStep(2000, "gain1_2000x");
        var s25 = CameraHardwareCapabilities.BuildPreampGainStep(2500, "gain1_2500x");
        var s50 = CameraHardwareCapabilities.BuildPreampGainStep(5000, "gain1_5000x");
        var pga15 = CameraHardwareCapabilities.BuildPreampGainStep(1, "pga_gain_1500x");
        var numOnly = CameraHardwareCapabilities.BuildPreampGainStep(3500, null);
        var pgaNumOnly = CameraHardwareCapabilities.BuildPreampGainStep(4, "");

        Assert(s20 != null && Math.Abs(s20.Multiplier - 2.0) < 1e-4 && Math.Abs(s20.GainDb - 6.0206f) < 0.01f, "gain1_2000x must parse to 2.0x (~6.02 dB).");
        Assert(s25 != null && Math.Abs(s25.Multiplier - 2.5) < 1e-4 && Math.Abs(s25.GainDb - 7.9588f) < 0.01f, "gain1_2500x must parse to 2.5x (~7.96 dB).");
        Assert(s50 != null && Math.Abs(s50.Multiplier - 5.0) < 1e-4 && Math.Abs(s50.GainDb - 13.9794f) < 0.01f, "gain1_5000x must parse to 5.0x (~13.98 dB).");
        Assert(pga15 != null && Math.Abs(pga15.Multiplier - 1.5) < 1e-4, "pga_gain_1500x must parse to 1.5x.");
        Assert(numOnly != null && Math.Abs(numOnly.Multiplier - 3.5) < 1e-4, "Numeric enum 3500 without symbolic must parse to 3.5x.");
        Assert(pgaNumOnly != null && Math.Abs(pgaNumOnly.Multiplier - 3.0) < 1e-4, "PGA index 4 without symbolic must parse to 3.0x.");

        var steps = new[] { s20!, s25!, s50! };
        var closestLow = CameraHardwareCapabilities.FindClosestPreampGainStep(steps, 0.0f);
        var closestMid = CameraHardwareCapabilities.FindClosestPreampGainStep(steps, 8.2f);
        var closestHigh = CameraHardwareCapabilities.FindClosestPreampGainStep(steps, 18.0f);

        Assert(closestLow?.EnumValue == 2000, "0 dB must map to lowest step 2.0x.");
        Assert(closestMid?.EnumValue == 2500, "8.2 dB must map to closest step 2.5x.");
        Assert(closestHigh?.EnumValue == 5000, "18 dB must map to highest step 5.0x.");

        Assert(CameraHardwareCapabilities.IsBayerPixelFormatName("Bayer BG 8"), "Bayer BG 8 name must be detected as Bayer.");
        Assert(!CameraHardwareCapabilities.IsBayerPixelFormatName("RGB 8"), "RGB 8 must not be detected as Bayer.");
        Assert(CameraHardwareCapabilities.IsBayerPixelFormatCode(0x0108000B), "GVSP BayerBG8 code must be detected as Bayer.");
        Assert(!CameraHardwareCapabilities.IsBayerPixelFormatCode(0x02180014), "GVSP RGB8Packed code must not be detected as Bayer.");
    }

    private static void Test_14()
    {
        using var src = new Mat(64, 64, MatType.CV_8UC3, new Scalar(128, 128, 128));

        // 1. Gamma = 1.0 -> Zero-Allocation (trả về đúng reference input)
        var pNeutral = new CameraParameters { Gamma = 1.0f };
        var resNeutral = CameraDriverBase.ApplySoftwarePostProcessing(src, pNeutral, hardwareGammaApplied: false);
        Assert(ReferenceEquals(resNeutral, src), "Gamma=1.0 without other adjustments must return original Mat reference (Zero-Allocation).");

        // 2. Gamma = 0.5 -> làm sáng vùng trung tính (128/255)^0.5 * 255 ≈ 181
        var pBright = new CameraParameters { Gamma = 0.5f };
        using var resBright = CameraDriverBase.ApplySoftwarePostProcessing(src, pBright, hardwareGammaApplied: false);
        var pxBright = resBright.At<Vec3b>(10, 10);
        Assert(pxBright.Item0 >= 178 && pxBright.Item0 <= 184, $"Gamma=0.5 software LUT expected ~181, got {pxBright.Item0}.");

        // 3. Gamma = 2.0 -> làm tối vùng trung tính (128/255)^2.0 * 255 ≈ 64
        var pDark = new CameraParameters { Gamma = 2.0f };
        using var resDark = CameraDriverBase.ApplySoftwarePostProcessing(src, pDark, hardwareGammaApplied: false);
        var pxDark = resDark.At<Vec3b>(10, 10);
        Assert(pxDark.Item0 >= 61 && pxDark.Item0 <= 67, $"Gamma=2.0 software LUT expected ~64, got {pxDark.Item0}.");

        // 4. Khi hardwareGammaApplied = true -> bỏ qua software LUT
        var resHw = CameraDriverBase.ApplySoftwarePostProcessing(src, pBright, hardwareGammaApplied: true);
        Assert(ReferenceEquals(resHw, src), "When hardwareGammaApplied=true, software Gamma LUT must be skipped.");
    }

    private sealed class FakeMvCh250Driver : CameraDriverBase
    {
        private readonly CameraPreampGainStep[] _preampSteps =
        {
            CameraHardwareCapabilities.BuildPreampGainStep(2000, "gain1_2000x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(2500, "gain1_2500x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(3000, "gain1_3000x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(3500, "gain1_3500x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(4000, "gain1_4000x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(4500, "gain1_4500x")!,
            CameraHardwareCapabilities.BuildPreampGainStep(5000, "gain1_5000x")!
        };

        private CameraHardwareCapabilities _caps = new();

        public FakeMvCh250Driver()
        {
            _isOpened = true;
            UpdateCapabilitiesForFormat("Bayer BG 8", true);
        }

        private void UpdateCapabilitiesForFormat(string pixelFormat, bool softwareGammaFallback)
        {
            bool isBayer = CameraHardwareCapabilities.IsBayerPixelFormatName(pixelFormat);
            _caps = new CameraHardwareCapabilities
            {
                SensorMaxWidth = 5120,
                SensorMaxHeight = 5120,
                RoiWidthMin = 64,
                RoiWidthInc = 32,
                RoiHeightMin = 32,
                RoiHeightInc = 8,
                RoiOffsetXInc = 16,
                RoiOffsetYInc = 4,
                HasGainRange = true,
                GainMinDb = _preampSteps[0].GainDb,
                GainMaxDb = _preampSteps[^1].GainDb,
                UsesPreampGain = true,
                PreampGainSteps = _preampSteps.Select(s => s.Clone()).ToList(),
                HasGammaRange = true,
                GammaMin = 0.1f,
                GammaMax = 4.0f,
                IsGammaSupported = true,
                IsSoftwareGammaFallback = softwareGammaFallback,
                IsGammaLockedByBayerPixelFormat = isBayer && softwareGammaFallback,
                ActivePixelFormat = pixelFormat
            };
        }

        public override bool TryGetSensorMaxSize(out int width, out int height)
        {
            width = 5120;
            height = 5120;
            return true;
        }

        public override bool TryGetHardwareCapabilities(out CameraHardwareCapabilities capabilities)
        {
            capabilities = _caps.Clone();
            return true;
        }

        public override Task<bool> OpenAsync(CameraDeviceInfo device)
        {
            _deviceInfo = device;
            _isOpened = true;
            return Task.FromResult(true);
        }

        public override Task CloseAsync()
        {
            _isOpened = false;
            return Task.CompletedTask;
        }

        public override Task<bool> StartGrabbingAsync()
        {
            _isGrabbing = true;
            return Task.FromResult(true);
        }

        public override Task StopGrabbingAsync()
        {
            _isGrabbing = false;
            return Task.CompletedTask;
        }

        public override Task<Mat?> GrabFrameAsync(int timeoutMs = 1000)
        {
            using var raw = new Mat(64, 64, MatType.CV_8UC3, new Scalar(128, 128, 128));
            CameraParameters p;
            bool hwGamma;
            lock (_lock)
            {
                p = _parameters.Clone();
                hwGamma = _hardwareGammaApplied;
            }
            var processed = ApplySoftwarePostProcessing(raw, p, _hardwareReverseXApplied, _hardwareReverseYApplied, hwGamma);
            return Task.FromResult<Mat?>(ReferenceEquals(processed, raw) ? raw.Clone() : processed);
        }

        public override Task<bool> ExecuteSoftwareTriggerAsync() => Task.FromResult(true);

        public override async Task ApplyParametersAsync(CameraParameters parameters)
        {
            await base.ApplyParametersAsync(parameters);

            string pf = string.IsNullOrWhiteSpace(parameters.PixelFormat) ? "Bayer BG 8" : parameters.PixelFormat;
            bool isBayer = CameraHardwareCapabilities.IsBayerPixelFormatName(pf);

            var step = CameraHardwareCapabilities.FindClosestPreampGainStep(_preampSteps, parameters.GainDb)!;
            float clampedGamma = CameraHardwareCapabilities.ClampFloatToRange(parameters.Gamma, 0.1f, 4.0f);

            lock (_lock)
            {
                _parameters.GainDb = step.GainDb;
                _parameters.Gamma = clampedGamma;
                _hardwareGammaApplied = !isBayer;
                UpdateCapabilitiesForFormat(pf, isBayer);
            }

            var report = new CameraParameterApplyReport
            {
                GainApplied = true,
                GainUsedPreampFallback = true,
                AppliedGainDb = step.GainDb,
                AppliedPreampGainLabel = step.DisplayLabel,
                GammaApplied = true,
                GammaUsedSoftwareFallback = isBayer,
                AppliedGamma = clampedGamma
            };

            lock (_lock)
            {
                _lastApplyReport = report;
            }
        }
    }

    private static async Task Test_15()
    {
        using var mvCh250 = new FakeMvCh250Driver();
        using var camService = new CameraService();
        var initialParams = new CameraParameters
        {
            PixelFormat = "Bayer BG 8",
            GainDb = 0.0f,
            Gamma = 0.5f
        };

        camService.AttachTestDriver(mvCh250, new CameraDeviceInfo
        {
            Vendor = CameraVendor.Hikrobot,
            InterfaceType = CameraInterfaceType.GigE,
            ModelName = "MV-CH250-90TC-C-NF"
        }, initialParams);

        using var vm = new JobCameraSettingsViewModel(camService, initialParams, "Job_CH250");
        await Task.Delay(60);

        Assert(vm.UsesPreampGain, "MV-CH250 must enable UsesPreampGain on ViewModel.");
        Assert(vm.PreampGainSteps.Count == 7, $"Expected 7 PreampGain steps, got {vm.PreampGainSteps.Count}.");
        Assert(vm.SelectedPreampGainStep?.EnumValue == 2000, "Initial 0 dB must snap to 2.0x (6.02 dB).");
        Assert(vm.GainRangeHintText.Contains("PreampGain"), $"Gain hint must mention PreampGain, got '{vm.GainRangeHintText}'.");
        Assert(vm.GammaRangeHintText.Contains("Gamma phần mềm") && vm.GammaRangeHintText.Contains("Bayer BG 8"),
            $"Bayer mode must explain Software Gamma LUT fallback, got '{vm.GammaRangeHintText}'.");
        Assert(!vm.StatusMessage.Contains("không hỗ trợ"), $"StatusMessage must NOT claim unsupported, got '{vm.StatusMessage}'.");

        // Snapshot ở Bayer BG 8 với Gamma = 0.5 phải sáng hơn 128 (~181) nhờ Software Gamma LUT
        using (var snapBayer = await camService.CaptureSnapshotAsync())
        {
            Assert(snapBayer != null && snapBayer.At<Vec3b>(10, 10).Item0 >= 178,
                "Snapshot in Bayer BG 8 with Gamma=0.5 must apply Software Gamma LUT.");
        }

        // Chọn nấc PreampGain 4.0x (~12.04 dB)
        var step4x = vm.PreampGainSteps.First(s => s.EnumValue == 4000);
        vm.SelectedPreampGainStep = step4x;
        Assert(Math.Abs(vm.GainDb - step4x.GainDb) < 0.05f, "Selecting ComboBox PreampGain step must update GainDb.");

        // Chuyển PixelFormat sang RGB 8 -> mở lại Gamma phần cứng
        vm.SelectedPixelFormat = "RGB 8";
        var applyMethod = typeof(JobCameraSettingsViewModel).GetMethod("ApplyCameraParametersAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)applyMethod.Invoke(vm, new object[] { false })!;

        Assert(mvCh250.IsHardwareGammaApplied, "Switching to RGB 8 must enable hardware Gamma.");
        Assert(vm.GammaRangeHintText.Contains("Gamma phần cứng"), $"RGB 8 hint must indicate hardware Gamma, got '{vm.GammaRangeHintText}'.");
        Assert(!vm.StatusMessage.StartsWith("⚠️"), $"StatusMessage must not keep warning after valid apply, got '{vm.StatusMessage}'.");
    }

    private static void Test_16()
    {
        string xamlPath = Path.GetFullPath(Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..",
            "VisionInspectionApp.UI", "Views", "JobCameraSettingsWindow.xaml"));

        Assert(File.Exists(xamlPath), $"JobCameraSettingsWindow.xaml not found at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);

        Assert(xaml.Contains("CmbPreampGainStep") &&
               xaml.Contains("PreampGainSteps") &&
               xaml.Contains("SelectedPreampGainStep") &&
               xaml.Contains("UsesPreampGain"),
            "JobCameraSettingsWindow.xaml must expose ComboBox CmbPreampGainStep bound to PreampGainSteps/SelectedPreampGainStep/UsesPreampGain.");
        Assert(xaml.Contains("GainRangeHintText}\" Visibility=\"{Binding HasGainRangeHint, Converter={StaticResource BoolToVis}}\" TextWrapping=\"Wrap\"") &&
               xaml.Contains("GammaRangeHintText}\" Visibility=\"{Binding HasGammaRangeHint, Converter={StaticResource BoolToVis}}\" TextWrapping=\"Wrap\""),
            "Gain/Gamma hint TextBlocks must have TextWrapping=\"Wrap\".");
    }
}
