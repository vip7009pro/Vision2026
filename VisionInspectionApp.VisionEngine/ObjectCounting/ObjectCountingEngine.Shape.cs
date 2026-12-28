using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenCvSharp;

namespace VisionInspectionApp.VisionEngine;

public static partial class ObjectCountingEngine
{
    internal readonly record struct OrientedEdgePoint(float Dx, float Dy, float Nx, float Ny);

    internal sealed class OrientedTemplateModel
    {
        public OrientedEdgePoint[] Points { get; init; } = Array.Empty<OrientedEdgePoint>();
        public float[] TemplateNx { get; init; } = Array.Empty<float>();
        public float[] TemplateNy { get; init; } = Array.Empty<float>();
        public int Width { get; init; }
        public int Height { get; init; }
    }

    private static OrientedTemplateModel? BuildOrientedTemplateModel(Mat templateGray, int maxPoints = 180)
    {
        if (templateGray.Width < 8 || templateGray.Height < 8)
            return null;

        using var smooth = new Mat();
        Cv2.GaussianBlur(templateGray, smooth, new Size(3, 3), 0.8);

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(smooth, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(smooth, gy, MatType.CV_32F, 0, 1, 3);

        int w = smooth.Width;
        int h = smooth.Height;
        var raw = new List<(float Mag, int X, int Y, float Nx, float Ny)>(w * h / 6);
        var mags = new List<float>(w * h / 6);

        unsafe
        {
            float* pGx = (float*)gx.Data;
            float* pGy = (float*)gy.Data;
            int stepX = (int)(gx.Step() / sizeof(float));
            int stepY = (int)(gy.Step() / sizeof(float));

            for (int y = 1; y < h - 1; y++)
            {
                float* rx = pGx + y * stepX;
                float* ry = pGy + y * stepY;
                for (int x = 1; x < w - 1; x++)
                {
                    float dx = rx[x];
                    float dy = ry[x];
                    float mag = MathF.Sqrt(dx * dx + dy * dy);
                    if (mag >= 16.0f)
                    {
                        mags.Add(mag);
                        raw.Add((mag, x, y, dx / mag, dy / mag));
                    }
                }
            }
        }

        if (raw.Count < 10)
            return null;

        mags.Sort();
        float percThresh = mags[(int)(mags.Count * 0.65)];
        float adaptThresh = Math.Max(22.0f, percThresh * 0.85f);

        var strong = raw.Where(p => p.Mag >= adaptThresh).OrderByDescending(p => p.Mag).ToList();
        if (strong.Count < 16)
        {
            strong = raw.OrderByDescending(p => p.Mag).Take(Math.Min(raw.Count, maxPoints)).ToList();
        }

        // Lấy mẫu cách đều theo không gian để phủ khắp vật thể, không bị dồn vào 1 cạnh
        float minSpacing = Math.Max(2.0f, MathF.Sqrt((w * h) / Math.Max(60f, maxPoints * 2.2f)));
        float minSpacingSq = minSpacing * minSpacing;
        var picked = new List<(int X, int Y, float Nx, float Ny)>(maxPoints);

        foreach (var c in strong)
        {
            if (picked.Count >= maxPoints) break;
            bool tooClose = false;
            for (int i = 0; i < picked.Count; i++)
            {
                float dx = c.X - picked[i].X;
                float dy = c.Y - picked[i].Y;
                if (dx * dx + dy * dy < minSpacingSq)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose)
            {
                picked.Add((c.X, c.Y, c.Nx, c.Ny));
            }
        }

        if (picked.Count < 10)
        {
            // Giảm khoảng cách nếu template quá ít biên
            picked.Clear();
            int stride = Math.Max(1, strong.Count / maxPoints);
            for (int i = 0; i < strong.Count && picked.Count < maxPoints; i += stride)
            {
                picked.Add((strong[i].X, strong[i].Y, strong[i].Nx, strong[i].Ny));
            }
        }

        if (picked.Count < 10)
            return null;

        float cx = w / 2.0f;
        float cy = h / 2.0f;
        var tplNx = new float[w * h];
        var tplNy = new float[w * h];
        foreach (var rp in raw)
        {
            int idx = rp.Y * w + rp.X;
            tplNx[idx] = rp.Nx;
            tplNy[idx] = rp.Ny;
        }

        return new OrientedTemplateModel
        {
            Width = w,
            Height = h,
            TemplateNx = tplNx,
            TemplateNy = tplNy,
            Points = picked.Select(p => new OrientedEdgePoint(p.X - cx, p.Y - cy, p.Nx, p.Ny)).ToArray()
        };
    }

    private static (float[] Nx, float[] Ny, int Width, int Height) BuildNormalizedGradientMap(Mat gray, float minMag = 16.0f, bool spread3x3 = false)
    {
        using var smooth = new Mat();
        Cv2.GaussianBlur(gray, smooth, new Size(3, 3), 0.8);

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(smooth, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(smooth, gy, MatType.CV_32F, 0, 1, 3);

        int w = smooth.Width;
        int h = smooth.Height;
        var nx = new float[w * h];
        var ny = new float[w * h];
        var magArr = spread3x3 ? new float[w * h] : null;

        unsafe
        {
            float* pGx = (float*)gx.Data;
            float* pGy = (float*)gy.Data;
            int stepX = (int)(gx.Step() / sizeof(float));
            int stepY = (int)(gy.Step() / sizeof(float));

            for (int y = 1; y < h - 1; y++)
            {
                int rowOff = y * w;
                float* rx = pGx + y * stepX;
                float* ry = pGy + y * stepY;
                for (int x = 1; x < w - 1; x++)
                {
                    float dx = rx[x];
                    float dy = ry[x];
                    float mag = MathF.Sqrt(dx * dx + dy * dy);
                    if (mag >= minMag)
                    {
                        nx[rowOff + x] = dx / mag;
                        ny[rowOff + x] = dy / mag;
                        if (magArr != null) magArr[rowOff + x] = mag;
                    }
                }
            }
        }

        if (!spread3x3 || magArr == null)
            return (nx, ny, w, h);

        // Lan tỏa hướng gradient mạnh nhất trong vùng 3x3 để tăng dung sai dịch chuyển 1-2px khi quét thô
        var spNx = new float[w * h];
        var spNy = new float[w * h];
        for (int y = 1; y < h - 1; y++)
        {
            int rowOff = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                float bestMag = 0f;
                float bx = 0f, by = 0f;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int nr = (y + dy) * w;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int idx = nr + x + dx;
                        float m = magArr[idx];
                        if (m > bestMag)
                        {
                            bestMag = m;
                            bx = nx[idx];
                            by = ny[idx];
                        }
                    }
                }
                spNx[rowOff + x] = bx;
                spNy[rowOff + x] = by;
            }
        }

        return (spNx, spNy, w, h);
    }

    internal static double ComputeAlignedGradientScore(Mat alignedPatchGray, OrientedTemplateModel model, bool ignorePolarity)
    {
        if (alignedPatchGray.Empty() || alignedPatchGray.Width != model.Width || alignedPatchGray.Height != model.Height)
            return 0.0;

        var (snx, sny, w, h) = BuildNormalizedGradientMap(alignedPatchGray, minMag: 12.0f, spread3x3: false);
        return ComputeForwardGradientScore(snx, sny, w, h, model, ignorePolarity);
    }

    /// <summary>
    /// Chấm điểm gradient định hướng 2 chiều (F1/Harmonic Mean):
    /// - fwd: cạnh mẫu có xuất hiện đúng hướng trên ứng viên không.
    /// - rev: cạnh mạnh bên trong vùng lõi ứng viên có khớp với mẫu không (phạt mạnh distractor có họa tiết lạ).
    /// </summary>
    internal static double ComputeBidirectionalGradientScore(Mat alignedPatchGray, OrientedTemplateModel model, bool ignorePolarity)
    {
        if (alignedPatchGray.Empty() || alignedPatchGray.Width != model.Width || alignedPatchGray.Height != model.Height)
            return 0.0;

        var (snx, sny, w, h) = BuildNormalizedGradientMap(alignedPatchGray, minMag: 16.0f, spread3x3: false);
        double fwd = ComputeForwardGradientScore(snx, sny, w, h, model, ignorePolarity);

        if (model.TemplateNx.Length != w * h || model.TemplateNy.Length != w * h)
            return fwd;

        int margin = Math.Max(2, Math.Min(w, h) / 14);
        int revCount = 0;
        double revSum = 0.0;
        var tnxMap = model.TemplateNx;
        var tnyMap = model.TemplateNy;

        for (int y = margin; y < h - margin; y++)
        {
            int rowOff = y * w;
            for (int x = margin; x < w - margin; x++)
            {
                int idx = rowOff + x;
                float cnx = snx[idx];
                float cny = sny[idx];
                if (cnx == 0f && cny == 0f) continue;

                revCount++;
                float bestDot = 0f;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int nr = (y + dy) * w;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nIdx = nr + (x + dx);
                        float tnx = tnxMap[nIdx];
                        float tny = tnyMap[nIdx];
                        if (tnx == 0f && tny == 0f) continue;

                        float dot = cnx * tnx + cny * tny;
                        if (ignorePolarity) dot = MathF.Abs(dot);
                        if (dot > bestDot) bestDot = dot;
                    }
                }
                if (bestDot > 0f) revSum += bestDot;
            }
        }

        double rev = revCount > 0 ? Math.Clamp(revSum / revCount, 0.0, 1.0) : fwd;
        return Math.Clamp((2.0 * fwd * rev) / (fwd + rev + 1e-6), 0.0, 1.0);
    }

    private static double ComputeForwardGradientScore(float[] snx, float[] sny, int w, int h, OrientedTemplateModel model, bool ignorePolarity)
    {
        float cx = w / 2.0f;
        float cy = h / 2.0f;
        double sum = 0.0;
        var pts = model.Points;

        for (int i = 0; i < pts.Length; i++)
        {
            int px = (int)MathF.Round(cx + pts[i].Dx);
            int py = (int)MathF.Round(cy + pts[i].Dy);
            if (px < 1 || px >= w - 1 || py < 1 || py >= h - 1) continue;

            float bestDot = 0f;
            float tnx = pts[i].Nx;
            float tny = pts[i].Ny;

            for (int dy = -1; dy <= 1; dy++)
            {
                int rowOff = (py + dy) * w;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int idx = rowOff + (px + dx);
                    float gx = snx[idx];
                    float gy = sny[idx];
                    if (gx == 0f && gy == 0f) continue;

                    float dot = tnx * gx + tny * gy;
                    if (ignorePolarity) dot = MathF.Abs(dot);
                    if (dot > bestDot) bestDot = dot;
                }
            }

            if (bestDot > 0f) sum += bestDot;
        }

        return Math.Clamp(sum / pts.Length, 0.0, 1.0);
    }

    private static List<DetectedObjectCandidate> DetectByShapeMatching(
        Mat searchGray,
        Mat templateGray,
        double minScore,
        double minAngle,
        double maxAngle,
        double angleStep,
        double baseAngleOffsetDeg,
        bool full360,
        bool subDegree,
        bool ignorePolarity,
        int maxCandidates)
    {
        var model = BuildOrientedTemplateModel(templateGray, maxPoints: 160);
        if (model == null)
        {
            return DetectByNormalizedCorrelation(searchGray, templateGray, minScore, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, subDegree, maxCandidates);
        }

        double coarseThresh = Math.Max(0.30, minScore * 0.68);
        var proposals = CollectCoarseOrientedShapeHits(
            searchGray, templateGray, coarseThresh, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, ignorePolarity, maxCandidates * 4);

        var rawCandidates = new ConcurrentBag<DetectedObjectCandidate>();
        double searchHalfAngle = Math.Clamp(angleStep * 1.5, 2.0, 10.0);

        Parallel.ForEach(proposals, hit =>
        {
            bool ok = RefineShapePoseOnUnrotatedPatch(
                searchGray,
                templateGray,
                model,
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
                ignorePolarity,
                out double bestX,
                out double bestY,
                out double bestAngle,
                out double bestScore);

            if (ok && bestScore >= minScore)
            {
                rawCandidates.Add(new DetectedObjectCandidate
                {
                    X = bestX,
                    Y = bestY,
                    AngleDeg = NormalizeAngle180(bestAngle),
                    Score = Math.Clamp(bestScore, 0.0, 1.0),
                    Width = templateGray.Width,
                    Height = templateGray.Height
                });
            }
        });

        return rawCandidates.ToList();
    }

    private static List<CoarseHit> CollectCoarseOrientedShapeHits(
        Mat searchGray,
        Mat templateGray,
        double coarseThresh,
        double minAngle,
        double maxAngle,
        double angleStep,
        double baseAngleOffsetDeg,
        bool full360,
        bool ignorePolarity,
        int maxTotalProposals)
    {
        int minTemplDim = Math.Min(templateGray.Width, templateGray.Height);
        int minSearchDim = Math.Min(searchGray.Width, searchGray.Height);

        double scale = 1.0;
        if (minTemplDim >= 100 && minSearchDim >= 360) scale = 0.4;
        else if (minTemplDim >= 36 && minSearchDim >= 180) scale = 0.5;

        using var searchWork = scale < 0.99 ? new Mat() : searchGray.Clone();
        using var templWork = scale < 0.99 ? new Mat() : templateGray.Clone();
        if (scale < 0.99)
        {
            Cv2.Resize(searchGray, searchWork, new Size(Math.Max(16, (int)Math.Round(searchGray.Width * scale)), Math.Max(16, (int)Math.Round(searchGray.Height * scale))), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(templateGray, templWork, new Size(Math.Max(12, (int)Math.Round(templateGray.Width * scale)), Math.Max(12, (int)Math.Round(templateGray.Height * scale))), 0, 0, InterpolationFlags.Area);
        }

        var coarseModel = BuildOrientedTemplateModel(templWork, maxPoints: 90);
        if (coarseModel == null)
            return new List<CoarseHit>();

        var (snx, sny, w, h) = BuildNormalizedGradientMap(searchWork, minMag: 14.0f, spread3x3: true);
        int gridStep = (w >= 260 && h >= 260) ? 2 : 1;
        double coarseAngleStep = scale < 0.99
            ? Math.Clamp(angleStep * 1.5, 2.0, 10.0)
            : Math.Clamp(angleStep, 0.5, 12.0);

        var angles = BuildAngleList(minAngle, maxAngle, coarseAngleStep, baseAngleOffsetDeg, full360);
        var hits = new ConcurrentBag<CoarseHit>();
        double invScale = 1.0 / scale;
        int n = coarseModel.Points.Length;
        float minNeeded = (float)(coarseThresh * n);

        Parallel.ForEach(angles, angleCw =>
        {
            double rad = angleCw * Math.PI / 180.0;
            float cosA = (float)Math.Cos(rad);
            float sinA = (float)Math.Sin(rad);

            var rotPts = new (int Dx, int Dy, float Nx, float Ny)[n];
            int maxAbsDx = 0, maxAbsDy = 0;
            for (int i = 0; i < n; i++)
            {
                var p = coarseModel.Points[i];
                int rdx = (int)MathF.Round(p.Dx * cosA - p.Dy * sinA);
                int rdy = (int)MathF.Round(p.Dx * sinA + p.Dy * cosA);
                float rnx = p.Nx * cosA - p.Ny * sinA;
                float rny = p.Nx * sinA + p.Ny * cosA;
                rotPts[i] = (rdx, rdy, rnx, rny);
                if (Math.Abs(rdx) > maxAbsDx) maxAbsDx = Math.Abs(rdx);
                if (Math.Abs(rdy) > maxAbsDy) maxAbsDy = Math.Abs(rdy);
            }

            int marginX = Math.Max(2, maxAbsDx - 1);
            int marginY = Math.Max(2, maxAbsDy - 1);
            if (w <= marginX * 2 + 2 || h <= marginY * 2 + 2)
                return;

            int rows = (h - 2 * marginY) / gridStep;
            int cols = (w - 2 * marginX) / gridStep;
            if (rows < 3 || cols < 3)
                return;

            var scoreGrid = new float[rows * cols];

            for (int ry = 0; ry < rows; ry++)
            {
                int cy = marginY + ry * gridStep;
                int rowBase = ry * cols;
                for (int rx = 0; rx < cols; rx++)
                {
                    int cx = marginX + rx * gridStep;
                    float dotSum = 0f;

                    for (int i = 0; i < n; i++)
                    {
                        var rp = rotPts[i];
                        int px = cx + rp.Dx;
                        int py = cy + rp.Dy;
                        if ((uint)px < (uint)w && (uint)py < (uint)h)
                        {
                            int idx = py * w + px;
                            float gx = snx[idx];
                            float gy = sny[idx];
                            if (gx != 0f || gy != 0f)
                            {
                                float dot = rp.Nx * gx + rp.Ny * gy;
                                if (ignorePolarity) dot = MathF.Abs(dot);
                                if (dot > 0f) dotSum += dot;
                            }
                        }

                        // Branch-and-bound early exit
                        if (dotSum + (n - 1 - i) < minNeeded)
                        {
                            dotSum = -1f;
                            break;
                        }
                    }

                    if (dotSum >= minNeeded)
                    {
                        scoreGrid[rowBase + rx] = Math.Clamp(dotSum / n, 0f, 1f);
                    }
                }
            }

            for (int ry = 1; ry < rows - 1; ry++)
            {
                int rowBase = ry * cols;
                for (int rx = 1; rx < cols - 1; rx++)
                {
                    float v = scoreGrid[rowBase + rx];
                    if (v >= coarseThresh &&
                        v >= scoreGrid[rowBase - cols + rx - 1] &&
                        v >= scoreGrid[rowBase - cols + rx] &&
                        v >= scoreGrid[rowBase - cols + rx + 1] &&
                        v >= scoreGrid[rowBase + rx - 1] &&
                        v >  scoreGrid[rowBase + rx + 1] &&
                        v >= scoreGrid[rowBase + cols + rx - 1] &&
                        v >  scoreGrid[rowBase + cols + rx] &&
                        v >  scoreGrid[rowBase + cols + rx + 1])
                    {
                        double cx = (marginX + rx * gridStep) * invScale;
                        double cy = (marginY + ry * gridStep) * invScale;
                        hits.Add(new CoarseHit(cx, cy, angleCw, v));
                    }
                }
            }
        });

        double clusterRadius = Math.Max(8.0, Math.Min(templateGray.Width, templateGray.Height) * 0.45);
        return ApplySpatialCoarseNms(hits, clusterRadius, maxAngleHypothesesPerCluster: 2, maxTotal: Math.Max(24, maxTotalProposals));
    }

    private static bool RefineShapePoseOnUnrotatedPatch(
        Mat searchGray,
        Mat templateGray,
        OrientedTemplateModel model,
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
        out double bestX,
        out double bestY,
        out double bestAngleCw,
        out double bestScore)
    {
        // Tinh chỉnh định vị bằng NCC + Oriented Gradient cùng lúc trên patch dựng thẳng
        bool ok = RefinePoseOnUnrotatedPatch(
            searchGray,
            templateGray,
            model,
            initX,
            initY,
            initAngleCw,
            searchHalfAngleDeg,
            baseStepDeg,
            minAngle,
            maxAngle,
            baseAngleOffsetDeg,
            full360,
            subDegree,
            ignorePolarity,
            useGradAssist: true,
            out bestX,
            out bestY,
            out bestAngleCw,
            out double znccScore,
            out double gradScore);

        if (!ok)
        {
            bestScore = 0.0;
            return false;
        }

        // ShapeMatching ưu tiên điểm định hướng biên (vẫn giữ thông tin vị trí tinh từ NCC nếu biên trùng)
        bestScore = Math.Max(gradScore, 0.70 * gradScore + 0.30 * znccScore);
        return true;
    }
}
