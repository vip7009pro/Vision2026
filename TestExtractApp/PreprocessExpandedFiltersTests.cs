using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Xml.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Views;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class PreprocessExpandedFiltersTests
{
    public static void RunAllTests()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("==========================================================");
        Console.WriteLine(" RUNNING SUITE: PREPROCESS EXPANDED FILTERS & SLIDER INPUT");
        Console.WriteLine("==========================================================");
        Console.ResetColor();

        Test_01_BrightnessContrast_Levels_Sigmoid_HistEq_ContrastStretch();
        Test_02_HsvColorRangeFilter_And_ExtendedColorChannels();
        Test_03_ExtendedIllumination_TopHat_BlackHat_Retinex_Divisive();
        Test_04_Denoising_Box_Guided_NlMeans_And_Sharpen_DoG_Gabor();
        Test_05_ExtendedGradients_And_AutoCanny();
        Test_06_ExtendedThresholds_AdaptiveMean_Niblack_Wolf_Bradley_Trunc_ToZero_Hysteresis();
        Test_07_Morphology_Skeleton_OpenClose_CloseOpen_And_FillHoles_AreaFilter();
        Test_08_JsonSerialization_BackwardCompat_And_HasAnyActiveFilter_AutoTunerClone();
        Test_09_MemoryLeak_SoakLoop_AllNewFilters();
        Test_10_SliderNumericInput_And_PreprocessPanel_WpfTwoWayBinding();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("----------------------------------------------------------");
        Console.WriteLine(" ALL PREPROCESS EXPANDED FILTER TESTS PASSED (10/10)!");
        Console.WriteLine("----------------------------------------------------------\n");
        Console.ResetColor();
    }

    private static void Test_01_BrightnessContrast_Levels_Sigmoid_HistEq_ContrastStretch()
    {
        Console.Write("[Test 01] Brightness/Contrast, Levels, Sigmoid, HistEq, ContrastStretch... ");
        var prep = new ImagePreprocessor();

        // 1. Brightness & Contrast (alpha=2.0, beta=20 on gray=140 -> (140-128)*2 + 128 + 20 = 172)
        using var srcGray = new Mat(40, 40, MatType.CV_8UC1, new Scalar(140));
        using (var dst = prep.Run(srcGray, new PreprocessSettings
        {
            UseGray = false,
            UseBrightnessContrast = true,
            ContrastAlpha = 2.0,
            BrightnessBeta = 20.0
        }))
        {
            Assert(dst.Get<byte>(10, 10) == 172, $"Expected 172, got {dst.Get<byte>(10, 10)}");
        }

        // 2. Brightness/Contrast preserves 3-ch BGR when UseGray = false
        using var srcColor = new Mat(40, 40, MatType.CV_8UC3, new Scalar(100, 128, 150));
        using (var dst = prep.Run(srcColor, new PreprocessSettings
        {
            UseGray = false,
            UseBrightnessContrast = true,
            ContrastAlpha = 1.0,
            BrightnessBeta = 25.0
        }))
        {
            Assert(dst.Channels() == 3, "Brightness/Contrast with UseGray=false should preserve 3 channels");
            var px = dst.Get<Vec3b>(10, 10);
            Assert(px.Item0 == 125 && px.Item1 == 153 && px.Item2 == 175, $"Expected (125,153,175), got ({px.Item0},{px.Item1},{px.Item2})");
        }

        // 3. Intensity Levels (50..200 -> 0..255)
        using var lvlSrc = new Mat(40, 40, MatType.CV_8UC1, new Scalar(125));
        lvlSrc.Set<byte>(0, 0, 50);
        lvlSrc.Set<byte>(0, 1, 200);
        using (var dst = prep.Run(lvlSrc, new PreprocessSettings
        {
            UseIntensityLevels = true,
            LevelsBlackPoint = 50,
            LevelsWhitePoint = 200
        }))
        {
            Assert(dst.Get<byte>(0, 0) == 0, "BlackPoint 50 must map to 0");
            Assert(dst.Get<byte>(0, 1) == 255, "WhitePoint 200 must map to 255");
            Assert(Math.Abs(dst.Get<byte>(10, 10) - 128) <= 2, $"Midpoint 125 must map near 128, got {dst.Get<byte>(10, 10)}");
        }

        // 4. Sigmoid S-Curve separates dark & bright around cutoff 0.5
        using var sigSrc = new Mat(40, 40, MatType.CV_8UC1, new Scalar(80));
        Cv2.Rectangle(sigSrc, new OpenCvSharp.Rect(10, 10, 20, 20), new Scalar(180), -1);
        using (var dst = prep.Run(sigSrc, new PreprocessSettings
        {
            UseSigmoidContrast = true,
            SigmoidGain = 10.0,
            SigmoidCutoff = 0.5
        }))
        {
            byte dark = dst.Get<byte>(2, 2);
            byte bright = dst.Get<byte>(20, 20);
            Assert(dark < 80 && bright > 180, $"Sigmoid should expand separation: dark={dark}, bright={bright}");
        }

        // 5. Histogram Equalization
        using (var dst = prep.Run(sigSrc, new PreprocessSettings { UseHistogramEqualization = true }))
        {
            Assert(dst.Width == 40 && dst.Height == 40 && dst.Channels() == 1, "HistEq valid");
            Assert(dst.Get<byte>(20, 20) > dst.Get<byte>(2, 2), "HistEq preserves relative ordering");
        }

        // 6. Percentile Contrast Stretch ignores isolated single outlier pixel
        using var outlierSrc = new Mat(100, 100, MatType.CV_8UC1, new Scalar(100));
        Cv2.Rectangle(outlierSrc, new OpenCvSharp.Rect(20, 20, 60, 60), new Scalar(150), -1);
        outlierSrc.Set<byte>(0, 0, 0);
        outlierSrc.Set<byte>(0, 1, 255);
        using (var dst = prep.Run(outlierSrc, new PreprocessSettings
        {
            UseContrastStretch = true,
            ContrastLowPercentile = 1.0,
            ContrastHighPercentile = 99.0
        }))
        {
            Assert(dst.Get<byte>(5, 5) == 0, $"1% percentile should stretch bulk 100 to 0, got {dst.Get<byte>(5, 5)}");
            Assert(dst.Get<byte>(50, 50) == 255, $"99% percentile should stretch bulk 150 to 255, got {dst.Get<byte>(50, 50)}");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_02_HsvColorRangeFilter_And_ExtendedColorChannels()
    {
        Console.Write("[Test 02] HSV Color Range Filter (incl. Wrap-around) & Extended Channels... ");
        var prep = new ImagePreprocessor();

        // Pure red (BGR: 0, 0, 255 -> HSV Hue = 0) and pure green (BGR: 0, 255, 0 -> Hue = 60)
        using var bgr = new Mat(40, 40, MatType.CV_8UC3, new Scalar(0, 255, 0));
        Cv2.Rectangle(bgr, new OpenCvSharp.Rect(10, 10, 20, 20), new Scalar(0, 0, 255), -1);

        // Wrap-around Red filter: HueMin = 170, HueMax = 10
        using (var mask = prep.Run(bgr, new PreprocessSettings
        {
            UseGray = false,
            UseColorRangeFilter = true,
            ColorRangeHueMin = 170,
            ColorRangeHueMax = 10,
            ColorRangeSatMin = 100,
            ColorRangeSatMax = 255,
            ColorRangeValMin = 100,
            ColorRangeValMax = 255,
            ColorRangeOutputBinary = true
        }))
        {
            Assert(mask.Channels() == 1, "Binary HSV output must be 1 channel");
            Assert(mask.Get<byte>(20, 20) == 255, "Red center must match wrap-around Hue [170..10]");
            Assert(mask.Get<byte>(2, 2) == 0, "Green border must be excluded");
        }

        // Masked BGR mode + Invert
        using (var masked = prep.Run(bgr, new PreprocessSettings
        {
            UseGray = false,
            UseColorRangeFilter = true,
            ColorRangeHueMin = 50,
            ColorRangeHueMax = 70,
            ColorRangeInvert = true,
            ColorRangeOutputBinary = false
        }))
        {
            Assert(masked.Channels() == 3, "Non-binary HSV mask keeps 3 BGR channels");
            var greenPx = masked.Get<Vec3b>(2, 2);
            var redPx = masked.Get<Vec3b>(20, 20);
            Assert(greenPx.Item1 == 0, "Green inverted out");
            Assert(redPx.Item2 == 255, "Red kept after inverting green");
        }

        // All 9 new color channels
        var newChannels = new[]
        {
            PreprocessColorChannel.Lab_a,
            PreprocessColorChannel.Lab_b,
            PreprocessColorChannel.YCrCb_Y,
            PreprocessColorChannel.YCrCb_Cr,
            PreprocessColorChannel.YCrCb_Cb,
            PreprocessColorChannel.GrayMax,
            PreprocessColorChannel.GrayMin,
            PreprocessColorChannel.RedMinusGreen,
            PreprocessColorChannel.BlueMinusRed
        };

        using var sample = new Mat(32, 32, MatType.CV_8UC3, new Scalar(30, 80, 200));
        foreach (var ch in newChannels)
        {
            using var chMat = prep.Run(sample, new PreprocessSettings { ColorChannel = ch });
            Assert(chMat.Channels() == 1 && chMat.Width == 32 && chMat.Height == 32, $"Channel {ch} valid");
            if (ch == PreprocessColorChannel.GrayMax)
                Assert(chMat.Get<byte>(5, 5) == 200, "GrayMax should be 200");
            if (ch == PreprocessColorChannel.GrayMin)
                Assert(chMat.Get<byte>(5, 5) == 30, "GrayMin should be 30");
            if (ch == PreprocessColorChannel.RedMinusGreen)
                Assert(chMat.Get<byte>(5, 5) == 120, "RedMinusGreen 200-80=120");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_03_ExtendedIllumination_TopHat_BlackHat_Retinex_Divisive()
    {
        Console.Write("[Test 03] Illumination (TopHat, BlackHat, RetinexSSR, DivisiveNormalize)... ");
        var prep = new ImagePreprocessor();

        using var src = new Mat(120, 120, MatType.CV_8UC1, new Scalar(80));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(45, 45, 30, 30), new Scalar(200), -1);

        var presets = new[]
        {
            IlluminationCorrectionPreset.TopHatIllumination,
            IlluminationCorrectionPreset.BlackHatIllumination,
            IlluminationCorrectionPreset.RetinexSSR,
            IlluminationCorrectionPreset.DivisiveNormalize
        };

        foreach (var preset in presets)
        {
            foreach (int k in new[] { 11, 101 })
            {
                using var dst = prep.Run(src, new PreprocessSettings
                {
                    IlluminationCorrection = preset,
                    IlluminationKernel = k
                });
                Assert(dst.Width == 120 && dst.Height == 120 && dst.Channels() == 1,
                    $"Preset {preset} k={k} valid");
            }
        }

        // TopHat on bright spot should highlight the bright center > background
        using (var topHat = prep.Run(src, new PreprocessSettings
        {
            IlluminationCorrection = IlluminationCorrectionPreset.TopHatIllumination,
            IlluminationKernel = 51
        }))
        {
            Assert(topHat.Get<byte>(60, 60) > topHat.Get<byte>(10, 10), "TopHat highlights bright defect");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_04_Denoising_Box_Guided_NlMeans_And_Sharpen_DoG_Gabor()
    {
        Console.Write("[Test 04] Denoising (Box, Guided, NLMeans) & Sharpen, DoG, Gabor... ");
        var prep = new ImagePreprocessor();

        using var src = new Mat(80, 80, MatType.CV_8UC1, new Scalar(60));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(20, 20, 40, 40), new Scalar(180), -1);

        // Denoisers
        using (var box = prep.Run(src, new PreprocessSettings { UseBoxBlur = true, BoxKernel = 5 }))
            Assert(box.Width == 80 && box.Height == 80, "BoxBlur valid");

        using (var guided = prep.Run(src, new PreprocessSettings { UseGuidedFilter = true, GuidedRadius = 4, GuidedEps = 100 }))
            Assert(guided.Width == 80 && guided.Get<byte>(40, 40) > 150 && guided.Get<byte>(5, 5) < 80, "GuidedFilter preserves step edge");

        using (var nlm = prep.Run(src, new PreprocessSettings { UseNlMeansDenoise = true, NlMeansH = 7.0, NlMeansTemplateWindow = 5, NlMeansSearchWindow = 15 }))
            Assert(nlm.Width == 80 && nlm.Channels() == 1, "NLMeans valid");

        // All 4 Sharpen methods (including UnsharpMask with threshold)
        foreach (var method in Enum.GetValues<PreprocessSharpenMethod>())
        {
            using var shp = prep.Run(src, new PreprocessSettings
            {
                UseSharpen = true,
                SharpenMethod = method,
                SharpenAmount = 1.5,
                SharpenRadius = 3,
                SharpenThreshold = method == PreprocessSharpenMethod.UnsharpMask ? 5 : 0
            });
            Assert(shp.Width == 80 && shp.Height == 80, $"Sharpen {method} valid");
        }

        // DoG Bandpass
        using (var dog = prep.Run(src, new PreprocessSettings { UseDoG = true, DoGSigma1 = 1.0, DoGSigma2 = 3.0, DoGNormalize = true }))
        {
            Assert(dog.Width == 80 && dog.Channels() == 1, "DoG valid");
        }

        // Gabor directional selectivity: vertical bars respond much stronger to theta=0 (vertical) than theta=90 (horizontal)
        using var vertBars = new Mat(80, 80, MatType.CV_8UC1, new Scalar(40));
        for (int x = 10; x < 70; x += 10)
        {
            Cv2.Line(vertBars, new OpenCvSharp.Point(x, 5), new OpenCvSharp.Point(x, 75), new Scalar(220), 2);
        }
        using var g0 = prep.Run(vertBars, new PreprocessSettings { UseGaborFilter = true, GaborKernelSize = 15, GaborSigma = 3.0, GaborThetaDeg = 0.0, GaborLambda = 10.0, GaborGamma = 0.5 });
        using var g90 = prep.Run(vertBars, new PreprocessSettings { UseGaborFilter = true, GaborKernelSize = 15, GaborSigma = 3.0, GaborThetaDeg = 90.0, GaborLambda = 10.0, GaborGamma = 0.5 });
        double mean0 = Cv2.Mean(g0).Val0;
        double mean90 = Cv2.Mean(g90).Val0;
        Assert(mean0 > mean90 * 1.5, $"Gabor theta=0 ({mean0:F1}) should respond stronger to vertical bars than theta=90 ({mean90:F1})");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_05_ExtendedGradients_And_AutoCanny()
    {
        Console.Write("[Test 05] Extended Gradients (SobelX/Y, ScharrX/Y, Prewitt, Roberts, LoG) & AutoCanny... ");
        var prep = new ImagePreprocessor();

        using var src = new Mat(64, 64, MatType.CV_8UC1, new Scalar(40));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(16, 16, 32, 32), new Scalar(210), -1);

        var newGrads = new[]
        {
            PreprocessGradientType.SobelX,
            PreprocessGradientType.SobelY,
            PreprocessGradientType.ScharrX,
            PreprocessGradientType.ScharrY,
            PreprocessGradientType.Prewitt,
            PreprocessGradientType.RobertsCross,
            PreprocessGradientType.LoG
        };

        foreach (var g in newGrads)
        {
            using var dst = prep.Run(src, new PreprocessSettings { GradientType = g, GradientKernel = 3, GradientScale = 1.0 });
            Assert(dst.Width == 64 && dst.Height == 64 && dst.Channels() == 1, $"Gradient {g} valid");
            Assert(Cv2.CountNonZero(dst) > 0, $"Gradient {g} detected non-zero edges");
        }

        // Auto Canny
        using (var edges = prep.Run(src, new PreprocessSettings { UseCanny = true, UseAutoCanny = true, AutoCannySigma = 0.33 }))
        {
            Assert(edges.Channels() == 1 && Cv2.CountNonZero(edges) > 20, "AutoCanny detected rectangle edges");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_06_ExtendedThresholds_AdaptiveMean_Niblack_Wolf_Bradley_Trunc_ToZero_Hysteresis()
    {
        Console.Write("[Test 06] Extended Thresholds (AdaptiveMean, Niblack, Wolf, Bradley, Trunc, ToZero, Hysteresis)... ");
        var prep = new ImagePreprocessor();

        using var src = new Mat(80, 80, MatType.CV_8UC1, new Scalar(60));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(20, 20, 40, 40), new Scalar(200), -1);

        foreach (var t in new[]
        {
            PreprocessThresholdType.AdaptiveMean,
            PreprocessThresholdType.Niblack,
            PreprocessThresholdType.Wolf,
            PreprocessThresholdType.Bradley
        })
        {
            using var dst = prep.Run(src, new PreprocessSettings
            {
                UseThreshold = true,
                ThresholdType = t,
                MaskWidth = 15,
                MaskHeight = 15,
                LocalOffset = -5,
                SauvolaK = 0.2,
                NiblackK = -0.2,
                BradleyT = 15.0
            });
            Assert(dst.Channels() == 1 && dst.Width == 80, $"Threshold {t} valid");
        }

        // Truncate / ToZero / ToZeroInv
        using (var trunc = prep.Run(src, new PreprocessSettings { UseThreshold = true, ThresholdType = PreprocessThresholdType.Truncate, ThresholdLow = 120 }))
            Assert(trunc.Get<byte>(40, 40) == 120 && trunc.Get<byte>(5, 5) == 60, "Truncate clamps >=120 to 120");

        using (var tz = prep.Run(src, new PreprocessSettings { UseThreshold = true, ThresholdType = PreprocessThresholdType.ToZero, ThresholdLow = 120 }))
            Assert(tz.Get<byte>(40, 40) == 200 && tz.Get<byte>(5, 5) == 0, "ToZero zeros <120");

        using (var tzi = prep.Run(src, new PreprocessSettings { UseThreshold = true, ThresholdType = PreprocessThresholdType.ToZeroInv, ThresholdLow = 120 }))
            Assert(tzi.Get<byte>(40, 40) == 0 && tzi.Get<byte>(5, 5) == 60, "ToZeroInv zeros >120");

        // Hysteresis: connected weak+strong region kept, isolated weak region dropped
        using var hystSrc = new Mat(80, 80, MatType.CV_8UC1, new Scalar(20));
        Cv2.Rectangle(hystSrc, new OpenCvSharp.Rect(10, 10, 20, 20), new Scalar(120), -1); // weak only
        Cv2.Rectangle(hystSrc, new OpenCvSharp.Rect(45, 10, 25, 25), new Scalar(120), -1); // weak
        Cv2.Rectangle(hystSrc, new OpenCvSharp.Rect(50, 15, 10, 10), new Scalar(220), -1); // strong seed inside weak
        using (var hyst = prep.Run(hystSrc, new PreprocessSettings
        {
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Hysteresis,
            ThresholdLow = 100,
            ThresholdHigh = 180
        }))
        {
            Assert(hyst.Get<byte>(15, 15) == 0, "Isolated weak region without strong seed must be suppressed");
            Assert(hyst.Get<byte>(12, 47) == 255, "Weak region touching strong seed must be preserved");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_07_Morphology_Skeleton_OpenClose_CloseOpen_And_FillHoles_AreaFilter()
    {
        Console.Write("[Test 07] Morphology (Skeleton, OpenClose, CloseOpen) & FillHoles / AreaFilter... ");
        var prep = new ImagePreprocessor();

        using var src = new Mat(80, 80, MatType.CV_8UC1, new Scalar(0));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(15, 15, 50, 50), new Scalar(255), -1);
        Cv2.Rectangle(src, new OpenCvSharp.Rect(30, 30, 20, 20), new Scalar(0), -1); // hole inside
        Cv2.Rectangle(src, new OpenCvSharp.Rect(2, 2, 3, 3), new Scalar(255), -1);   // 9px noise speck

        // Fill Holes
        using (var filled = prep.Run(src, new PreprocessSettings { UseFillHoles = true }))
        {
            Assert(filled.Get<byte>(40, 40) == 255, "FillHoles must fill interior black hole");
            Assert(filled.Get<byte>(0, 0) == 0, "FillHoles must keep background black");
        }

        // Area Filter (remove 9px speck, keep large 2100px square)
        using (var areaDst = prep.Run(src, new PreprocessSettings { UseAreaFilter = true, AreaFilterMinPx = 50, AreaFilterMaxPx = 0 }))
        {
            Assert(areaDst.Get<byte>(3, 3) == 0, "AreaFilter must remove 9px speck");
            Assert(areaDst.Get<byte>(20, 20) == 255, "AreaFilter must keep large object");
        }

        // Skeleton, OpenClose, CloseOpen
        foreach (var mType in new[] { PreprocessMorphType.Skeleton, PreprocessMorphType.OpenClose, PreprocessMorphType.CloseOpen })
        {
            using var mor = prep.Run(src, new PreprocessSettings
            {
                UseMorphology = true,
                MorphType = mType,
                MorphKernelSize = 3,
                MorphIterations = 1
            });
            Assert(mor.Width == 80 && mor.Height == 80 && Cv2.CountNonZero(mor) > 0, $"Morph {mType} valid");
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_08_JsonSerialization_BackwardCompat_And_HasAnyActiveFilter_AutoTunerClone()
    {
        Console.Write("[Test 08] JSON Round-Trip, Backward Compat, HasAnyActiveFilter & AutoTuner Clone... ");

        var defaults = new PreprocessSettings();
        Assert(!defaults.HasAnyActiveFilter(), "Default PreprocessSettings must have HasAnyActiveFilter == false");

        var custom = new PreprocessSettings
        {
            UseGray = false,
            UseBrightnessContrast = true,
            ContrastAlpha = 1.75,
            BrightnessBeta = -30,
            UseIntensityLevels = true,
            LevelsBlackPoint = 15,
            LevelsWhitePoint = 240,
            UseHistogramEqualization = true,
            UseContrastStretch = true,
            ContrastLowPercentile = 2.0,
            ContrastHighPercentile = 98.0,
            UseSigmoidContrast = true,
            SigmoidGain = 8.0,
            SigmoidCutoff = 0.45,
            UseColorRangeFilter = true,
            ColorRangeHueMin = 160,
            ColorRangeHueMax = 15,
            ColorRangeSatMin = 60,
            ColorRangeSatMax = 250,
            ColorRangeValMin = 50,
            ColorRangeValMax = 245,
            ColorRangeInvert = true,
            ColorRangeOutputBinary = false,
            UseBoxBlur = true,
            BoxKernel = 5,
            UseGuidedFilter = true,
            GuidedRadius = 6,
            GuidedEps = 250.0,
            UseNlMeansDenoise = true,
            NlMeansH = 9.0,
            NlMeansTemplateWindow = 5,
            NlMeansSearchWindow = 15,
            UseSharpen = true,
            SharpenMethod = PreprocessSharpenMethod.Emphasize,
            SharpenAmount = 2.2,
            SharpenRadius = 5,
            SharpenThreshold = 10,
            UseDoG = true,
            DoGSigma1 = 1.2,
            DoGSigma2 = 4.0,
            DoGNormalize = false,
            UseGaborFilter = true,
            GaborKernelSize = 15,
            GaborSigma = 4.0,
            GaborThetaDeg = 45.0,
            GaborLambda = 12.0,
            GaborGamma = 0.8,
            UseAutoCanny = true,
            AutoCannySigma = 0.25,
            NiblackK = -0.35,
            BradleyT = 22.0,
            UseFillHoles = true,
            UseAreaFilter = true,
            AreaFilterMinPx = 35,
            AreaFilterMaxPx = 5000,
            ThresholdType = PreprocessThresholdType.Hysteresis,
            MorphType = PreprocessMorphType.Skeleton,
            GradientType = PreprocessGradientType.RobertsCross,
            ColorChannel = PreprocessColorChannel.Lab_a,
            IlluminationCorrection = IlluminationCorrectionPreset.RetinexSSR
        };
        Assert(custom.HasAnyActiveFilter(), "Custom PreprocessSettings must have HasAnyActiveFilter == true");

        string json = JsonSerializer.Serialize(custom);
        var deser = JsonSerializer.Deserialize<PreprocessSettings>(json);
        Assert(deser != null, "Deserialized not null");
        Assert(deser!.UseBrightnessContrast && Math.Abs(deser.ContrastAlpha - 1.75) < 1e-6 && Math.Abs(deser.BrightnessBeta + 30) < 1e-6, "Brightness/Contrast preserved");
        Assert(deser.UseSharpen && deser.SharpenMethod == PreprocessSharpenMethod.Emphasize, "Sharpen preserved");
        Assert(deser.UseGaborFilter && Math.Abs(deser.GaborThetaDeg - 45.0) < 1e-6, "Gabor preserved");
        Assert(deser.ThresholdType == PreprocessThresholdType.Hysteresis, "ThresholdType preserved");
        Assert(deser.MorphType == PreprocessMorphType.Skeleton, "MorphType preserved");
        Assert(deser.GradientType == PreprocessGradientType.RobertsCross, "GradientType preserved");
        Assert(deser.ColorChannel == PreprocessColorChannel.Lab_a, "ColorChannel preserved");
        Assert(deser.IlluminationCorrection == IlluminationCorrectionPreset.RetinexSSR, "Illumination preserved");

        // AutoTuner clone parity
        var cloned = PreprocessAutoTuner.CloneSettings(custom);
        Assert(cloned.UseBrightnessContrast && Math.Abs(cloned.ContrastAlpha - 1.75) < 1e-6, "CloneSettings copied Brightness/Contrast");
        Assert(cloned.UseGaborFilter && Math.Abs(cloned.GaborThetaDeg - 45.0) < 1e-6, "CloneSettings copied Gabor");
        Assert(cloned.UseAreaFilter && cloned.AreaFilterMinPx == 35 && cloned.AreaFilterMaxPx == 5000, "CloneSettings copied AreaFilter");

        // Backward compatibility with legacy JSON missing all new fields
        string legacyJson = @"{ ""UseGray"": true, ""UseThreshold"": true, ""ThresholdLow"": 120 }";
        var legacy = JsonSerializer.Deserialize<PreprocessSettings>(legacyJson);
        Assert(legacy != null && legacy.UseGray && !legacy.UseBrightnessContrast && !legacy.UseSharpen && !legacy.UseAreaFilter, "Legacy JSON defaults preserved");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_09_MemoryLeak_SoakLoop_AllNewFilters()
    {
        Console.Write("[Test 09] Memory Leak Soak Loop (50 iterations across new filters)... ");
        var prep = new ImagePreprocessor();
        using var src = new Mat(160, 160, MatType.CV_8UC3, new Scalar(90, 130, 190));
        Cv2.Rectangle(src, new OpenCvSharp.Rect(30, 30, 100, 100), new Scalar(200, 210, 220), -1);

        var settings = new PreprocessSettings
        {
            UseColorRangeFilter = false,
            ColorChannel = PreprocessColorChannel.Lab_b,
            UseBrightnessContrast = true,
            ContrastAlpha = 1.3,
            BrightnessBeta = 10,
            UseIntensityLevels = true,
            LevelsBlackPoint = 10,
            LevelsWhitePoint = 240,
            UseSigmoidContrast = true,
            IlluminationCorrection = IlluminationCorrectionPreset.TopHatIllumination,
            IlluminationKernel = 51,
            UseGuidedFilter = true,
            GuidedRadius = 3,
            GuidedEps = 100,
            UseSharpen = true,
            SharpenMethod = PreprocessSharpenMethod.UnsharpMask,
            UseDoG = true,
            UseGaborFilter = true,
            GradientType = PreprocessGradientType.Prewitt,
            UseThreshold = true,
            ThresholdType = PreprocessThresholdType.Hysteresis,
            ThresholdLow = 60,
            ThresholdHigh = 140,
            UseFillHoles = true,
            UseAreaFilter = true,
            AreaFilterMinPx = 20
        };

        long memBefore = GC.GetTotalMemory(true);
        for (int i = 0; i < 50; i++)
        {
            using var dst = prep.Run(src, settings);
            Assert(dst.Width == 160 && dst.Height == 160, $"Soak iter {i} valid");
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        long memAfter = GC.GetTotalMemory(true);
        long delta = memAfter - memBefore;
        Assert(delta < 5 * 1024 * 1024, $"Memory delta too large: {delta / 1024} KB");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static void Test_10_SliderNumericInput_And_PreprocessPanel_WpfTwoWayBinding()
    {
        Console.Write("[Test 10] SliderNumericInput Two-Way Sync & PreprocessSettingsPanel XAML... ");

        // 1. Verify PreprocessSettingsPanel.xaml has zero bare <Slider> elements and is wired into ToolEditorView & GlobalPreprocessWindow
        string panelXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "PreprocessSettingsPanel.xaml");
        var panelDoc = XDocument.Load(panelXamlPath);
        int bareSliders = panelDoc.Descendants().Count(e => e.Name.LocalName == "Slider");
        int numericSliders = panelDoc.Descendants().Count(e => e.Name.LocalName == "SliderNumericInput");
        Assert(bareSliders == 0, $"PreprocessSettingsPanel.xaml must have 0 bare Sliders, found {bareSliders}");
        Assert(numericSliders >= 30, $"PreprocessSettingsPanel.xaml must use SliderNumericInput for all sliders, found {numericSliders}");

        string toolEditorXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolEditorView.xaml");
        var toolDoc = XDocument.Load(toolEditorXamlPath);
        Assert(toolDoc.Descendants().Any(e => e.Name.LocalName == "GeometryCreationAndImageOpsPanel"),
            "ToolEditorView.xaml must embed GeometryCreationAndImageOpsPanel");

        string geomPanelXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "ToolPanels", "GeometryCreationAndImageOpsPanel.xaml");
        var geomPanelDoc = XDocument.Load(geomPanelXamlPath);
        bool toolHasPanel = geomPanelDoc.Descendants().Any(e => e.Name.LocalName == "PreprocessSettingsPanel");
        Assert(toolHasPanel, "GeometryCreationAndImageOpsPanel.xaml must embed PreprocessSettingsPanel");

        string globalXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "GlobalPreprocessWindow.xaml");
        var globalDoc = XDocument.Load(globalXamlPath);
        bool globalHasPanel = globalDoc.Descendants().Any(e => e.Name.LocalName == "PreprocessSettingsPanel");
        Assert(globalHasPanel, "GlobalPreprocessWindow.xaml must embed PreprocessSettingsPanel");

        string teachXamlPath = FindRepoFile("VisionInspectionApp.UI", "Views", "TeachView.xaml");
        var teachDoc = XDocument.Load(teachXamlPath);
        int teachNumericSliders = teachDoc.Descendants().Count(e => e.Name.LocalName == "SliderNumericInput");
        Assert(teachNumericSliders >= 4, $"TeachView.xaml Preprocess sliders should use SliderNumericInput, found {teachNumericSliders}");

        // 2. STA WPF two-way binding test
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var vm = new ToolEditorViewModel();
                vm.NewGraphCommand.Execute(null);

                var pre1 = new ToolGraphNodeViewModel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = "Preprocess",
                    RefName = "PRE1",
                    X = 120,
                    Y = 120
                };
                var pre2 = new ToolGraphNodeViewModel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = "Preprocess",
                    RefName = "PRE2",
                    X = 240,
                    Y = 120
                };
                vm.Nodes.Add(pre1);
                vm.Nodes.Add(pre2);
                vm.Config!.PreprocessNodes.Add(new PreprocessNodeDefinition { Name = "PRE1", Settings = new PreprocessSettings() });
                vm.Config!.PreprocessNodes.Add(new PreprocessNodeDefinition { Name = "PRE2", Settings = new PreprocessSettings { ContrastAlpha = 3.2, BrightnessBeta = -40 } });
                vm.SelectedNode = pre1;

                var ctrlAlpha = new SliderNumericInput
                {
                    Minimum = 0.1,
                    Maximum = 5.0,
                    TickFrequency = 0.05,
                    StringFormat = "0.00"
                };
                ctrlAlpha.SetBinding(SliderNumericInput.ValueProperty, new Binding(nameof(ToolEditorViewModel.ContrastAlpha))
                {
                    Mode = BindingMode.TwoWay
                });

                var ctrlBeta = new SliderNumericInput
                {
                    Minimum = -255,
                    Maximum = 255,
                    TickFrequency = 1,
                    IsSnapToTickEnabled = true,
                    IsInteger = true,
                    StringFormat = "0"
                };
                ctrlBeta.SetBinding(SliderNumericInput.ValueProperty, new Binding(nameof(ToolEditorViewModel.BrightnessBeta))
                {
                    Mode = BindingMode.TwoWay
                });

                var ctrlBlur = new SliderNumericInput
                {
                    Minimum = 1,
                    Maximum = 51,
                    TickFrequency = 2,
                    IsSnapToTickEnabled = true,
                    IsInteger = true,
                    SnapOdd = true,
                    StringFormat = "0"
                };
                ctrlBlur.SetBinding(SliderNumericInput.ValueProperty, new Binding(nameof(ToolEditorViewModel.BlurKernel))
                {
                    Mode = BindingMode.TwoWay
                });

                var panel = new PreprocessSettingsPanel();
                var stack = new System.Windows.Controls.StackPanel();
                stack.Children.Add(ctrlAlpha);
                stack.Children.Add(ctrlBeta);
                stack.Children.Add(ctrlBlur);
                stack.Children.Add(panel);

                var win = new System.Windows.Window
                {
                    DataContext = vm,
                    Content = stack,
                    Width = 420,
                    Height = 600,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                win.Show();
                try
                {
                    // A. Typing into TextBox updates Slider and VM immediately
                    ctrlAlpha.InnerTextBox.Text = "2.5";
                    Assert(Math.Abs(ctrlAlpha.InnerSlider.Value - 2.5) < 1e-6, $"Slider must move to 2.5, got {ctrlAlpha.InnerSlider.Value}");
                    Assert(Math.Abs(vm.ContrastAlpha - 2.5) < 1e-6, $"VM ContrastAlpha must be 2.5, got {vm.ContrastAlpha}");

                    ctrlBeta.InnerTextBox.Text = "45";
                    Assert(Math.Abs(ctrlBeta.InnerSlider.Value - 45) < 1e-6, $"Beta Slider must move to 45, got {ctrlBeta.InnerSlider.Value}");
                    Assert(Math.Abs(vm.BrightnessBeta - 45) < 1e-6, $"VM BrightnessBeta must be 45, got {vm.BrightnessBeta}");

                    // B. Moving Slider updates TextBox and VM
                    ctrlAlpha.InnerSlider.Value = 1.75;
                    Assert(ctrlAlpha.InnerTextBox.Text == "1.75", $"TextBox must update to 1.75, got '{ctrlAlpha.InnerTextBox.Text}'");
                    Assert(Math.Abs(vm.ContrastAlpha - 1.75) < 1e-6, "VM ContrastAlpha must update to 1.75");

                    // C. SnapOdd snaps even number "6" -> "7" on LostFocus
                    ctrlBlur.InnerTextBox.Text = "6";
                    ctrlBlur.InnerTextBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                    Assert(vm.BlurKernel == 7, $"BlurKernel must snap even 6 to 7, got {vm.BlurKernel}");
                    Assert(ctrlBlur.InnerTextBox.Text == "7" && Math.Abs(ctrlBlur.InnerSlider.Value - 7) < 1e-6, "Blur Slider & TextBox must be 7");

                    // D. Exceeding Maximum clamps to 255 on LostFocus
                    ctrlBeta.InnerTextBox.Text = "999";
                    ctrlBeta.InnerTextBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                    Assert(Math.Abs(vm.BrightnessBeta - 255) < 1e-6, $"BrightnessBeta must clamp to 255, got {vm.BrightnessBeta}");
                    Assert(ctrlBeta.InnerTextBox.Text == "255", $"Beta TextBox must clamp to 255, got '{ctrlBeta.InnerTextBox.Text}'");

                    // E. Switching selected Preprocess node updates Slider & TextBox
                    vm.SelectedNode = pre2;
                    Assert(Math.Abs(ctrlAlpha.InnerSlider.Value - 3.2) < 1e-6 && ctrlAlpha.InnerTextBox.Text == "3.20",
                        $"Switching to PRE2 must sync Slider/TextBox to 3.20, got {ctrlAlpha.InnerSlider.Value} / '{ctrlAlpha.InnerTextBox.Text}'");
                    Assert(Math.Abs(ctrlBeta.InnerSlider.Value - (-40)) < 1e-6 && ctrlBeta.InnerTextBox.Text == "-40",
                        $"Switching to PRE2 must sync Beta to -40, got '{ctrlBeta.InnerTextBox.Text}'");

                    // F. ResetPreprocessSettingsCommand restores defaults on Slider & TextBox
                    vm.ResetPreprocessSettingsCommand.Execute(null);
                    Assert(Math.Abs(ctrlAlpha.InnerSlider.Value - 1.0) < 1e-6 && ctrlAlpha.InnerTextBox.Text == "1.00",
                        $"Reset must restore Alpha to 1.00, got '{ctrlAlpha.InnerTextBox.Text}'");
                    Assert(Math.Abs(ctrlBeta.InnerSlider.Value - 0.0) < 1e-6 && ctrlBeta.InnerTextBox.Text == "0",
                        $"Reset must restore Beta to 0, got '{ctrlBeta.InnerTextBox.Text}'");
                }
                finally
                {
                    win.Close();
                }
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
        {
            throw new Exception(staEx.Message, staEx);
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("PASSED");
        Console.ResetColor();
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not find {Path.Combine(relativeParts)} from {AppContext.BaseDirectory}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"FAILED: {message}");
            Console.ResetColor();
            throw new Exception(message);
        }
    }
}
