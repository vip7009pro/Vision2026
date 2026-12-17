using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionInspectionApp.Application;

public readonly record struct ContourCompareAlignResult(
    bool Applied,
    double Dx,
    double Dy,
    double AngleDeg,
    double MatchScore,
    double M00,
    double M01,
    double M02,
    double M10,
    double M11,
    double M12)
{
    public Point2d MapAlignedToSearch(Point2d ptAligned)
    {
        if (!Applied)
        {
            return new Point2d(ptAligned.X + M02, ptAligned.Y + M12);
        }

        double u = ptAligned.X - M02;
        double v = ptAligned.Y - M12;
        return new Point2d(M00 * u + M10 * v, M01 * u + M11 * v);
    }
}

/// <summary>
/// Hỗ trợ căn chỉnh Rigid 2D (tịnh tiến dx, dy + bù xoay dAngle + SubPixel) cho ContourCompare,
/// tính khoảng cách DistanceTransform có clamp biên ROI (tránh nhảy giả 999px)
/// và dựng bộ 4 ảnh debug trực quan (Template, Current, Edges, Overlay).
/// </summary>
public static class ContourCompareAutoAligner
{
    private const int CoarseMaxDimPx = 240;

    public static Mat ExtractAndAlignTestCrop(
        Mat searchCropPad,
        Mat templCrop,
        bool autoAlign,
        int maxShiftPx,
        double maxAngleDeg,
        bool subPixelAlign,
        bool restrictToShiftWindow,
        out ContourCompareAlignResult alignResult)
    {
        alignResult = default;
        if (searchCropPad is null || templCrop is null || searchCropPad.Empty() || templCrop.Empty())
        {
            return new Mat();
        }

        if (searchCropPad.Width < templCrop.Width || searchCropPad.Height < templCrop.Height)
        {
            var fallbackRect = new Rect(
                Math.Max(0, (searchCropPad.Width - templCrop.Width) / 2),
                Math.Max(0, (searchCropPad.Height - templCrop.Height) / 2),
                templCrop.Width,
                templCrop.Height).Intersect(new Rect(0, 0, searchCropPad.Width, searchCropPad.Height));

            if (fallbackRect.Width <= 0 || fallbackRect.Height <= 0)
            {
                return new Mat();
            }

            alignResult = new ContourCompareAlignResult(
                Applied: false,
                Dx: 0.0,
                Dy: 0.0,
                AngleDeg: 0.0,
                MatchScore: 0.0,
                M00: 1.0, M01: 0.0, M02: -fallbackRect.X,
                M10: 0.0, M11: 1.0, M12: -fallbackRect.Y);
            // Note: when Applied=false, MapAlignedToSearch adds M02/M12, so store positive offset:
            alignResult = alignResult with { M02 = fallbackRect.X, M12 = fallbackRect.Y };
            return new Mat(searchCropPad, fallbackRect).Clone();
        }

        double clampedAngle = autoAlign ? Math.Clamp(maxAngleDeg, 0.0, 180.0) : 0.0;
        int clampedShift = Math.Clamp(maxShiftPx, 1, 100);

        if (!autoAlign || clampedAngle <= 1e-4)
        {
            return ExtractTranslationOnly(
                searchCropPad,
                templCrop,
                autoAlign,
                clampedShift,
                subPixelAlign && autoAlign,
                restrictToShiftWindow && autoAlign,
                out alignResult);
        }

        return ExtractRigid2D(
            searchCropPad,
            templCrop,
            clampedShift,
            clampedAngle,
            subPixelAlign,
            restrictToShiftWindow,
            out alignResult);
    }

    private static Mat ExtractTranslationOnly(
        Mat searchCropPad,
        Mat templCrop,
        bool autoAlign,
        int shiftPx,
        bool subPixelAlign,
        bool restrictToShiftWindow,
        out ContourCompareAlignResult alignResult)
    {
        using var matchRes = new Mat();
        Cv2.MatchTemplate(searchCropPad, templCrop, matchRes, TemplateMatchModes.CCoeffNormed);

        Point maxLoc;
        double maxScore;
        if (restrictToShiftWindow)
        {
            FindBestInShiftWindow(matchRes, searchCropPad.Size(), templCrop.Size(), shiftPx, out maxLoc, out maxScore);
        }
        else
        {
            Cv2.MinMaxLoc(matchRes, out _, out maxScore, out _, out maxLoc);
        }

        double expectedX = (searchCropPad.Width - templCrop.Width) / 2.0;
        double expectedY = (searchCropPad.Height - templCrop.Height) / 2.0;

        if (subPixelAlign && maxScore < 0.999)
        {
            ComputeSubPixelPeak(matchRes, maxLoc, out double subX, out double subY);
            double dx = subX - expectedX;
            double dy = subY - expectedY;

            using var warpM = new Mat(2, 3, MatType.CV_64FC1);
            warpM.Set(0, 0, 1.0); warpM.Set(0, 1, 0.0); warpM.Set(0, 2, -subX);
            warpM.Set(1, 0, 0.0); warpM.Set(1, 1, 1.0); warpM.Set(1, 2, -subY);

            var aligned = new Mat();
            Cv2.WarpAffine(searchCropPad, aligned, warpM, templCrop.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);

            alignResult = new ContourCompareAlignResult(
                Applied: true,
                Dx: dx,
                Dy: dy,
                AngleDeg: 0.0,
                MatchScore: maxScore,
                M00: 1.0, M01: 0.0, M02: -subX,
                M10: 0.0, M11: 1.0, M12: -subY);
            return aligned;
        }

        var rect = new Rect(maxLoc.X, maxLoc.Y, templCrop.Width, templCrop.Height)
            .Intersect(new Rect(0, 0, searchCropPad.Width, searchCropPad.Height));

        alignResult = new ContourCompareAlignResult(
            Applied: true,
            Dx: rect.X - expectedX,
            Dy: rect.Y - expectedY,
            AngleDeg: 0.0,
            MatchScore: maxScore,
            M00: 1.0, M01: 0.0, M02: -rect.X,
            M10: 0.0, M11: 1.0, M12: -rect.Y);
        return new Mat(searchCropPad, rect).Clone();
    }

    private static Mat ExtractRigid2D(
        Mat searchCropPad,
        Mat templCrop,
        int shiftPx,
        double maxAngleDeg,
        bool subPixelAlign,
        bool restrictToShiftWindow,
        out ContourCompareAlignResult alignResult)
    {
        int sw = searchCropPad.Width;
        int sh = searchCropPad.Height;
        int tw = templCrop.Width;
        int th = templCrop.Height;

        int maxDim = Math.Max(sw, sh);
        double scale = maxDim > CoarseMaxDimPx ? Math.Max(0.2, (double)CoarseMaxDimPx / maxDim) : 1.0;
        int smallSw = Math.Max(16, (int)Math.Round(sw * scale));
        int smallSh = Math.Max(16, (int)Math.Round(sh * scale));
        int smallTw = Math.Max(8, (int)Math.Round(tw * scale));
        int smallTh = Math.Max(8, (int)Math.Round(th * scale));

        if (smallSw < smallTw || smallSh < smallTh || smallTw < 12 || smallTh < 12)
        {
            scale = 1.0;
            smallSw = sw;
            smallSh = sh;
            smallTw = tw;
            smallTh = th;
        }

        using var searchSmallOwned = scale < 0.99 ? new Mat() : null;
        using var tplSmallOwned = scale < 0.99 ? new Mat() : null;
        if (searchSmallOwned is not null && tplSmallOwned is not null)
        {
            Cv2.Resize(searchCropPad, searchSmallOwned, new Size(smallSw, smallSh), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(templCrop, tplSmallOwned, new Size(smallTw, smallTh), 0, 0, InterpolationFlags.Area);
        }

        Mat searchS = searchSmallOwned ?? searchCropPad;
        Mat tplS = tplSmallOwned ?? templCrop;
        var centerS = new Point2f(searchS.Width / 2.0f, searchS.Height / 2.0f);
        int shiftS = Math.Max(1, (int)Math.Ceiling(shiftPx * scale));

        double coarseStep = maxAngleDeg <= 15.0 ? 1.0 : (maxAngleDeg <= 45.0 ? 2.0 : 4.0);
        var coarseAngles = BuildSymmetricAngleGrid(maxAngleDeg, coarseStep);

        double bestCoarseAngle = 0.0;
        double bestCoarseScore = double.NegativeInfinity;
        using var rotBufS = new Mat();
        using var resBufS = new Mat();

        foreach (double a in coarseAngles)
        {
            double score = EvaluateAngleScore(searchS, tplS, centerS, a, restrictToShiftWindow, shiftS, rotBufS, resBufS);
            if (score > bestCoarseScore)
            {
                bestCoarseScore = score;
                bestCoarseAngle = a;
            }
        }

        // Stage 2: Fine sweep around bestCoarseAngle + parabolic angle refinement
        double fineStep = Math.Clamp(coarseStep / 5.0, 0.15, 0.5);
        double fineMin = Math.Max(-maxAngleDeg, bestCoarseAngle - coarseStep);
        double fineMax = Math.Min(maxAngleDeg, bestCoarseAngle + coarseStep);
        int steps = Math.Max(2, (int)Math.Round((fineMax - fineMin) / fineStep));
        double actualStep = (fineMax - fineMin) / steps;

        var fineSamples = new List<(double Angle, double Score)>(steps + 1);
        int bestFineIdx = 0;
        double bestFineScore = double.NegativeInfinity;

        for (int i = 0; i <= steps; i++)
        {
            double a = fineMin + i * actualStep;
            double score = EvaluateAngleScore(searchS, tplS, centerS, a, restrictToShiftWindow, shiftS, rotBufS, resBufS);
            fineSamples.Add((a, score));
            if (score > bestFineScore)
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
            if (Math.Abs(denom) > 1e-7 && denom < 0)
            {
                double delta = Math.Clamp((v0 - v2) / denom, -0.5, 0.5);
                refinedAngle = Math.Clamp(refinedAngle + delta * actualStep, -maxAngleDeg, maxAngleDeg);
            }
        }

        if (Math.Abs(refinedAngle) < 0.03)
        {
            refinedAngle = 0.0;
        }

        // Stage 3: Full-res match + optional fine angle check + single combined WarpAffine
        var centerFull = new Point2f(sw / 2.0f, sh / 2.0f);
        if (subPixelAlign && Math.Max(sw, sh) <= 800 && Math.Abs(refinedAngle) > 1e-4)
        {
            double bestFullAngle = refinedAngle;
            double bestFullA = double.NegativeInfinity;
            using var rotTmp = new Mat();
            using var resTmp = new Mat();
            for (int k = -1; k <= 1; k++)
            {
                double candA = Math.Clamp(refinedAngle + k * 0.15, -maxAngleDeg, maxAngleDeg);
                double sVal = EvaluateAngleScore(searchCropPad, templCrop, centerFull, candA, restrictToShiftWindow, shiftPx, rotTmp, resTmp);
                if (sVal > bestFullA)
                {
                    bestFullA = sVal;
                    bestFullAngle = candA;
                }
            }
            refinedAngle = bestFullAngle;
            if (Math.Abs(refinedAngle) < 0.03)
            {
                refinedAngle = 0.0;
            }
        }

        using var rotFullOwned = Math.Abs(refinedAngle) > 1e-4 ? new Mat() : null;
        Mat evalFull = searchCropPad;
        if (rotFullOwned is not null)
        {
            using var rM = Cv2.GetRotationMatrix2D(centerFull, refinedAngle, 1.0);
            Cv2.WarpAffine(searchCropPad, rotFullOwned, rM, searchCropPad.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            evalFull = rotFullOwned;
        }

        using var matchResFull = new Mat();
        Cv2.MatchTemplate(evalFull, templCrop, matchResFull, TemplateMatchModes.CCoeffNormed);

        Point maxLoc;
        double maxScore;
        if (restrictToShiftWindow)
        {
            FindBestInShiftWindow(matchResFull, searchCropPad.Size(), templCrop.Size(), shiftPx, out maxLoc, out maxScore);
        }
        else
        {
            Cv2.MinMaxLoc(matchResFull, out _, out maxScore, out _, out maxLoc);
        }

        double subX = maxLoc.X;
        double subY = maxLoc.Y;
        if (subPixelAlign && maxScore < 0.999)
        {
            ComputeSubPixelPeak(matchResFull, maxLoc, out subX, out subY);
        }

        double expectedX = (sw - tw) / 2.0;
        double expectedY = (sh - th) / 2.0;

        using var combinedM = Cv2.GetRotationMatrix2D(centerFull, refinedAngle, 1.0);
        combinedM.Set(0, 2, combinedM.Get<double>(0, 2) - subX);
        combinedM.Set(1, 2, combinedM.Get<double>(1, 2) - subY);

        var alignedOut = new Mat();
        Cv2.WarpAffine(searchCropPad, alignedOut, combinedM, templCrop.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);

        alignResult = new ContourCompareAlignResult(
            Applied: true,
            Dx: subX - expectedX,
            Dy: subY - expectedY,
            AngleDeg: refinedAngle,
            MatchScore: maxScore,
            M00: combinedM.Get<double>(0, 0),
            M01: combinedM.Get<double>(0, 1),
            M02: combinedM.Get<double>(0, 2),
            M10: combinedM.Get<double>(1, 0),
            M11: combinedM.Get<double>(1, 1),
            M12: combinedM.Get<double>(1, 2));

        return alignedOut;
    }

    private static double EvaluateAngleScore(
        Mat searchMat,
        Mat tplMat,
        Point2f center,
        double angleDeg,
        bool restrictToShiftWindow,
        int shiftPx,
        Mat rotBuf,
        Mat resBuf)
    {
        Mat srcForMatch;
        if (Math.Abs(angleDeg) < 1e-5)
        {
            srcForMatch = searchMat;
        }
        else
        {
            using var m = Cv2.GetRotationMatrix2D(center, angleDeg, 1.0);
            Cv2.WarpAffine(searchMat, rotBuf, m, searchMat.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            srcForMatch = rotBuf;
        }

        Cv2.MatchTemplate(srcForMatch, tplMat, resBuf, TemplateMatchModes.CCoeffNormed);
        if (restrictToShiftWindow)
        {
            FindBestInShiftWindow(resBuf, searchMat.Size(), tplMat.Size(), shiftPx, out _, out double score);
            return score;
        }

        Cv2.MinMaxLoc(resBuf, out _, out double maxVal, out _, out _);
        return maxVal;
    }

    private static void FindBestInShiftWindow(
        Mat matchRes,
        Size searchSize,
        Size tplSize,
        int shiftPx,
        out Point bestLoc,
        out double bestVal)
    {
        int expX = (searchSize.Width - tplSize.Width) / 2;
        int expY = (searchSize.Height - tplSize.Height) / 2;
        var win = new Rect(expX - shiftPx, expY - shiftPx, shiftPx * 2 + 1, shiftPx * 2 + 1)
            .Intersect(new Rect(0, 0, matchRes.Cols, matchRes.Rows));

        if (win.Width <= 0 || win.Height <= 0)
        {
            Cv2.MinMaxLoc(matchRes, out _, out bestVal, out _, out bestLoc);
            return;
        }

        using var sub = new Mat(matchRes, win);
        Cv2.MinMaxLoc(sub, out _, out bestVal, out _, out Point localMax);
        bestLoc = new Point(win.X + localMax.X, win.Y + localMax.Y);
    }

    private static void ComputeSubPixelPeak(Mat matchRes, Point maxLoc, out double subX, out double subY)
    {
        subX = maxLoc.X;
        subY = maxLoc.Y;

        if (maxLoc.X > 0 && maxLoc.X < matchRes.Cols - 1)
        {
            float v0 = matchRes.At<float>(maxLoc.Y, maxLoc.X - 1);
            float v1 = matchRes.At<float>(maxLoc.Y, maxLoc.X);
            float v2 = matchRes.At<float>(maxLoc.Y, maxLoc.X + 1);
            float denom = 2.0f * (v0 - 2.0f * v1 + v2);
            if (denom < -1e-6f)
            {
                float delta = (v0 - v2) / denom;
                if (Math.Abs(delta) <= 0.75f) subX += delta;
            }
        }

        if (maxLoc.Y > 0 && maxLoc.Y < matchRes.Rows - 1)
        {
            float v0 = matchRes.At<float>(maxLoc.Y - 1, maxLoc.X);
            float v1 = matchRes.At<float>(maxLoc.Y, maxLoc.X);
            float v2 = matchRes.At<float>(maxLoc.Y + 1, maxLoc.X);
            float denom = 2.0f * (v0 - 2.0f * v1 + v2);
            if (denom < -1e-6f)
            {
                float delta = (v0 - v2) / denom;
                if (Math.Abs(delta) <= 0.75f) subY += delta;
            }
        }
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

    /// <summary>
    /// Đọc khoảng cách từ DistanceTransform có clamp biên hợp lệ + phần tràn ngoài biên.
    /// Tránh hoàn toàn lỗi nhảy giả lên 999.0px khi điểm contour sát mép ROI bị dịch nhẹ 1-2px.
    /// </summary>
    public static double SampleDistanceMapClamped(Mat distMap, double x, double y, bool bilinear)
    {
        if (distMap is null || distMap.Empty())
        {
            return 999.0;
        }

        int w = distMap.Cols;
        int h = distMap.Rows;
        if (w <= 0 || h <= 0)
        {
            return 999.0;
        }

        double cx = Math.Clamp(x, 0.0, w - 1);
        double cy = Math.Clamp(y, 0.0, h - 1);
        double dxOut = x < 0.0 ? -x : (x > w - 1 ? x - (w - 1) : 0.0);
        double dyOut = y < 0.0 ? -y : (y > h - 1 ? y - (h - 1) : 0.0);
        double outPenalty = (dxOut > 0.0 || dyOut > 0.0) ? Math.Sqrt(dxOut * dxOut + dyOut * dyOut) : 0.0;

        double borderDist;
        if (!bilinear || w < 2 || h < 2)
        {
            int ix = Math.Clamp((int)Math.Round(cx), 0, w - 1);
            int iy = Math.Clamp((int)Math.Round(cy), 0, h - 1);
            borderDist = distMap.At<float>(iy, ix);
        }
        else
        {
            int x0 = Math.Clamp((int)Math.Floor(cx), 0, w - 2);
            int y0 = Math.Clamp((int)Math.Floor(cy), 0, h - 2);
            double fx = cx - x0;
            double fy = cy - y0;

            float d00 = distMap.At<float>(y0, x0);
            float d10 = distMap.At<float>(y0, x0 + 1);
            float d01 = distMap.At<float>(y0 + 1, x0);
            float d11 = distMap.At<float>(y0 + 1, x0 + 1);

            double top = d00 + (d10 - d00) * fx;
            double bot = d01 + (d11 - d01) * fx;
            borderDist = top + (bot - top) * fy;
        }

        return borderDist + outPenalty;
    }

    public static void RefineContourIcp(
        IReadOnlyList<Point2d> allTestLocalPoints,
        Mat distMapTpl,
        Size cropSize,
        double maxAllowedDist,
        double matchCorrVal,
        bool autoAlign,
        bool subPixelAlign,
        double maxAngleDeg,
        out double icpDx,
        out double icpDy,
        out double icpAngleDeg)
    {
        icpDx = 0.0;
        icpDy = 0.0;
        icpAngleDeg = 0.0;

        if (allTestLocalPoints.Count == 0 || distMapTpl.Empty())
        {
            return;
        }

        double clipThreshSq = maxAllowedDist * maxAllowedDist * 2.0;
        double centerX = cropSize.Width / 2.0;
        double centerY = cropSize.Height / 2.0;
        int step = Math.Max(1, allTestLocalPoints.Count / 120);

        double EvalErr(double tX, double tY, double angDeg, bool bilinear)
        {
            double sum = 0.0;
            bool hasRot = Math.Abs(angDeg) > 1e-5;
            double cos = 1.0, sin = 0.0;
            if (hasRot)
            {
                double rad = angDeg * Math.PI / 180.0;
                cos = Math.Cos(rad);
                sin = Math.Sin(rad);
            }

            for (int k = 0; k < allTestLocalPoints.Count; k += step)
            {
                var p = allTestLocalPoints[k];
                double px = p.X;
                double py = p.Y;
                if (hasRot)
                {
                    double dx = px - centerX;
                    double dy = py - centerY;
                    px = centerX + dx * cos - dy * sin;
                    py = centerY + dx * sin + dy * cos;
                }

                double d = SampleDistanceMapClamped(distMapTpl, px + tX, py + tY, bilinear);
                sum += Math.Min(clipThreshSq, d * d);
            }

            return sum;
        }

        double zeroErr = EvalErr(0.0, 0.0, 0.0, subPixelAlign && autoAlign);
        if (matchCorrVal >= 0.999 && zeroErr <= 1e-4)
        {
            return;
        }

        if (zeroErr <= 1e-4)
        {
            return;
        }

        double bestErr = zeroErr;
        double regWeight = autoAlign ? 1.5 : 5.0;

        for (double tX = -3; tX <= 3; tX += 1.0)
        {
            for (double tY = -3; tY <= 3; tY += 1.0)
            {
                if (tX == 0 && tY == 0) continue;
                double err = EvalErr(tX, tY, 0.0, false) + regWeight * (tX * tX + tY * tY);
                if (err < bestErr)
                {
                    bestErr = err;
                    icpDx = tX;
                    icpDy = tY;
                }
            }
        }

        if (!autoAlign)
        {
            return;
        }

        bool allowAngle = maxAngleDeg > 1e-4;
        if (allowAngle)
        {
            double bestA = 0.0;
            double bestErrA = EvalErr(icpDx, icpDy, 0.0, subPixelAlign);
            for (double a = -1.0; a <= 1.0 + 1e-6; a += 0.25)
            {
                if (Math.Abs(a) < 1e-5) continue;
                double err = EvalErr(icpDx, icpDy, a, subPixelAlign) + 0.5 * a * a;
                if (err < bestErrA)
                {
                    bestErrA = err;
                    bestA = a;
                }
            }
            icpAngleDeg = bestA;
        }

        if (subPixelAlign)
        {
            // Coarse -> Fine sub-pixel coordinate descent (0.25px -> 0.05px)
            bestErr = EvalErr(icpDx, icpDy, icpAngleDeg, true);
            foreach (double stride in new[] { 0.25, 0.05 })
            {
                double baseDx = icpDx;
                double baseDy = icpDy;
                for (int ix = -2; ix <= 2; ix++)
                {
                    for (int iy = -2; iy <= 2; iy++)
                    {
                        if (ix == 0 && iy == 0) continue;
                        double cx = Math.Clamp(baseDx + ix * stride, -3.5, 3.5);
                        double cy = Math.Clamp(baseDy + iy * stride, -3.5, 3.5);
                        double err = EvalErr(cx, cy, icpAngleDeg, true);
                        if (err + 1e-6 < bestErr)
                        {
                            bestErr = err;
                            icpDx = cx;
                            icpDy = cy;
                        }
                    }
                }

                if (allowAngle)
                {
                    double baseA = icpAngleDeg;
                    double aStride = stride * 0.8;
                    for (int ia = -2; ia <= 2; ia++)
                    {
                        if (ia == 0) continue;
                        double ca = Math.Clamp(baseA + ia * aStride, -1.5, 1.5);
                        double err = EvalErr(icpDx, icpDy, ca, true);
                        if (err + 1e-6 < bestErr)
                        {
                            bestErr = err;
                            icpAngleDeg = ca;
                        }
                    }
                }
            }
        }
    }

    public static Point2d TransformIcpPoint(Point2d pt, Size cropSize, double dx, double dy, double angleDeg)
    {
        double px = pt.X;
        double py = pt.Y;
        if (Math.Abs(angleDeg) > 1e-5)
        {
            double cx = cropSize.Width / 2.0;
            double cy = cropSize.Height / 2.0;
            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double ddx = px - cx;
            double ddy = py - cy;
            px = cx + ddx * cos - ddy * sin;
            py = cy + ddx * sin + ddy * cos;
        }
        return new Point2d(px + dx, py + dy);
    }

    public static Point2d InverseIcpPoint(Point2d ptAligned, Size cropSize, double dx, double dy, double angleDeg)
    {
        double px = ptAligned.X - dx;
        double py = ptAligned.Y - dy;
        if (Math.Abs(angleDeg) > 1e-5)
        {
            double cx = cropSize.Width / 2.0;
            double cy = cropSize.Height / 2.0;
            double rad = -angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double ddx = px - cx;
            double ddy = py - cy;
            px = cx + ddx * cos - ddy * sin;
            py = cy + ddx * sin + ddy * cos;
        }
        return new Point2d(px, py);
    }

    public static void BuildDebugImages(
        Mat templCrop,
        Mat testCrop,
        List<Point[]> tplContours,
        List<Point[]> testContours,
        Mat? edgeTpl,
        Mat? edgeTest,
        double c1,
        double c2,
        List<List<Point2d>>? passLocalSegs,
        List<List<Point2d>>? failLocalSegs,
        Point2d? worstLocalPt,
        bool hasFailPoint,
        out byte[]? imgTpl,
        out byte[]? imgCur,
        out byte[]? imgEdges,
        out byte[]? imgOverlay)
    {
        imgTpl = null;
        imgCur = null;
        imgEdges = null;
        imgOverlay = null;

        try
        {
            if (templCrop is not null && !templCrop.Empty())
            {
                using var tplVis = templCrop.Channels() == 1
                    ? templCrop.CvtColor(ColorConversionCodes.GRAY2BGR)
                    : templCrop.Clone();
                if (tplContours.Count > 0)
                {
                    Cv2.DrawContours(tplVis, tplContours, -1, new Scalar(0, 215, 255), 1, LineTypes.AntiAlias);
                }
                Cv2.ImEncode(".png", tplVis, out imgTpl);
            }

            if (testCrop is not null && !testCrop.Empty())
            {
                using var curVis = testCrop.Channels() == 1
                    ? testCrop.CvtColor(ColorConversionCodes.GRAY2BGR)
                    : testCrop.Clone();
                if (testContours.Count > 0)
                {
                    Cv2.DrawContours(curVis, testContours, -1, new Scalar(255, 220, 0), 1, LineTypes.AntiAlias);
                }
                Cv2.ImEncode(".png", curVis, out imgCur);
            }

            if (templCrop is not null && !templCrop.Empty() && testCrop is not null && !testCrop.Empty())
            {
                using var rawCannyTplOwned = edgeTpl is null ? new Mat() : null;
                using var rawCannyTestOwned = edgeTest is null ? new Mat() : null;
                Mat eTpl = edgeTpl ?? rawCannyTplOwned!;
                Mat eTest = edgeTest ?? rawCannyTestOwned!;
                if (edgeTpl is null) Cv2.Canny(templCrop, eTpl, c1, c2);
                if (edgeTest is null) Cv2.Canny(testCrop, eTest, c1, c2);

                using var edgeVis = new Mat(templCrop.Rows, templCrop.Cols, MatType.CV_8UC3, Scalar.Black);
                if (eTpl.Size() == edgeVis.Size() && eTest.Size() == edgeVis.Size())
                {
                    using var overlap = new Mat();
                    Cv2.BitwiseAnd(eTpl, eTest, overlap);
                    edgeVis.SetTo(new Scalar(0, 215, 255), eTpl);   // Gold: Template edge
                    edgeVis.SetTo(new Scalar(255, 220, 0), eTest);  // Cyan: Current edge
                    edgeVis.SetTo(new Scalar(0, 255, 80), overlap); // Lime: Overlap
                }
                Cv2.ImEncode(".png", edgeVis, out imgEdges);

                using var overlayBase = testCrop.Channels() == 1
                    ? testCrop.CvtColor(ColorConversionCodes.GRAY2BGR)
                    : testCrop.Clone();
                using var overlayVis = new Mat();
                overlayBase.ConvertTo(overlayVis, -1, 0.65, 0);

                if (tplContours.Count > 0)
                {
                    Cv2.DrawContours(overlayVis, tplContours, -1, new Scalar(0, 200, 255), 1, LineTypes.AntiAlias);
                }

                DrawPolylineList(overlayVis, passLocalSegs, new Scalar(0, 230, 80), 2);
                DrawPolylineList(overlayVis, failLocalSegs, new Scalar(40, 40, 255), 2);

                if (hasFailPoint && worstLocalPt.HasValue)
                {
                    int wx = Math.Clamp((int)Math.Round(worstLocalPt.Value.X), 0, overlayVis.Cols - 1);
                    int wy = Math.Clamp((int)Math.Round(worstLocalPt.Value.Y), 0, overlayVis.Rows - 1);
                    int radius = Math.Clamp(Math.Min(overlayVis.Cols, overlayVis.Rows) / 18, 4, 12);
                    Cv2.Circle(overlayVis, new Point(wx, wy), radius, new Scalar(0, 0, 255), 2, LineTypes.AntiAlias);
                    Cv2.Line(overlayVis, new Point(wx - radius - 2, wy), new Point(wx + radius + 2, wy), new Scalar(0, 0, 255), 1, LineTypes.AntiAlias);
                    Cv2.Line(overlayVis, new Point(wx, wy - radius - 2), new Point(wx, wy + radius + 2), new Scalar(0, 0, 255), 1, LineTypes.AntiAlias);
                }

                Cv2.ImEncode(".png", overlayVis, out imgOverlay);
            }
        }
        catch
        {
            // Ignore debug image encoding errors
        }
    }

    private static void DrawPolylineList(Mat dst, List<List<Point2d>>? segs, Scalar color, int thickness)
    {
        if (segs is null || segs.Count == 0)
        {
            return;
        }

        foreach (var seg in segs)
        {
            if (seg.Count < 2) continue;
            var pts = new Point[seg.Count];
            for (int i = 0; i < seg.Count; i++)
            {
                pts[i] = new Point((int)Math.Round(seg[i].X), (int)Math.Round(seg[i].Y));
            }
            Cv2.Polylines(dst, new[] { pts }, false, color, thickness, LineTypes.AntiAlias);
        }
    }
}
