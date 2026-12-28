using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public static partial class ObjectCountingEngine
{
    private sealed class OnnxVisionEntry : IDisposable
    {
        public required InferenceSession Session { get; init; }
        public required string InputName { get; init; }
        public required string OutputName { get; init; }
        public required int InputHeight { get; init; }
        public required int InputWidth { get; init; }
        public required bool IsNchw { get; init; }
        public required bool SupportsDynamicBatch { get; init; }
        public required int OutputRank { get; init; }
        public required long FileSize { get; init; }
        public required DateTime LastWriteUtc { get; init; }

        public void Dispose() => Session.Dispose();
    }

    private sealed record FeatureEmbedding(float[] Vector, float[][]? PatchTokens)
    {
        public float ComputeSimilarity(FeatureEmbedding other)
        {
            float vecSim = CosineSimilarity(Vector, other.Vector);
            if (PatchTokens == null || other.PatchTokens == null || PatchTokens.Length == 0 || PatchTokens.Length != other.PatchTokens.Length)
                return vecSim;

            double sum = 0.0;
            for (int i = 0; i < PatchTokens.Length; i++)
            {
                sum += CosineSimilarity(PatchTokens[i], other.PatchTokens[i]);
            }
            float patchSim = (float)(sum / PatchTokens.Length);
            return 0.55f * vecSim + 0.45f * patchSim;
        }
    }

    private static readonly ConcurrentDictionary<string, OnnxVisionEntry> _onnxVisionCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, FeatureEmbedding> _templateEmbeddingCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _onnxVisionLock = new();

    private static readonly float[] ImageNetMean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] ImageNetStd = { 0.229f, 0.224f, 0.225f };

    private static void ClearAiCaches(bool disposeSessions)
    {
        _templateEmbeddingCache.Clear();
        if (!disposeSessions) return;

        lock (_onnxVisionLock)
        {
            foreach (var kvp in _onnxVisionCache)
            {
                try { kvp.Value.Dispose(); } catch { }
            }
            _onnxVisionCache.Clear();
        }
    }

    private static List<DetectedObjectCandidate> DetectByHybridGradientNcc(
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
        int maxCandidates,
        out string engineInfo)
    {
        var shapeModel = BuildOrientedTemplateModel(templateGray, maxPoints: 160);
        double coarseNccThresh = Math.Max(0.32, minScore * 0.70);
        double coarseShapeThresh = Math.Max(0.30, minScore * 0.65);

        List<CoarseHit> nccHits = new();
        List<CoarseHit> shapeHits = new();

        if (shapeModel != null)
        {
            Parallel.Invoke(
                () => nccHits = CollectCoarseNccHits(searchGray, templateGray, coarseNccThresh, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, maxCandidates * 4),
                () => shapeHits = CollectCoarseOrientedShapeHits(searchGray, templateGray, coarseShapeThresh, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, ignorePolarity, maxCandidates * 4));
            engineInfo = "Hybrid Gradient+NCC";
        }
        else
        {
            nccHits = CollectCoarseNccHits(searchGray, templateGray, coarseNccThresh, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, maxCandidates * 4);
            engineInfo = "Hybrid NCC (Template phẳng)";
        }

        var mergedHits = new List<CoarseHit>(nccHits.Count + shapeHits.Count);
        mergedHits.AddRange(nccHits);
        mergedHits.AddRange(shapeHits);

        double clusterRadius = Math.Max(8.0, Math.Min(templateGray.Width, templateGray.Height) * 0.45);
        var proposals = ApplySpatialCoarseNms(mergedHits, clusterRadius, maxAngleHypothesesPerCluster: 2, maxTotal: Math.Max(32, maxCandidates * 5));

        var rawCandidates = new ConcurrentBag<DetectedObjectCandidate>();
        double searchHalfAngle = Math.Clamp(angleStep * 1.5, 2.0, 10.0);
        bool hasShape = shapeModel != null;

        Parallel.ForEach(proposals, hit =>
        {
            bool ok = RefinePoseOnUnrotatedPatch(
                searchGray,
                templateGray,
                shapeModel,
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
                useGradAssist: hasShape,
                out double bestX,
                out double bestY,
                out double bestAngle,
                out double znccScore,
                out double gradScore);

            if (!ok) return;

            using var alignedPatch = ExtractUnrotatedPatchCw(searchGray, bestX, bestY, bestAngle, templateGray.Width, templateGray.Height);
            double z = Math.Clamp(znccScore, 0.0, 1.0);
            double? coreZncc = null;
            double localZncc = (!alignedPatch.Empty() && alignedPatch.Width == templateGray.Width && alignedPatch.Height == templateGray.Height)
                ? ComputeLocalGridZnccScore(alignedPatch, templateGray, z, out coreZncc)
                : z;

            double combined;
            if (hasShape)
            {
                double biGrad = (!alignedPatch.Empty() && alignedPatch.Width == templateGray.Width && alignedPatch.Height == templateGray.Height)
                    ? ComputeBidirectionalGradientScore(alignedPatch, shapeModel!, ignorePolarity)
                    : Math.Clamp(gradScore, 0.0, 1.0);

                combined = 0.30 * z + 0.35 * localZncc + 0.35 * biGrad;
                if (Math.Min(localZncc, biGrad) < 0.45)
                {
                    combined *= 0.78;
                }
            }
            else
            {
                combined = 0.50 * z + 0.50 * localZncc;
            }

            if (coreZncc.HasValue && coreZncc.Value < 0.55)
            {
                double coreFactor = Math.Clamp(0.40 + 0.60 * (coreZncc.Value / 0.55), 0.40, 1.0);
                combined *= coreFactor;
            }

            if (combined >= minScore)
            {
                rawCandidates.Add(new DetectedObjectCandidate
                {
                    X = bestX,
                    Y = bestY,
                    AngleDeg = NormalizeAngle180(bestAngle),
                    Score = Math.Clamp(combined, 0.0, 1.0),
                    Width = templateGray.Width,
                    Height = templateGray.Height
                });
            }
        });

        return rawCandidates.ToList();
    }

    private static double ComputeLocalGridZnccScore(Mat alignedPatchGray, Mat templateGray, double fallbackGlobalZncc, out double? interiorCoreZncc)
    {
        interiorCoreZncc = null;
        int w = templateGray.Width;
        int h = templateGray.Height;
        if (Math.Min(w, h) < 24 || alignedPatchGray.Width != w || alignedPatchGray.Height != h)
            return fallbackGlobalZncc;

        int cols = w >= h * 1.5 ? 3 : 2;
        int rows = h >= w * 1.5 ? 3 : 2;
        double cellW = w / (double)cols;
        double cellH = h / (double)rows;
        double padX = cellW * 0.10;
        double padY = cellH * 0.10;

        double sumScore = 0.0;
        double minScore = 1.0;
        int validCells = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int x0 = Math.Max(0, (int)Math.Floor(c * cellW - padX));
                int y0 = Math.Max(0, (int)Math.Floor(r * cellH - padY));
                int x1 = Math.Min(w, (int)Math.Ceiling((c + 1) * cellW + padX));
                int y1 = Math.Min(h, (int)Math.Ceiling((r + 1) * cellH + padY));
                int cw = x1 - x0;
                int ch = y1 - y0;
                if (cw < 8 || ch < 8) continue;

                var rect = new Rect(x0, y0, cw, ch);
                using var tCell = new Mat(templateGray, rect);
                Cv2.MeanStdDev(tCell, out _, out var tStd);
                if (tStd.Val0 < 6.0) continue;

                using var aCell = new Mat(alignedPatchGray, rect);
                Cv2.MeanStdDev(aCell, out _, out var aStd);
                double cellScore;
                if (aStd.Val0 < 1.5)
                {
                    cellScore = 0.0;
                }
                else
                {
                    using var res = new Mat();
                    Cv2.MatchTemplate(aCell, tCell, res, TemplateMatchModes.CCoeffNormed);
                    float v = res.At<float>(0, 0);
                    cellScore = (float.IsNaN(v) || float.IsInfinity(v)) ? 0.0 : Math.Clamp(v, 0.0, 1.0);
                }

                sumScore += cellScore;
                if (cellScore < minScore) minScore = cellScore;
                validCells++;
            }
        }

        if (Math.Min(w, h) >= 30)
        {
            int cx0 = (int)(w * 0.18);
            int cy0 = (int)(h * 0.18);
            int cw = w - 2 * cx0;
            int ch = h - 2 * cy0;
            if (cw >= 12 && ch >= 12)
            {
                var coreRect = new Rect(cx0, cy0, cw, ch);
                using var tCore = new Mat(templateGray, coreRect);
                Cv2.MeanStdDev(tCore, out _, out var tCoreStd);
                if (tCoreStd.Val0 >= 8.0)
                {
                    using var aCore = new Mat(alignedPatchGray, coreRect);
                    Cv2.MeanStdDev(aCore, out _, out var aCoreStd);
                    double coreZncc;
                    if (aCoreStd.Val0 < 1.5)
                    {
                        coreZncc = 0.0;
                    }
                    else
                    {
                        using var resCore = new Mat();
                        Cv2.MatchTemplate(aCore, tCore, resCore, TemplateMatchModes.CCoeffNormed);
                        float vc = resCore.At<float>(0, 0);
                        coreZncc = (float.IsNaN(vc) || float.IsInfinity(vc)) ? 0.0 : Math.Clamp(vc, 0.0, 1.0);
                    }

                    sumScore += coreZncc;
                    if (coreZncc < minScore) minScore = coreZncc;
                    validCells++;
                    interiorCoreZncc = coreZncc;
                }
            }
        }

        if (validCells == 0)
            return fallbackGlobalZncc;

        double meanScore = sumScore / validCells;
        return Math.Clamp(0.55 * meanScore + 0.45 * minScore, 0.0, 1.0);
    }

    private static List<DetectedObjectCandidate> DetectByAiHybrid(
        Mat searchColorOrGray,
        Mat searchGray,
        Mat templateColorOrGray,
        Mat templateGray,
        ObjectCountingDefinition def,
        double minScore,
        double minAngle,
        double maxAngle,
        double angleStep,
        double baseAngleOffsetDeg,
        bool full360,
        bool subDegree,
        bool ignorePolarity,
        double maxOverlap,
        int maxCandidates,
        out string engineInfo)
    {
        string? modelPath = ObjectCountingModelCatalog.ResolveModelPath(def.OnnxModelPath, out bool explicitMissing);
        if (string.IsNullOrEmpty(modelPath))
        {
            var fallback = DetectByHybridGradientNcc(searchGray, templateGray, minScore, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, maxCandidates, out _);
            engineInfo = explicitMissing
                ? $"Hybrid Gradient+NCC (Không thấy {Path.GetFileName(def.OnnxModelPath)})"
                : "Hybrid Gradient+NCC (Chưa có Model AI)";
            return fallback;
        }

        OnnxVisionEntry? entry;
        try
        {
            entry = GetOrLoadOnnxVisionEntry(modelPath);
        }
        catch (Exception ex)
        {
            var fallback = DetectByHybridGradientNcc(searchGray, templateGray, minScore, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, maxCandidates, out _);
            engineInfo = $"Hybrid Gradient+NCC (Lỗi ONNX: {ex.Message})";
            return fallback;
        }

        // Stage 1: Recall cao từ Hybrid Gradient+NCC để không bỏ sót vật thể biến đổi ánh sáng
        double proposalMin = Math.Max(0.28, minScore * 0.62);
        var stage1Raw = DetectByHybridGradientNcc(
            searchGray, templateGray, proposalMin, minAngle, maxAngle, angleStep, baseAngleOffsetDeg, full360, subDegree, ignorePolarity, Math.Max(maxCandidates * 3, 24), out _);

        int maxStage1Verify = Math.Clamp(maxCandidates * 3, 24, 160);
        var stage1Dedup = ApplyRotatedNms(stage1Raw, templateGray.Width, templateGray.Height, Math.Min(0.45, maxOverlap + 0.10), maxStage1Verify);
        if (stage1Dedup.Count == 0)
        {
            engineInfo = $"AI Hybrid ({Path.GetFileName(modelPath)})";
            return new List<DetectedObjectCandidate>();
        }

        // Stage 2: Trích xuất embedding AI ONNX & xác minh Cosine Similarity
        using var searchBgr = ToBgrOwned(searchColorOrGray);
        using var templBgr = ToBgrOwned(templateColorOrGray);

        string templKey = $"{modelPath}|{ComputeMatContentHash(templBgr)}";
        if (!_templateEmbeddingCache.TryGetValue(templKey, out var templateEmbed))
        {
            var templList = RunEmbeddingBatch(entry, new[] { templBgr });
            if (templList.Count == 0)
            {
                engineInfo = $"Hybrid Gradient+NCC (AI trả về rỗng)";
                return stage1Dedup.Where(c => c.Score >= minScore).ToList();
            }
            templateEmbed = templList[0];
            _templateEmbeddingCache[templKey] = templateEmbed;
        }

        var patches = new List<Mat>(stage1Dedup.Count);
        try
        {
            foreach (var c in stage1Dedup)
            {
                var p = ExtractUnrotatedPatchCw(searchBgr, c.X, c.Y, c.AngleDeg, templateGray.Width, templateGray.Height);
                if (p.Empty())
                {
                    p.Dispose();
                    p = new Mat(templateGray.Height, templateGray.Width, MatType.CV_8UC3, Scalar.All(128));
                }
                patches.Add(p);
            }

            var candEmbeds = RunEmbeddingBatch(entry, patches);
            double aiWeight = Math.Clamp(def.AiWeight, 0.10, 0.85);
            var verified = new List<DetectedObjectCandidate>(stage1Dedup.Count);

            for (int i = 0; i < stage1Dedup.Count && i < candEmbeds.Count; i++)
            {
                var c = stage1Dedup[i];
                double cvScore = Math.Clamp(c.Score, 0.0, 1.0);
                double aiCos = templateEmbed.ComputeSimilarity(candEmbeds[i]);
                // Hiệu chuẩn tương phản cosine cho đặc trưng CNN/ViT (thường nền khác nhau quanh 0.45-0.65)
                double aiCal = Math.Clamp((aiCos - 0.45) / 0.55, 0.0, 1.0);

                double fused = (1.0 - aiWeight) * cvScore + aiWeight * aiCal;
                if (aiCal < 0.45)
                {
                    // Veto mạnh ứng viên bị AI đánh giá khác hẳn vật thể mẫu
                    fused *= (aiCal / 0.45);
                }
                if (cvScore < 0.58)
                {
                    // Symmetric CV damping: không cho embedding AI toàn cục hồi sinh distractor sai cấu trúc lõi
                    fused *= Math.Clamp(0.55 + 0.45 * (cvScore / 0.58), 0.55, 1.0);
                }

                if (fused >= minScore)
                {
                    c.Score = Math.Clamp(fused, 0.0, 1.0);
                    verified.Add(c);
                }
            }

            engineInfo = $"AI Hybrid ({Path.GetFileName(modelPath)})";
            return verified;
        }
        finally
        {
            foreach (var p in patches) p.Dispose();
        }
    }

    private static OnnxVisionEntry GetOrLoadOnnxVisionEntry(string modelPath)
    {
        var fi = new FileInfo(modelPath);
        if (_onnxVisionCache.TryGetValue(modelPath, out var existing)
            && existing.FileSize == fi.Length
            && existing.LastWriteUtc == fi.LastWriteTimeUtc)
        {
            return existing;
        }

        lock (_onnxVisionLock)
        {
            if (_onnxVisionCache.TryGetValue(modelPath, out existing)
                && existing.FileSize == fi.Length
                && existing.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                return existing;
            }

            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
            };

            var session = new InferenceSession(modelPath, opts);
            var inKvp = session.InputMetadata.First();
            var outKvp = session.OutputMetadata.First();
            int[] inDims = inKvp.Value.Dimensions;
            int[] outDims = outKvp.Value.Dimensions;

            bool isNchw = true;
            int inputH = 224;
            int inputW = 224;
            bool dynamicBatch = true;

            if (inDims.Length == 4)
            {
                dynamicBatch = inDims[0] <= 0;
                if (inDims[1] == 3)
                {
                    isNchw = true;
                    inputH = inDims[2] > 0 ? inDims[2] : 224;
                    inputW = inDims[3] > 0 ? inDims[3] : 224;
                }
                else if (inDims[3] == 3)
                {
                    isNchw = false;
                    inputH = inDims[1] > 0 ? inDims[1] : 224;
                    inputW = inDims[2] > 0 ? inDims[2] : 224;
                }
            }

            var entry = new OnnxVisionEntry
            {
                Session = session,
                InputName = inKvp.Key,
                OutputName = outKvp.Key,
                InputHeight = inputH,
                InputWidth = inputW,
                IsNchw = isNchw,
                SupportsDynamicBatch = dynamicBatch,
                OutputRank = outDims.Length,
                FileSize = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc
            };

            if (existing != null)
            {
                try { existing.Dispose(); } catch { }
            }

            _onnxVisionCache[modelPath] = entry;
            return entry;
        }
    }

    private static List<FeatureEmbedding> RunEmbeddingBatch(OnnxVisionEntry entry, IReadOnlyList<Mat> bgrPatches)
    {
        var results = new List<FeatureEmbedding>(bgrPatches.Count);
        int maxChunk = entry.SupportsDynamicBatch ? 32 : 1;

        for (int start = 0; start < bgrPatches.Count; start += maxChunk)
        {
            int count = Math.Min(maxChunk, bgrPatches.Count - start);
            int h = entry.InputHeight;
            int w = entry.InputWidth;

            var dims = entry.IsNchw
                ? new[] { count, 3, h, w }
                : new[] { count, h, w, 3 };
            var tensor = new DenseTensor<float>(dims);

            for (int n = 0; n < count; n++)
            {
                FillNormalizedImageTensor(tensor, n, bgrPatches[start + n], h, w, entry.IsNchw);
            }

            var inputs = new[] { NamedOnnxValue.CreateFromTensor(entry.InputName, tensor) };
            using var outputs = entry.Session.Run(inputs);
            var outVal = outputs.FirstOrDefault(o => string.Equals(o.Name, entry.OutputName, StringComparison.OrdinalIgnoreCase))
                         ?? outputs.First();
            var outTensor = outVal.AsTensor<float>();
            var outDims = outTensor.Dimensions;

            ExtractEmbeddingsFromTensor(outTensor, outDims, count, results);
        }

        return results;
    }

    private static void FillNormalizedImageTensor(DenseTensor<float> tensor, int batchIdx, Mat bgr, int targetH, int targetW, bool isNchw)
    {
        // Letterbox vuông giữ nguyên tỷ lệ khung hình để không làm méo vật thể chữ nhật thuôn dài
        int side = Math.Max(bgr.Width, bgr.Height);
        int padTop = (side - bgr.Height) / 2;
        int padBottom = side - bgr.Height - padTop;
        int padLeft = (side - bgr.Width) / 2;
        int padRight = side - bgr.Width - padLeft;

        using var square = new Mat();
        Cv2.CopyMakeBorder(bgr, square, padTop, padBottom, padLeft, padRight, BorderTypes.Replicate);

        using var resized = new Mat();
        Cv2.Resize(square, resized, new Size(targetW, targetH), 0, 0, InterpolationFlags.Linear);

        using var rgb = new Mat();
        Cv2.CvtColor(resized, rgb, ColorConversionCodes.BGR2RGB);

        unsafe
        {
            byte* pData = (byte*)rgb.Data;
            int step = (int)rgb.Step();
            float m0 = ImageNetMean[0], m1 = ImageNetMean[1], m2 = ImageNetMean[2];
            float s0 = ImageNetStd[0], s1 = ImageNetStd[1], s2 = ImageNetStd[2];
            const float inv255 = 1.0f / 255.0f;

            for (int y = 0; y < targetH; y++)
            {
                byte* row = pData + y * step;
                for (int x = 0; x < targetW; x++)
                {
                    int off = x * 3;
                    float r = (row[off] * inv255 - m0) / s0;
                    float g = (row[off + 1] * inv255 - m1) / s1;
                    float b = (row[off + 2] * inv255 - m2) / s2;

                    if (isNchw)
                    {
                        tensor[batchIdx, 0, y, x] = r;
                        tensor[batchIdx, 1, y, x] = g;
                        tensor[batchIdx, 2, y, x] = b;
                    }
                    else
                    {
                        tensor[batchIdx, y, x, 0] = r;
                        tensor[batchIdx, y, x, 1] = g;
                        tensor[batchIdx, y, x, 2] = b;
                    }
                }
            }
        }
    }

    private static void ExtractEmbeddingsFromTensor(Tensor<float> outTensor, ReadOnlySpan<int> dims, int batchCount, List<FeatureEmbedding> dst)
    {
        if (dims.Length == 2)
        {
            int featDim = dims[1];
            for (int n = 0; n < batchCount; n++)
            {
                var vec = new float[featDim];
                for (int d = 0; d < featDim; d++) vec[d] = outTensor[n, d];
                L2NormalizeInPlace(vec);
                dst.Add(new FeatureEmbedding(vec, null));
            }
        }
        else if (dims.Length == 3)
        {
            // ViT / DINOv2: [N, T, D] -> CLS token (0) + lấy mẫu tối đa 16 patch tokens
            int tokens = dims[1];
            int featDim = dims[2];
            int patchStride = Math.Max(1, (tokens - 1) / 16);

            for (int n = 0; n < batchCount; n++)
            {
                var cls = new float[featDim];
                for (int d = 0; d < featDim; d++) cls[d] = outTensor[n, 0, d];
                L2NormalizeInPlace(cls);

                var patches = new List<float[]>();
                for (int t = 1; t < tokens; t += patchStride)
                {
                    var pv = new float[featDim];
                    for (int d = 0; d < featDim; d++) pv[d] = outTensor[n, t, d];
                    L2NormalizeInPlace(pv);
                    patches.Add(pv);
                }

                dst.Add(new FeatureEmbedding(cls, patches.ToArray()));
            }
        }
        else if (dims.Length == 4)
        {
            // Feature map [N, C, H', W'] -> Global Average Pooling
            int channels = dims[1];
            int fh = dims[2];
            int fw = dims[3];
            float invSpatial = 1.0f / Math.Max(1, fh * fw);

            for (int n = 0; n < batchCount; n++)
            {
                var vec = new float[channels];
                for (int c = 0; c < channels; c++)
                {
                    double sum = 0.0;
                    for (int y = 0; y < fh; y++)
                    {
                        for (int x = 0; x < fw; x++)
                        {
                            sum += outTensor[n, c, y, x];
                        }
                    }
                    vec[c] = (float)(sum * invSpatial);
                }
                L2NormalizeInPlace(vec);
                dst.Add(new FeatureEmbedding(vec, null));
            }
        }
        else
        {
            int total = (int)outTensor.Length;
            int perBatch = Math.Max(1, total / Math.Max(1, batchCount));
            var flat = outTensor.ToArray();
            for (int n = 0; n < batchCount; n++)
            {
                var vec = new float[perBatch];
                Array.Copy(flat, n * perBatch, vec, 0, Math.Min(perBatch, flat.Length - n * perBatch));
                L2NormalizeInPlace(vec);
                dst.Add(new FeatureEmbedding(vec, null));
            }
        }
    }

    private static void L2NormalizeInPlace(float[] vec)
    {
        double sumSq = 0.0;
        for (int i = 0; i < vec.Length; i++)
        {
            sumSq += vec[i] * vec[i];
        }
        if (sumSq <= 1e-12) return;
        float invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        for (int i = 0; i < vec.Length; i++)
        {
            vec[i] *= invNorm;
        }
    }

    private static float CosineSimilarity(float[] a, float[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        double dot = 0.0;
        for (int i = 0; i < len; i++)
        {
            dot += a[i] * b[i];
        }
        return (float)dot;
    }

    private static string ComputeMatContentHash(Mat mat)
    {
        using var thumb = new Mat();
        Cv2.Resize(mat, thumb, new Size(32, 32), 0, 0, InterpolationFlags.Area);
        int byteLen = (int)(thumb.Total() * thumb.ElemSize());
        byte[] buf = new byte[byteLen + 8];
        BitConverter.GetBytes(mat.Width).CopyTo(buf, 0);
        BitConverter.GetBytes(mat.Height).CopyTo(buf, 4);
        System.Runtime.InteropServices.Marshal.Copy(thumb.Data, buf, 8, byteLen);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(buf));
    }
}
