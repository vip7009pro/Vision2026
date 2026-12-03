using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace TestExtractApp;

public static class SurfaceCompareRigidAutoAlignTests
{
    private static InspectionService CreateInspectionService()
    {
        return new InspectionService(
            new ImagePreprocessor(),
            new PatternMatcher(),
            new DistanceCalculator(),
            new LineDetector(),
            new DefectDetector());
    }

    public static void RunTests()
    {
        Test_AutoAlignRigid2D_RotatedShiftedText_EliminatesFalseNg();
        Test_AutoAlignRigid2D_RealMissingStroke_DetectedAtAccurateGlobalPosition();
        Test_AutoAlignRigid2D_ConfidenceGuardAndBorderMask();
    }

    private static Mat CreateTextSampleImage(int imgW, int imgH, Rect roi)
    {
        var img = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.All(225));
        // Subtle frame border inside ROI + crisp multi-character text
        Cv2.PutText(
            img,
            "VISION-2026-OK",
            new Point(roi.X + 28, roi.Y + roi.Height / 2 + 14),
            HersheyFonts.HersheySimplex,
            1.35,
            Scalar.All(30),
            3,
            LineTypes.AntiAlias);
        return img;
    }

    private static Mat ApplyCwRotationAndShift(Mat src, Point2f pivot, double cwAngleDeg, double shiftX, double shiftY)
    {
        // OpenCV GetRotationMatrix2D uses CCW positive angle -> pass -cwAngleDeg to rotate object CW
        using var m = Cv2.GetRotationMatrix2D(pivot, -cwAngleDeg, 1.0);
        m.Set(0, 2, m.Get<double>(0, 2) + shiftX);
        m.Set(1, 2, m.Get<double>(1, 2) + shiftY);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, m, src.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
        return dst;
    }

    private static void Test_AutoAlignRigid2D_RotatedShiftedText_EliminatesFalseNg()
    {
        Console.WriteLine("--> Test 16: SurfaceCompare Rigid 2D AutoAlign (dx, dy, dAngle) Eliminates Rotated Text False NG");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_rigid_ok_{Guid.NewGuid():N}.png");
        try
        {
            var roiRect = new Rect(120, 120, 420, 140);
            var roi = new Roi { X = roiRect.X, Y = roiRect.Y, Width = roiRect.Width, Height = roiRect.Height, Angle = 0 };
            using var baseImg = CreateTextSampleImage(700, 400, roiRect);
            using (var tpl = new Mat(baseImg, roiRect))
            {
                Cv2.ImWrite(tempTpl, tpl);
            }

            var pivot = new Point2f(roiRect.X + roiRect.Width / 2.0f, roiRect.Y + roiRect.Height / 2.0f);
            // Simulate +1.8 deg residual rotation error + (+5, -3) px shift
            using var rotatedTestImg = ApplyCwRotationAndShift(baseImg, pivot, cwAngleDeg: 1.8, shiftX: 5.0, shiftY: -3.0);

            var inspector = CreateInspectionService();

            // 1. Translation-only AutoAlign (MaxAngleDeg = 0) should fail due to tilted text ends
            var cfgTransOnly = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_TransOnly",
                        TemplateImageFile = tempTpl,
                        InspectRoi = roi,
                        TemplateRoi = roi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 45,
                        MorphKernel = 3,
                        MinBlobArea = 20,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0,
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 12,
                        AutoAlignMaxAngleDeg = 0.0,
                        SubPixelAlign = true
                    }
                }
            };

            var resTrans = inspector.Inspect(rotatedTestImg, cfgTransOnly);
            var scTrans = resTrans.SurfaceCompares[0];
            if (scTrans.Pass)
            {
                throw new Exception($"Expected translation-only AutoAlign to report false NG on 1.8° rotated text, but it passed (MaxArea={scTrans.MaxArea}).");
            }

            // 2. Rigid 2D AutoAlign (MaxAngleDeg = 3.0) should recover angle & shift and PASS with 0 defects
            var cfgRigid = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_Rigid2D",
                        TemplateImageFile = tempTpl,
                        InspectRoi = roi,
                        TemplateRoi = roi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 45,
                        MorphKernel = 3,
                        MinBlobArea = 20,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0,
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 12,
                        AutoAlignMaxAngleDeg = 3.0,
                        SubPixelAlign = true
                    }
                }
            };

            var sw = Stopwatch.StartNew();
            var resRigid = inspector.Inspect(rotatedTestImg, cfgRigid);
            sw.Stop();
            var scRigid = resRigid.SurfaceCompares[0];
            if (!scRigid.Pass || scRigid.Count != 0)
            {
                throw new Exception($"Expected Rigid 2D AutoAlign to PASS with 0 defects on 1.8° rotated text, got Pass={scRigid.Pass}, Count={scRigid.Count}, MaxArea={scRigid.MaxArea}");
            }

            Console.WriteLine($"   [OK] Translation-only had {scTrans.Count} false defects (MaxArea={scTrans.MaxArea:F0}); Rigid 2D AutoAlign PASSED with 0 defects in {sw.Elapsed.TotalMilliseconds:F2} ms.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void Test_AutoAlignRigid2D_RealMissingStroke_DetectedAtAccurateGlobalPosition()
    {
        Console.WriteLine("--> Test 17: SurfaceCompare Rigid 2D AutoAlign Detects Real Missing Stroke at Accurate Global Position");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_rigid_ng_{Guid.NewGuid():N}.png");
        try
        {
            var roiRect = new Rect(120, 120, 420, 140);
            var roi = new Roi { X = roiRect.X, Y = roiRect.Y, Width = roiRect.Width, Height = roiRect.Height, Angle = 0 };
            using var baseImg = CreateTextSampleImage(700, 400, roiRect);
            using (var tpl = new Mat(baseImg, roiRect))
            {
                Cv2.ImWrite(tempTpl, tpl);
            }

            // Create a real defect (erase a 18x18 chunk over the right side of the text) BEFORE rotating/shifting
            var defectRectBase = new Rect(roiRect.X + 330, roiRect.Y + 55, 18, 18);
            var defectCenterBase = new Point2d(defectRectBase.X + defectRectBase.Width / 2.0, defectRectBase.Y + defectRectBase.Height / 2.0);
            using var defectiveBase = baseImg.Clone();
            Cv2.Rectangle(defectiveBase, defectRectBase, Scalar.All(225), -1);

            var pivot = new Point2f(roiRect.X + roiRect.Width / 2.0f, roiRect.Y + roiRect.Height / 2.0f);
            double cwAngle = -2.2;
            double shiftX = -4.0;
            double shiftY = 5.0;
            using var rotatedDefectImg = ApplyCwRotationAndShift(defectiveBase, pivot, cwAngle, shiftX, shiftY);

            // Compute expected global position of the defect after CW rotation & shift
            double rad = cwAngle * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double dx0 = defectCenterBase.X - pivot.X;
            double dy0 = defectCenterBase.Y - pivot.Y;
            var expectedGlobalCenter = new Point2d(
                pivot.X + dx0 * cos - dy0 * sin + shiftX,
                pivot.Y + dx0 * sin + dy0 * cos + shiftY);

            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_RigidDefect",
                        TemplateImageFile = tempTpl,
                        InspectRoi = roi,
                        TemplateRoi = roi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 45,
                        MorphKernel = 3,
                        MinBlobArea = 15,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0,
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 12,
                        AutoAlignMaxAngleDeg = 3.5,
                        SubPixelAlign = true
                    }
                }
            };

            var inspector = CreateInspectionService();
            var res = inspector.Inspect(rotatedDefectImg, cfg);
            var sc = res.SurfaceCompares[0];
            if (sc.Pass || sc.Count == 0 || sc.Defects.Count == 0)
            {
                throw new Exception($"Expected Rigid 2D AutoAlign to detect real missing stroke, got Pass={sc.Pass}, Count={sc.Count}");
            }

            // Pick largest defect and verify its mapped global centroid is close to expectedGlobalCenter
            var mainDefect = sc.Defects[0];
            foreach (var d in sc.Defects)
            {
                if (d.Area > mainDefect.Area) mainDefect = d;
            }

            double err = Math.Sqrt(
                Math.Pow(mainDefect.Centroid.X - expectedGlobalCenter.X, 2) +
                Math.Pow(mainDefect.Centroid.Y - expectedGlobalCenter.Y, 2));
            if (err > 6.0)
            {
                throw new Exception($"Mapped defect centroid too far from true rotated defect: expected=({expectedGlobalCenter.X:F1},{expectedGlobalCenter.Y:F1}), got=({mainDefect.Centroid.X:F1},{mainDefect.Centroid.Y:F1}), err={err:F2}px");
            }

            Console.WriteLine($"   [OK] Real missing stroke detected (Count={sc.Count}, Area={mainDefect.Area:F0}px) at accurate global pos (err={err:F2}px, angle={mainDefect.Angle:F2}°).");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }

    private static void Test_AutoAlignRigid2D_ConfidenceGuardAndBorderMask()
    {
        Console.WriteLine("--> Test 18: SurfaceCompare Rigid 2D Confidence Guard & Tilted Border Mask");

        string tempTpl = Path.Combine(Path.GetTempPath(), $"sc_rigid_guard_{Guid.NewGuid():N}.png");
        try
        {
            var roiRect = new Rect(100, 100, 320, 120);
            var roi = new Roi { X = roiRect.X, Y = roiRect.Y, Width = roiRect.Width, Height = roiRect.Height, Angle = 0 };
            using var baseImg = CreateTextSampleImage(560, 340, roiRect);
            // Add high-contrast dark band right at the ROI border to stress BorderTypes.Replicate masking
            Cv2.Rectangle(baseImg, new Rect(roiRect.X, roiRect.Y, roiRect.Width, 6), Scalar.All(25), -1);
            using (var tpl = new Mat(baseImg, roiRect))
            {
                Cv2.ImWrite(tempTpl, tpl);
            }

            var pivot = new Point2f(roiRect.X + roiRect.Width / 2.0f, roiRect.Y + roiRect.Height / 2.0f);
            using var rotatedImg = ApplyCwRotationAndShift(baseImg, pivot, cwAngleDeg: 2.5, shiftX: 4.0, shiftY: 3.0);

            var cfg = new VisionConfig
            {
                SurfaceCompares = new List<SurfaceCompareDefinition>
                {
                    new SurfaceCompareDefinition
                    {
                        Name = "SC_RigidBorder",
                        TemplateImageFile = tempTpl,
                        InspectRoi = roi,
                        TemplateRoi = roi,
                        Algorithm = SurfaceCompareAlgorithm.AbsDiff,
                        DiffThreshold = 50,
                        MorphKernel = 3,
                        MinBlobArea = 20,
                        MaxBlobArea = 99999,
                        MinCount = 0,
                        MaxCount = 0,
                        AutoAlign = true,
                        AutoAlignMaxShiftPx = 10,
                        AutoAlignMaxAngleDeg = 4.0,
                        SubPixelAlign = true
                    }
                }
            };

            var inspector = CreateInspectionService();
            var resClean = inspector.Inspect(rotatedImg, cfg);
            if (!resClean.SurfaceCompares[0].Pass)
            {
                throw new Exception($"Tilted border mask failed: got false NG with Count={resClean.SurfaceCompares[0].Count}, MaxArea={resClean.SurfaceCompares[0].MaxArea}");
            }

            // Confidence guard: completely blank image must still fail (NG) without crashing
            using var blankImg = new Mat(340, 560, MatType.CV_8UC1, Scalar.All(225));
            var resBlank = inspector.Inspect(blankImg, cfg);
            if (resBlank.SurfaceCompares[0].Pass)
            {
                throw new Exception("Blank image should fail SurfaceCompare even with Rigid 2D AutoAlign enabled!");
            }

            Console.WriteLine("   [OK] Tilted border mask prevented false border NG and Confidence Guard caught blank image.");
        }
        finally
        {
            if (File.Exists(tempTpl)) File.Delete(tempTpl);
        }
    }
}
