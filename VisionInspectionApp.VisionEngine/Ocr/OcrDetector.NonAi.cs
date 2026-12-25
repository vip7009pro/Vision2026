using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public static partial class OcrDetector
{
    private static OcrResult RunNonAiOcr(Mat gray, OcrDefinition def, double totalAngleDeg, Point2d centerFound)
    {
        using var bin = new Mat();

        // 1. Binarization với kích thước cửa sổ thích ứng theo chiều cao ROI
        BinarizePatch(gray, bin, def.BinarizeMethod);
        NormalizeTextPolarity(bin, def.InvertImage);

        // 2. Dot-Matrix Connector: Nối các chấm in kim thành nét chữ liền mạch (chỉ khi người dùng bật)
        if (def.EnableDotMatrixConnector && def.DotMatrixKernelSize >= 2)
        {
            var kSize = Math.Clamp(def.DotMatrixKernelSize, 2, 25);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kSize, kSize));
            Cv2.MorphologyEx(bin, bin, MorphTypes.Close, kernel);
        }

        // 3. Character Segmentation qua Connected Components + fallback Otsu nếu trống
        var candidateBoxes = ExtractCandidateBoxes(bin, def);
        if (candidateBoxes.Count == 0 && def.BinarizeMethod != OcrBinarizeMethod.Otsu)
        {
            BinarizePatch(gray, bin, OcrBinarizeMethod.Otsu);
            NormalizeTextPolarity(bin, def.InvertImage);
            candidateBoxes = ExtractCandidateBoxes(bin, def);
        }

        if (candidateBoxes.Count == 0)
        {
            return EvaluateSpec(def, new List<OcrCharResult>(), totalAngleDeg, new Rect(0, 0, bin.Width, bin.Height), "Không tìm thấy ký tự hợp lệ");
        }

        // 4. Gom nhóm dấu chấm/dấu thanh, tách chữ dính nét và sắp xếp thứ tự đọc
        int medianH = (int)Math.Max(8.0, ComputeMedian(candidateBoxes.Select(b => b.Height).ToList()));
        var mergedBoxes = MergeAdjacentAccentsAndDots(candidateBoxes, medianH);
        var separatedBoxes = SplitConnectedGlyphs(mergedBoxes, bin);
        var sortedBoxes = SortReadingOrder(separatedBoxes);

        // 5. Chuẩn bị Whitelist thông minh
        var allowedSet = BuildAllowedCharSet(def);

        // 6. Tải thư viện ký tự người dùng đã dạy (nếu có)
        var userTrainedMats = LoadUserTrainedTemplates(def);
        var fontLibrary = OcrFontLibrary.Instance;
        var charResults = new List<OcrCharResult>(sortedBoxes.Count);

        double avgHeight = sortedBoxes.Average(b => b.Height);
        double maxHeight = sortedBoxes.Max(b => b.Height);
        bool hasMixedCase = sortedBoxes.Any(b => b.Height > maxHeight * 0.82) && sortedBoxes.Any(b => b.Height < maxHeight * 0.75);

        try
        {
            foreach (var box in sortedBoxes)
            {
                using var charCrop = new Mat(bin, box);
                using var charNorm = OcrFontLibrary.NormalizeCharPatch(charCrop, OcrFontLibrary.NormW, OcrFontLibrary.NormH);
                using var charBlurred = OcrFontLibrary.ComputeBlurredFloat(charNorm);

                double charAspect = (double)box.Width / Math.Max(1, box.Height);
                int charHoles = OcrFontLibrary.CountHoles(charNorm);

                var (tlRatio, trRatio, blRatio, brRatio, isCenterHollow) = ComputeQuadrantStats(charNorm);
                double relHeight = box.Height / Math.Max(1.0, maxHeight);
                bool isShortGlyph = hasMixedCase && relHeight < 0.78;

                char bestChar = '?';
                double bestScore = -1.0;

                // ƯU TIÊN 1: Thư viện ký tự đã học của người dùng (User Trained Font)
                if (userTrainedMats.Count > 0)
                {
                    foreach (var tm in userTrainedMats)
                    {
                        if (!allowedSet.Contains(tm.Ch)) continue;

                        double softCc = ComputeNormCorrelation(charBlurred, tm.Blurred);
                        double iou = ComputeBinaryIoU(charNorm, tm.Norm);
                        double aspectScore = ComputeAspectSimilarity(charAspect, tm.Aspect);
                        double score = 0.50 * softCc + 0.35 * iou + 0.15 * aspectScore;

                        double finalScore = score >= 0.62 ? Math.Min(1.0, score + 0.10) : score;
                        if (finalScore > bestScore)
                        {
                            bestScore = finalScore;
                            bestChar = tm.Ch;
                        }
                    }
                }

                // ƯU TIÊN 2: Thư viện Font đa đặc trưng (TrueType + Hershey)
                if (bestScore < 0.88)
                {
                    foreach (var kvp in fontLibrary)
                    {
                        char ch = kvp.Key;
                        if (!allowedSet.Contains(ch)) continue;

                        // Hard geometric guard cho dấu câu nhỏ / gạch ngang / ký tự lùn
                        double priorAdj = ComputeGeometricPriorAdjustment(ch, box, avgHeight, isShortGlyph, tlRatio, trRatio, blRatio, brRatio, isCenterHollow);
                        if (double.IsNegativeInfinity(priorAdj)) continue;

                        foreach (var tpl in kvp.Value)
                        {
                            // Quick reject nếu tỷ lệ chiều rộng/cao quá lệch
                            double aspectScore = ComputeAspectSimilarity(charAspect, tpl.AspectRatio);
                            if (aspectScore < 0.25 && ch != '.' && ch != ',' && ch != '-') continue;

                            double softCc = ComputeNormCorrelation(charBlurred, tpl.BlurredNorm);
                            double iou = ComputeBinaryIoU(charNorm, tpl.BinaryNorm);

                            int holeDiff = Math.Abs(charHoles - tpl.HoleCount);
                            double holeAdj = holeDiff == 0 ? 0.04 : (holeDiff == 1 ? -0.08 : -0.18);

                            // Branch-and-bound pruning: bỏ qua Chamfer nếu điểm tối đa không thể vượt bestScore
                            double partial = 0.35 * softCc + 0.30 * iou + 0.15 * aspectScore + holeAdj + priorAdj;
                            if (partial + 0.20 <= bestScore) continue;

                            double chamfer = ComputeChamferSimilarity(charNorm, tpl.DistanceMap);
                            double score = partial + 0.20 * chamfer;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestChar = ch;
                            }
                        }
                    }
                }

                double confidence = Math.Clamp(Math.Round(bestScore, 3), 0.0, 1.0);
                if (bestScore >= 0.20 && bestChar != '?')
                {
                    charResults.Add(new OcrCharResult(bestChar, box, confidence));
                }
            }
        }
        finally
        {
            foreach (var tm in userTrainedMats)
            {
                tm.Norm.Dispose();
                tm.Blurred.Dispose();
            }
        }

        var overallBoundingBox = charResults.Count > 0
            ? GetEnclosingRect(charResults.Select(c => c.BoundingBox))
            : new Rect(0, 0, bin.Width, bin.Height);

        return EvaluateSpec(def, charResults, totalAngleDeg, overallBoundingBox);
    }

    /// <summary>
    /// Tính năng Dạy Ký Tự Mẫu (Character Font Training) chuẩn công nghiệp như Hikrobot MVS.
    /// </summary>
    public static List<OcrUserCharacterTemplate> TeachCharacters(
        Mat matBgrOrGray,
        OcrDefinition def,
        string? labelSequence = null,
        Point2d originTeach = default,
        Point2d originFound = default,
        double originAngleDeg = 0.0,
        ImagePreprocessor? preprocessor = null,
        PreprocessSettings? preprocessSettings = null)
    {
        var result = new List<OcrUserCharacterTemplate>();
        if (matBgrOrGray is null || matBgrOrGray.Empty() || def is null || def.SearchRoi.Width <= 0 || def.SearchRoi.Height <= 0)
            return result;

        string labels = !string.IsNullOrWhiteSpace(labelSequence) ? labelSequence : (def.ExpectedText ?? string.Empty);
        var cleanLabels = labels.Where(c => c != ' ').ToList();
        if (cleanLabels.Count == 0) return result;

        Mat? patch = null;
        try
        {
            patch = Geometry2D.ExtractStraightRoi(matBgrOrGray, def.SearchRoi, originTeach, originFound, originAngleDeg, out _);
        }
        catch { }

        if (patch == null || patch.Empty() || patch.Width < 8 || patch.Height < 8)
        {
            patch?.Dispose();
            int cx = Math.Clamp(def.SearchRoi.X, 0, matBgrOrGray.Width - 1);
            int cy = Math.Clamp(def.SearchRoi.Y, 0, matBgrOrGray.Height - 1);
            int cw = Math.Clamp(def.SearchRoi.Width, 1, matBgrOrGray.Width - cx);
            int ch = Math.Clamp(def.SearchRoi.Height, 1, matBgrOrGray.Height - cy);
            if (cw < 8 || ch < 8) return result;
            patch = new Mat(matBgrOrGray, new Rect(cx, cy, cw, ch)).Clone();
        }

        using var patchOwned = patch;

        Mat processedPatch = patchOwned;
        using var preprocessedOwned = (preprocessor != null && preprocessSettings != null)
            ? preprocessor.Run(patchOwned, preprocessSettings)
            : null;
        if (preprocessedOwned != null && !preprocessedOwned.Empty())
            processedPatch = preprocessedOwned;

        using var patchGrayOwned = processedPatch.Channels() == 1 ? null : processedPatch.CvtColor(ColorConversionCodes.BGR2GRAY);
        Mat gray = patchGrayOwned ?? processedPatch;

        using var bin = new Mat();
        BinarizePatch(gray, bin, def.BinarizeMethod);
        NormalizeTextPolarity(bin, def.InvertImage);

        if (def.EnableDotMatrixConnector && def.DotMatrixKernelSize >= 2)
        {
            var kSize = Math.Clamp(def.DotMatrixKernelSize, 2, 25);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kSize, kSize));
            Cv2.MorphologyEx(bin, bin, MorphTypes.Close, kernel);
        }

        var candidateBoxes = ExtractCandidateBoxes(bin, def);
        if (candidateBoxes.Count == 0 && def.BinarizeMethod != OcrBinarizeMethod.Otsu)
        {
            BinarizePatch(gray, bin, OcrBinarizeMethod.Otsu);
            NormalizeTextPolarity(bin, def.InvertImage);
            candidateBoxes = ExtractCandidateBoxes(bin, def);
        }
        if (candidateBoxes.Count == 0)
        {
            Cv2.BitwiseNot(bin, bin);
            candidateBoxes = ExtractCandidateBoxes(bin, def);
        }
        if (candidateBoxes.Count == 0) return result;

        int medianH = (int)Math.Max(8.0, ComputeMedian(candidateBoxes.Select(b => b.Height).ToList()));
        var mergedBoxes = MergeAdjacentAccentsAndDots(candidateBoxes, medianH);
        var separatedBoxes = SplitConnectedGlyphs(mergedBoxes, bin);
        var sortedBoxes = SortReadingOrder(separatedBoxes);

        if (sortedBoxes.Count < cleanLabels.Count && sortedBoxes.Count > 0)
        {
            int diff = cleanLabels.Count - sortedBoxes.Count;
            var refinedBoxes = new List<Rect>();
            foreach (var b in sortedBoxes)
            {
                if (diff > 0 && b.Width > b.Height * 1.1)
                {
                    int parts = Math.Min(diff + 1, Math.Max(2, (int)Math.Round((double)b.Width / Math.Max(1.0, b.Height * 0.65))));
                    int partW = b.Width / parts;
                    for (int p = 0; p < parts; p++)
                        refinedBoxes.Add(new Rect(b.X + p * partW, b.Y, partW, b.Height));
                    diff -= (parts - 1);
                }
                else
                {
                    refinedBoxes.Add(b);
                }
            }
            sortedBoxes = SortReadingOrder(refinedBoxes);
        }

        for (int i = 0; i < sortedBoxes.Count && i < cleanLabels.Count; i++)
        {
            char label = cleanLabels[i];
            var box = sortedBoxes[i];
            using var charCrop = new Mat(bin, box);
            using var charNorm = OcrFontLibrary.NormalizeCharPatch(charCrop, OcrFontLibrary.NormW, OcrFontLibrary.NormH);

            if (Cv2.ImEncode(".png", charNorm, out var buf))
            {
                result.Add(new OcrUserCharacterTemplate
                {
                    Character = label,
                    ImageBase64 = Convert.ToBase64String(buf),
                    Width = OcrFontLibrary.NormW,
                    Height = OcrFontLibrary.NormH,
                    CreatedAt = DateTime.Now
                });
            }
        }

        return result;
    }

    private static HashSet<char> BuildAllowedCharSet(OcrDefinition def)
    {
        var rawWhitelist = def.CharWhitelist ?? string.Empty;
        var allowedSet = new HashSet<char>();

        if (!string.IsNullOrWhiteSpace(def.ExpectedText))
        {
            foreach (char c in def.ExpectedText)
                if (c != ' ') allowedSet.Add(c);
        }

        if (string.IsNullOrWhiteSpace(rawWhitelist) ||
            string.Equals(rawWhitelist.Trim(), "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-/. :", StringComparison.Ordinal) ||
            def.MatchingMode == OcrMatchingMode.AnyText)
        {
            foreach (char c in "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-/. :_+%#")
                allowedSet.Add(c);
        }
        else
        {
            foreach (char c in rawWhitelist)
                allowedSet.Add(c);
        }

        return allowedSet;
    }

    private static List<(char Ch, Mat Norm, Mat Blurred, double Aspect)> LoadUserTrainedTemplates(OcrDefinition def)
    {
        var list = new List<(char, Mat, Mat, double)>();
        if (def.TrainedCharacters == null || def.TrainedCharacters.Count == 0) return list;

        foreach (var tc in def.TrainedCharacters)
        {
            if (string.IsNullOrWhiteSpace(tc.ImageBase64)) continue;
            try
            {
                var bytes = Convert.FromBase64String(tc.ImageBase64);
                var m = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
                if (!m.Empty())
                {
                    if (m.Width != OcrFontLibrary.NormW || m.Height != OcrFontLibrary.NormH)
                    {
                        var resized = new Mat();
                        Cv2.Resize(m, resized, new Size(OcrFontLibrary.NormW, OcrFontLibrary.NormH));
                        m.Dispose();
                        m = resized;
                    }
                    var blurred = OcrFontLibrary.ComputeBlurredFloat(m);
                    double aspect = ComputeInkAspectRatio(m);
                    list.Add((tc.Character, m, blurred, aspect));
                }
            }
            catch { }
        }
        return list;
    }

    private static double ComputeInkAspectRatio(Mat norm)
    {
        using var nz = new Mat();
        Cv2.FindNonZero(norm, nz);
        if (nz.Total() == 0) return 0.7;
        var br = Cv2.BoundingRect(nz);
        return (double)br.Width / Math.Max(1, br.Height);
    }

    private static (double Tl, double Tr, double Bl, double Br, bool IsCenterHollow) ComputeQuadrantStats(Mat norm)
    {
        using var qTopRight = new Mat(norm, new Rect(12, 0, 12, 16));
        using var qTopLeft = new Mat(norm, new Rect(0, 0, 12, 16));
        using var qBottomRight = new Mat(norm, new Rect(12, 16, 12, 16));
        using var qBottomLeft = new Mat(norm, new Rect(0, 16, 12, 16));
        using var qCenter = new Mat(norm, new Rect(8, 10, 8, 12));

        double invQ = 1.0 / (12 * 16);
        return (
            Cv2.CountNonZero(qTopLeft) * invQ,
            Cv2.CountNonZero(qTopRight) * invQ,
            Cv2.CountNonZero(qBottomLeft) * invQ,
            Cv2.CountNonZero(qBottomRight) * invQ,
            Cv2.CountNonZero(qCenter) / (8.0 * 12.0) < 0.15
        );
    }

    private static double ComputeGeometricPriorAdjustment(
        char ch,
        Rect box,
        double avgHeight,
        bool isShortGlyph,
        double tlRatio,
        double trRatio,
        double blRatio,
        double brRatio,
        bool isCenterHollow)
    {
        if (ch == '.' || ch == ',')
        {
            if (box.Width > Math.Max(8, avgHeight * 0.45) || box.Height > Math.Max(8, avgHeight * 0.45))
                return double.NegativeInfinity;
            return 0.0;
        }
        if (ch == '-')
        {
            if (box.Height > Math.Max(8, avgHeight * 0.45) || box.Width < box.Height * 1.1)
                return double.NegativeInfinity;
            return 0.0;
        }
        if (ch == ':')
        {
            if (box.Width > Math.Max(10, avgHeight * 0.50))
                return double.NegativeInfinity;
            return 0.0;
        }

        if (box.Width < Math.Max(3, (int)(avgHeight * 0.15)) && box.Height < Math.Max(4, (int)(avgHeight * 0.25)))
            return double.NegativeInfinity;

        if (isShortGlyph && (char.IsUpper(ch) || char.IsDigit(ch)))
            return double.NegativeInfinity;

        double adj = 0.0;
        if (ch == 'U' && trRatio < 0.05) adj -= 0.22;
        if (ch == 'L' && trRatio > 0.16) adj -= 0.22;
        if (ch == 'J' && (blRatio > 0.35 || trRatio < 0.08)) adj -= 0.16;
        if (ch == 'g' && !isShortGlyph && blRatio < 0.12) adj -= 0.12;
        if (ch == 'o' && !isCenterHollow) adj -= 0.16;
        if (ch == 'a' && isCenterHollow && Math.Abs(tlRatio - trRatio) < 0.15 && Math.Abs(blRatio - brRatio) < 0.15) adj -= 0.14;
        return adj;
    }

    private static double ComputeAspectSimilarity(double a, double b)
    {
        double ratio = Math.Min(a, b) / Math.Max(0.05, Math.Max(a, b));
        return Math.Clamp(ratio, 0.0, 1.0);
    }

    private static unsafe double ComputeNormCorrelation(Mat blurredA, Mat blurredB)
    {
        byte* pa = (byte*)blurredA.DataPointer;
        byte* pb = (byte*)blurredB.DataPointer;
        int n = blurredA.Rows * blurredA.Cols;

        double sumA = 0, sumB = 0;
        for (int i = 0; i < n; i++)
        {
            sumA += pa[i];
            sumB += pb[i];
        }
        double meanA = sumA / n;
        double meanB = sumB / n;

        double num = 0, denA = 0, denB = 0;
        for (int i = 0; i < n; i++)
        {
            double da = pa[i] - meanA;
            double db = pb[i] - meanB;
            num += da * db;
            denA += da * da;
            denB += db * db;
        }

        double denom = Math.Sqrt(denA * denB);
        if (denom < 1e-6) return 0.0;
        return Math.Clamp(num / denom, 0.0, 1.0);
    }

    private static unsafe double ComputeBinaryIoU(Mat a, Mat b)
    {
        byte* pa = (byte*)a.DataPointer;
        byte* pb = (byte*)b.DataPointer;
        int n = a.Rows * a.Cols;

        int inter = 0, union = 0;
        for (int i = 0; i < n; i++)
        {
            bool va = pa[i] > 128;
            bool vb = pb[i] > 128;
            if (va && vb) inter++;
            if (va || vb) union++;
        }

        return union > 0 ? (double)inter / union : 0.0;
    }

    private static unsafe double ComputeChamferSimilarity(Mat charNorm, Mat tplDistMap)
    {
        byte* pc = (byte*)charNorm.DataPointer;
        float* pd = (float*)tplDistMap.DataPointer;
        int n = charNorm.Rows * charNorm.Cols;

        double sumDist = 0;
        int fgCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (pc[i] > 128)
            {
                float d = pd[i];
                sumDist += d > 6.0f ? 6.0f : d;
                fgCount++;
            }
        }
        if (fgCount == 0) return 0.0;
        double meanDist = sumDist / fgCount;
        return Math.Clamp(1.0 - meanDist / 4.0, 0.0, 1.0);
    }

    private static void ApplySauvolaFast(Mat gray, Mat dst)
    {
        int kSize = Math.Clamp((gray.Height / 2) | 1, 15, 51);
        const double k = 0.2;
        const double r = 128.0;

        using var mean = new Mat();
        using var sqr = new Mat();
        using var meanSqr = new Mat();
        using var stdDev = new Mat();

        Cv2.Blur(gray, mean, new Size(kSize, kSize));
        Cv2.Multiply(gray, gray, sqr, 1.0, MatType.CV_32F);
        Cv2.Blur(sqr, meanSqr, new Size(kSize, kSize));

        using var mean32f = new Mat();
        mean.ConvertTo(mean32f, MatType.CV_32F);

        using var variance = new Mat();
        Cv2.Subtract(meanSqr, mean32f.Mul(mean32f), variance);
        Cv2.Max(variance, 0.0, variance);
        Cv2.Sqrt(variance, stdDev);

        using var stdDevTerm = new Mat();
        Cv2.Divide(stdDev, r, stdDevTerm);

        // Phát hiện nền tối chữ sáng từ viền ảnh để tránh Sauvola biến nền phẳng tối thành trắng
        double borderSum = 0;
        int borderCnt = 0;
        for (int x = 0; x < gray.Width; x += Math.Max(1, gray.Width / 32))
        {
            borderSum += gray.At<byte>(0, x) + gray.At<byte>(gray.Height - 1, x);
            borderCnt += 2;
        }
        bool isDarkBg = borderCnt > 0 && (borderSum / borderCnt) < 100.0;

        if (isDarkBg)
        {
            // T = mean * (1 + k * (1 - stdDev / r)) -> luôn CAO hơn nền tối phẳng
            Cv2.Subtract(1.0, stdDevTerm, stdDevTerm);
            Cv2.Multiply(stdDevTerm, k, stdDevTerm);
            Cv2.Add(stdDevTerm, 1.0, stdDevTerm);
            using var thresholdMat = new Mat();
            Cv2.Multiply(mean32f, stdDevTerm, thresholdMat);
            using var offsetMat = new Mat();
            Cv2.Add(thresholdMat, 8.0, offsetMat);
            using var threshold8u = new Mat();
            offsetMat.ConvertTo(threshold8u, MatType.CV_8U);
            Cv2.Compare(gray, threshold8u, dst, CmpType.GT);
        }
        else
        {
            // Sauvola chuẩn cho nền sáng chữ tối: T = mean * (1 + k * (stdDev / r - 1))
            Cv2.Subtract(stdDevTerm, 1.0, stdDevTerm);
            Cv2.Multiply(stdDevTerm, k, stdDevTerm);
            Cv2.Add(stdDevTerm, 1.0, stdDevTerm);

            using var thresholdMat = new Mat();
            Cv2.Multiply(mean32f, stdDevTerm, thresholdMat);

            using var threshold8u = new Mat();
            thresholdMat.ConvertTo(threshold8u, MatType.CV_8U);
            Cv2.Compare(gray, threshold8u, dst, CmpType.GT);
        }
    }

    private static void BinarizePatch(Mat gray, Mat bin, OcrBinarizeMethod method)
    {
        int blockSize = Math.Clamp((gray.Height / 2) | 1, 15, 51);
        switch (method)
        {
            case OcrBinarizeMethod.Sauvola:
                ApplySauvolaFast(gray, bin);
                break;
            case OcrBinarizeMethod.AdaptiveMean:
                Cv2.AdaptiveThreshold(gray, bin, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.Binary, blockSize, 4);
                break;
            case OcrBinarizeMethod.AdaptiveGaussian:
                Cv2.AdaptiveThreshold(gray, bin, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, blockSize, 4);
                break;
            case OcrBinarizeMethod.Otsu:
            default:
                Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                break;
        }
    }

    private static void NormalizeTextPolarity(Mat bin, bool forceInvert)
    {
        if (bin.Width <= 0 || bin.Height <= 0) return;

        // Tôn trọng rõ ràng cờ InvertImage khi người dùng chủ động bật
        if (forceInvert)
        {
            Cv2.BitwiseNot(bin, bin);
            return;
        }

        // Auto-Polarity thông minh khi để mặc định: đảm bảo chữ trắng (255) trên nền đen (0)
        int totalPixels = bin.Width * bin.Height;
        int whiteCount = Cv2.CountNonZero(bin);
        double whiteRatio = (double)whiteCount / totalPixels;

        int borderWhite = 0, borderTotal = 0;
        for (int x = 0; x < bin.Width; x++)
        {
            if (bin.At<byte>(0, x) > 128) borderWhite++;
            if (bin.At<byte>(bin.Height - 1, x) > 128) borderWhite++;
            borderTotal += 2;
        }
        for (int y = 0; y < bin.Height; y++)
        {
            if (bin.At<byte>(y, 0) > 128) borderWhite++;
            if (bin.At<byte>(y, bin.Width - 1) > 128) borderWhite++;
            borderTotal += 2;
        }
        double borderWhiteRatio = borderTotal > 0 ? (double)borderWhite / borderTotal : 0.0;

        if (borderWhiteRatio > 0.50 || (borderWhiteRatio > 0.35 && whiteRatio > 0.45) || whiteRatio > 0.55)
        {
            Cv2.BitwiseNot(bin, bin);
        }
    }

    private static List<Rect> ExtractCandidateBoxes(Mat bin, OcrDefinition def)
    {
        var candidateBoxes = new List<Rect>();
        if (bin.Width <= 0 || bin.Height <= 0) return candidateBoxes;

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int nLabels = Cv2.ConnectedComponentsWithStats(bin, labels, stats, centroids);

        int totalPixels = bin.Width * bin.Height;
        int minArea = def.MinCharArea > 0 ? def.MinCharArea : 6;
        int maxArea = def.MaxCharArea > 0 ? def.MaxCharArea : (int)(totalPixels * 0.70);

        for (int i = 1; i < nLabels; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

            bool isDashCandidate = height >= 2 && width >= 6 && width >= height * 1.8 && area >= 8;
            if (!isDashCandidate && (area < minArea || width < 2 || height < 4)) continue;
            if (area > maxArea || (width > bin.Width * 0.95 && height > bin.Height * 0.85)) continue;
            if (width >= bin.Width * 0.75 && height <= Math.Max(6, (int)(bin.Height * 0.25))) continue;
            if (height >= bin.Height * 0.85 && width <= Math.Max(4, (int)(bin.Width * 0.10))) continue;

            candidateBoxes.Add(new Rect(left, top, width, height));
        }

        return candidateBoxes;
    }

    private static List<Rect> MergeAdjacentAccentsAndDots(List<Rect> boxes, int refCharHeight)
    {
        var result = new List<Rect>(boxes);
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < result.Count; i++)
            {
                for (int j = i + 1; j < result.Count; j++)
                {
                    var r1 = result[i];
                    var r2 = result[j];

                    int overlapX = Math.Min(r1.Right, r2.Right) - Math.Max(r1.Left, r2.Left);
                    int distY = r1.Top > r2.Top ? r1.Top - r2.Bottom : r2.Top - r1.Bottom;

                    if (overlapX > Math.Min(r1.Width, r2.Width) * 0.4 && distY >= 0 && distY <= refCharHeight * 0.35)
                    {
                        result[i] = r1.Union(r2);
                        result.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
                if (merged) break;
            }
        }
        return result;
    }

    private static List<Rect> SplitConnectedGlyphs(List<Rect> boxes, Mat bin)
    {
        var result = new List<Rect>();
        if (boxes.Count == 0) return result;

        double avgHeight = boxes.Average(b => b.Height);
        foreach (var b in boxes)
        {
            if (b.Width > b.Height * 1.25 && b.Width >= 16 && b.Height >= 8)
            {
                var subSplits = FindSplitBoxesByVerticalProjection(bin, b, avgHeight);
                if (subSplits.Count > 1)
                {
                    result.AddRange(subSplits);
                    continue;
                }
            }
            result.Add(b);
        }
        return result;
    }

    private static List<Rect> FindSplitBoxesByVerticalProjection(Mat bin, Rect box, double avgHeight)
    {
        var splits = new List<Rect>();
        if (box.Width <= 0 || box.Height <= 0) return splits;

        using var patch = new Mat(bin, box);
        int w = patch.Width, h = patch.Height;

        int[] rawProj = new int[w];
        for (int x = 0; x < w; x++)
        {
            int cnt = 0;
            for (int y = 0; y < h; y++)
                if (patch.At<byte>(y, x) > 128) cnt++;
            rawProj[x] = cnt;
        }

        // Smooth histogram (3-column moving average)
        double[] proj = new double[w];
        for (int x = 0; x < w; x++)
        {
            int l = Math.Max(0, x - 1), r = Math.Min(w - 1, x + 1);
            double s = 0;
            for (int k = l; k <= r; k++) s += rawProj[k];
            proj[x] = s / (r - l + 1);
        }

        double targetCharWidth = Math.Max(8.0, avgHeight * 0.60);
        int minCharWidth = Math.Max(4, (int)(targetCharWidth * 0.45));
        double valleyThresh = Math.Max(2.0, h * 0.22);

        var cutX = new List<int> { 0 };
        int lastCut = 0;
        for (int x = minCharWidth; x < w - minCharWidth; x++)
        {
            if (x - lastCut < minCharWidth) continue;
            bool isMin = true;
            for (int dx = -2; dx <= 2; dx++)
            {
                int nx = x + dx;
                if (nx >= 0 && nx < w && proj[nx] < proj[x]) { isMin = false; break; }
            }
            if (isMin && proj[x] <= valleyThresh)
            {
                cutX.Add(x);
                lastCut = x;
            }
        }
        cutX.Add(w);

        if (cutX.Count <= 2) return splits;

        for (int i = 0; i < cutX.Count - 1; i++)
        {
            int startX = cutX[i];
            int subW = cutX[i + 1] - startX;
            if (subW < 3) continue;

            var tight = TightenBoundingBox(patch, startX, 0, subW, h);
            if (tight.Width >= 2 && tight.Height >= 4)
                splits.Add(new Rect(box.X + tight.X, box.Y + tight.Y, tight.Width, tight.Height));
        }

        return splits;
    }

    private static Rect TightenBoundingBox(Mat patch, int x, int y, int w, int h)
    {
        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        for (int cy = y; cy < y + h; cy++)
        {
            for (int cx = x; cx < x + w; cx++)
            {
                if (patch.At<byte>(cy, cx) > 128)
                {
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;
                }
            }
        }
        return minX == int.MaxValue ? default : new Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    private static List<Rect> SortReadingOrder(List<Rect> boxes)
    {
        if (boxes.Count <= 1) return boxes;

        double avgH = boxes.Average(r => r.Height);
        double rowTolerance = Math.Max(12.0, avgH * 0.5);

        var rows = new List<List<Rect>>();
        foreach (var b in boxes.OrderBy(r => r.Top + r.Height / 2.0))
        {
            double cy = b.Top + b.Height / 2.0;
            bool added = false;
            foreach (var row in rows)
            {
                double rowCy = row.Average(r => r.Top + r.Height / 2.0);
                if (Math.Abs(cy - rowCy) <= rowTolerance)
                {
                    row.Add(b);
                    added = true;
                    break;
                }
            }
            if (!added) rows.Add(new List<Rect> { b });
        }

        var result = new List<Rect>(boxes.Count);
        foreach (var row in rows.OrderBy(r => r.Average(x => x.Top + x.Height / 2.0)))
            result.AddRange(row.OrderBy(r => r.Left));
        return result;
    }

    private static Rect GetEnclosingRect(IEnumerable<Rect> rects)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var r in rects)
        {
            minX = Math.Min(minX, r.Left);
            minY = Math.Min(minY, r.Top);
            maxX = Math.Max(maxX, r.Right);
            maxY = Math.Max(maxY, r.Bottom);
        }
        return minX == int.MaxValue ? default : new Rect(minX, minY, maxX - minX, maxY - minY);
    }
}
