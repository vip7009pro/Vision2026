using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace TestExtractApp;

public static class PreprocessMaskOverlayTests
{
    public static void RunAllTests()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunTestsOnSta();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Exception($"PreprocessMaskOverlayTests failed: {failure.Message}", failure);
        }
    }

    private static void RunTestsOnSta()
    {
        Console.WriteLine("\n==================================================");
        Console.WriteLine("🟣 RUNNING PREPROCESS MASK OVERLAY TESTS (TASK 464)");
        Console.WriteLine("==================================================");

        Test_01_ExcludeRectangle_MasksInsideOnly();
        Test_02_IncludeCircle_MasksOutsideOnly();
        Test_03_IncludeRectPlusExcludeRect_CombinesCorrectly();
        Test_04_FollowOriginPoseTransform_ShiftsExpectedRegion();
        Test_05_EmptyOrNullRois_ReturnsNull();
        Test_06_DownscaledDisplayBitmap_PreservesSourceMetadata();
        Test_07_MaskFillBrush_MatchesMaskColor();

        Console.WriteLine("✅ ALL 7 PREPROCESS MASK OVERLAY TESTS PASSED!\n");
    }

    private static void Test_01_ExcludeRectangle_MasksInsideOnly()
    {
        var rois = new List<PreprocessRoiDefinition>
        {
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Rectangle,
                Mode = PreprocessRoiMode.Exclude,
                FollowOrigin = false,
                X = 100,
                Y = 100,
                Width = 200,
                Height = 100
            }
        };

        var geo = PreprocessMaskGeometryBuilder.BuildMaskedRegion(rois, 1000, 800)
            ?? throw new Exception("Expected non-null geometry for Exclude rectangle");

        if (!geo.FillContains(new System.Windows.Point(200, 150)))
            throw new Exception("Expected (200,150) inside Exclude rect to be masked");
        if (geo.FillContains(new System.Windows.Point(50, 50)))
            throw new Exception("Expected (50,50) outside Exclude rect to remain unmasked");

        var bounds = geo.Bounds;
        if (Math.Abs(bounds.X - 100) > 1.0 || Math.Abs(bounds.Y - 100) > 1.0 ||
            Math.Abs(bounds.Width - 200) > 1.0 || Math.Abs(bounds.Height - 100) > 1.0)
            throw new Exception($"Unexpected bounds for Exclude rect: {bounds}");

        Console.WriteLine("[PASS] Test_01_ExcludeRectangle_MasksInsideOnly");
    }

    private static void Test_02_IncludeCircle_MasksOutsideOnly()
    {
        var rois = new List<PreprocessRoiDefinition>
        {
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Circle,
                Mode = PreprocessRoiMode.Include,
                FollowOrigin = false,
                CircleCenterX = 500,
                CircleCenterY = 400,
                CircleRadius = 50
            }
        };

        var geo = PreprocessMaskGeometryBuilder.BuildMaskedRegion(rois, 1000, 800)
            ?? throw new Exception("Expected non-null geometry for Include circle");

        if (geo.FillContains(new System.Windows.Point(500, 400)))
            throw new Exception("Expected center (500,400) inside Include circle to be unmasked");
        if (!geo.FillContains(new System.Windows.Point(10, 10)))
            throw new Exception("Expected corner (10,10) outside Include circle to be masked");

        Console.WriteLine("[PASS] Test_02_IncludeCircle_MasksOutsideOnly");
    }

    private static void Test_03_IncludeRectPlusExcludeRect_CombinesCorrectly()
    {
        var rois = new List<PreprocessRoiDefinition>
        {
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Rectangle,
                Mode = PreprocessRoiMode.Include,
                FollowOrigin = false,
                X = 100,
                Y = 100,
                Width = 400,
                Height = 400
            },
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Rectangle,
                Mode = PreprocessRoiMode.Exclude,
                FollowOrigin = false,
                X = 200,
                Y = 200,
                Width = 50,
                Height = 50
            }
        };

        var geo = PreprocessMaskGeometryBuilder.BuildMaskedRegion(rois, 1000, 800)
            ?? throw new Exception("Expected non-null geometry for Include+Exclude combination");

        if (!geo.FillContains(new System.Windows.Point(220, 220)))
            throw new Exception("Expected (220,220) inside Exclude cutout to be masked");
        if (geo.FillContains(new System.Windows.Point(150, 150)))
            throw new Exception("Expected (150,150) inside Include and outside Exclude to be unmasked");
        if (!geo.FillContains(new System.Windows.Point(600, 600)))
            throw new Exception("Expected (600,600) outside Include to be masked");

        Console.WriteLine("[PASS] Test_03_IncludeRectPlusExcludeRect_CombinesCorrectly");
    }

    private static void Test_04_FollowOriginPoseTransform_ShiftsExpectedRegion()
    {
        static Point2d ShiftPose(Point2d p) => new Point2d(p.X + 50, p.Y);

        var followRoi = new List<PreprocessRoiDefinition>
        {
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Rectangle,
                Mode = PreprocessRoiMode.Exclude,
                FollowOrigin = true,
                X = 100,
                Y = 100,
                Width = 200,
                Height = 100
            }
        };

        var geoFollow = PreprocessMaskGeometryBuilder.BuildMaskedRegion(followRoi, 1000, 800, ShiftPose, 0.0)
            ?? throw new Exception("Expected non-null geometry for FollowOrigin=true");

        if (!geoFollow.FillContains(new System.Windows.Point(320, 150)))
            throw new Exception("Expected shifted (320,150) to be masked when FollowOrigin=true");
        if (geoFollow.FillContains(new System.Windows.Point(120, 150)))
            throw new Exception("Expected unshifted (120,150) to be unmasked when FollowOrigin=true and shifted +50");

        var staticRoi = new List<PreprocessRoiDefinition>
        {
            new PreprocessRoiDefinition
            {
                Shape = PreprocessRoiShape.Rectangle,
                Mode = PreprocessRoiMode.Exclude,
                FollowOrigin = false,
                X = 100,
                Y = 100,
                Width = 200,
                Height = 100
            }
        };

        var geoStatic = PreprocessMaskGeometryBuilder.BuildMaskedRegion(staticRoi, 1000, 800, ShiftPose, 0.0)
            ?? throw new Exception("Expected non-null geometry for FollowOrigin=false");

        if (geoStatic.FillContains(new System.Windows.Point(320, 150)))
            throw new Exception("Expected (320,150) to be unmasked when FollowOrigin=false");
        if (!geoStatic.FillContains(new System.Windows.Point(120, 150)))
            throw new Exception("Expected (120,150) to remain masked when FollowOrigin=false");

        Console.WriteLine("[PASS] Test_04_FollowOriginPoseTransform_ShiftsExpectedRegion");
    }

    private static void Test_05_EmptyOrNullRois_ReturnsNull()
    {
        if (PreprocessMaskGeometryBuilder.BuildMaskedRegion(null, 1000, 800) is not null)
            throw new Exception("Expected null for null ROIs");
        if (PreprocessMaskGeometryBuilder.BuildMaskedRegion(new List<PreprocessRoiDefinition>(), 1000, 800) is not null)
            throw new Exception("Expected null for empty ROIs");

        Console.WriteLine("[PASS] Test_05_EmptyOrNullRois_ReturnsNull");
    }

    private static void Test_06_DownscaledDisplayBitmap_PreservesSourceMetadata()
    {
        bool prev = MatExtensions.UseOriginalQualityPreview;
        try
        {
            MatExtensions.UseOriginalQualityPreview = false;
            using var bigMat = new Mat(3000, 4000, MatType.CV_8UC3, new Scalar(40, 80, 120));
            var bmp = bigMat.ToBitmapSourceForDisplay();
            if (bmp is null)
                throw new Exception("ToBitmapSourceForDisplay returned null");
            if (bmp.PixelWidth > 1280)
                throw new Exception($"Expected PixelWidth <= 1280, got {bmp.PixelWidth}");
            if (!bmp.TryGetSourcePixelSize(out int srcW, out int srcH) || srcW != 4000 || srcH != 3000)
                throw new Exception($"Expected source metadata 4000x3000, got {srcW}x{srcH}");
        }
        finally
        {
            MatExtensions.UseOriginalQualityPreview = prev;
        }

        Console.WriteLine("[PASS] Test_06_DownscaledDisplayBitmap_PreservesSourceMetadata");
    }

    private static void Test_07_MaskFillBrush_MatchesMaskColor()
    {
        var blackBrush = PreprocessMaskGeometryBuilder.GetMaskFillBrush(PreprocessMaskColor.Black) as System.Windows.Media.SolidColorBrush
            ?? throw new Exception("Expected SolidColorBrush for Black mask");
        if (blackBrush.Color != System.Windows.Media.Color.FromArgb(0x66, 0x9C, 0x27, 0xB0))
            throw new Exception($"Unexpected Black mask color: {blackBrush.Color}");

        var whiteBrush = PreprocessMaskGeometryBuilder.GetMaskFillBrush(PreprocessMaskColor.White) as System.Windows.Media.SolidColorBrush
            ?? throw new Exception("Expected SolidColorBrush for White mask");
        if (whiteBrush.Color != System.Windows.Media.Color.FromArgb(0x66, 0x4C, 0xAF, 0x50))
            throw new Exception($"Unexpected White mask color: {whiteBrush.Color}");

        Console.WriteLine("[PASS] Test_07_MaskFillBrush_MatchesMaskColor");
    }
}
