using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public struct DetectedObjectCandidate
{
    public double X;
    public double Y;
    public double AngleDeg;
    public double Score;
    public double Width;
    public double Height;
}

public static partial class ObjectCountingEngine
{
    private readonly record struct CoarseHit(double X, double Y, double AngleCw, double Score);

    private static readonly ConcurrentDictionary<string, Mat> _templateCache = new(StringComparer.OrdinalIgnoreCase);

    public static void ClearCache()
    {
        foreach (var kvp in _templateCache)
        {
            kvp.Value?.Dispose();
        }
        _templateCache.Clear();
        ClearAiCaches(disposeSessions: true);
    }

    public static void ClearTemplateCache()
    {
        foreach (var kvp in _templateCache)
        {
            kvp.Value?.Dispose();
        }
        _templateCache.Clear();
        ClearAiCaches(disposeSessions: false);
    }

    /// <summary>
    /// Thực hiện phát hiện và đếm tất cả các vật thể tương đồng với template trong vùng Search ROI,
    /// bất kể vật thể nằm ở vị trí nào và xoay theo phương hướng nào (quy ước góc dương = cùng chiều kim đồng hồ CW).
    /// </summary>
    public static (int FoundCount, bool Pass, List<DetectedObjectCandidate> Objects) CountObjects(
        Mat searchMat,
        Mat templateMat,
        ObjectCountingDefinition def,
        Rect searchRoiRect)
    {
        var (foundCount, pass, objects, _) = CountObjectsWithInfo(searchMat, templateMat, def, searchRoiRect, baseAngleOffsetDeg: 0.0);
        return (foundCount, pass, objects);
    }

    /// <summary>
    /// Phiên bản mở rộng trả thêm thông tin Engine/Model thực sự đã chạy và hỗ trợ bù góc nền (baseAngleOffsetDeg).
    /// </summary>
    public static (int FoundCount, bool Pass, List<DetectedObjectCandidate> Objects, string EngineInfo) CountObjectsWithInfo(
        Mat searchMat,
        Mat templateMat,
        ObjectCountingDefinition def,
        Rect searchRoiRect,
        double baseAngleOffsetDeg = 0.0)
    {
        if (searchMat == null || searchMat.Empty() || templateMat == null || templateMat.Empty())
        {
            int zeroCount = 0;
            bool zeroPass = zeroCount >= def.MinCount && zeroCount <= def.MaxCount;
            return (zeroCount, zeroPass, new List<DetectedObjectCandidate>(), "No input");
        }

        int rx = Math.Clamp(searchRoiRect.X, 0, searchMat.Width - 1);
        int ry = Math.Clamp(searchRoiRect.Y, 0, searchMat.Height - 1);
        var boundedRoi = new Rect(
            rx,
            ry,
            Math.Clamp(searchRoiRect.Width, 1, searchMat.Width - rx),
            Math.Clamp(searchRoiRect.Height, 1, searchMat.Height - ry));

        if (boundedRoi.Width < 4 || boundedRoi.Height < 4)
        {
            int zeroCount = 0;
            bool zeroPass = zeroCount >= def.MinCount && zeroCount <= def.MaxCount;
            return (zeroCount, zeroPass, new List<DetectedObjectCandidate>(), "ROI too small");
        }

        using var searchCrop = new Mat(searchMat, boundedRoi);
        using var searchGray = ToGrayOwned(searchCrop);
        using var templateGray = ToGrayOwned(templateMat);

        int maxSearchDim = Math.Max(searchGray.Width, searchGray.Height);
        int minTemplDim = Math.Min(templateGray.Width, templateGray.Height);
        if (minTemplDim < 4 || searchGray.Width < minTemplDim || searchGray.Height < minTemplDim || maxSearchDim < Math.Max(templateGray.Width, templateGray.Height) * 0.6)
        {
            int zeroCount = 0;
            bool zeroPass = zeroCount >= def.MinCount && zeroCount <= def.MaxCount;
            return (zeroCount, zeroPass, new List<DetectedObjectCandidate>(), "Search smaller than template");
        }

        double minScore = Math.Clamp(def.MinScore, 0.1, 1.0);
        double minAngle = Math.Min(def.MinAngle, def.MaxAngle);
        double maxAngle = Math.Max(def.MinAngle, def.MaxAngle);
        double step = Math.Clamp(def.AngleStep, 0.5, 30.0);
        double maxOverlap = Math.Clamp(def.MaxOverlap, 0.05, 0.95);
        int maxLimit = Math.Max(1, def.MaxFoundLimit);
        bool subDegree = def.EnableSubDegreeRefinement;
        bool ignorePolarity = def.IgnorePolarity;
        bool full360 = (maxAngle - minAngle) >= 359.0;

        string engineInfo;
        List<DetectedObjectCandidate> candidates;

        switch (def.Algorithm)
        {
            case ObjectCountingAlgorithm.ShapeMatching:
                candidates = DetectByShapeMatching(searchGray, templateGray, minScore, minAngle, maxAngle, step, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, maxLimit);
                engineInfo = "Oriented Gradient Shape";
                break;

            case ObjectCountingAlgorithm.NormalizedCorrelation:
                candidates = DetectByNormalizedCorrelation(searchGray, templateGray, minScore, minAngle, maxAngle, step, baseAngleOffsetDeg, full360, subDegree, maxLimit);
                engineInfo = "Masked Pyramid ZNCC";
                break;

            case ObjectCountingAlgorithm.AiHybridMatching:
                candidates = DetectByAiHybrid(searchCrop, searchGray, templateMat, templateGray, def, minScore, minAngle, maxAngle, step, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, maxOverlap, maxLimit, out engineInfo);
                break;

            case ObjectCountingAlgorithm.HybridGradientNcc:
            default:
                candidates = DetectByHybridGradientNcc(searchGray, templateGray, minScore, minAngle, maxAngle, step, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, maxLimit, out engineInfo);
                break;
        }

        // Chuyển tọa độ từ Search ROI về tọa độ ảnh gốc & chuẩn hóa góc về (-180, 180]
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            c.X += boundedRoi.X;
            c.Y += boundedRoi.Y;
            c.AngleDeg = NormalizeAngle180(c.AngleDeg);
            c.Width = templateGray.Width;
            c.Height = templateGray.Height;
            candidates[i] = c;
        }

        var finalObjects = ApplyRotatedNms(candidates, templateGray.Width, templateGray.Height, maxOverlap, maxLimit);

        int foundCount = finalObjects.Count;
        bool pass = foundCount >= def.MinCount && foundCount <= def.MaxCount;

        return (foundCount, pass, finalObjects, engineInfo);
    }

    internal static Mat ToGrayOwned(Mat src)
    {
        if (src.Channels() == 1) return src.Clone();
        if (src.Channels() == 4) return src.CvtColor(ColorConversionCodes.BGRA2GRAY);
        return src.CvtColor(ColorConversionCodes.BGR2GRAY);
    }

    internal static Mat ToBgrOwned(Mat src)
    {
        if (src.Channels() == 3) return src.Clone();
        if (src.Channels() == 4) return src.CvtColor(ColorConversionCodes.BGRA2BGR);
        return src.CvtColor(ColorConversionCodes.GRAY2BGR);
    }

    /// <summary>
    /// Chuẩn hóa góc về khoảng (-180, 180].
    /// </summary>
    public static double NormalizeAngle180(double angleDeg)
    {
        double a = angleDeg % 360.0;
        if (a > 180.0) a -= 360.0;
        if (a <= -180.0) a += 360.0;
        if (Math.Abs(a) < 1e-4) a = 0.0;
        return a;
    }

    /// <summary>
    /// Khoảng cách góc ngắn nhất giữa 2 góc (độ).
    /// </summary>
    public static double AngleDiffDeg(double a, double b)
    {
        return Math.Abs(NormalizeAngle180(a - b));
    }

    internal static bool IsAngleInRange(double angleCw, double minAngle, double maxAngle, double baseOffsetDeg, bool full360)
    {
        if (full360) return true;
        double rel = NormalizeAngle180(angleCw - baseOffsetDeg);
        double lo = minAngle - 0.01;
        double hi = maxAngle + 0.01;
        if (rel >= lo && rel <= hi) return true;
        if (rel + 360.0 >= lo && rel + 360.0 <= hi) return true;
        if (rel - 360.0 >= lo && rel - 360.0 <= hi) return true;
        return false;
    }

    internal static List<double> BuildAngleList(double minAngle, double maxAngle, double step, double baseAngleOffsetDeg, bool full360)
    {
        var angles = new List<double>();
        if (full360)
        {
            for (double a = -180.0; a < 180.0 - 1e-4; a += step)
            {
                angles.Add(NormalizeAngle180(a));
            }
            if (!angles.Any(a => Math.Abs(a) < 1e-4))
            {
                angles.Add(0.0);
                angles.Sort();
            }
            return angles;
        }

        double effMin = minAngle + baseAngleOffsetDeg;
        double effMax = maxAngle + baseAngleOffsetDeg;
        for (double a = effMin; a <= effMax + 1e-4; a += step)
        {
            angles.Add(NormalizeAngle180(a));
        }

        double normBase = NormalizeAngle180(baseAngleOffsetDeg);
        if (!angles.Any(a => AngleDiffDeg(a, normBase) < 1e-4) && minAngle <= 0 && maxAngle >= 0)
        {
            angles.Add(normBase);
        }

        return angles.DistinctBy(a => Math.Round(a, 3)).OrderBy(a => a).ToList();
    }

    /// <summary>
    /// Xoay ảnh template theo chiều KIM ĐỒNG HỒ (CW dương trên màn hình WPF) kèm mặt nạ nhị phân chính xác
    /// để loại bỏ hoàn toàn 4 góc đệm khi tính Masked ZNCC.
    /// Lưu ý: OpenCV GetRotationMatrix2D(+angle) xoay CCW, nên truyền -angleCwDeg để xoay CW!
    /// </summary>
    internal static Mat RotateImageWithMaskCw(Mat src, double angleCwDeg, out Mat mask)
    {
        if (Math.Abs(angleCwDeg) < 1e-4)
        {
            mask = new Mat(src.Size(), MatType.CV_8UC1, Scalar.All(255));
            return src.Clone();
        }

        var center = new Point2f(src.Width / 2.0f, src.Height / 2.0f);
        using var rotMat = Cv2.GetRotationMatrix2D(center, -angleCwDeg, 1.0);

        double rad = Math.Abs(angleCwDeg * Math.PI / 180.0);
        double cos = Math.Abs(Math.Cos(rad));
        double sin = Math.Abs(Math.Sin(rad));

        int newW = Math.Max(src.Width, (int)Math.Ceiling(src.Width * cos + src.Height * sin));
        int newH = Math.Max(src.Height, (int)Math.Ceiling(src.Width * sin + src.Height * cos));

        rotMat.Set(0, 2, rotMat.At<double>(0, 2) + (newW / 2.0 - center.X));
        rotMat.Set(1, 2, rotMat.At<double>(1, 2) + (newH / 2.0 - center.Y));

        var dst = new Mat();
        Cv2.WarpAffine(src, dst, rotMat, new Size(newW, newH), InterpolationFlags.Linear, BorderTypes.Replicate);

        using var srcMask = new Mat(src.Size(), MatType.CV_8UC1, Scalar.All(255));
        if (src.Width >= 12 && src.Height >= 12)
        {
            // Co nhẹ viền 1px tránh hiệu ứng biên nội suy khi xoay
            Cv2.Rectangle(srcMask, new Rect(0, 0, src.Width, src.Height), Scalar.Black, 1);
        }

        mask = new Mat();
        Cv2.WarpAffine(srcMask, mask, rotMat, new Size(newW, newH), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.Black);
        return dst;
    }

    /// <summary>
    /// Cắt patch dựng thẳng (un-rotated) quanh tâm (centerX, centerY) của vật thể đang nghiêng angleCwDeg CW.
    /// Sử dụng góc +angleCwDeg trong OpenCV (tức CCW) để đưa vật thể về thẳng 0°.
    /// </summary>
    internal static Mat ExtractUnrotatedPatchCw(Mat src, double centerX, double centerY, double angleCwDeg, int outW, int outH)
    {
        int diag = (int)Math.Ceiling(Math.Sqrt(outW * (double)outW + outH * (double)outH)) + 4;
        int halfDiag = diag / 2 + 2;

        int srcX0 = (int)Math.Floor(centerX - halfDiag);
        int srcY0 = (int)Math.Floor(centerY - halfDiag);
        int srcX1 = (int)Math.Ceiling(centerX + halfDiag);
        int srcY1 = (int)Math.Ceiling(centerY + halfDiag);

        int clX0 = Math.Max(0, srcX0);
        int clY0 = Math.Max(0, srcY0);
        int clX1 = Math.Min(src.Width, srcX1);
        int clY1 = Math.Min(src.Height, srcY1);

        if (clX1 <= clX0 || clY1 <= clY0)
        {
            return new Mat();
        }

        using var sub = new Mat(src, new Rect(clX0, clY0, clX1 - clX0, clY1 - clY0));
        var centerInSub = new Point2f((float)(centerX - clX0), (float)(centerY - clY0));

        // OpenCV GetRotationMatrix2D(+angleCwDeg) xoay ngược kim đồng hồ -> dựng thẳng vật thể đang xoay +angleCwDeg CW
        using var rotMat = Cv2.GetRotationMatrix2D(centerInSub, angleCwDeg, 1.0);
        rotMat.Set(0, 2, rotMat.At<double>(0, 2) + (outW / 2.0 - centerInSub.X));
        rotMat.Set(1, 2, rotMat.At<double>(1, 2) + (outH / 2.0 - centerInSub.Y));

        var dst = new Mat();
        Cv2.WarpAffine(sub, dst, rotMat, new Size(outW, outH), InterpolationFlags.Linear, BorderTypes.Replicate);
        return dst;
    }

    private static List<CoarseHit> ApplySpatialCoarseNms(
        IEnumerable<CoarseHit> hits,
        double minDistPx,
        int maxAngleHypothesesPerCluster,
        int maxTotal)
    {
        var sorted = hits
            .Where(h => !double.IsNaN(h.Score) && !double.IsInfinity(h.Score))
            .OrderByDescending(h => h.Score)
            .ToList();

        var kept = new List<CoarseHit>(Math.Min(sorted.Count, maxTotal));
        double minDistSq = minDistPx * minDistPx;

        foreach (var h in sorted)
        {
            if (kept.Count >= maxTotal) break;

            int samePosCount = 0;
            bool sameAngle = false;
            for (int i = 0; i < kept.Count; i++)
            {
                double dx = h.X - kept[i].X;
                double dy = h.Y - kept[i].Y;
                if (dx * dx + dy * dy < minDistSq)
                {
                    samePosCount++;
                    if (AngleDiffDeg(h.AngleCw, kept[i].AngleCw) < 15.0)
                    {
                        sameAngle = true;
                        break;
                    }
                    if (samePosCount >= maxAngleHypothesesPerCluster)
                    {
                        break;
                    }
                }
            }

            if (!sameAngle && samePosCount < maxAngleHypothesesPerCluster)
            {
                kept.Add(h);
            }
        }

        return kept;
    }

    private static double ParabolicOffset(double left, double center, double right)
    {
        double denom = 2.0 * (left - 2.0 * center + right);
        if (Math.Abs(denom) < 1e-7) return 0.0;
        double delta = (left - right) / denom;
        return Math.Clamp(delta, -0.5, 0.5);
    }

    /// <summary>
    /// Lọc bỏ các phát hiện trùng lặp dựa trên hộp chữ nhật xoay (Rotated IoU) và khoảng cách tâm.
    /// </summary>
    public static List<DetectedObjectCandidate> ApplyRotatedNms(
        List<DetectedObjectCandidate> candidates,
        double templW,
        double templH,
        double maxOverlapIoU,
        int maxResults)
    {
        if (candidates == null || candidates.Count == 0) return new List<DetectedObjectCandidate>();

        var sorted = candidates
            .Where(c => !double.IsNaN(c.Score) && !double.IsInfinity(c.Score))
            .OrderByDescending(c => c.Score)
            .ToList();
        var kept = new List<DetectedObjectCandidate>();

        double centerDistRatio = Math.Clamp(1.0 - maxOverlapIoU, 0.35, 0.78);
        double centerDistThreshold = Math.Min(templW, templH) * centerDistRatio;
        double centerDistSqThresh = centerDistThreshold * centerDistThreshold;
        double minArea = Math.Max(1.0, templW * templH);

        foreach (var cand in sorted)
        {
            if (kept.Count >= maxResults) break;

            bool isDuplicate = false;
            var rrCand = new RotatedRect(
                new Point2f((float)cand.X, (float)cand.Y),
                new Size2f((float)templW, (float)templH),
                (float)cand.AngleDeg);

            foreach (var existing in kept)
            {
                double dx = cand.X - existing.X;
                double dy = cand.Y - existing.Y;
                if (dx * dx + dy * dy < centerDistSqThresh)
                {
                    isDuplicate = true;
                    break;
                }

                var rrExisting = new RotatedRect(
                    new Point2f((float)existing.X, (float)existing.Y),
                    new Size2f((float)templW, (float)templH),
                    (float)existing.AngleDeg);

                Cv2.RotatedRectangleIntersection(rrCand, rrExisting, out Point2f[] intersectPts);
                if (intersectPts != null && intersectPts.Length >= 3)
                {
                    double interArea = Cv2.ContourArea(intersectPts);
                    if (interArea / minArea > maxOverlapIoU)
                    {
                        isDuplicate = true;
                        break;
                    }
                }
            }

            if (!isDuplicate)
            {
                kept.Add(cand);
            }
        }

        return kept;
    }

    /// <summary>
    /// Helper cửa sổ suy giảm biên mềm (giữ lại để tương thích ngược, không tự áp lên mọi template nữa).
    /// </summary>
    public static Mat ApplyCircularWindow(Mat src)
    {
        if (src == null || src.Empty()) return new Mat();
        if (src.Width < 16 || src.Height < 16) return src.Clone();

        var dst = src.Clone();
        int w = src.Width;
        int h = src.Height;
        double cx = w / 2.0;
        double cy = h / 2.0;
        double rx = w * 0.46;
        double ry = h * 0.46;

        double meanBg = 0;
        int bgCount = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double nx = (x - cx) / rx;
                double ny = (y - cy) / ry;
                if (nx * nx + ny * ny > 0.64)
                {
                    meanBg += src.At<byte>(y, x);
                    bgCount++;
                }
            }
        }
        meanBg = bgCount > 0 ? meanBg / bgCount : 128.0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double nx = (x - cx) / rx;
                double ny = (y - cy) / ry;
                double d = Math.Sqrt(nx * nx + ny * ny);
                byte val = src.At<byte>(y, x);

                if (d <= 0.70)
                {
                    dst.Set(y, x, val);
                }
                else if (d <= 1.0)
                {
                    double wgt = 0.5 * (1.0 + Math.Cos(Math.PI * (d - 0.70) / 0.30));
                    double blended = val * wgt + meanBg * (1.0 - wgt);
                    dst.Set(y, x, (byte)Math.Clamp(Math.Round(blended), 0, 255));
                }
                else
                {
                    dst.Set(y, x, (byte)Math.Clamp(Math.Round(meanBg), 0, 255));
                }
            }
        }

        return dst;
    }

    private static void SanitizeScoreMap(Mat scoreMap)
    {
        unsafe
        {
            float* pData = (float*)scoreMap.Data;
            int step = (int)(scoreMap.Step() / sizeof(float));
            int h = scoreMap.Height;
            int w = scoreMap.Width;
            for (int y = 0; y < h; y++)
            {
                float* row = pData + y * step;
                for (int x = 0; x < w; x++)
                {
                    float v = row[x];
                    if (float.IsNaN(v) || float.IsInfinity(v) || v > 1.001f || v < -1.001f)
                    {
                        row[x] = 0f;
                    }
                }
            }
        }
    }

    private static void FindLocalPeaks(Mat scoreMap, double threshold, Action<int, int, double> onPeak)
    {
        int w = scoreMap.Width;
        int h = scoreMap.Height;
        if (w < 3 || h < 3) return;

        unsafe
        {
            float* pData = (float*)scoreMap.Data;
            int step = (int)(scoreMap.Step() / sizeof(float));

            for (int y = 1; y < h - 1; y++)
            {
                int rowIdx = y * step;
                for (int x = 1; x < w - 1; x++)
                {
                    float v = pData[rowIdx + x];
                    if (v >= threshold && !float.IsNaN(v) && !float.IsInfinity(v))
                    {
                        if (v >= pData[rowIdx - step + x - 1] &&
                            v >= pData[rowIdx - step + x] &&
                            v >= pData[rowIdx - step + x + 1] &&
                            v >= pData[rowIdx + x - 1] &&
                            v >  pData[rowIdx + x + 1] &&
                            v >= pData[rowIdx + step + x - 1] &&
                            v >  pData[rowIdx + step + x] &&
                            v >  pData[rowIdx + step + x + 1])
                        {
                            onPeak(x, y, v);
                        }
                    }
                }
            }
        }
    }
}
