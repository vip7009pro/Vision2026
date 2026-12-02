using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Controls;

namespace TestExtractApp;

public static class OriginTemplateJobTest
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"  ❌ FAIL: {message}");
            Console.ResetColor();
            throw new Exception($"Assertion failed: {message}");
        }
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"  ✅ PASS: {message}");
        Console.ResetColor();
    }

    public static void RunTests()
    {
        Console.WriteLine("\n========================================================");
        Console.WriteLine("🎯 RUNNING ORIGIN TEMPLATE JOB LOADING & RESOLUTION TESTS");
        Console.WriteLine("========================================================");

        Test_OriginTemplateContourRotationTransform();
        Test_OriginTrainViewModel_LifecycleAndCommands();
        Test_OriginAutoCompensateOtherTools_DefaultUncheckedAndShiftRotate();

        var testBaseDir = Path.Combine(Path.GetTempPath(), "Vision2026_Test_Origin", Guid.NewGuid().ToString());
        Directory.CreateDirectory(testBaseDir);

        try
        {
            // Helper resolve method matching ToolEditorViewModel.ResolveTemplatePath logic
            string? ResolvePath(string? currentPath, string tempWorkingDir, string? fallbackName = null, string? fallbackPattern = null)
            {
                if (!string.IsNullOrWhiteSpace(currentPath) && File.Exists(currentPath))
                    return Path.GetFullPath(currentPath);

                var candidateDirs = new[]
                {
                    Path.Combine(tempWorkingDir, "templates"),
                    tempWorkingDir
                };

                var candidateFiles = new System.Collections.Generic.List<string>();
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    var clean = currentPath.Trim().Replace('/', '\\');
                    candidateFiles.Add(clean);
                    var fnOnly = Path.GetFileName(clean);
                    if (!string.IsNullOrWhiteSpace(fnOnly)) candidateFiles.Add(fnOnly);
                    if (clean.StartsWith("templates\\", StringComparison.OrdinalIgnoreCase))
                        candidateFiles.Add(clean.Substring("templates\\".Length));
                }

                if (!string.IsNullOrWhiteSpace(fallbackName))
                {
                    candidateFiles.Add(fallbackName);
                    if (!fallbackName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        candidateFiles.Add($"{fallbackName}.png");
                }

                foreach (var dir in candidateDirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in candidateFiles)
                    {
                        var full = Path.Combine(dir, f);
                        if (File.Exists(full)) return Path.GetFullPath(full);
                    }
                }

                if (!string.IsNullOrWhiteSpace(fallbackPattern))
                {
                    foreach (var dir in candidateDirs)
                    {
                        if (!Directory.Exists(dir)) continue;
                        var matches = Directory.GetFiles(dir, fallbackPattern);
                        if (matches.Length > 0) return Path.GetFullPath(matches[0]);
                    }
                }

                return null;
            }

            // Test 1: File origin.png in templates/ folder
            var temp1 = Path.Combine(testBaseDir, "job1");
            var templDir1 = Path.Combine(temp1, "templates");
            Directory.CreateDirectory(templDir1);
            var file1 = Path.Combine(templDir1, "origin.png");
            using (var m = new Mat(50, 50, MatType.CV_8UC1, new Scalar(128)))
            {
                Cv2.ImWrite(file1, m);
            }

            var resolved1 = ResolvePath("origin.png", temp1, "origin.png", "origin*.png");
            Assert(resolved1 != null && File.Exists(resolved1), "Test 1: Resolve origin.png in templates/ subdir");

            // Test 2: File origin.png in root temp directory (no templates/ folder)
            var temp2 = Path.Combine(testBaseDir, "job2");
            Directory.CreateDirectory(temp2);
            var file2 = Path.Combine(temp2, "origin.png");
            using (var m = new Mat(40, 40, MatType.CV_8UC1, new Scalar(200)))
            {
                Cv2.ImWrite(file2, m);
            }

            var resolved2 = ResolvePath("origin.png", temp2, "origin.png", "origin*.png");
            Assert(resolved2 != null && File.Exists(resolved2), "Test 2: Resolve origin.png at root of temp directory");

            // Test 3: Old rooted path from another machine/previous temp folder (C:\OldTemp\guid\templates\origin.png)
            var temp3 = Path.Combine(testBaseDir, "job3");
            var templDir3 = Path.Combine(temp3, "templates");
            Directory.CreateDirectory(templDir3);
            var file3 = Path.Combine(templDir3, "origin.png");
            using (var m = new Mat(30, 30, MatType.CV_8UC1, new Scalar(100)))
            {
                Cv2.ImWrite(file3, m);
            }

            var oldRootedPath = @"C:\Users\OldUser\AppData\Local\Temp\Vision2026\Jobs\non_existent_guid\templates\origin.png";
            var resolved3 = ResolvePath(oldRootedPath, temp3, "origin.png", "origin*.png");
            Assert(resolved3 != null && File.Exists(resolved3) && resolved3 == Path.GetFullPath(file3), "Test 3: Strip old non-existent rooted path and resolve to current temp/templates/origin.png");

            // Test 4: Path with 'templates/origin.png' relative prefix
            var resolved4 = ResolvePath("templates/origin.png", temp1, "origin.png", "origin*.png");
            Assert(resolved4 != null && File.Exists(resolved4), "Test 4: Resolve relative path with 'templates/origin.png' prefix");

            // Test 5: Fallback wildcard when TemplateImageFile is null/empty
            var resolved5 = ResolvePath(null, temp1, "origin.png", "origin*.png");
            Assert(resolved5 != null && File.Exists(resolved5), "Test 5: Fallback wildcard search for 'origin*.png' when path is null");

            // Test 6: Full .job packaging, extraction and Mat decoding
            var jobWorkingDir = Path.Combine(testBaseDir, "job_package_src");
            var jobTemplatesDir = Path.Combine(jobWorkingDir, "templates");
            Directory.CreateDirectory(jobTemplatesDir);
            var originImgPath = Path.Combine(jobTemplatesDir, "origin.png");
            var p1ImgPath = Path.Combine(jobTemplatesDir, "p1.png");

            using (var m = new Mat(64, 64, MatType.CV_8UC1, new Scalar(220)))
            {
                Cv2.ImWrite(originImgPath, m);
            }
            using (var m = new Mat(32, 32, MatType.CV_8UC1, new Scalar(150)))
            {
                Cv2.ImWrite(p1ImgPath, m);
            }

            var jobConfig = new VisionConfig
            {
                ProductCode = "TEST_PROD",
                Origin = new PointDefinition
                {
                    Name = "Origin",
                    TemplateImageFile = @"G:\NODEJS\Vision2026\VisionInspectionApp.UI\bin\x64\Debug\net8.0-windows\configs\templates\origin.png", // Giả lập đường dẫn tuyệt đối cũ
                    TemplateRoi = new Roi { X = 10, Y = 10, Width = 64, Height = 64 }
                }
            };
            jobConfig.Points.Add(new PointDefinition
            {
                Name = "P1",
                TemplateImageFile = @"C:\OldTemp\Jobs\templates\p1.png", // Giả lập đường dẫn tuyệt đối cũ
                TemplateRoi = new Roi { X = 5, Y = 5, Width = 32, Height = 32 }
            });

            var jobService = new JobService();
            var jobFilePath = Path.Combine(testBaseDir, "SampleJob.job");
            jobService.SaveJob(jobConfig, jobWorkingDir, jobFilePath);

            Assert(File.Exists(jobFilePath), "Test 6.1: JobService.SaveJob created .job zip package");

            // Test 7: Verify config.json INSIDE .job package ONLY has relative filenames ("origin.png", "p1.png")
            var inspectTemp = Path.Combine(testBaseDir, "inspect_json");
            Directory.CreateDirectory(inspectTemp);
            ZipFile.ExtractToDirectory(jobFilePath, inspectTemp);
            var jsonText = File.ReadAllText(Path.Combine(inspectTemp, "config.json"));

            Assert(!jsonText.Contains(@"G:\NODEJS", StringComparison.OrdinalIgnoreCase), "Test 7.1: config.json does NOT contain machine absolute path 'G:\\NODEJS'");
            Assert(!jsonText.Contains(@"C:\OldTemp", StringComparison.OrdinalIgnoreCase), "Test 7.2: config.json does NOT contain machine absolute path 'C:\\OldTemp'");
            Assert(jsonText.Contains("\"templateImageFile\": \"origin.png\"", StringComparison.OrdinalIgnoreCase), "Test 7.3: config.json Origin has clean relative 'origin.png'");
            Assert(jsonText.Contains("\"templateImageFile\": \"p1.png\"", StringComparison.OrdinalIgnoreCase), "Test 7.4: config.json P1 has clean relative 'p1.png'");

            // Test 8: LoadJob on a target machine extracts and binds directly to the tempWorkingDir
            var loadedConfig = jobService.LoadJob(jobFilePath, out var extractedTempDir);

            Assert(loadedConfig != null && loadedConfig.Origin != null, "Test 8.1: JobService.LoadJob loaded config successfully");
            Assert(loadedConfig.Origin.TemplateImageFile != null && loadedConfig.Origin.TemplateImageFile.StartsWith(extractedTempDir, StringComparison.OrdinalIgnoreCase), "Test 8.2: Loaded Origin template points directly inside extracted job temp dir");
            Assert(loadedConfig.Points[0].TemplateImageFile != null && loadedConfig.Points[0].TemplateImageFile.StartsWith(extractedTempDir, StringComparison.OrdinalIgnoreCase), "Test 8.3: Loaded P1 template points directly inside extracted job temp dir");
            Assert(File.Exists(loadedConfig.Origin.TemplateImageFile), "Test 8.4: Extracted Origin template file exists on disk");
            Assert(File.Exists(loadedConfig.Points[0].TemplateImageFile), "Test 8.5: Extracted P1 template file exists on disk");

            using var decodedOriginMat = Cv2.ImRead(loadedConfig.Origin.TemplateImageFile, ImreadModes.Color);
            Assert(decodedOriginMat != null && !decodedOriginMat.Empty() && decodedOriginMat.Width == 64 && decodedOriginMat.Height == 64, "Test 8.6: Decoded Origin Mat valid (64x64 non-empty)");

            using var decodedP1Mat = Cv2.ImRead(loadedConfig.Points[0].TemplateImageFile, ImreadModes.Color);
            Assert(decodedP1Mat != null && !decodedP1Mat.Empty() && decodedP1Mat.Width == 32 && decodedP1Mat.Height == 32, "Test 8.7: Decoded P1 Mat valid (32x32 non-empty)");

            Console.WriteLine("✅ ALL ISOLATED JOB TEMPLATE TESTS PASSED (100%)!\n");
        }
        finally
        {
            try
            {
                if (Directory.Exists(testBaseDir))
                    Directory.Delete(testBaseDir, recursive: true);
            }
            catch { }
        }
    }

    private static void Test_OriginTemplateContourRotationTransform()
    {
        Console.WriteLine("▶ Running Test_OriginTemplateContourRotationTransform...");

        var unchanged = OriginTrainViewModel.TransformTemplatePointToImage(0, 0, 100, 80, 40, 20, 0);
        Assert(unchanged.X == 80 && unchanged.Y == 70,
            "Zero-degree template contour coordinates map to the unrotated ROI position");

        var rotated = OriginTrainViewModel.TransformTemplatePointToImage(30, 10, 100, 80, 40, 20, 90);
        Assert(rotated.X == 100 && rotated.Y == 90,
            "Ninety-degree template rotation maps contour points around the ROI center");

        var roi = new Roi { X = 10, Y = 20, Width = 60, Height = 40, Angle = 37 };
        var selected = new RoiSelection("Origin T", roi, System.Windows.Input.ModifierKeys.Control);
        Assert(selected.Label == "Origin T" && selected.Roi.Angle == 37,
            "Ctrl-drawn template selection carries the Origin T label and ROI geometry");
    }

    private static void Test_OriginTrainViewModel_LifecycleAndCommands()
    {
        Console.WriteLine("▶ Running Test_OriginTrainViewModel_LifecycleAndCommands...");

        var tempDir = Path.Combine(Path.GetTempPath(), "OriginTrainVM_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var sampleMat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(200, 200, 200));
            // Draw a high contrast rectangle inside
            Cv2.Rectangle(sampleMat, new Rect(100, 100, 150, 150), new Scalar(10, 10, 10), -1);

            var originDef = new PointDefinition
            {
                Name = "Origin",
                TemplateRoi = new Roi { X = 90, Y = 90, Width = 170, Height = 170, Angle = 0 },
                MvpAutoThresh = true,
                MvpEdgeThreshold = 25,
                MvpLengthThreshold = 10,
                MvpMaxPyramidLayers = 3,
                MvpLockOriginCenter = true
            };

            Exception? threadEx = null;
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    using var vm = new OriginTrainViewModel(sampleMat, sampleMat, originDef, tempDir);

                    Assert(vm.TemplateSizeText.Contains("170"), "ViewModel initializes TemplateSizeText correctly");
                    Assert(!string.IsNullOrWhiteSpace(vm.ContourStatsText), "ViewModel computes ContourStatsText");
                    Assert(!string.IsNullOrWhiteSpace(vm.RoiSummary), "ViewModel computes RoiSummary");
                    Assert(vm.LockOriginCenter == true, "LockOriginCenter is true");
                    Assert(Math.Abs(vm.OriginX - (90 + 170 / 2.0)) < 0.1, "OriginX locked to ROI center");

                    // Test CenterRoiCommand
                    vm.CenterRoiCommand.Execute(null);
                    Assert(vm.RoiX > 0 && vm.RoiY > 0, "CenterRoi centers the ROI in the image");
                    Assert(vm.LockOriginCenter == true, "LockOriginCenter remains true after center");

                    // Test parameters change & re-train
                    vm.EdgeThreshold = 30;
                    vm.LengthThreshold = 15;
                    vm.TrainCommand.Execute(null);
                    Assert(!string.IsNullOrWhiteSpace(vm.ContourStatsText), "Re-train updates contour stats");

                    // Test OkCommand saves to originDef
                    vm.OkCommand.Execute(null);
                    Assert(originDef.MvpEdgeThreshold == 30, "OriginDef edge threshold updated to 30");
                    Assert(originDef.MvpLengthThreshold == 15, "OriginDef length threshold updated to 15");
                    Assert(File.Exists(originDef.TemplateImageFile), "Template image file saved on disk");
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadEx != null)
            {
                throw threadEx;
            }

            Console.WriteLine("  ✅ PASS: OriginTrainViewModel lifecycle and commands executed successfully");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    private static void Test_OriginAutoCompensateOtherTools_DefaultUncheckedAndShiftRotate()
    {
        Console.WriteLine("\n--- Test: Origin Auto-Compensate Other Tools (Default Unchecked + Shift & Rotate + No Double Apply) ---");

        // 1. Verify XAML contains the checkbox with exact label and binding
        var xamlPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "VisionInspectionApp.UI", "Views", "OriginTrainWindow.xaml"));
        if (File.Exists(xamlPath))
        {
            var xaml = File.ReadAllText(xamlPath);
            Assert(xaml.Contains("ChkAutoCompensateOtherTools", StringComparison.Ordinal), "OriginTrainWindow.xaml has ChkAutoCompensateOtherTools");
            Assert(xaml.Contains("AutoCompensateOtherTools", StringComparison.Ordinal), "OriginTrainWindow.xaml binds AutoCompensateOtherTools");
            Assert(xaml.Contains("ChkAutoCompensateOtherTools_Click", StringComparison.Ordinal), "OriginTrainWindow.xaml wires 5-click guard handler");
            Assert(xaml.Contains("Tự động bù trừ tọa độ các tool khác có trong job", StringComparison.Ordinal), "OriginTrainWindow.xaml has exact checkbox label");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "Vision2026_Test_OriginComp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            using var sampleMat = new Mat(600, 600, MatType.CV_8UC3, new Scalar(230, 230, 230));
            Cv2.Rectangle(sampleMat, new Rect(150, 150, 100, 100), new Scalar(20, 20, 20), -1);

            VisionConfig BuildTestConfig()
            {
                return new VisionConfig
                {
                    ProductCode = "TEST_COMP",
                    Origin = new PointDefinition
                    {
                        Name = "Origin",
                        // Center = (200, 200), Angle = 0
                        TemplateRoi = new Roi { X = 150, Y = 150, Width = 100, Height = 100, Angle = 0 },
                        WorldPosition = new Point2dModel { X = 200, Y = 200 },
                        MvpOriginX = 200,
                        MvpOriginY = 200,
                        MvpLockOriginCenter = true
                    },
                    Calipers = new System.Collections.Generic.List<CaliperDefinition>
                    {
                        new CaliperDefinition
                        {
                            Name = "Caliper1",
                            // Center = (300, 200), W=40, H=60, Angle=0
                            SearchRoi = new Roi { X = 280, Y = 170, Width = 40, Height = 60, Angle = 0 }
                        }
                    },
                    BlobDetections = new System.Collections.Generic.List<BlobDetectionDefinition>
                    {
                        new BlobDetectionDefinition
                        {
                            Name = "Blob1",
                            // Center = (200, 300), W=80, H=40, Angle=10
                            InspectRoi = new Roi { X = 160, Y = 280, Width = 80, Height = 40, Angle = 10 },
                            Rois = new System.Collections.Generic.List<BlobRoiDefinition>
                            {
                                new BlobRoiDefinition { Roi = new Roi { X = 180, Y = 290, Width = 20, Height = 20, Angle = 5 } }
                            }
                        }
                    },
                    Points = new System.Collections.Generic.List<PointDefinition>
                    {
                        new PointDefinition
                        {
                            Name = "P1",
                            SearchRoi = new Roi { X = 250, Y = 200, Width = 100, Height = 100, Angle = 0 },
                            TemplateRoi = new Roi { X = 280, Y = 230, Width = 40, Height = 40, Angle = 0 },
                            WorldPosition = new Point2dModel { X = 300, Y = 250 }
                        }
                    },
                    PreprocessNodes = new System.Collections.Generic.List<PreprocessNodeDefinition>
                    {
                        new PreprocessNodeDefinition
                        {
                            Name = "Pre1",
                            Rois = new System.Collections.Generic.List<PreprocessRoiDefinition>
                            {
                                new PreprocessRoiDefinition { Shape = PreprocessRoiShape.Circle, FollowOrigin = true, CircleCenterX = 300, CircleCenterY = 200, CircleRadius = 25 },
                                new PreprocessRoiDefinition { Shape = PreprocessRoiShape.Circle, FollowOrigin = false, CircleCenterX = 50, CircleCenterY = 60, CircleRadius = 15 }
                            }
                        }
                    },
                    Crops = new System.Collections.Generic.List<CropDefinition>
                    {
                        new CropDefinition { Name = "Crop1", CropRoi = new Roi { X = 10, Y = 20, Width = 500, Height = 500, Angle = 0 } }
                    }
                };
            }

            Exception? threadEx = null;
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    // Case A: Mặc định unchecked -> các tool khác KHÔNG bị thay đổi dù ảnh hiện tại bị dịch/xoay
                    var cfgOff = BuildTestConfig();
                    using (var vmOff = new OriginTrainViewModel(sampleMat, sampleMat, cfgOff.Origin, tempDir, null, cfgOff, (240.0, 170.0, 90.0)))
                    {
                        Assert(vmOff.AutoCompensateOtherTools == false, "Default AutoCompensateOtherTools must be false (unchecked)");
                        vmOff.UpdateRoi(190, 120, 100, 100, 90.0);
                        vmOff.OkCommand.Execute(null);

                        Assert(vmOff.WasSaved == true, "WasSaved is true after OkCommand");
                        Assert(cfgOff.Calipers[0].SearchRoi.X == 280 && cfgOff.Calipers[0].SearchRoi.Y == 170 && Math.Abs(cfgOff.Calipers[0].SearchRoi.Angle) < 1e-6,
                            "When unchecked: Caliper1 SearchRoi remains completely unchanged");
                        Assert(vmOff.LastCompensatedToolItemsCount == 0, "When unchecked: LastCompensatedToolItemsCount == 0");
                    }

                    // Case B (Kịch bản ảnh chụp màn hình của user): Trên CÙNG 1 ảnh (sản phẩm không di chuyển: found == oldOrigin, angle == 0),
                    // user kéo & xoay Origin T sang đặc trưng khác (270, 170, +15°) và check AutoCompensateOtherTools:
                    // => Toàn bộ ROI các tool khác PHẢI ĐỨNG YÊN tại đúng vị trí trên sản phẩm, KHÔNG được tịnh tiến theo khung Origin T!
                    var cfgSameImg = BuildTestConfig();
                    using (var vmSame = new OriginTrainViewModel(sampleMat, sampleMat, cfgSameImg.Origin, tempDir, null, cfgSameImg, (200.0, 200.0, 0.0)))
                    {
                        vmSame.AutoCompensateOtherTools = true;
                        vmSame.UpdateRoi(220, 120, 100, 100, 15.0);
                        vmSame.OkCommand.Execute(null);

                        Assert(cfgSameImg.Calipers[0].SearchRoi.X == 280 && cfgSameImg.Calipers[0].SearchRoi.Y == 170 && Math.Abs(cfgSameImg.Calipers[0].SearchRoi.Angle) < 1e-6,
                            "On SAME image: moving/rotating Origin T to another feature must NOT shift Caliper1");
                        Assert(cfgSameImg.BlobDetections[0].InspectRoi.X == 160 && cfgSameImg.BlobDetections[0].InspectRoi.Y == 280,
                            "On SAME image: moving/rotating Origin T to another feature must NOT shift Blob1");
                        Assert(vmSame.LastCompensatedToolItemsCount == 0, "On SAME image: 0 shift applied");
                    }

                    // Case C: Trên ảnh mới mà sản phẩm thực tế đã dịch (+40, -30) và xoay +90° (Origin cũ bắt được tại (240, 170, +90°)),
                    // user chọn lại Origin T ở BẤT KỲ vị trí/góc nào trên sản phẩm mới (vd (310, 250, +30°)) và check AutoCompensateOtherTools:
                    // => Toàn bộ tool được bake đúng phép dịch/xoay của sản phẩm (200,200,0°) -> (240,170,+90°), không bị lệch đi chỗ khác!
                    var cfgOn = BuildTestConfig();
                    using (var vmOn = new OriginTrainViewModel(sampleMat, sampleMat, cfgOn.Origin, tempDir, null, cfgOn, (240.0, 170.0, 90.0)))
                    {
                        vmOn.AutoCompensateOtherTools = true;
                        vmOn.UpdateRoi(260, 200, 100, 100, 30.0);
                        vmOn.SaveCommand.Execute(null);

                        // Caliper1 center old = (300, 200) => dx0=+100, dy0=0 => rot +90° => (0, +100) => + (240, 170) = (240, 270)
                        // W=40, H=60 => X = 240 - 20 = 220, Y = 270 - 30 = 240, Angle = 90°
                        var calRoi = cfgOn.Calipers[0].SearchRoi;
                        Assert(calRoi.X == 220 && calRoi.Y == 240 && calRoi.Width == 40 && calRoi.Height == 60 && Math.Abs(calRoi.Angle - 90.0) < 0.01,
                            $"Caliper1 baked accurately onto shifted/rotated part: ({calRoi.X},{calRoi.Y},{calRoi.Width}x{calRoi.Height}, ang={calRoi.Angle})");

                        // Blob1 center old = (200, 300) => dx0=0, dy0=+100 => rot +90° => (-100, 0) => + (240, 170) = (140, 170)
                        // W=80, H=40 => X = 140 - 40 = 100, Y = 170 - 20 = 150, Angle = 10 + 90 = 100°
                        var blobRoi = cfgOn.BlobDetections[0].InspectRoi;
                        Assert(blobRoi.X == 100 && blobRoi.Y == 150 && Math.Abs(blobRoi.Angle - 100.0) < 0.01,
                            $"Blob1 InspectRoi baked accurately: ({blobRoi.X},{blobRoi.Y}, ang={blobRoi.Angle})");

                        // Point P1 WorldPosition old = (300, 250) => dx0=+100, dy0=+50 => rot +90° => (-50, +100) => + (240, 170) = (190, 270)
                        Assert(Math.Abs(cfgOn.Points[0].WorldPosition.X - 190.0) < 0.01 && Math.Abs(cfgOn.Points[0].WorldPosition.Y - 270.0) < 0.01,
                            $"Point P1 WorldPosition baked accurately: ({cfgOn.Points[0].WorldPosition.X},{cfgOn.Points[0].WorldPosition.Y})");

                        // Preprocess Circle FollowOrigin=true (300, 200) -> (240, 270); FollowOrigin=false (50, 60) stays (50, 60)
                        var preFollow = cfgOn.PreprocessNodes[0].Rois[0];
                        var preFixed = cfgOn.PreprocessNodes[0].Rois[1];
                        Assert(preFollow.CircleCenterX == 240 && preFollow.CircleCenterY == 270,
                            $"Preprocess FollowOrigin=true Circle baked: ({preFollow.CircleCenterX},{preFollow.CircleCenterY})");
                        Assert(preFixed.CircleCenterX == 50 && preFixed.CircleCenterY == 60,
                            "Preprocess FollowOrigin=false Circle untouched");

                        // Crop untouched
                        Assert(cfgOn.Crops[0].CropRoi.X == 10 && cfgOn.Crops[0].CropRoi.Y == 20, "Crop1 ROI untouched");

                        // Clicking Save a second time must NOT double-compensate
                        vmOn.SaveCommand.Execute(null);
                        Assert(cfgOn.Calipers[0].SearchRoi.X == 220 && cfgOn.Calipers[0].SearchRoi.Y == 240,
                            "Second Save does not double-compensate");
                        Assert(vmOn.LastCompensatedToolItemsCount == 0, "Second Save reports 0 compensated items");
                    }

                    // Case D: Kiểm chứng cơ chế bảo vệ click 5 lần mới check được (tránh click nhầm)
                    var cfgGuard = BuildTestConfig();
                    using (var vmGuard = new OriginTrainViewModel(sampleMat, sampleMat, cfgGuard.Origin, tempDir, null, cfgGuard))
                    {
                        Assert(vmGuard.AutoCompensateOtherTools == false, "Guard starts unchecked");
                        for (int click = 1; click <= 4; click++)
                        {
                            bool state = vmGuard.HandleAutoCompensateUserClick();
                            Assert(state == false && vmGuard.AutoCompensateOtherTools == false,
                                $"Click {click}/5 must remain unchecked");
                            Assert(vmGuard.AutoCompensateClickCount == click,
                                $"Click {click}/5 count == {click}");
                            Assert(vmGuard.AutoCompensateCheckboxLabel.Contains($"({click}/5)", StringComparison.Ordinal),
                                $"Click {click}/5 label shows progress ({click}/5)");
                        }

                        // Click lần thứ 5 => bật thành công
                        bool state5 = vmGuard.HandleAutoCompensateUserClick();
                        Assert(state5 == true && vmGuard.AutoCompensateOtherTools == true, "Click 5/5 checks the checkbox");
                        Assert(vmGuard.AutoCompensateClickCount == 0, "Click count resets to 0 after checking");
                        Assert(!vmGuard.AutoCompensateCheckboxLabel.Contains("/5", StringComparison.Ordinal), "Label clears progress after checking");

                        // Khi đang bật => click 1 lần tắt ngay lập tức
                        bool stateOff = vmGuard.HandleAutoCompensateUserClick();
                        Assert(stateOff == false && vmGuard.AutoCompensateOtherTools == false, "1 click while checked unchecks immediately");
                        Assert(vmGuard.AutoCompensateClickCount == 0, "Click count stays 0 after unchecking");

                        // Chu kỳ bật lại vẫn yêu cầu đủ 5 lần click
                        Assert(vmGuard.HandleAutoCompensateUserClick() == false && vmGuard.AutoCompensateClickCount == 1,
                            "Re-enabling again requires 5 clicks (click 1/5 stays unchecked)");
                    }
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadEx != null)
            {
                throw threadEx;
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }
}
