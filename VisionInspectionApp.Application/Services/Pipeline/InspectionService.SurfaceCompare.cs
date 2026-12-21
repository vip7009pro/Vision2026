using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.Application;

public partial class InspectionService
{
    private static SurfaceCompareResult RunSurfaceCompare(
        Mat matBgrOrGray, 
        Point2d originTeach, 
        Point2d originFound, 
        double angleDeg, 
        SurfaceCompareDefinition def,
        ImagePreprocessor preprocessor,
        PreprocessSettings settings,
        bool captureDebugImages = true)
    {
        if (matBgrOrGray is null)
        {
            return new SurfaceCompareResult(def.Name, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        if (def is null || string.IsNullOrWhiteSpace(def.Name))
        {
            return new SurfaceCompareResult(string.Empty, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        var templateRoiTeach = def.TemplateRoi;
        var inspectRoiTeach = def.InspectRoi;

        if (templateRoiTeach.Width <= 0 || templateRoiTeach.Height <= 0)
        {
            templateRoiTeach = inspectRoiTeach;
        }

        if (inspectRoiTeach.Width <= 0 || inspectRoiTeach.Height <= 0)
        {
            inspectRoiTeach = templateRoiTeach;
        }

        if (templateRoiTeach.Width <= 0 || templateRoiTeach.Height <= 0 || inspectRoiTeach.Width <= 0 || inspectRoiTeach.Height <= 0)
        {
            return new SurfaceCompareResult(def.Name, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        if (string.IsNullOrWhiteSpace(def.TemplateImageFile) || !File.Exists(def.TemplateImageFile))
        {
            return new SurfaceCompareResult(def.Name, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        // Load template image (using RAM Cache).
        // Note: The template image file is already cropped from the tool's input image at teach time,
        // which means any upstream preprocessing has already been applied. Re-running the preprocessor
        // on templRaw is redundant and destructive (especially for range thresholding InRange).
        using var templRaw = GetCachedSurfaceCompareTemplate(def.TemplateImageFile);
        if (templRaw is null || templRaw.Empty())
        {
            return new SurfaceCompareResult(def.Name, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        // Extract and match template crop
        using var tplCrop = new Mat();
        if (templRaw.Width == templateRoiTeach.Width && templRaw.Height == templateRoiTeach.Height)
        {
            templRaw.CopyTo(tplCrop);
        }
        else if (templRaw.Width == inspectRoiTeach.Width && templRaw.Height == inspectRoiTeach.Height &&
                 templateRoiTeach.X >= inspectRoiTeach.X && templateRoiTeach.Y >= inspectRoiTeach.Y &&
                 templateRoiTeach.X + templateRoiTeach.Width <= inspectRoiTeach.X + inspectRoiTeach.Width &&
                 templateRoiTeach.Y + templateRoiTeach.Height <= inspectRoiTeach.Y + inspectRoiTeach.Height)
        {
            // Gracefully recover when template image was saved with InspectRoi dimensions
            int subX = templateRoiTeach.X - inspectRoiTeach.X;
            int subY = templateRoiTeach.Y - inspectRoiTeach.Y;
            using var subPatch = new Mat(templRaw, new Rect(subX, subY, templateRoiTeach.Width, templateRoiTeach.Height));
            subPatch.CopyTo(tplCrop);
        }
        else
        {
            Cv2.Resize(templRaw, tplCrop, new Size(templateRoiTeach.Width, templateRoiTeach.Height), 0, 0, InterpolationFlags.Area);
        }

        // We need to un-rotate the target image to match the teach template orientation.
        var trTeach = new Roi { X = templateRoiTeach.X, Y = templateRoiTeach.Y, Width = templateRoiTeach.Width, Height = templateRoiTeach.Height, Angle = templateRoiTeach.Angle };
        using var testCropRaw = ExtractStraightRoi(matBgrOrGray, trTeach, originTeach, originFound, angleDeg, out var centerFoundTpl);
        if (testCropRaw.Width <= 0 || testCropRaw.Height <= 0)
        {
            return new SurfaceCompareResult(def.Name, 0, 0.0, new List<SurfaceCompareDefect>(), false);
        }

        using var testCropGrayOwned = testCropRaw.Channels() == 1 ? null : testCropRaw.CvtColor(ColorConversionCodes.BGR2GRAY);
        Mat testCropGray = testCropGrayOwned ?? testCropRaw;

        // Apply any local preprocessing steps if needed (e.g. if matBgrOrGray was not preprocessed upstream)
        bool hasActiveSettings = settings != null && settings.HasAnyActiveFilter();

        using var testCrop = hasActiveSettings
            ? preprocessor.Run(testCropGray, settings!)
            : testCropGray.Clone();

        Rect? validCropRect = null;
        if (testCrop.Width != tplCrop.Width || testCrop.Height != tplCrop.Height)
        {
            int rx = (int)Math.Round(centerFoundTpl.X - templateRoiTeach.Width / 2.0);
            int ry = (int)Math.Round(centerFoundTpl.Y - templateRoiTeach.Height / 2.0);
            int dstX = Math.Max(0, -rx);
            int dstY = Math.Max(0, -ry);
            int copyW = Math.Min(testCrop.Width, Math.Max(0, tplCrop.Width - dstX));
            int copyH = Math.Min(testCrop.Height, Math.Max(0, tplCrop.Height - dstY));

            using var padded = tplCrop.Clone();
            if (copyW > 0 && copyH > 0)
            {
                using var srcRegion = new Mat(testCrop, new Rect(0, 0, copyW, copyH));
                using var dstRegion = new Mat(padded, new Rect(dstX, dstY, copyW, copyH));
                srcRegion.CopyTo(dstRegion);
                validCropRect = new Rect(dstX, dstY, copyW, copyH);
            }
            else
            {
                validCropRect = new Rect(0, 0, 0, 0);
            }
            padded.CopyTo(testCrop);
        }

        SurfaceCompareAlignResult alignResult = default;
        if (def.AutoAlign && def.AutoAlignMaxShiftPx > 0)
        {
            alignResult = SurfaceCompareAutoAligner.AlignInPlace(
                testCrop,
                tplCrop,
                def.AutoAlignMaxShiftPx,
                def.AutoAlignMaxAngleDeg,
                def.SubPixelAlign);
        }

        // Normalize lighting if enabled (adjust test crop mean & stddev toward template crop)
        if (def.NormalizeLighting)
        {
            Cv2.MeanStdDev(tplCrop, out Scalar tplMean, out Scalar tplStd);
            Cv2.MeanStdDev(testCrop, out Scalar testMean, out Scalar testStd);

            double stdT = tplStd.Val0;
            double stdC = testStd.Val0;
            if (stdC > 1.0)
            {
                double alpha = stdT > 1.0 ? Math.Clamp(stdT / stdC, 0.5, 2.0) : 1.0;
                double beta = tplMean.Val0 - alpha * testMean.Val0;
                testCrop.ConvertTo(testCrop, -1, alpha, beta);
            }
            else
            {
                double diff = tplMean.Val0 - testMean.Val0;
                testCrop.ConvertTo(testCrop, -1, 1.0, diff);
            }
        }

        using var bw = new Mat();
        var thr = Math.Clamp(def.DiffThreshold, 0, 255);

        void ApplySpatialEdgeToleranceBand(Mat targetBw, Mat referenceTpl, int edgeTolPx, int blurSpreadPx = 0)
        {
            if (edgeTolPx <= 0) return;
            var totalRadius = edgeTolPx + Math.Max(0, blurSpreadPx);
            using var edgeMap = new Mat();
            Cv2.Canny(referenceTpl, edgeMap, 50, 150);
            using var tolKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(totalRadius * 2 + 1, totalRadius * 2 + 1));
            using var edgeBand = new Mat();
            Cv2.Dilate(edgeMap, edgeBand, tolKernel);
            using var notBand = new Mat();
            Cv2.BitwiseNot(edgeBand, notBand);
            Cv2.BitwiseAnd(targetBw, notBand, targetBw);
        }

        if (def.Algorithm == SurfaceCompareAlgorithm.SSIM)
        {
            var winSize = Math.Clamp(def.SsimWindowSize > 0 ? def.SsimWindowSize : 7, 3, 21);
            if (winSize % 2 == 0) winSize += 1;

            using var img1Float = new Mat();
            using var img2Float = new Mat();
            testCrop.ConvertTo(img1Float, MatType.CV_32FC1);
            tplCrop.ConvertTo(img2Float, MatType.CV_32FC1);

            using var mu1 = new Mat();
            using var mu2 = new Mat();
            var kSize = new Size(winSize, winSize);
            Cv2.GaussianBlur(img1Float, mu1, kSize, 1.5);
            Cv2.GaussianBlur(img2Float, mu2, kSize, 1.5);

            using var mu1Sq = new Mat();
            using var mu2Sq = new Mat();
            using var mu1Mu2 = new Mat();
            Cv2.Multiply(mu1, mu1, mu1Sq);
            Cv2.Multiply(mu2, mu2, mu2Sq);
            Cv2.Multiply(mu1, mu2, mu1Mu2);

            using var sigma1Sq = new Mat();
            using var sigma2Sq = new Mat();
            using var sigma12 = new Mat();

            using var t1 = new Mat();
            using var t2 = new Mat();
            using var t3 = new Mat();
            Cv2.Multiply(img1Float, img1Float, t1);
            Cv2.GaussianBlur(t1, t1, kSize, 1.5);
            Cv2.Subtract(t1, mu1Sq, sigma1Sq);
            Cv2.Max(sigma1Sq, 0.0, sigma1Sq);

            Cv2.Multiply(img2Float, img2Float, t2);
            Cv2.GaussianBlur(t2, t2, kSize, 1.5);
            Cv2.Subtract(t2, mu2Sq, sigma2Sq);
            Cv2.Max(sigma2Sq, 0.0, sigma2Sq);

            Cv2.Multiply(img1Float, img2Float, t3);
            Cv2.GaussianBlur(t3, t3, kSize, 1.5);
            Cv2.Subtract(t3, mu1Mu2, sigma12);

            const double C1 = 6.5025, C2 = 58.5225;
            using var num1 = new Mat();
            using var num2 = new Mat();
            using var den1 = new Mat();
            using var den2 = new Mat();

            Cv2.AddWeighted(mu1Mu2, 2.0, mu1Mu2, 0, C1, num1);
            Cv2.AddWeighted(sigma12, 2.0, sigma12, 0, C2, num2);

            Cv2.AddWeighted(mu1Sq, 1.0, mu2Sq, 1.0, C1, den1);
            Cv2.AddWeighted(sigma1Sq, 1.0, sigma2Sq, 1.0, C2, den2);

            using var num = new Mat();
            using var den = new Mat();
            Cv2.Multiply(num1, num2, num);
            Cv2.Multiply(den1, den2, den);

            using var ssimMap = new Mat();
            Cv2.Divide(num, den, ssimMap);
            Cv2.Max(ssimMap, 0.0, ssimMap);
            Cv2.Min(ssimMap, 1.0, ssimMap);

            using var dissim = new Mat();
            using var ones = new Mat(ssimMap.Rows, ssimMap.Cols, MatType.CV_32FC1, Scalar.All(1.0));
            Cv2.Subtract(ones, ssimMap, dissim);
            Cv2.Multiply(dissim, Scalar.All(255.0), dissim);

            using var dissim8u = new Mat();
            dissim.ConvertTo(dissim8u, MatType.CV_8UC1);

            var ssimVal = def.SsimThreshold > 0 ? def.SsimThreshold : 0.85;
            var ssimThr = Math.Clamp((1.0 - ssimVal) * 255.0, 5.0, 250.0);
            Cv2.Threshold(dissim8u, bw, ssimThr, 255, ThresholdTypes.Binary);

            ApplySpatialEdgeToleranceBand(bw, tplCrop, def.EdgeTolerancePx, winSize / 2);
        }
        else if (def.Algorithm == SurfaceCompareAlgorithm.GradientAdaptive)
        {
            using var grad1X = new Mat();
            using var grad1Y = new Mat();
            using var grad2X = new Mat();
            using var grad2Y = new Mat();
            Cv2.Sobel(testCrop, grad1X, MatType.CV_16S, 1, 0);
            Cv2.Sobel(testCrop, grad1Y, MatType.CV_16S, 0, 1);
            Cv2.Sobel(tplCrop, grad2X, MatType.CV_16S, 1, 0);
            Cv2.Sobel(tplCrop, grad2Y, MatType.CV_16S, 0, 1);

            using var absGrad1X = new Mat();
            using var absGrad1Y = new Mat();
            using var absGrad2X = new Mat();
            using var absGrad2Y = new Mat();
            Cv2.ConvertScaleAbs(grad1X, absGrad1X);
            Cv2.ConvertScaleAbs(grad1Y, absGrad1Y);
            Cv2.ConvertScaleAbs(grad2X, absGrad2X);
            Cv2.ConvertScaleAbs(grad2Y, absGrad2Y);

            using var mag1 = new Mat();
            using var mag2 = new Mat();
            Cv2.AddWeighted(absGrad1X, 0.5, absGrad1Y, 0.5, 0, mag1);
            Cv2.AddWeighted(absGrad2X, 0.5, absGrad2Y, 0.5, 0, mag2);

            using var gradDiff = new Mat();
            Cv2.Absdiff(mag1, mag2, gradDiff);

            using var grayDiff = new Mat();
            Cv2.Absdiff(testCrop, tplCrop, grayDiff);

            using var combinedDiff = new Mat();
            var wGrad = Math.Clamp(def.GradientWeight > 0 ? def.GradientWeight : 0.5, 0.0, 1.0);
            Cv2.AddWeighted(grayDiff, 1.0 - wGrad, gradDiff, wGrad, 0, combinedDiff);

            Cv2.Threshold(combinedDiff, bw, thr, 255, ThresholdTypes.Binary);

            ApplySpatialEdgeToleranceBand(bw, tplCrop, def.EdgeTolerancePx);
        }
        else if (def.Algorithm == SurfaceCompareAlgorithm.EdgeCompare)
        {
            using var grad1X = new Mat();
            using var grad1Y = new Mat();
            using var grad2X = new Mat();
            using var grad2Y = new Mat();
            Cv2.Scharr(testCrop, grad1X, MatType.CV_16S, 1, 0);
            Cv2.Scharr(testCrop, grad1Y, MatType.CV_16S, 0, 1);
            Cv2.Scharr(tplCrop, grad2X, MatType.CV_16S, 1, 0);
            Cv2.Scharr(tplCrop, grad2Y, MatType.CV_16S, 0, 1);

            using var absGrad1X = new Mat();
            using var absGrad1Y = new Mat();
            using var absGrad2X = new Mat();
            using var absGrad2Y = new Mat();
            Cv2.ConvertScaleAbs(grad1X, absGrad1X);
            Cv2.ConvertScaleAbs(grad1Y, absGrad1Y);
            Cv2.ConvertScaleAbs(grad2X, absGrad2X);
            Cv2.ConvertScaleAbs(grad2Y, absGrad2Y);

            using var mag1 = new Mat();
            using var mag2 = new Mat();
            Cv2.AddWeighted(absGrad1X, 0.5, absGrad1Y, 0.5, 0, mag1);
            Cv2.AddWeighted(absGrad2X, 0.5, absGrad2Y, 0.5, 0, mag2);

            using var edgeDiff = new Mat();
            Cv2.Absdiff(mag1, mag2, edgeDiff);

            Cv2.Threshold(edgeDiff, bw, thr, 255, ThresholdTypes.Binary);

            ApplySpatialEdgeToleranceBand(bw, tplCrop, def.EdgeTolerancePx);
        }
        else
        {
            var edgeTol = Math.Max(0, def.EdgeTolerancePx);
            if (edgeTol > 0)
            {
                using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(edgeTol * 2 + 1, edgeTol * 2 + 1));
                using var maxImg = new Mat();
                using var minImg = new Mat();
                Cv2.MorphologyEx(tplCrop, maxImg, MorphTypes.Dilate, kernel);
                Cv2.MorphologyEx(tplCrop, minImg, MorphTypes.Erode, kernel);

                using var diffHigh = new Mat();
                using var diffLow = new Mat();
                Cv2.Subtract(testCrop, maxImg, diffHigh);
                Cv2.Subtract(minImg, testCrop, diffLow);

                using var defectRaw = new Mat();
                Cv2.BitwiseOr(diffHigh, diffLow, defectRaw);
                Cv2.Threshold(defectRaw, bw, thr, 255, ThresholdTypes.Binary);
            }
            else
            {
                using var diffGray = new Mat();
                Cv2.Absdiff(testCrop, tplCrop, diffGray);
                Cv2.Threshold(diffGray, bw, thr, 255, ThresholdTypes.Binary);
            }
        }

        // Zero out out-of-bounds areas and border regions replicated by AutoAlign WarpAffine (translation + rotation)
        SurfaceCompareAutoAligner.ApplyValidAndBorderMask(bw, validCropRect, alignResult);

        static Point[] RoiCornersInTemplateLocal(Roi subRoi, Roi tplRoi)
        {
            var subCenter = new Point2d(subRoi.X + subRoi.Width / 2.0, subRoi.Y + subRoi.Height / 2.0);
            var tplCx = tplRoi.X + tplRoi.Width / 2.0;
            var tplCy = tplRoi.Y + tplRoi.Height / 2.0;
            var tplCenter = new Point2d(tplCx, tplCy);

            var raw = new[]
            {
                new Point2d(subRoi.X, subRoi.Y),
                new Point2d(subRoi.X + subRoi.Width, subRoi.Y),
                new Point2d(subRoi.X + subRoi.Width, subRoi.Y + subRoi.Height),
                new Point2d(subRoi.X, subRoi.Y + subRoi.Height)
            };

            var pts = new Point[4];
            for (int c = 0; c < 4; c++)
            {
                var pWorld = Math.Abs(subRoi.Angle) > 1e-4 ? Rotate(raw[c], subCenter, subRoi.Angle) : raw[c];
                var pLocal = Math.Abs(tplRoi.Angle) > 1e-4 ? Rotate(pWorld, tplCenter, -tplRoi.Angle) : pWorld;
                pts[c] = new Point(
                    (int)Math.Round(pLocal.X - tplCx + tplRoi.Width / 2.0),
                    (int)Math.Round(pLocal.Y - tplCy + tplRoi.Height / 2.0));
            }
            return pts;
        }

        // Apply include/exclude multi-ROI mask (definitions are in teach space).
        var rois = def.Rois;
        if (rois is not null && rois.Count > 0)
        {
            using var mask = new Mat(bw.Rows, bw.Cols, MatType.CV_8UC1, Scalar.Black);

            var anyInclude = false;
            foreach (var rr0 in rois)
            {
                if (rr0 is null || rr0.Roi.Width <= 0 || rr0.Roi.Height <= 0)
                {
                    continue;
                }

                var ptsI = RoiCornersInTemplateLocal(rr0.Roi, templateRoiTeach);

                if (rr0.Mode == BlobRoiMode.Include)
                {
                    anyInclude = true;
                    Cv2.FillPoly(mask, new[] { ptsI }, Scalar.White);
                }
            }

            if (!anyInclude)
            {
                mask.SetTo(Scalar.White);
            }

            foreach (var rr0 in rois)
            {
                if (rr0 is null || rr0.Mode != BlobRoiMode.Exclude || rr0.Roi.Width <= 0 || rr0.Roi.Height <= 0)
                {
                    continue;
                }

                var ptsI = RoiCornersInTemplateLocal(rr0.Roi, templateRoiTeach);

                Cv2.FillPoly(mask, new[] { ptsI }, Scalar.Black);
            }

            Cv2.BitwiseAnd(bw, mask, bw);
        }
        else
        {
            // If no sub-ROIs are defined, default to masking with the TemplateRoi transformed.
            using var mask = new Mat(bw.Rows, bw.Cols, MatType.CV_8UC1, Scalar.Black);
            var tr0 = def.TemplateRoi;
            if (tr0.Width <= 0 || tr0.Height <= 0) tr0 = def.InspectRoi;

            var ptsI = RoiCornersInTemplateLocal(tr0, templateRoiTeach);
            
            Cv2.FillPoly(mask, new[] { ptsI }, Scalar.White);
            Cv2.BitwiseAnd(bw, mask, bw);
        }

        // Capture debug previews (Raw Diff) — bỏ qua khi chạy liên tục để tiết kiệm chi phí encode PNG
        byte[]? imgBin = null;
        if (captureDebugImages)
        {
            try { Cv2.ImEncode(".png", bw, out imgBin); } catch { }
        }

        var k = Math.Max(1, def.MorphKernel);
        if (k % 2 == 0) k += 1;
        if (k >= 3)
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k));
            Cv2.MorphologyEx(bw, bw, MorphTypes.Close, kernel);
            Cv2.MorphologyEx(bw, bw, MorphTypes.Open, kernel);
        }

        var minArea = Math.Max(0, def.MinBlobArea);
        var maxArea = def.MaxBlobArea > 0 ? Math.Max(minArea, def.MaxBlobArea) : int.MaxValue;

        var defects = new List<SurfaceCompareDefect>();
        double maxFoundArea = 0.0;

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var nLabels = Cv2.ConnectedComponentsWithStats(
            bw,
            labels,
            stats,
            centroids,
            PixelConnectivity.Connectivity8,
            MatType.CV_32S);

        for (var i = 1; i < nLabels; i++)
        {
            var left = stats.Get<int>(i, (int)ConnectedComponentsTypes.Left);
            var top = stats.Get<int>(i, (int)ConnectedComponentsTypes.Top);
            var width = stats.Get<int>(i, (int)ConnectedComponentsTypes.Width);
            var height = stats.Get<int>(i, (int)ConnectedComponentsTypes.Height);
            var areaPx = stats.Get<int>(i, (int)ConnectedComponentsTypes.Area);

            // Track max area found before filtering (for debug/tuning)
            if (areaPx > maxFoundArea) maxFoundArea = areaPx;

            if (areaPx < minArea || areaPx > maxArea)
            {
                continue;
            }

            var cx = centroids.Get<double>(i, 0);
            var cy = centroids.Get<double>(i, 1);

            // Map local coordinates from straight patch back to global found image
            // (compensating AutoAlign rigid 2D transform (dx, dy, dAngle) and TemplateRoi's own angle)
            double totalAngleDeg = angleDeg + templateRoiTeach.Angle;
            double defectGlobalAngleDeg = totalAngleDeg + (alignResult.Applied ? alignResult.AngleDeg : 0.0);
            var localCenterInTest = alignResult.Applied
                ? alignResult.MapAlignedPointToSource(new Point2d(left + width / 2.0, top + height / 2.0), templateRoiTeach.Width, templateRoiTeach.Height)
                : new Point2d(left + width / 2.0, top + height / 2.0);
            var globalCenterForRect = MapToGlobal(localCenterInTest, templateRoiTeach.Width, templateRoiTeach.Height, centerFoundTpl, totalAngleDeg);
            
            var fullRect = new Rect((int)Math.Round(globalCenterForRect.X - width / 2.0), (int)Math.Round(globalCenterForRect.Y - height / 2.0), width, height);
            var localCentroidInTest = alignResult.Applied
                ? alignResult.MapAlignedPointToSource(new Point2d(cx, cy), templateRoiTeach.Width, templateRoiTeach.Height)
                : new Point2d(cx, cy);
            var centroid = MapToGlobal(localCentroidInTest, templateRoiTeach.Width, templateRoiTeach.Height, centerFoundTpl, totalAngleDeg);

            defects.Add(new SurfaceCompareDefect(fullRect, defectGlobalAngleDeg, centroid, areaPx));
        }

        var pass = defects.Count >= def.MinCount && defects.Count <= def.MaxCount;

        // Capture debug previews if needed (for troubleshooting)
        byte[]? imgTpl = null;
        byte[]? imgCur = null;
        byte[]? imgDif = null;
        if (captureDebugImages)
        {
            try
            {
                Cv2.ImEncode(".png", tplCrop, out imgTpl);
                Cv2.ImEncode(".png", testCrop, out imgCur);
                Cv2.ImEncode(".png", bw, out imgDif);      // Resulting diff after morphology
            }
            catch { /* Ignore encoding errors */ }
        }

        return new SurfaceCompareResult(def.Name, defects.Count, maxFoundArea, defects, pass, imgTpl, imgCur, imgBin, imgDif);
    }

}
