using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionInspectionApp.Application;

public readonly record struct SurfaceCompareAlignResult(
    bool Applied,
    double Dx,
    double Dy,
    double AngleDeg,
    double MatchScore)
{
    public bool HasTransform => Applied && (Math.Abs(Dx) > 1e-3 || Math.Abs(Dy) > 1e-3 || Math.Abs(AngleDeg) > 1e-3);

    public Mat BuildWarpMatrix(int width, int height)
    {
        var center = new Point2f(width / 2.0f, height / 2.0f);
        var m = Cv2.GetRotationMatrix2D(center, AngleDeg, 1.0);
        m.Set(0, 2, m.Get<double>(0, 2) - Dx);
        m.Set(1, 2, m.Get<double>(1, 2) - Dy);
        return m;
    }

    public Point2d MapAlignedPointToSource(Point2d ptAligned, int width, int height)
    {
        var shifted = new Point2d(ptAligned.X + Dx, ptAligned.Y + Dy);
        if (Math.Abs(AngleDeg) <= 1e-6)
        {
            return shifted;
        }

        double cx = width / 2.0;
        double cy = height / 2.0;
        double rad = AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = shifted.X - cx;
        double dy = shifted.Y - cy;
        return new Point2d(
            cx + dx * cos - dy * sin,
            cy + dx * sin + dy * cos);
    }
}

/// <summary>
/// Căn chỉnh cục bộ 2D (tịnh tiến dx, dy và tùy chọn bù góc xoay dAngle) cho SurfaceCompare.
/// - Khi maxAngleDeg == 0: chạy nhánh dịch chuyển thuần tốc độ cao tương thích ngược 100%.
/// - Khi maxAngleDeg > 0: quét góc thô → tinh trên ảnh thu nhỏ + nội suy parabol góc,
///   sau đó tinh chỉnh dịch chuyển ở độ phân giải gốc và WarpAffine gộp đúng 1 lần (tránh làm mờ kép).
/// </summary>
public static class SurfaceCompareAutoAligner
{
    private const double ConfidenceGuardMaxSqDiff = 0.45;
    private const int CoarseMaxDimPx = 320;

    public static SurfaceCompareAlignResult AlignInPlace(
        Mat testCrop,
        Mat tplCrop,
        int maxShiftPx,
        double maxAngleDeg,
        bool subPixelAlign)
    {
        if (testCrop is null || tplCrop is null || testCrop.Empty() || tplCrop.Empty())
        {
            return default;
        }

        if (testCrop.Width != tplCrop.Width || testCrop.Height != tplCrop.Height)
        {
            return default;
        }

        int shift = Math.Clamp(maxShiftPx, 1, 30);
        if (testCrop.Width <= shift * 2 || testCrop.Height <= shift * 2)
        {
            return default;
        }

        double clampedMaxAngle = Math.Clamp(maxAngleDeg, 0.0, 15.0);
        if (clampedMaxAngle <= 1e-4)
        {
            return AlignTranslationOnlyInPlace(testCrop, tplCrop, shift, subPixelAlign);
        }

        return AlignRigid2DInPlace(testCrop, tplCrop, shift, clampedMaxAngle, subPixelAlign);
    }

    public static void ApplyValidAndBorderMask(
        Mat bw,
        Rect? validCropRect,
        in SurfaceCompareAlignResult alignResult)
    {
        if (bw is null || bw.Empty())
        {
            return;
        }

        int w = bw.Cols;
        int h = bw.Rows;

        if (alignResult.Applied && Math.Abs(alignResult.AngleDeg) > 1e-3)
        {
            using var srcValid = validCropRect.HasValue
                ? new Mat(h, w, MatType.CV_8UC1, Scalar.Black)
                : new Mat(h, w, MatType.CV_8UC1, Scalar.White);

            if (validCropRect.HasValue)
            {
                var vr = validCropRect.Value.Intersect(new Rect(0, 0, w, h));
                if (vr.Width > 0 && vr.Height > 0)
                {
                    using var subValid = new Mat(srcValid, vr);
                    subValid.SetTo(Scalar.White);
                }
            }

            using var warpM = alignResult.BuildWarpMatrix(w, h);
            using var warpedValid = new Mat();
            Cv2.WarpAffine(
                srcValid,
                warpedValid,
                warpM,
                new Size(w, h),
                InterpolationFlags.Nearest,
                BorderTypes.Constant,
                Scalar.Black);

            // Erode 1px to eliminate linear-interpolation border bleed at tilted edges
            using var erodeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.Erode(warpedValid, warpedValid, erodeKernel);
            Cv2.BitwiseAnd(bw, warpedValid, bw);
            return;
        }

        // Translation-only (or unaligned) fast path
        if (validCropRect.HasValue)
        {
            using var validMask = new Mat(h, w, MatType.CV_8UC1, Scalar.Black);
            var vr = validCropRect.Value.Intersect(new Rect(0, 0, w, h));
            if (vr.Width > 0 && vr.Height > 0)
            {
                using var subValid = new Mat(validMask, vr);
                subValid.SetTo(Scalar.White);
            }
            Cv2.BitwiseAnd(bw, validMask, bw);
        }

        if (!alignResult.Applied)
        {
            return;
        }

        double alignDx = alignResult.Dx;
        double alignDy = alignResult.Dy;
        if (Math.Abs(alignDx) > 1e-3 || Math.Abs(alignDy) > 1e-3)
        {
            if (alignDx > 1e-3)
            {
                int padX = Math.Min(w, (int)Math.Ceiling(alignDx));
                if (padX > 0)
                {
                    using var strip = new Mat(bw, new Rect(w - padX, 0, padX, h));
                    strip.SetTo(Scalar.Black);
                }
            }
            else if (alignDx < -1e-3)
            {
                int padX = Math.Min(w, (int)Math.Ceiling(-alignDx));
                if (padX > 0)
                {
                    using var strip = new Mat(bw, new Rect(0, 0, padX, h));
                    strip.SetTo(Scalar.Black);
                }
            }

            if (alignDy > 1e-3)
            {
                int padY = Math.Min(h, (int)Math.Ceiling(alignDy));
                if (padY > 0)
                {
                    using var strip = new Mat(bw, new Rect(0, h - padY, w, padY));
                    strip.SetTo(Scalar.Black);
                }
            }
            else if (alignDy < -1e-3)
            {
                int padY = Math.Min(h, (int)Math.Ceiling(-alignDy));
                if (padY > 0)
                {
                    using var strip = new Mat(bw, new Rect(0, 0, w, padY));
                    strip.SetTo(Scalar.Black);
                }
            }
        }
    }

    private static SurfaceCompareAlignResult AlignTranslationOnlyInPlace(
        Mat testCrop,
        Mat tplCrop,
        int shift,
        bool subPixelAlign)
    {
        var innerRect = new Rect(shift, shift, tplCrop.Width - shift * 2, tplCrop.Height - shift * 2);
        using var tplInner = new Mat(tplCrop, innerRect);
        using var matchRes = new Mat();
        Cv2.MatchTemplate(testCrop, tplInner, matchRes, TemplateMatchModes.SqDiffNormed);
        Cv2.MinMaxLoc(matchRes, out double minVal, out _, out Point minLoc, out _);

        if (minVal > ConfidenceGuardMaxSqDiff)
        {
            return new SurfaceCompareAlignResult(false, 0.0, 0.0, 0.0, minVal);
        }

        ComputeSubPixelOffset(matchRes, minLoc, shift, subPixelAlign, out double dx, out double dy);
        if (Math.Abs(dx) > 1e-3 || Math.Abs(dy) > 1e-3)
        {
            using var m = new Mat(2, 3, MatType.CV_32FC1);
            m.Set(0, 0, 1.0f); m.Set(0, 1, 0.0f); m.Set(0, 2, (float)-dx);
            m.Set(1, 0, 0.0f); m.Set(1, 1, 1.0f); m.Set(1, 2, (float)-dy);
            using var alignedTest = new Mat();
            Cv2.WarpAffine(testCrop, alignedTest, m, testCrop.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            alignedTest.CopyTo(testCrop);
            return new SurfaceCompareAlignResult(true, dx, dy, 0.0, minVal);
        }

        return new SurfaceCompareAlignResult(false, 0.0, 0.0, 0.0, minVal);
    }

    private static SurfaceCompareAlignResult AlignRigid2DInPlace(
        Mat testCrop,
        Mat tplCrop,
        int shift,
        double maxAngleDeg,
        bool subPixelAlign)
    {
        int w = testCrop.Width;
        int h = testCrop.Height;

        int maxDim = Math.Max(w, h);
        double scale = maxDim > CoarseMaxDimPx ? Math.Max(0.25, (double)CoarseMaxDimPx / maxDim) : 1.0;
        int scaledW = (int)Math.Round(w * scale);
        int scaledH = (int)Math.Round(h * scale);
        if (scaledW < 24 || scaledH < 24)
        {
            scale = 1.0;
            scaledW = w;
            scaledH = h;
        }

        using var testSmallOwned = scale < 0.99 ? new Mat() : null;
        using var tplSmallOwned = scale < 0.99 ? new Mat() : null;
        if (testSmallOwned != null && tplSmallOwned != null)
        {
            Cv2.Resize(testCrop, testSmallOwned, new Size(scaledW, scaledH), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(tplCrop, tplSmallOwned, new Size(scaledW, scaledH), 0, 0, InterpolationFlags.Area);
        }

        Mat testS = testSmallOwned ?? testCrop;
        Mat tplS = tplSmallOwned ?? tplCrop;

        int maxAllowedShiftS = Math.Max(1, Math.Min(tplS.Width, tplS.Height) / 3);
        int shiftS = Math.Clamp((int)Math.Ceiling(shift * scale), 1, maxAllowedShiftS);
        if (tplS.Width <= shiftS * 2 + 4 || tplS.Height <= shiftS * 2 + 4)
        {
            return AlignTranslationOnlyInPlace(testCrop, tplCrop, shift, subPixelAlign);
        }

        using var tplInnerS = new Mat(tplS, new Rect(shiftS, shiftS, tplS.Width - shiftS * 2, tplS.Height - shiftS * 2));
        var centerS = new Point2f(testS.Width / 2.0f, testS.Height / 2.0f);

        // Stage 1: Coarse angle sweep (centered on 0.0°)
        double coarseStep = Math.Clamp(maxAngleDeg / 4.0, 0.4, 1.5);
        var coarseAngles = BuildSymmetricAngleGrid(maxAngleDeg, coarseStep);

        double bestCoarseScore = double.MaxValue;
        double bestCoarseAngle = 0.0;
        using var rotBufS = new Mat();
        using var resBufS = new Mat();

        foreach (double a in coarseAngles)
        {
            double score = EvaluateAngleScore(testS, tplInnerS, centerS, a, rotBufS, resBufS);
            if (score < bestCoarseScore)
            {
                bestCoarseScore = score;
                bestCoarseAngle = a;
            }
        }

        if (bestCoarseScore > ConfidenceGuardMaxSqDiff)
        {
            return new SurfaceCompareAlignResult(false, 0.0, 0.0, 0.0, bestCoarseScore);
        }

        // Stage 2: Fine angle sweep around best coarse angle + parabolic sub-angle interpolation
        double fineStep = Math.Clamp(coarseStep / 5.0, 0.1, 0.25);
        double fineMin = Math.Max(-maxAngleDeg, bestCoarseAngle - coarseStep);
        double fineMax = Math.Min(maxAngleDeg, bestCoarseAngle + coarseStep);

        var fineSamples = new List<(double Angle, double Score)>();
        int steps = Math.Max(2, (int)Math.Round((fineMax - fineMin) / fineStep));
        double actualStep = (fineMax - fineMin) / steps;
        int bestFineIdx = 0;
        double bestFineScore = double.MaxValue;

        for (int i = 0; i <= steps; i++)
        {
            double a = fineMin + i * actualStep;
            double score = EvaluateAngleScore(testS, tplInnerS, centerS, a, rotBufS, resBufS);
            fineSamples.Add((a, score));
            if (score < bestFineScore)
            {
                bestFineScore = score;
                bestFineIdx = i;
            }
        }

        double refinedAngle = fineSamples[bestFineIdx].Angle;
        if (bestFineIdx > 0 && bestFineIdx < fineSamples.Count - 1)
        {
            double v0 = fineSamples[bestFineIdx - 1].Score;
            double v1 = fineSamples[bestFineIdx].Score;
            double v2 = fineSamples[bestFineIdx + 1].Score;
            double denom = 2.0 * (v0 - 2.0 * v1 + v2);
            if (denom > 1e-7)
            {
                double delta = Math.Clamp((v0 - v2) / denom, -0.5, 0.5);
                refinedAngle = Math.Clamp(refinedAngle + delta * actualStep, -maxAngleDeg, maxAngleDeg);
            }
        }

        // Snap negligible angles to 0° to avoid needless rotation resampling
        if (Math.Abs(refinedAngle) < 0.03)
        {
            refinedAngle = 0.0;
        }

        // Stage 3: Full-resolution translation alignment at refinedAngle, then single combined WarpAffine
        using var rotFullOwned = Math.Abs(refinedAngle) > 1e-4 ? new Mat() : null;
        Mat evalFull = testCrop;
        if (rotFullOwned != null)
        {
            using var rotM = Cv2.GetRotationMatrix2D(new Point2f(w / 2.0f, h / 2.0f), refinedAngle, 1.0);
            Cv2.WarpAffine(testCrop, rotFullOwned, rotM, testCrop.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            evalFull = rotFullOwned;
        }

        using var tplInnerFull = new Mat(tplCrop, new Rect(shift, shift, w - shift * 2, h - shift * 2));
        using var matchResFull = new Mat();
        Cv2.MatchTemplate(evalFull, tplInnerFull, matchResFull, TemplateMatchModes.SqDiffNormed);
        Cv2.MinMaxLoc(matchResFull, out double minValFull, out _, out Point minLocFull, out _);

        if (minValFull > ConfidenceGuardMaxSqDiff)
        {
            return new SurfaceCompareAlignResult(false, 0.0, 0.0, 0.0, minValFull);
        }

        ComputeSubPixelOffset(matchResFull, minLocFull, shift, subPixelAlign, out double dx, out double dy);

        if (Math.Abs(dx) > 1e-3 || Math.Abs(dy) > 1e-3 || Math.Abs(refinedAngle) > 1e-3)
        {
            var result = new SurfaceCompareAlignResult(true, dx, dy, refinedAngle, minValFull);
            using var combinedM = result.BuildWarpMatrix(w, h);
            using var alignedTest = new Mat();
            Cv2.WarpAffine(testCrop, alignedTest, combinedM, testCrop.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            alignedTest.CopyTo(testCrop);
            return result;
        }

        return new SurfaceCompareAlignResult(false, 0.0, 0.0, 0.0, minValFull);
    }

    private static List<double> BuildSymmetricAngleGrid(double maxAngleDeg, double stepDeg)
    {
        var list = new List<double> { 0.0 };
        double a = stepDeg;
        while (a < maxAngleDeg - 1e-5)
        {
            list.Add(a);
            list.Add(-a);
            a += stepDeg;
        }
        list.Add(maxAngleDeg);
        list.Add(-maxAngleDeg);
        list.Sort();
        return list;
    }

    private static double EvaluateAngleScore(
        Mat testS,
        Mat tplInnerS,
        Point2f centerS,
        double angleDeg,
        Mat rotBuf,
        Mat resBuf)
    {
        Mat srcForMatch;
        if (Math.Abs(angleDeg) < 1e-5)
        {
            srcForMatch = testS;
        }
        else
        {
            using var m = Cv2.GetRotationMatrix2D(centerS, angleDeg, 1.0);
            Cv2.WarpAffine(testS, rotBuf, m, testS.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            srcForMatch = rotBuf;
        }

        Cv2.MatchTemplate(srcForMatch, tplInnerS, resBuf, TemplateMatchModes.SqDiffNormed);
        Cv2.MinMaxLoc(resBuf, out double minVal, out _, out _, out _);
        return minVal;
    }

    private static void ComputeSubPixelOffset(
        Mat matchRes,
        Point minLoc,
        int shift,
        bool subPixelAlign,
        out double dx,
        out double dy)
    {
        double subX = minLoc.X;
        double subY = minLoc.Y;

        if (subPixelAlign && minLoc.X > 0 && minLoc.X < matchRes.Cols - 1)
        {
            float v0 = matchRes.At<float>(minLoc.Y, minLoc.X - 1);
            float v1 = matchRes.At<float>(minLoc.Y, minLoc.X);
            float v2 = matchRes.At<float>(minLoc.Y, minLoc.X + 1);
            float denom = 2.0f * (v0 - 2.0f * v1 + v2);
            if (Math.Abs(denom) > 1e-6f)
            {
                float delta = (v0 - v2) / denom;
                if (Math.Abs(delta) <= 0.75f) subX += delta;
            }
        }

        if (subPixelAlign && minLoc.Y > 0 && minLoc.Y < matchRes.Rows - 1)
        {
            float v0 = matchRes.At<float>(minLoc.Y - 1, minLoc.X);
            float v1 = matchRes.At<float>(minLoc.Y, minLoc.X);
            float v2 = matchRes.At<float>(minLoc.Y + 1, minLoc.X);
            float denom = 2.0f * (v0 - 2.0f * v1 + v2);
            if (Math.Abs(denom) > 1e-6f)
            {
                float delta = (v0 - v2) / denom;
                if (Math.Abs(delta) <= 0.75f) subY += delta;
            }
        }

        dx = subX - shift;
        dy = subY - shift;
    }
}
