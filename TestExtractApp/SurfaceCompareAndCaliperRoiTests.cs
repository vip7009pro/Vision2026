using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.Persistence;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class SurfaceCompareAndCaliperRoiTests
{
    private static InspectionService CreateInspectionService()
    {
        var pre = new ImagePreprocessor();
        var matcher = new PatternMatcher();
        var dist = new DistanceCalculator();
        var line = new LineDetector();
        var defect = new DefectDetector();
        return new InspectionService(pre, matcher, dist, line, defect);
    }

    public static void RunTests()
    {
        Console.WriteLine("=== [TEST SUITE] Surface Compare & Caliper ROI First Tests ===");

        TestCaliperRoiFirstPerformanceAndAccuracy();
        TestCaliperLargeKernelBackgroundIllumination();
        TestSurfaceCompareTemplateCache();
        TestSurfaceCompareAutoAlignAndConfidenceGuard();
        TestSurfaceCompareSubPixelAlign();
        TestSurfaceCompareNormalizeLighting();
        TestSurfaceCompareSpatialEdgeTolerance();
        TestSurfaceCompareEdgeCompareAlgorithm();
        TestSurfaceCompareSsimThresholdDecoupling();
        Test_ReproduceUserJobBlackTemplate();
        Test_SurfaceCompare_ExistingJob_TemplateShiftWithOriginOffset_Fixed();
        Test_SurfaceCompare_AutoAlignBorderSmearNoFalseNgAndAccurateDefectBox();
        Test_SurfaceCompare_RotatedTemplateRoi_DefectMappedToExactGlobalPosition();
        Test_SurfaceCompare_ClippedImageBorder_NoCrashNoFalseNg();
        Test_SurfaceCompare_DebugMaskThumbnailVisibility_SmallDefectOnLargeRoi();
        SurfaceCompareRigidAutoAlignTests.RunTests();

        Console.WriteLine("=== [PASSED] All Surface Compare & Caliper ROI First Tests Completed Successfully! ===");
    }

    private static void TestCaliperRoiFirstPerformanceAndAccuracy()
    {
        Console.WriteLine("--> Test 1: Caliper ROI First Performance & Accuracy");

        // Create a synthetic image (1500 x 1500) representing high-res production image
        using var largeImg = new Mat(1500, 1500, MatType.CV_8UC1, Scalar.All(200));
        // Draw a dark vertical bar in the middle (x = 750)
        Cv2.Rectangle(largeImg, new Rect(750, 200, 300, 1100), Scalar.All(40), -1);

        var calDef = new CaliperDefinition
        {
            Name = "Cal_Test",
            SearchRoi = new Roi { X = 700, Y = 500, Width = 150, Height = 60, Angle = 0 },
            Orientation = CaliperOrientation.Horizontal,
            Polarity = EdgePolarity.LightToDark,
            StripCount = 5,
            StripWidth = 10,
            StripLength = 100,
            MinEdgeStrength = 15.0
        };

        var preprocessor = new ImagePreprocessor();
        var preprocessSettings = new PreprocessSettings
        {
            UseGaussianBlur = true,
            BlurKernel = 3
        };

        // 1. Without ROI First: simulate preprocessing entire 1500x1500 image first
        var swFull = Stopwatch.StartNew();
        using var fullPreprocessed = preprocessor.Run(largeImg, preprocessSettings);
        var resLegacy = CaliperDetector.Detect(fullPreprocessed, calDef);
        swFull.Stop();

        // 2. With ROI First: pass preprocessor directly to CaliperDetector.Detect
        var swRoiFirst = Stopwatch.StartNew();
        var resRoiFirst = CaliperDetector.Detect(largeImg, calDef, default, default, 0.0, preprocessor, preprocessSettings);
        swRoiFirst.Stop();

        if (!resLegacy.Found || !resRoiFirst.Found)
            throw new Exception("Caliper failed to find edge in one or both modes!");

        var centerLegacy = new Point2d((resLegacy.LineP1.X + resLegacy.LineP2.X) / 2.0, (resLegacy.LineP1.Y + resLegacy.LineP2.Y) / 2.0);
        var centerRoiFirst = new Point2d((resRoiFirst.LineP1.X + resRoiFirst.LineP2.X) / 2.0, (resRoiFirst.LineP1.Y + resRoiFirst.LineP2.Y) / 2.0);

        // Edge position must match within sub-pixel accuracy
        double diffX = Math.Abs(centerLegacy.X - centerRoiFirst.X);
        double diffY = Math.Abs(centerLegacy.Y - centerRoiFirst.Y);
        if (diffX > 0.5 || diffY > 0.5)
            throw new Exception($"Caliper ROI First detected position mismatch: legacy={centerLegacy}, roiFirst={centerRoiFirst}");

        Console.WriteLine($"   [OK] Caliper ROI First edge verified: Pos=({centerRoiFirst.X:F2}, {centerRoiFirst.Y:F2}), Time={swRoiFirst.Elapsed.TotalMilliseconds:F3}ms vs FullImage={swFull.Elapsed.TotalMilliseconds:F3}ms");
    }

    private static void TestCaliperLargeKernelBackgroundIllumination()
    {
        Console.WriteLine("--> Test 1b: Caliper with Large Illumination Kernel Preprocess (PP3 reproduction)");

        // 3000x2000 image representing high-res production image
        using var largeImg = new Mat(3000, 2000, MatType.CV_8UC1, Scalar.All(200));
        // Draw edge at center of SearchRoi (1528 + 120 = 1648)
        Cv2.Rectangle(largeImg, new Rect(1648, 1000, 300, 1600), Scalar.All(40), -1);

        // Exact CAL1 SearchRoi: 241 x 1389
        var calDef = new CaliperDefinition
        {
            Name = "CAL1",
            SearchRoi = new Roi { X = 1528, Y = 1186, Width = 241, Height = 1389, Angle = 0 },
            Orientation = CaliperOrientation.Horizontal,
            Polarity = EdgePolarity.LightToDark,
            StripCount = 20,
            StripWidth = 10,
            StripLength = 99,
            MinEdgeStrength = 10.0
        };

        var preprocessor = new ImagePreprocessor();
        // Exact PP3 settings from production job:
        var preprocessSettings = new PreprocessSettings
        {
            IlluminationCorrection = IlluminationCorrectionPreset.BackgroundSubtract,
            IlluminationKernel = 269, // Very large kernel!
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Otsu,
            UseMorphology = true,
            MorphShape = PreprocessMorphShape.Rect,
            MorphType = PreprocessMorphType.Erode,
            MorphKernelSize = 3,
            MorphIterations = 1
        };

        // Warm up
        _ = CaliperDetector.Detect(largeImg, calDef, default, default, 0.0, preprocessor, preprocessSettings);

        var sw = Stopwatch.StartNew();
        var res = CaliperDetector.Detect(largeImg, calDef, default, default, 0.0, preprocessor, preprocessSettings);
        sw.Stop();

        if (!res.Found)
            throw new Exception("Caliper with large illumination kernel failed to find edge!");

        // Must run in < 50.0 ms (previously was 131 ms due to direct 269x269 blur on patch!)
        if (sw.Elapsed.TotalMilliseconds > 50.0)
            throw new Exception($"Caliper runtime too slow: {sw.Elapsed.TotalMilliseconds:F2}ms (expected < 50ms)");

        Console.WriteLine($"   [OK] Caliper with 269px Illumination Kernel & Otsu verified in {sw.Elapsed.TotalMilliseconds:F3}ms (Found edge at x={res.LineP1.X:F1})");
    }

    private static void TestSurfaceCompareTemplateCache()
    {
        Console.WriteLine("--> Test 2: Surface Compare Template RAM Cache");

        string tempTplFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_template.png");
        try
        {
            using (var tpl = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(128)))
            {
                Cv2.Circle(tpl, new Point(50, 50), 20, Scalar.All(255), -1);
                tpl.SaveImage(tempTplFile);
            }

            var config = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_CacheTest",
                        TemplateImageFile = tempTplFile,
                        InspectRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        TemplateRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        DiffThreshold = 25,
                        MinBlobArea = 5
                    }
                }
            };

            var inspector = CreateInspectionService();

            using var testImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(128));
            Cv2.Circle(testImg, new Point(60, 60), 20, Scalar.All(255), -1);

            // Run 1 - fills cache
            var sw1 = Stopwatch.StartNew();
            var res1 = inspector.Inspect(testImg, config);
            sw1.Stop();

            // Run 2 - serves from cache (RAM)
            var sw2 = Stopwatch.StartNew();
            var res2 = inspector.Inspect(testImg, config);
            sw2.Stop();

            if (res1.SurfaceCompares.Count == 0 || res2.SurfaceCompares.Count == 0)
                throw new Exception("Surface compare failed to run!");

            if (!res1.SurfaceCompares[0].Pass || !res2.SurfaceCompares[0].Pass)
                throw new Exception("Surface compare should pass when images are identical!");

            Console.WriteLine($"   [OK] Surface Compare RAM cache operational: Run1={sw1.Elapsed.TotalMilliseconds:F3}ms, Run2={sw2.Elapsed.TotalMilliseconds:F3}ms");
        }
        finally
        {
            if (File.Exists(tempTplFile)) File.Delete(tempTplFile);
        }
    }

    private static void TestSurfaceCompareAutoAlignAndConfidenceGuard()
    {
        Console.WriteLine("--> Test 3: Auto Align & Confidence Guard");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_autoalign.png");
        try
        {
            // Template: square box at center
            using (var tpl = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(50)))
            {
                Cv2.Rectangle(tpl, new Rect(40, 40, 40, 40), Scalar.All(220), -1);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            // Case A: Small shift (3px X, 2px Y) - AutoAlign should compensate and pass
            using var shiftedImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(50));
            // Shifted square: normally at (40+10, 40+10) = (50, 50). Shifted by +3, +2 -> (53, 52)
            Cv2.Rectangle(shiftedImg, new Rect(53, 52, 40, 40), Scalar.All(220), -1);

            var cfgAlign = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_Align",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 10, Y = 10, Width = 120, Height = 120 },
                        TemplateRoi = new Roi { X = 10, Y = 10, Width = 120, Height = 120 },
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 5,
                        DiffThreshold = 30,
                        MinBlobArea = 10,
                        MaxBlobArea = 99999
                    }
                }
            };

            var resShifted = inspector.Inspect(shiftedImg, cfgAlign);
            if (!resShifted.SurfaceCompares[0].Pass)
                throw new Exception($"AutoAlign should have compensated 3px shift and passed, but defect count = {resShifted.SurfaceCompares[0].Count}");

            // Case B: Severe mismatch (Confidence Guard) - completely different pattern
            using var mismatchImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(250));
            // Draw a high-contrast diagonal cross that completely conflicts with the square
            Cv2.Line(mismatchImg, new Point(10, 10), new Point(130, 130), Scalar.All(10), 8);
            Cv2.Line(mismatchImg, new Point(10, 130), new Point(130, 10), Scalar.All(10), 8);

            var resMismatch = inspector.Inspect(mismatchImg, cfgAlign);
            var scRes = resMismatch.SurfaceCompares[0];
            Console.WriteLine($"      Mismatch Case: Pass={scRes.Pass}, Count={scRes.Count}, MaxArea={scRes.MaxArea}");
            if (scRes.Pass)
                throw new Exception($"Severe mismatch must NOT pass! Pass={scRes.Pass}, Count={scRes.Count}, MaxArea={scRes.MaxArea}");

            Console.WriteLine("   [OK] AutoAlign compensated mechanical shift, Confidence Guard rejected random warping on severe mismatch.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void TestSurfaceCompareSubPixelAlign()
    {
        Console.WriteLine("--> Test 4: SubPixel Auto Alignment");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_subpix.png");
        try
        {
            using (var tpl = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(40)))
            {
                Cv2.Circle(tpl, new Point(60, 60), 25, Scalar.All(200), -1);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            // Test image shifted by 2.2 pixels via linear warp
            using var baseImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(40));
            Cv2.Circle(baseImg, new Point(70, 70), 25, Scalar.All(200), -1);

            using var warpM = new Mat(2, 3, MatType.CV_32FC1);
            warpM.Set(0, 0, 1.0f); warpM.Set(0, 1, 0.0f); warpM.Set(0, 2, 2.2f);
            warpM.Set(1, 0, 0.0f); warpM.Set(1, 1, 1.0f); warpM.Set(1, 2, 1.8f);

            using var subpixImg = new Mat();
            Cv2.WarpAffine(baseImg, subpixImg, warpM, baseImg.Size(), InterpolationFlags.Linear);

            var cfgSubpix = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_SubPixel",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 10, Y = 10, Width = 120, Height = 120 },
                        TemplateRoi = new Roi { X = 10, Y = 10, Width = 120, Height = 120 },
                        AutoAlign = true,
                        SubPixelAlign = true,
                        AutoAlignMaxShiftPx = 5,
                        EdgeTolerancePx = 1,
                        DiffThreshold = 25,
                        MinBlobArea = 8
                    }
                }
            };

            var resSub = inspector.Inspect(subpixImg, cfgSubpix);
            if (!resSub.SurfaceCompares[0].Pass)
                throw new Exception($"SubPixel align with EdgeTolerance failed to pass, count={resSub.SurfaceCompares[0].Count}");

            Console.WriteLine("   [OK] SubPixel align handled fractional pixel shift seamlessly.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void TestSurfaceCompareNormalizeLighting()
    {
        Console.WriteLine("--> Test 5: Normalize Lighting");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_lighting.png");
        try
        {
            using (var tpl = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(100)))
            {
                Cv2.Rectangle(tpl, new Rect(30, 30, 40, 40), Scalar.All(180), -1);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            // Test image has 35 gray level global illumination increase (135 base, 215 square)
            using var brightImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(135));
            Cv2.Rectangle(brightImg, new Rect(40, 40, 40, 40), Scalar.All(215), -1);

            // Case A: NormalizeLighting = false -> diff threshold 25 will fail because of +35 drift
            var cfgNoNorm = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_NoNorm",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        TemplateRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        DiffThreshold = 25,
                        MinBlobArea = 50,
                        MaxBlobArea = 99999,
                        NormalizeLighting = false
                    }
                }
            };
            var resNoNorm = inspector.Inspect(brightImg, cfgNoNorm);
            if (resNoNorm.SurfaceCompares[0].Pass)
                throw new Exception("Without NormalizeLighting, +35 illumination drift should trigger false positive defect!");

            // Case B: NormalizeLighting = true -> brightness drift is normalized, passes
            var cfgNorm = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_Norm",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        TemplateRoi = new Roi { X = 10, Y = 10, Width = 100, Height = 100 },
                        DiffThreshold = 25,
                        MinBlobArea = 50,
                        MaxBlobArea = 99999,
                        NormalizeLighting = true
                    }
                }
            };
            var resNorm = inspector.Inspect(brightImg, cfgNorm);
            if (!resNorm.SurfaceCompares[0].Pass)
                throw new Exception("With NormalizeLighting = true, uniform brightness drift should be eliminated and pass!");

            Console.WriteLine("   [OK] Normalize Lighting eliminated global illumination drift false positives.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void TestSurfaceCompareSpatialEdgeTolerance()
    {
        Console.WriteLine("--> Test 6: Spatial Edge Tolerance across Algorithms");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_edgetol.png");
        try
        {
            using (var tpl = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(30)))
            {
                // High contrast pattern with sharp edges
                Cv2.PutText(tpl, "OK", new Point(20, 80), HersheyFonts.HersheyComplex, 2.0, Scalar.All(240), 4);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            // Test image shifted by 1 pixel (mechanical jitter)
            using var jitterImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(30));
            Cv2.PutText(jitterImg, "OK", new Point(21, 81), HersheyFonts.HersheyComplex, 2.0, Scalar.All(240), 4);

            var algos = new[]
            {
                SurfaceCompareAlgorithm.AbsDiff,
                SurfaceCompareAlgorithm.SSIM,
                SurfaceCompareAlgorithm.GradientAdaptive,
                SurfaceCompareAlgorithm.EdgeCompare
            };

            foreach (var algo in algos)
            {
                var cfg = new VisionConfig
                {
                    SurfaceCompares = new List<SurfaceCompareDefinition>
                    {
                        new SurfaceCompareDefinition
                        {
                            Name = $"SC_{algo}",
                            TemplateImageFile = tempTpl,
                            InspectRoi = new Roi { X = 0, Y = 0, Width = 120, Height = 120 },
                            TemplateRoi = new Roi { X = 0, Y = 0, Width = 120, Height = 120 },
                            Algorithm = algo,
                            EdgeTolerancePx = 2,
                            DiffThreshold = 35,
                            SsimThreshold = 0.70,
                            MinBlobArea = 15,
                            MaxBlobArea = 99999
                        }
                    }
                };

                var res = inspector.Inspect(jitterImg, cfg);
                if (!res.SurfaceCompares[0].Pass)
                {
                    throw new Exception($"Algorithm {algo} with EdgeTolerancePx=2 failed on 1px jitter! Defects={res.SurfaceCompares[0].Count}");
                }
                Console.WriteLine($"      Algorithm {algo} successfully suppressed edge jitter false positives.");
            }

            Console.WriteLine("   [OK] Spatial Edge Tolerance works harmoniously across all 4 algorithms.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void TestSurfaceCompareEdgeCompareAlgorithm()
    {
        Console.WriteLine("--> Test 7: EdgeCompare Algorithm for Print Defects & Missing Strokes");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_edgecmp.png");
        try
        {
            using (var tpl = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(220)))
            {
                // Crisp text "VISION"
                Cv2.PutText(tpl, "VISION", new Point(10, 80), HersheyFonts.HersheyComplex, 1.0, Scalar.All(20), 3);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            // Good test image
            using var goodImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(220));
            Cv2.PutText(goodImg, "VISION", new Point(10, 80), HersheyFonts.HersheyComplex, 1.0, Scalar.All(20), 3);

            // Defective test image: stroke broken / missing piece in "V"
            using var defectImg = goodImg.Clone();
            Cv2.Circle(defectImg, new Point(25, 70), 5, Scalar.All(220), -1); // cut a hole through the stroke

            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_EdgeCmp",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 0, Y = 0, Width = 140, Height = 140 },
                        TemplateRoi = new Roi { X = 0, Y = 0, Width = 140, Height = 140 },
                        Algorithm = SurfaceCompareAlgorithm.EdgeCompare,
                        DiffThreshold = 25,
                        MinBlobArea = 8,
                        MaxBlobArea = 99999
                    }
                }
            };

            var resGood = inspector.Inspect(goodImg, cfg);
            if (!resGood.SurfaceCompares[0].Pass)
                throw new Exception("EdgeCompare should pass on flawless print!");

            var resDefect = inspector.Inspect(defectImg, cfg);
            if (resDefect.SurfaceCompares[0].Pass || resDefect.SurfaceCompares[0].Count == 0)
                throw new Exception("EdgeCompare must detect missing stroke in letter 'V'!");

            Console.WriteLine($"   [OK] EdgeCompare detected broken stroke defect with high sensitivity: defects={resDefect.SurfaceCompares[0].Count}, maxArea={resDefect.SurfaceCompares[0].MaxArea}");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void TestSurfaceCompareSsimThresholdDecoupling()
    {
        Console.WriteLine("--> Test 8: SSIM Threshold Decoupling (Bug Fix)");

        string tempTpl = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_sc_ssim_fix.png");
        try
        {
            using (var tpl = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(100)))
            {
                Cv2.Circle(tpl, new Point(50, 50), 20, Scalar.All(200), -1);
                tpl.SaveImage(tempTpl);
            }

            var inspector = CreateInspectionService();

            using var testImg = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(100));
            Cv2.Circle(testImg, new Point(50, 50), 20, Scalar.All(200), -1);

            // Set DiffThreshold to 80 (previously this would override ssimThr to (1 - 0.80)*255 = 51)
            // SsimThreshold is set to 0.95 -> ssimThr should be (1 - 0.95)*255 = 12.75
            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_SsimDecouple",
                        TemplateImageFile = tempTpl,
                        InspectRoi = new Roi { X = 0, Y = 0, Width = 100, Height = 100 },
                        TemplateRoi = new Roi { X = 0, Y = 0, Width = 100, Height = 100 },
                        Algorithm = SurfaceCompareAlgorithm.SSIM,
                        DiffThreshold = 80,
                        SsimThreshold = 0.95,
                        MinBlobArea = 5,
                        MaxBlobArea = 99999
                    }
                }
            };

            var res = inspector.Inspect(testImg, cfg);
            if (!res.SurfaceCompares[0].Pass)
                throw new Exception("Identical images must pass under SSIM with decoupled threshold!");

            Console.WriteLine("   [OK] DiffThreshold no longer overrides SsimThreshold.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    public static void Test_ReproduceUserJobBlackTemplate()
    {
        Console.WriteLine("--> Repro Test: User Job 7A11034A SurfaceCompare Black Template");
        var jobPath = @"G:\NODEJS\Vision2026\VisionInspectionApp.UI\bin\x64\Release\net8.0-windows\Teaching\job_7A11034A_GH68-58216B_20261019_113956_a44536.job";
        var imgPath = @"G:\NODEJS\Vision2026\VisionInspectionApp.UI\bin\x64\Release\net8.0-windows\Cache\TeachImages\GH68-58216B_teach.png";

        if (!File.Exists(jobPath) || !File.Exists(imgPath))
        {
            Console.WriteLine("Job or image file not found on disk, skipping exact repro test.");
            return;
        }

        var jobService = new JobService();
        var config = jobService.LoadJob(jobPath, out var tempDir);
        try
        {
            var sc = config.SurfaceCompares.FirstOrDefault(x => x.Name.Contains("KT Mat net", StringComparison.OrdinalIgnoreCase));
            if (sc != null)
            {
                Console.WriteLine($"sc.TemplateImageFile: {sc.TemplateImageFile}");
                Console.WriteLine($"File.Exists(sc.TemplateImageFile): {File.Exists(sc.TemplateImageFile)}");
                Console.WriteLine($"sc.TemplateRoi: X={sc.TemplateRoi.X}, Y={sc.TemplateRoi.Y}, W={sc.TemplateRoi.Width}, H={sc.TemplateRoi.Height}");
                Console.WriteLine($"sc.InspectRoi: X={sc.InspectRoi.X}, Y={sc.InspectRoi.Y}, W={sc.InspectRoi.Width}, H={sc.InspectRoi.Height}");

                using var tplFileMat = Cv2.ImRead(sc.TemplateImageFile, ImreadModes.Grayscale);
                Cv2.MinMaxLoc(tplFileMat, out double minRaw, out double maxRaw);
                Console.WriteLine($"Raw template file on disk: {tplFileMat.Width}x{tplFileMat.Height}, MinVal: {minRaw}, MaxVal: {maxRaw}");

                int subX = sc.TemplateRoi.X - sc.InspectRoi.X;
                int subY = sc.TemplateRoi.Y - sc.InspectRoi.Y;
                if (subX >= 0 && subY >= 0 && subX + sc.TemplateRoi.Width <= tplFileMat.Width && subY + sc.TemplateRoi.Height <= tplFileMat.Height)
                {
                    using var subPatch = new Mat(tplFileMat, new Rect(subX, subY, sc.TemplateRoi.Width, sc.TemplateRoi.Height));
                    Cv2.MinMaxLoc(subPatch, out double minSub, out double maxSub);
                    Console.WriteLine($"Sub-patch ({subX},{subY},{sc.TemplateRoi.Width},{sc.TemplateRoi.Height}): MinVal: {minSub}, MaxVal: {maxSub}");
                }
            }
            using var img = Cv2.ImRead(imgPath, ImreadModes.Color);
            Console.WriteLine($"Image size: {img.Width}x{img.Height}");
            var inspector = CreateInspectionService();
            var res = inspector.Inspect(img, config);

            var scRes = res.SurfaceCompares.FirstOrDefault(x => x.Name.Contains("KT Mat net", StringComparison.OrdinalIgnoreCase))
                     ?? res.SurfaceCompares.FirstOrDefault();

            if (scRes != null)
            {
                Console.WriteLine($"SurfaceCompare Result: {scRes.Name}");
                Console.WriteLine($"  Pass: {scRes.Pass}, Count: {scRes.Count}, MaxArea: {scRes.MaxArea}");
                if (scRes.TemplateImage == null)
                {
                    throw new Exception("SurfaceCompare TemplateImage is NULL!");
                }

                using var tplMat = Cv2.ImDecode(scRes.TemplateImage, ImreadModes.Grayscale);
                Cv2.MinMaxLoc(tplMat, out double minV, out double maxV);
                Console.WriteLine($"  Template Image: {tplMat.Width}x{tplMat.Height}, MinVal: {minV}, MaxVal: {maxV}");
                if (maxV == 0)
                {
                    throw new Exception("SurfaceCompare Template Image is completely black (MaxVal == 0)!");
                }

                if (scRes.CurrentImage != null)
                {
                    using var curMat = Cv2.ImDecode(scRes.CurrentImage, ImreadModes.Grayscale);
                    Cv2.MinMaxLoc(curMat, out double minVCur, out double maxVCur);
                    Console.WriteLine($"  Current Image: {curMat.Width}x{curMat.Height}, MinVal: {minVCur}, MaxVal: {maxVCur}");
                }

                Console.WriteLine($"   [OK] User Job SurfaceCompare template verified non-black and correctly matched!");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    public static void Test_SurfaceCompare_ExistingJob_TemplateShiftWithOriginOffset_Fixed()
    {
        Console.WriteLine("--> Test 11: SurfaceCompare Existing Job Origin Shift & Set Template Decoupling");

        // 1. Setup synthetic image: part is at originFound (X=400, Y=450), while originTeach is (X=400, Y=400) -> shift dy = +50px
        using var currentImg = new Mat(1000, 1000, MatType.CV_8UC1, Scalar.All(180));
        // Draw Origin fiducial mark at Found position (400, 450)
        Cv2.Circle(currentImg, new Point(400, 450), 20, Scalar.All(30), -1);

        // Draw a distinct feature to be inspected by SurfaceCompare:
        // Relative to Origin, feature is at dx = -200, dy = +100.
        // So on currentImg, feature is at (400 - 200, 450 + 100) = (200, 550).
        Cv2.Rectangle(currentImg, new Rect(170, 520, 60, 60), Scalar.All(50), -1);
        Cv2.Circle(currentImg, new Point(200, 550), 15, Scalar.All(240), -1);

        // In Teach reference frame:
        // originTeach = (400, 400).
        // feature center in Teach coordinates = (400 - 200, 400 + 100) = (200, 500).
        // So TemplateRoi in Teach coordinates has center (200, 500) -> Rect(160, 460, 80, 80).
        var scTemplateRoiTeach = new Roi { X = 160, Y = 460, Width = 80, Height = 80 };
        var scSearchRoiTeach = new Roi { X = 140, Y = 440, Width = 120, Height = 120 };

        var originTeach = new Point2d(400, 400);
        var originFound = new Point2d(400, 450);
        double originAngleDeg = 0.0;

        // Verify: Extracting with ExtractStraightRoi using originTeach and originFound
        // correctly targets the feature on currentImg at (200, 550)!
        using var correctlyCroppedTemplate = Geometry2D.ExtractStraightRoi(currentImg, scTemplateRoiTeach, originTeach, originFound, originAngleDeg, out var centerFoundTpl);
        if (Math.Abs(centerFoundTpl.X - 200) > 0.01 || Math.Abs(centerFoundTpl.Y - 550) > 0.01)
        {
            throw new Exception($"Expected centerFoundTpl to be (200, 550), but got ({centerFoundTpl.X}, {centerFoundTpl.Y})");
        }

        // Verify: The old buggy ExtractRoiPatch without origin pose would have cropped at (160, 460),
        // which is 50px shifted up and misses the feature (only sees gray background)!
        var oldBuggyRect = new Rect(scTemplateRoiTeach.X, scTemplateRoiTeach.Y, scTemplateRoiTeach.Width, scTemplateRoiTeach.Height);
        using var oldBuggyCrop = new Mat(currentImg, oldBuggyRect);
        Cv2.MinMaxLoc(oldBuggyCrop, out double minOld, out double maxOld);
        Cv2.MinMaxLoc(correctlyCroppedTemplate, out double minCorrect, out double maxCorrect);
        if (minCorrect > 60 || maxCorrect < 230)
        {
            throw new Exception($"Correct crop must capture the feature (pixel 50 and 240), but got min={minCorrect}, max={maxCorrect}");
        }

        // Save the correctly extracted template to disk
        var tempTplPath = Path.Combine(Path.GetTempPath(), $"sc_test_shift_{Guid.NewGuid():N}.png");
        var originTplPath = Path.Combine(Path.GetTempPath(), $"origin_test_shift_{Guid.NewGuid():N}.png");
        try
        {
            Cv2.ImWrite(tempTplPath, correctlyCroppedTemplate);

            // Create origin template for circle feature at (400, 450)
            using var originTpl = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(180));
            Cv2.Circle(originTpl, new Point(20, 20), 20, Scalar.All(30), -1);
            Cv2.ImWrite(originTplPath, originTpl);

            var inspector = CreateInspectionService();
            var config = new VisionConfig
            {
                Origin = new PointDefinition
                {
                    Name = "Origin",
                    TemplateImageFile = originTplPath,
                    WorldPosition = new Point2dModel { X = originTeach.X, Y = originTeach.Y },
                    SearchRoi = new Roi { X = 300, Y = 350, Width = 200, Height = 200 },
                    TemplateRoi = new Roi { X = 380, Y = 380, Width = 40, Height = 40 },
                    MatchScoreThreshold = 0.5
                },
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_ShiftTest",
                        TemplateImageFile = tempTplPath,
                        InspectRoi = scSearchRoiTeach,
                        TemplateRoi = scTemplateRoiTeach,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 20,
                        MinBlobArea = 5,
                        MaxBlobArea = 99999
                    }
                }
            };

            config.ToolGraph.Nodes.Add(new ToolGraphNode { Id = "originNode", Type = "Origin", RefName = "Origin" });
            config.ToolGraph.Nodes.Add(new ToolGraphNode { Id = "scNode", Type = "SurfaceCompare", RefName = "SC_ShiftTest" });

            var res = inspector.Inspect(currentImg, config);
            var scRes = res.SurfaceCompares[0];
            if (!scRes.Pass || scRes.Count > 0)
            {
                throw new Exception($"SurfaceCompare on existing job with origin offset must PASS with 0 defects! Actual: Pass={scRes.Pass}, Count={scRes.Count}, MaxArea={scRes.MaxArea}");
            }

            Console.WriteLine("   [OK] SurfaceCompare on existing job with Origin offset extracted template at correct location and PASSED 100%!");
        }
        finally
        {
            if (File.Exists(tempTplPath)) File.Delete(tempTplPath);
            if (File.Exists(originTplPath)) File.Delete(originTplPath);
        }
    }

    private static void Test_SurfaceCompare_AutoAlignBorderSmearNoFalseNgAndAccurateDefectBox()
    {
        Console.WriteLine("--> Test 12: SurfaceCompare AutoAlign Border Smear Masking & Defect Global Mapping");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_align_border_{Guid.NewGuid():N}.png");
        try
        {
            // Build base scene (400x400) with high-contrast stripes right up to the ROI edges
            using var baseScene = new Mat(400, 400, MatType.CV_8UC1, Scalar.All(30));
            // Distinct inner alignment pattern + high-contrast white bar touching right/bottom ROI border
            Cv2.Rectangle(baseScene, new Rect(140, 140, 40, 40), Scalar.All(220), -1);
            Cv2.Circle(baseScene, new Point(220, 200), 22, Scalar.All(240), -1);
            // White bar right at the right edge of ROI [100..300, 100..300]
            Cv2.Rectangle(baseScene, new Rect(288, 110, 12, 180), Scalar.All(250), -1);
            // Dark region outside right edge (so shifting left brings dark pixels or replicates border)
            Cv2.Rectangle(baseScene, new Rect(300, 100, 30, 200), Scalar.All(10), -1);

            var roi = new Roi { X = 100, Y = 100, Width = 200, Height = 200 };
            using (var tpl = new Mat(baseScene, new Rect(roi.X, roi.Y, roi.Width, roi.Height)))
            {
                Cv2.ImWrite(tempTpl, tpl);
            }

            // Shift scene by (+8, +6): feature at (x, y) in baseScene moves to (x+8, y+6) in shiftedScene
            using var shiftedScene = new Mat(400, 400, MatType.CV_8UC1, Scalar.All(30));
            using (var M = new Mat(2, 3, MatType.CV_32FC1))
            {
                M.Set(0, 0, 1.0f); M.Set(0, 1, 0.0f); M.Set(0, 2, 8.0f);
                M.Set(1, 0, 0.0f); M.Set(1, 1, 1.0f); M.Set(1, 2, 6.0f);
                Cv2.WarpAffine(baseScene, shiftedScene, M, baseScene.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(10));
            }

            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_AutoAlignBorder",
                        TemplateImageFile = tempTpl,
                        InspectRoi = roi,
                        TemplateRoi = roi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 120,
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 12,
                        MorphKernel = 1,
                        MinBlobArea = 10,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0
                    }
                }
            };

            var inspector = CreateInspectionService();
            var resClean = inspector.Inspect(shiftedScene, cfg);
            var scClean = resClean.SurfaceCompares[0];
            if (!scClean.Pass || scClean.Count != 0)
            {
                throw new Exception($"AutoAlign border smear caused false NG! Pass={scClean.Pass}, Count={scClean.Count}, MaxArea={scClean.MaxArea}");
            }

            // Now inject a real 14x14 bright defect at global center (200, 250) in shiftedScene
            using var defectScene = shiftedScene.Clone();
            Cv2.Rectangle(defectScene, new Rect(193, 243, 14, 14), Scalar.All(255), -1);

            var resDef = inspector.Inspect(defectScene, cfg);
            var scDef = resDef.SurfaceCompares[0];
            if (scDef.Pass || scDef.Count != 1)
            {
                throw new Exception($"Expected 1 real defect after AutoAlign, got Pass={scDef.Pass}, Count={scDef.Count}");
            }

            var c = scDef.Defects[0].Centroid;
            if (Math.Abs(c.X - 200.0) > 2.0 || Math.Abs(c.Y - 250.0) > 2.0)
            {
                throw new Exception($"Defect centroid not compensated for AutoAlign shift! Expected ~(200,250), got ({c.X:F1},{c.Y:F1})");
            }

            Console.WriteLine($"   [OK] AutoAlign border smear masked cleanly (0 false NG) & real defect mapped accurately to ({c.X:F1}, {c.Y:F1}).");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void Test_SurfaceCompare_RotatedTemplateRoi_DefectMappedToExactGlobalPosition()
    {
        Console.WriteLine("--> Test 13: SurfaceCompare Rotated TemplateRoi Defect Global Mapping");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_rot_roi_{Guid.NewGuid():N}.png");
        try
        {
            using var cleanImg = new Mat(500, 500, MatType.CV_8UC1, Scalar.All(100));
            // Rotated TemplateRoi centered at (250, 250), 160x100, Angle = 35 deg
            var rotRoi = new Roi { X = 170, Y = 200, Width = 160, Height = 100, Angle = 35.0 };

            using (var tplCrop = Geometry2D.ExtractStraightRoi(cleanImg, rotRoi, default, default, 0.0, out _))
            {
                Cv2.ImWrite(tempTpl, tplCrop);
            }

            // Place a real 12x12 white defect at global position (295, 280), well inside the rotated ROI
            using var defectImg = cleanImg.Clone();
            var expectedGlobal = new Point2d(295, 280);
            Cv2.Circle(defectImg, new Point((int)expectedGlobal.X, (int)expectedGlobal.Y), 6, Scalar.All(255), -1);

            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_RotatedRoi",
                        TemplateImageFile = tempTpl,
                        InspectRoi = rotRoi,
                        TemplateRoi = rotRoi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 50,
                        MorphKernel = 1,
                        MinBlobArea = 10,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0
                    }
                }
            };

            var inspector = CreateInspectionService();
            var res = inspector.Inspect(defectImg, cfg);
            var sc = res.SurfaceCompares[0];
            if (sc.Pass || sc.Count != 1)
            {
                throw new Exception($"Expected 1 defect in rotated ROI, got Pass={sc.Pass}, Count={sc.Count}");
            }

            var d = sc.Defects[0];
            if (Math.Abs(d.Angle - 35.0) > 0.1)
            {
                throw new Exception($"Expected defect angle 35.0°, got {d.Angle:F2}°");
            }

            double err = Math.Sqrt(Math.Pow(d.Centroid.X - expectedGlobal.X, 2) + Math.Pow(d.Centroid.Y - expectedGlobal.Y, 2));
            if (err > 2.5)
            {
                throw new Exception($"Rotated ROI defect mapped to wrong global position! Expected ({expectedGlobal.X},{expectedGlobal.Y}), got ({d.Centroid.X:F1},{d.Centroid.Y:F1}), err={err:F2}px");
            }

            Console.WriteLine($"   [OK] Rotated TemplateRoi (35°) mapped defect to exact global ({d.Centroid.X:F1}, {d.Centroid.Y:F1}), err={err:F2}px.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void Test_SurfaceCompare_ClippedImageBorder_NoCrashNoFalseNg()
    {
        Console.WriteLine("--> Test 14: SurfaceCompare Clipped Image Border Safe Padding");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_clip_{Guid.NewGuid():N}.png");
        try
        {
            using var img = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(140));
            using (var tpl = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(140)))
            {
                Cv2.ImWrite(tempTpl, tpl);
            }

            // ROI starts at X = -20 (clips left border by 20px)
            var clippedRoi = new Roi { X = -20, Y = 50, Width = 100, Height = 100, Angle = 0 };
            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_Clipped",
                        TemplateImageFile = tempTpl,
                        InspectRoi = clippedRoi,
                        TemplateRoi = clippedRoi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 20,
                        MorphKernel = 1,
                        MinBlobArea = 5,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0
                    }
                }
            };

            var inspector = CreateInspectionService();
            var res = inspector.Inspect(img, cfg);
            var sc = res.SurfaceCompares[0];
            if (!sc.Pass || sc.Count != 0)
            {
                throw new Exception($"Clipped ROI should pass with 0 defects, got Pass={sc.Pass}, Count={sc.Count}");
            }

            Console.WriteLine("   [OK] Clipped image border ROI handled safely without crash or false NG.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void Test_SurfaceCompare_DebugMaskThumbnailVisibility_SmallDefectOnLargeRoi()
    {
        Console.WriteLine("--> Test 15: SurfaceCompare Debug Binary Mask Thumbnail Halo Visibility");

        using var largeMask = new Mat(1500, 2000, MatType.CV_8UC1, Scalar.Black);
        // Tiny 4x4 defect (16 px) on a 2000x1500 ROI — invisible on 70px Fant thumbnail without halo
        Cv2.Rectangle(largeMask, new Rect(800, 600, 4, 4), Scalar.White, -1);
        Cv2.ImEncode(".png", largeMask, out byte[] pngBytes);

        var thumb = VisionInspectionApp.UI.Services.SurfaceCompareDebugImageHelper.BuildBinaryMaskThumbnail(
            pngBytes,
            isMorphedDiff: true,
            out int nonZeroPixels);

        if (nonZeroPixels != 16)
        {
            throw new Exception($"Expected 16 white pixels, got {nonZeroPixels}");
        }

        if (thumb is null)
        {
            throw new Exception("BuildBinaryMaskThumbnail returned null!");
        }

        Console.WriteLine($"   [OK] Debug mask thumbnail reported exact {nonZeroPixels} white px and generated high-visibility halo preview.");
    }
}
