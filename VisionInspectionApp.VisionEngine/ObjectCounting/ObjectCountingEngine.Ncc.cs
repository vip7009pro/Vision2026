using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenCvSharp;

namespace VisionInspectionApp.VisionEngine;

public static partial class ObjectCountingEngine
{
    private static List<DetectedObjectCandidate> DetectByNormalizedCorrelation(
        Mat searchGray,
        Mat templateGray,
        double minScore,
        double minAngle,
        double maxAngle,
        double angleStep,
        double baseAngleOffsetDeg,
        bool full360,
        bool subDegree,
        int maxCandidates)
    {
        double coarseThresh = Math.Max(0.32, minScore * 0.72);
        var coarseProposals = CollectCoarseNccHits(
            searchGray, templateGray, coarseThresh, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, maxCandidates * 4);

        var rawCandidates = new ConcurrentBag<DetectedObjectCandidate>();
        double searchHalfAngle = Math.Clamp(angleStep * 1.5, 2.0, 10.0);

        Parallel.ForEach(coarseProposals, hit =>
        {
            double bestX = hit.X;
            double bestY = hit.Y;
            double bestAngle = hit.AngleCw;

            bool ok = RefinePoseOnUnrotatedPatch(
                searchGray,
                templateGray,
                shapeModel: null,
                hit.X,
                hit.Y,
                hit.AngleCw,
                searchHalfAngle,
                angleStep,
                minAngle,
                maxAngle,
                baseAngleOffsetDeg,
                full360,
                subDegree,
                ignorePolarity: false,
                useGradAssist: false,
                out bestX,
                out bestY,
                out bestAngle,
                out double znccScore,
                out _);

            if (ok && znccScore >= minScore)
            {
                rawCandidates.Add(new DetectedObjectCandidate
                {
                    X = bestX,
                    Y = bestY,
                    AngleDeg = NormalizeAngle180(bestAngle),
                    Score = Math.Clamp(znccScore, 0.0, 1.0),
                    Width = templateGray.Width,
                    Height = templateGray.Height
                });
            }
        });

        return rawCandidates.ToList();
    }

    private static List<CoarseHit> CollectCoarseNccHits(
        Mat searchGray,
        Mat templateGray,
        double coarseScoreThresh,
        double minAngle,
        double maxAngle,
        double angleStep,
        double baseAngleOffsetDeg,
        bool full360,
        int maxTotalProposals)
    {
        int minTemplDim = Math.Min(templateGray.Width, templateGray.Height);
        int minSearchDim = Math.Min(searchGray.Width, searchGray.Height);

        double scale = 1.0;
        if (minTemplDim >= 120 && minSearchDim >= 360) scale = 0.35;
        else if (minTemplDim >= 28 && minSearchDim >= 140) scale = 0.5;

        using var searchWork = scale < 0.99 ? new Mat() : searchGray.Clone();
        using var templWork = scale < 0.99 ? new Mat() : templateGray.Clone();
        if (scale < 0.99)
        {
            Cv2.Resize(searchGray, searchWork, new Size(Math.Max(16, (int)Math.Round(searchGray.Width * scale)), Math.Max(16, (int)Math.Round(searchGray.Height * scale))), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(templateGray, templWork, new Size(Math.Max(12, (int)Math.Round(templateGray.Width * scale)), Math.Max(12, (int)Math.Round(templateGray.Height * scale))), 0, 0, InterpolationFlags.Area);
        }

        double coarseAngleStep = scale < 0.99
            ? Math.Clamp(angleStep * 1.5, 2.0, 10.0)
            : Math.Clamp(angleStep, 0.5, 15.0);

        var coarseAngles = BuildAngleList(minAngle, maxAngle, coarseAngleStep, baseAngleOffsetDeg, full360);
        var coarseHits = new ConcurrentBag<CoarseHit>();
        double invScale = 1.0 / scale;

        Parallel.ForEach(coarseAngles, angleCw =>
        {
            using var rotTempl = RotateImageWithMaskCw(templWork, angleCw, out var rotMask);
            using (rotMask)
            {
                if (searchWork.Width < rotTempl.Width || searchWork.Height < rotTempl.Height)
                    return;

                using var res = new Mat();
                if (Math.Abs(angleCw) < 1e-4)
                {
                    Cv2.MatchTemplate(searchWork, rotTempl, res, TemplateMatchModes.CCoeffNormed);
                }
                else
                {
                    Cv2.MatchTemplate(searchWork, rotTempl, res, TemplateMatchModes.CCoeffNormed, rotMask);
                }

                SanitizeScoreMap(res);

                double halfW = rotTempl.Width / 2.0;
                double halfH = rotTempl.Height / 2.0;

                FindLocalPeaks(res, coarseScoreThresh, (px, py, score) =>
                {
                    double cx = (px + halfW) * invScale;
                    double cy = (py + halfH) * invScale;
                    coarseHits.Add(new CoarseHit(cx, cy, angleCw, score));
                });

                // Kiểm tra thêm đỉnh toàn cục trong trường hợp map nhỏ hoặc đỉnh nằm sát biên
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);
                if (maxVal >= coarseScoreThresh && !double.IsNaN(maxVal) && !double.IsInfinity(maxVal))
                {
                    double cx = (maxLoc.X + halfW) * invScale;
                    double cy = (maxLoc.Y + halfH) * invScale;
                    coarseHits.Add(new CoarseHit(cx, cy, angleCw, maxVal));
                }
            }
        });

        double clusterRadius = Math.Max(8.0, Math.Min(templateGray.Width, templateGray.Height) * 0.45);
        return ApplySpatialCoarseNms(coarseHits, clusterRadius, maxAngleHypothesesPerCluster: 2, maxTotal: Math.Max(24, maxTotalProposals));
    }

    /// <summary>
    /// Tinh chỉnh góc & vị trí bằng cách DỰNG THẲNG patch (un-rotate) về đúng kích thước (W+2*pad, H+2*pad).
    /// Khắc phục triệt để lỗi template hình chữ nhật bị mất góc và lỗi đệm 4 góc làm thiên vị góc 0°.
    /// </summary>
    private static bool RefinePoseOnUnrotatedPatch(
        Mat searchGray,
        Mat templateGray,
        OrientedTemplateModel? shapeModel,
        double initX,
        double initY,
        double initAngleCw,
        double searchHalfAngleDeg,
        double baseStepDeg,
        double minAngle,
        double maxAngle,
        double baseAngleOffsetDeg,
        bool full360,
        bool subDegree,
        bool ignorePolarity,
        bool useGradAssist,
        out double bestX,
        out double bestY,
        out double bestAngleCw,
        out double bestZnccScore,
        out double bestGradScore)
    {
        bestX = initX;
        bestY = initY;
        bestAngleCw = NormalizeAngle180(initAngleCw);
        bestZnccScore = 0.0;
        bestGradScore = 0.0;

        int tw = templateGray.Width;
        int th = templateGray.Height;
        int pad = Math.Clamp(Math.Max(4, Math.Min(tw, th) / 6), 4, 16);
        int pw = tw + pad * 2;
        int ph = th + pad * 2;

        double fineStep = subDegree ? Math.Clamp(Math.Min(baseStepDeg, 1.5), 1.0, 2.0) : Math.Clamp(baseStepDeg, 1.0, 3.0);
        int steps = Math.Max(1, (int)Math.Ceiling(searchHalfAngleDeg / fineStep));

        var angleSamples = new List<(double Angle, double Combined, double Zncc, double Grad, double DxLocal, double DyLocal)>(steps * 2 + 1);
        double bestCombined = -1.0;
        int bestIdx = -1;

        for (int k = -steps; k <= steps; k++)
        {
            double ang = NormalizeAngle180(initAngleCw + k * fineStep);
            if (!IsAngleInRange(ang, minAngle, maxAngle, baseAngleOffsetDeg, full360))
                continue;

            using var patch = ExtractUnrotatedPatchCw(searchGray, initX, initY, ang, pw, ph);
            if (patch.Empty() || patch.Width < tw || patch.Height < th)
                continue;

            using var res = new Mat();
            Cv2.MatchTemplate(patch, templateGray, res, TemplateMatchModes.CCoeffNormed);
            SanitizeScoreMap(res);
            Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);

            if (double.IsNaN(maxVal) || double.IsInfinity(maxVal))
                maxVal = 0.0;

            // Bảo vệ vùng ảnh phẳng (phương sai quá thấp)
            using var subBest = new Mat(patch, new Rect(maxLoc.X, maxLoc.Y, tw, th));
            Cv2.MeanStdDev(subBest, out _, out var stdDev);
            if (stdDev.Val0 < 1.5)
                maxVal = 0.0;

            // Sub-pixel shift in unrotated patch space
            double spx = 0.0;
            double spy = 0.0;
            if (maxLoc.X > 0 && maxLoc.X < res.Width - 1)
                spx = ParabolicOffset(res.At<float>(maxLoc.Y, maxLoc.X - 1), res.At<float>(maxLoc.Y, maxLoc.X), res.At<float>(maxLoc.Y, maxLoc.X + 1));
            if (maxLoc.Y > 0 && maxLoc.Y < res.Height - 1)
                spy = ParabolicOffset(res.At<float>(maxLoc.Y - 1, maxLoc.X), res.At<float>(maxLoc.Y, maxLoc.X), res.At<float>(maxLoc.Y + 1, maxLoc.X));

            double dxLocal = (maxLoc.X + spx) - pad;
            double dyLocal = (maxLoc.Y + spy) - pad;
            double zncc = Math.Clamp(maxVal, 0.0, 1.0);
            double grad = 0.0;

            if (useGradAssist && shapeModel != null && shapeModel.Points.Length >= 10)
            {
                grad = ComputeAlignedGradientScore(subBest, shapeModel, ignorePolarity);
            }

            double combined = (useGradAssist && shapeModel != null && shapeModel.Points.Length >= 10)
                ? (0.55 * zncc + 0.45 * grad)
                : zncc;

            int idx = angleSamples.Count;
            angleSamples.Add((ang, combined, zncc, grad, dxLocal, dyLocal));
            if (combined > bestCombined)
            {
                bestCombined = combined;
                bestIdx = idx;
            }
        }

        if (bestIdx < 0)
            return false;

        var best = angleSamples[bestIdx];
        double finalAngle = best.Angle;
        double finalDxLocal = best.DxLocal;
        double finalDyLocal = best.DyLocal;
        double finalZncc = best.Zncc;
        double finalGrad = best.Grad;

        // Tinh chỉnh góc siêu mịn sub-degree (±0.25° quanh góc tốt nhất)
        if (subDegree)
        {
            double angleDelta = 0.0;
            if (bestIdx > 0 && bestIdx < angleSamples.Count - 1)
            {
                angleDelta = ParabolicOffset(
                    angleSamples[bestIdx - 1].Combined,
                    angleSamples[bestIdx].Combined,
                    angleSamples[bestIdx + 1].Combined) * fineStep;
            }

            double[] polishOffsets = { angleDelta, -0.5, -0.25, 0.25, 0.5 };
            double bestPolishCombined = best.Combined;

            foreach (double off in polishOffsets)
            {
                if (Math.Abs(off) < 0.08) continue;
                double candAng = NormalizeAngle180(best.Angle + off);
                if (!IsAngleInRange(candAng, minAngle, maxAngle, baseAngleOffsetDeg, full360))
                    continue;

                using var patch = ExtractUnrotatedPatchCw(searchGray, initX, initY, candAng, pw, ph);
                if (patch.Empty() || patch.Width < tw || patch.Height < th)
                    continue;

                using var res = new Mat();
                Cv2.MatchTemplate(patch, templateGray, res, TemplateMatchModes.CCoeffNormed);
                SanitizeScoreMap(res);
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);
                if (double.IsNaN(maxVal) || double.IsInfinity(maxVal)) continue;

                using var subBest = new Mat(patch, new Rect(maxLoc.X, maxLoc.Y, tw, th));
                Cv2.MeanStdDev(subBest, out _, out var stdDev);
                if (stdDev.Val0 < 1.5) continue;

                double zncc = Math.Clamp(maxVal, 0.0, 1.0);
                double grad = (useGradAssist && shapeModel != null && shapeModel.Points.Length >= 10)
                    ? ComputeAlignedGradientScore(subBest, shapeModel, ignorePolarity)
                    : 0.0;
                double combined = (useGradAssist && shapeModel != null && shapeModel.Points.Length >= 10)
                    ? (0.55 * zncc + 0.45 * grad)
                    : zncc;

                if (combined > bestPolishCombined)
                {
                    double spx = 0.0;
                    double spy = 0.0;
                    if (maxLoc.X > 0 && maxLoc.X < res.Width - 1)
                        spx = ParabolicOffset(res.At<float>(maxLoc.Y, maxLoc.X - 1), res.At<float>(maxLoc.Y, maxLoc.X), res.At<float>(maxLoc.Y, maxLoc.X + 1));
                    if (maxLoc.Y > 0 && maxLoc.Y < res.Height - 1)
                        spy = ParabolicOffset(res.At<float>(maxLoc.Y - 1, maxLoc.X), res.At<float>(maxLoc.Y, maxLoc.X), res.At<float>(maxLoc.Y + 1, maxLoc.X));

                    bestPolishCombined = combined;
                    finalAngle = candAng;
                    finalDxLocal = (maxLoc.X + spx) - pad;
                    finalDyLocal = (maxLoc.Y + spy) - pad;
                    finalZncc = zncc;
                    finalGrad = grad;
                }
            }
        }

        // Chuyển độ lệch cục bộ (dxLocal, dyLocal) về tọa độ searchGray bằng xoay CW +finalAngle
        double rad = finalAngle * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        bestX = initX + (finalDxLocal * cos - finalDyLocal * sin);
        bestY = initY + (finalDxLocal * sin + finalDyLocal * cos);
        bestAngleCw = NormalizeAngle180(finalAngle);
        bestZnccScore = finalZncc;
        bestGradScore = finalGrad;
        return true;
    }
}
