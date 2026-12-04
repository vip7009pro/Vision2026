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
        int total = 8;

        RunTest("Test_01_EnableHardwareRoi_OnFullSensor_EntersVisualEditModeWithoutCroppingCamera", () => Test_01().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_02_DragDrawSliderCenterAndExposureChange_WhileEditing_KeepCameraAtFullSize", () => Test_02().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_03_ApplyHardwareRoi_CropsCameraHidesOverlayAndLocksEditing", () => Test_03().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_04_OpenExistingJobWithHardwareRoi_StartsLockedCroppedUntilFullSize", () => Test_04().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_05_SwitchToFullSensorForRoiEdit_RestoresFullFramePreservesOldRoiAndAllowsRedrag", () => Test_05().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_06_SaveWhileEditingOnFullSize_SavesAndAppliesHardwareRoiToCamera", () => Test_06().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_07_CancelOrDisposeWithoutSave_RestoresOriginalCameraParameters", () => Test_07().GetAwaiter().GetResult(), ref passed);
        RunTest("Test_08_XamlBindingsAndOverlayIntegrityCheck", Test_08, ref passed);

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
}
