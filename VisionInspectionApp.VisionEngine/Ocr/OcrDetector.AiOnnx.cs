using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public static partial class OcrDetector
{
    private sealed record OnnxModelEntry(
        InferenceSession Session,
        string[] Dictionary,
        string InputName,
        int ReqChannels,
        int ReqHeight,
        int ReqWidth,
        long FileSize,
        DateTime LastWriteUtc,
        bool IsValidRecModel,
        string? InvalidReason);

    private static readonly ConcurrentDictionary<string, OnnxModelEntry> _onnxEntryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _onnxInitLock = new();

    private const string AsciiEnDictFallback =
        "0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~!\"#$%&'()*+,-./";
    private const string CrnnIndustrialFallback =
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-/. :";

    private static OcrResult RunAiOcr(Mat processedBgrOrGray, Mat gray, OcrDefinition def, double totalAngleDeg, Point2d centerFound)
    {
        // Guard: phát hiện sớm tên file không phải model OCR recognition
        if (!string.IsNullOrWhiteSpace(def.OnnxModelPath) && OcrModelCatalog.IsUnsupportedNonRecFileName(def.OnnxModelPath))
        {
            var fallbackRes = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
            return fallbackRes with
            {
                ErrorReason = $"[AI Nhắc Nhở: File '{Path.GetFileName(def.OnnxModelPath)}' không phải model nhận diện chữ (rec). Vui lòng dùng en_PP-OCRv5_rec_mobile.onnx hoặc model có đuôi '_rec*.onnx'. Đã fallback sang Non-AI.]"
            };
        }

        string? modelPath = OcrModelCatalog.ResolveModelPath(def.OnnxModelPath, out bool wasExplicitAndMissing);
        if (string.IsNullOrEmpty(modelPath))
        {
            var fallbackRes = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
            string tag = wasExplicitAndMissing
                ? $"[AI Model not found: '{Path.GetFileName(def.OnnxModelPath)}' -> Fallback to Non-AI]"
                : "[AI Model not found in models/ocr/ -> Fallback to Non-AI]";
            string note = string.IsNullOrWhiteSpace(fallbackRes.ErrorReason)
                ? tag
                : $"{fallbackRes.ErrorReason} {tag}";
            return fallbackRes with { ErrorReason = note };
        }

        try
        {
            var entry = GetOrLoadOnnxEntry(modelPath);
            if (!entry.IsValidRecModel)
            {
                var fallbackRes = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
                return fallbackRes with
                {
                    ErrorReason = $"[AI Nhắc Nhở: {entry.InvalidReason} Đã tự động chuyển sang Non-AI.]"
                };
            }

            // Chuẩn bị ảnh làm việc giữ nguyên 3 kênh BGR cho PaddleOCR PP-OCRv3/v4/v5
            using var bgrOwned = processedBgrOrGray.Channels() == 1
                ? processedBgrOrGray.CvtColor(ColorConversionCodes.GRAY2BGR)
                : (processedBgrOrGray.Channels() == 4
                    ? processedBgrOrGray.CvtColor(ColorConversionCodes.BGRA2BGR)
                    : null);
            Mat colorSrc = bgrOwned ?? processedBgrOrGray;

            Mat workColor = colorSrc;
            using var modifiedOwned = PrepareAiInputModifiers(colorSrc, def);
            if (modifiedOwned != null) workColor = modifiedOwned;

            var allowedFilter = BuildAiWhitelistSet(def);

            // Tách dòng / cắt sát vùng chữ thông minh bên trong Search ROI
            var lineRegions = ExtractTextLineRegionsForAi(workColor, out bool hasExcessivePadding);

            var allChars = new List<OcrCharResult>();
            if (lineRegions.Count >= 2)
            {
                for (int i = 0; i < lineRegions.Count; i++)
                {
                    var r = lineRegions[i];
                    var lineChars = RunOnnxSingleLine(entry, workColor, r, def, allowedFilter, out _);
                    if (lineChars.Count == 0) continue;

                    if (allChars.Count > 0)
                    {
                        var prev = allChars[^1].BoundingBox;
                        allChars.Add(new OcrCharResult(' ', new Rect(prev.Right, prev.Top, 2, prev.Height), 1.0));
                    }
                    allChars.AddRange(lineChars);
                }
            }
            else if (lineRegions.Count == 1 && hasExcessivePadding)
            {
                var tightRect = lineRegions[0];
                var tightChars = RunOnnxSingleLine(entry, workColor, tightRect, def, allowedFilter, out double tightConf);
                if (tightChars.Count > 0 && tightConf >= 0.85)
                {
                    allChars = tightChars;
                }
                else
                {
                    var fullRect = new Rect(0, 0, workColor.Width, workColor.Height);
                    var fullChars = RunOnnxSingleLine(entry, workColor, fullRect, def, allowedFilter, out double fullConf);
                    allChars = (fullChars.Count > 0 && (tightChars.Count == 0 || fullConf > tightConf))
                        ? fullChars
                        : tightChars;
                }
            }
            else
            {
                var fullRect = new Rect(0, 0, workColor.Width, workColor.Height);
                allChars = RunOnnxSingleLine(entry, workColor, fullRect, def, allowedFilter, out _);
            }

            var overallBox = allChars.Count > 0
                ? GetEnclosingRect(allChars.Where(c => c.Character != ' ').Select(c => c.BoundingBox))
                : new Rect(0, 0, workColor.Width, workColor.Height);

            return EvaluateSpec(def, allChars, totalAngleDeg, overallBox, preserveExplicitSpaces: true);
        }
        catch (Exception ex)
        {
            var fallbackRes = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
            return fallbackRes with { ErrorReason = $"[AI Error: {ex.Message} -> Fallback to Non-AI]" };
        }
    }

    private static Mat? PrepareAiInputModifiers(Mat colorSrc, OcrDefinition def)
    {
        bool needInvert = def.InvertImage;
        bool needDotMatrix = def.EnableDotMatrixConnector && def.DotMatrixKernelSize >= 2;
        if (!needInvert && !needDotMatrix) return null;

        var dst = colorSrc.Clone();
        if (needInvert)
            Cv2.BitwiseNot(dst, dst);

        if (needDotMatrix)
        {
            int kSize = Math.Clamp(def.DotMatrixKernelSize, 2, 15);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kSize, kSize));
            // Dùng Erode nhẹ trên chữ tối nền sáng hoặc Dilate trên chữ sáng nền tối để nối chấm in kim
            using var g = dst.CvtColor(ColorConversionCodes.BGR2GRAY);
            double borderMean = (g.At<byte>(0, 0) + g.At<byte>(0, g.Width - 1) + g.At<byte>(g.Height - 1, 0) + g.At<byte>(g.Height - 1, g.Width - 1)) * 0.25;
            Cv2.MorphologyEx(dst, dst, borderMean < 128 ? MorphTypes.Close : MorphTypes.Open, kernel);
        }
        return dst;
    }

    private static OnnxModelEntry GetOrLoadOnnxEntry(string path)
    {
        var fi = new FileInfo(path);
        if (_onnxEntryCache.TryGetValue(path, out var existing) &&
            existing.FileSize == fi.Length &&
            existing.LastWriteUtc == fi.LastWriteTimeUtc)
        {
            return existing;
        }

        lock (_onnxInitLock)
        {
            fi.Refresh();
            if (_onnxEntryCache.TryGetValue(path, out existing) &&
                existing.FileSize == fi.Length &&
                existing.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                return existing;
            }

            var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2))
            };

            var session = new InferenceSession(path, options);
            var inputName = session.InputMetadata.Keys.First();
            var inDims = session.InputMetadata[inputName].Dimensions;
            var outName = session.OutputMetadata.Keys.First();
            var outDims = session.OutputMetadata[outName].Dimensions;

            // Kiểm tra model phải là Text Recognition (output 3D [B, T, C])
            bool isValid = true;
            string? invalidReason = null;
            if (OcrModelCatalog.IsUnsupportedNonRecFileName(path))
            {
                isValid = false;
                invalidReason = $"File '{Path.GetFileName(path)}' không phải model nhận diện chữ (_rec).";
            }
            else if (outDims.Length != 3)
            {
                isValid = false;
                invalidReason = $"Model '{Path.GetFileName(path)}' có đầu ra {outDims.Length}D (không phải CTC 3D [B,T,C] của model OCR Recognition).";
            }
            else if (inDims.Length >= 4 && inDims[2] == 224 && inDims[3] == 224)
            {
                isValid = false;
                invalidReason = $"Model '{Path.GetFileName(path)}' là model phân loại xoay trang (224x224), không phải model nhận diện chữ.";
            }

            int reqChannels = inDims.Length >= 2 && inDims[1] > 0 ? inDims[1] : 3;
            int reqHeight = inDims.Length >= 3 && inDims[2] > 0 ? inDims[2] : 48;
            int reqWidth = inDims.Length >= 4 && inDims[3] > 0 ? inDims[3] : -1;

            int numClasses = (outDims.Length == 3 && outDims[2] > 0) ? outDims[2] : 0;
            string[] dictionary = isValid ? LoadCharacterDictionary(session, path, numClasses) : Array.Empty<string>();

            var created = new OnnxModelEntry(
                session,
                dictionary,
                inputName,
                reqChannels,
                reqHeight,
                reqWidth,
                fi.Length,
                fi.LastWriteTimeUtc,
                isValid,
                invalidReason);

            _onnxEntryCache[path] = created;
            return created;
        }
    }

    private static string[] LoadCharacterDictionary(InferenceSession session, string modelPath, int numClasses)
    {
        List<string>? rawChars = null;

        // 1. Ưu tiên cao nhất: metadata "character" nhúng sẵn trong ONNX của RapidOCR / PaddleOCR
        try
        {
            var meta = session.ModelMetadata.CustomMetadataMap;
            if (meta != null && meta.TryGetValue("character", out string? charBlob) && !string.IsNullOrEmpty(charBlob))
            {
                var lines = charBlob.Split('\n');
                var parsed = new List<string>(lines.Length);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].TrimEnd('\r');
                    if (i == lines.Length - 1 && line.Length == 0) continue;
                    parsed.Add(line);
                }
                if (parsed.Count >= 10)
                    rawChars = parsed;
            }
        }
        catch { }

        // 2. Sidecar dict files cùng thư mục
        if (rawChars == null)
        {
            string? dir = Path.GetDirectoryName(modelPath);
            string baseName = Path.GetFileNameWithoutExtension(modelPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string[] candidates =
                {
                    Path.Combine(dir, $"{baseName}.dict.txt"),
                    Path.Combine(dir, $"{baseName}_dict.txt"),
                    Path.Combine(dir, "dict.txt"),
                    Path.Combine(dir, "en_dict.txt"),
                    Path.Combine(dir, "ppocrv5_en_dict.txt"),
                    Path.Combine(dir, "ppocr_keys_v1.txt")
                };

                foreach (var c in candidates)
                {
                    if (!File.Exists(c)) continue;
                    var lines = File.ReadAllLines(c);
                    if (lines.Length >= 10)
                    {
                        rawChars = lines.ToList();
                        break;
                    }
                }
            }
        }

        // 3. Fallback chính xác theo thứ tự ASCII chuẩn PaddleOCR
        if (rawChars == null)
        {
            string fallback = (numClasses >= 40 && numClasses <= 43)
                ? CrnnIndustrialFallback
                : AsciiEnDictFallback;
            rawChars = fallback.Select(ch => ch.ToString()).ToList();
        }

        // Căn chỉnh theo chuẩn CTCLabelDecode: index 0 = blank, 1..N = chars, cuối = space (nếu numClasses == N + 2)
        int targetLen = numClasses > 0 ? numClasses : rawChars.Count + 2;
        var table = new string[Math.Max(targetLen, rawChars.Count + 2)];
        table[0] = string.Empty; // CTC blank
        for (int i = 0; i < rawChars.Count && i + 1 < table.Length; i++)
        {
            table[i + 1] = rawChars[i];
        }
        if (numClasses == 0 || numClasses >= rawChars.Count + 2)
        {
            table[rawChars.Count + 1] = " ";
        }
        return table;
    }

    private static List<Rect> ExtractTextLineRegionsForAi(Mat colorSrc, out bool hasExcessivePadding)
    {
        hasExcessivePadding = false;
        int w = colorSrc.Width, h = colorSrc.Height;
        if (h < 28 || w < 16)
            return new List<Rect> { new(0, 0, w, h) };

        using var gray = colorSrc.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var gradX = new Mat();
        Cv2.Sobel(gray, gradX, MatType.CV_16S, 1, 0, ksize: 3);
        using var absGrad = new Mat();
        Cv2.ConvertScaleAbs(gradX, absGrad);
        using var ink = new Mat();
        Cv2.Threshold(absGrad, ink, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        // Tính horizontal projection (số pixel cạnh dọc ở mỗi hàng y)
        double[] rowSum = new double[h];
        double maxRow = 0;
        for (int y = 0; y < h; y++)
        {
            int cnt = 0;
            for (int x = 0; x < w; x++)
                if (ink.At<byte>(y, x) > 128) cnt++;
            rowSum[y] = cnt;
            if (cnt > maxRow) maxRow = cnt;
        }

        if (maxRow < 4)
            return new List<Rect> { new(0, 0, w, h) };

        double activeThresh = Math.Max(2.0, maxRow * 0.14);
        var bands = new List<(int Top, int Bottom)>();
        int start = -1;
        for (int y = 0; y < h; y++)
        {
            if (rowSum[y] >= activeThresh)
            {
                if (start < 0) start = y;
            }
            else if (start >= 0)
            {
                bands.Add((start, y));
                start = -1;
            }
        }
        if (start >= 0) bands.Add((start, h));

        // Gộp các dải sát nhau (< 6px hoặc < 12% chiều cao dải)
        var merged = new List<(int Top, int Bottom)>();
        foreach (var b in bands)
        {
            if (b.Bottom - b.Top < 5) continue;
            if (merged.Count > 0 && b.Top - merged[^1].Bottom <= Math.Max(6, (int)((merged[^1].Bottom - merged[^1].Top) * 0.25)))
            {
                merged[^1] = (merged[^1].Top, b.Bottom);
            }
            else
            {
                merged.Add(b);
            }
        }

        if (merged.Count == 0)
            return new List<Rect> { new(0, 0, w, h) };

        // Cắt ngang & dọc sát từng dải dòng chữ để không bị nén thừa nền trắng
        var rects = new List<Rect>(merged.Count);
        foreach (var (top, bottom) in merged)
        {
            int bandH = bottom - top;
            int padY = Math.Max(6, (int)Math.Round(bandH * 0.28));
            int padX = Math.Max(8, (int)Math.Round(bandH * 0.35));
            int y0 = Math.Max(0, top - padY);
            int y1 = Math.Min(h, bottom + padY);
            int x0 = 0;
            int x1 = w;

            int leftX = w, rightX = 0;
            for (int x = 0; x < w; x++)
            {
                int colCnt = 0;
                for (int y = top; y < bottom; y++)
                    if (ink.At<byte>(y, x) > 128) colCnt++;
                if (colCnt >= 2)
                {
                    if (x < leftX) leftX = x;
                    if (x > rightX) rightX = x;
                }
            }
            if (rightX > leftX + 8)
            {
                x0 = Math.Max(0, leftX - padX);
                x1 = Math.Min(w, rightX + padX + 1);
            }

            rects.Add(new Rect(x0, y0, Math.Max(8, x1 - x0), Math.Max(8, y1 - y0)));
        }

        if (rects.Count == 1 && rects[0].Height < h * 0.60)
        {
            hasExcessivePadding = true;
        }
        return rects;
    }

    private static List<OcrCharResult> RunOnnxSingleLine(
        OnnxModelEntry entry,
        Mat colorSrc,
        Rect roiRect,
        OcrDefinition def,
        HashSet<char>? allowedFilter,
        out double avgConf)
    {
        using var cropRaw = new Mat(colorSrc, roiRect);
        const int borderPad = 4;
        using var padded = new Mat();
        Cv2.CopyMakeBorder(cropRaw, padded, borderPad, borderPad, borderPad, borderPad, BorderTypes.Replicate);

        var (inputTensor, resizedW, imgW) = BuildPaddleRecTensor(padded, entry);
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(entry.InputName, inputTensor) };

        using var outputs = entry.Session.Run(inputs);
        var outputTensor = outputs.First().AsTensor<float>();

        var chars = DecodeCtcOutput(outputTensor, entry.Dictionary, allowedFilter, roiRect, resizedW, imgW, borderPad, out avgConf);
        return RefineAiCharacterBoxes(cropRaw, def, chars, roiRect);
    }

    private static List<OcrCharResult> RefineAiCharacterBoxes(
        Mat cropRaw,
        OcrDefinition def,
        List<OcrCharResult> ctcChars,
        Rect roiRect)
    {
        var nonSpaceIndices = new List<int>();
        for (int i = 0; i < ctcChars.Count; i++)
        {
            if (ctcChars[i].Character != ' ')
                nonSpaceIndices.Add(i);
        }

        int nonSpaceCount = nonSpaceIndices.Count;
        if (nonSpaceCount == 0 || cropRaw.Empty() || cropRaw.Width < 4 || cropRaw.Height < 4)
            return ctcChars;

        using var grayOwned = cropRaw.Channels() == 1 ? null : cropRaw.CvtColor(ColorConversionCodes.BGR2GRAY);
        Mat grayCrop = grayOwned ?? cropRaw;

        using var bin = new Mat();
        Cv2.Threshold(grayCrop, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        // workColor đã đảo màu nếu def.InvertImage == true nên luôn auto-normalize về chữ trắng nền đen
        NormalizeTextPolarity(bin, forceInvert: false);

        if (def.EnableDotMatrixConnector && def.DotMatrixKernelSize >= 2)
        {
            int kSize = Math.Clamp(def.DotMatrixKernelSize, 2, 25);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kSize, kSize));
            Cv2.MorphologyEx(bin, bin, MorphTypes.Close, kernel);
        }

        var localDef = new OcrDefinition
        {
            MinCharArea = Math.Max(4, Math.Min(def.MinCharArea, (int)Math.Max(6, cropRaw.Height * cropRaw.Height * 0.01))),
            MaxCharArea = def.MaxCharArea > 0 ? def.MaxCharArea : (int)(bin.Width * bin.Height * 0.75)
        };

        var boxes = ExtractCandidateBoxes(bin, localDef);
        if (boxes.Count < Math.Max(1, nonSpaceCount / 2))
        {
            int blockSize = Math.Clamp((grayCrop.Height / 2) | 1, 15, 51);
            using var altBin = new Mat();
            Cv2.AdaptiveThreshold(grayCrop, altBin, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, blockSize, 6);
            NormalizeTextPolarity(altBin, forceInvert: false);
            var altBoxes = ExtractCandidateBoxes(altBin, localDef);
            if (Math.Abs(altBoxes.Count - nonSpaceCount) < Math.Abs(boxes.Count - nonSpaceCount) || altBoxes.Count > boxes.Count)
            {
                altBin.CopyTo(bin);
                boxes = altBoxes;
            }
        }

        if (boxes.Count == 0)
            return ctcChars;

        var tallBoxes = boxes.Where(b => b.Height >= 6).Select(b => b.Height).ToList();
        int refH = tallBoxes.Count > 0 ? (int)Math.Max(8.0, ComputeMedian(tallBoxes)) : Math.Max(8, cropRaw.Height / 2);

        boxes = MergeAdjacentAccentsAndDots(boxes, refH);
        boxes = SplitConnectedGlyphs(boxes, bin);
        boxes = boxes.OrderBy(b => b.Left).ToList();

        // Loại dần nhiễu nền / watermark nếu thừa box so với số ký tự AI đọc được
        if (boxes.Count > nonSpaceCount)
        {
            boxes = PruneOutlierGlyphBoxes(boxes, nonSpaceCount);
        }

        // Tách thêm các box rộng nhất tại thung lũng chiếu dọc nếu vẫn thiếu box do chữ dính nhau
        if (boxes.Count < nonSpaceCount)
        {
            boxes = ForceSplitWidestGlyphBoxes(boxes, bin, nonSpaceCount);
        }

        boxes = boxes.OrderBy(b => b.Left).ToList();
        var refined = new List<OcrCharResult>(ctcChars);

        if (boxes.Count == nonSpaceCount)
        {
            for (int k = 0; k < nonSpaceCount; k++)
            {
                int idx = nonSpaceIndices[k];
                var b = boxes[k];
                var globalLocalBox = new Rect(roiRect.X + b.X, roiRect.Y + b.Y, b.Width, b.Height);
                refined[idx] = refined[idx] with { BoundingBox = globalLocalBox };
            }
        }
        else
        {
            // Fallback sát vùng ink thực tế (không kéo giãn full chiều cao roiRect)
            int inkLeft = boxes.Min(b => b.Left);
            int inkTop = boxes.Min(b => b.Top);
            int inkRight = boxes.Max(b => b.Right);
            int inkBottom = boxes.Max(b => b.Bottom);
            int inkW = Math.Max(1, inkRight - inkLeft);
            int inkH = Math.Max(1, inkBottom - inkTop);

            double sliceW = (double)inkW / nonSpaceCount;
            for (int k = 0; k < nonSpaceCount; k++)
            {
                int idx = nonSpaceIndices[k];
                int sx = Math.Clamp((int)Math.Floor(inkLeft + k * sliceW), 0, bin.Width - 1);
                int ex = Math.Clamp((int)Math.Ceiling(inkLeft + (k + 1) * sliceW), sx + 1, bin.Width);
                var tight = TightenBoundingBox(bin, sx, inkTop, ex - sx, inkH);
                Rect chosen = (tight.Width >= 2 && tight.Height >= 4)
                    ? tight
                    : new Rect(sx, inkTop, Math.Max(2, ex - sx), inkH);
                var globalLocalBox = new Rect(roiRect.X + chosen.X, roiRect.Y + chosen.Y, chosen.Width, chosen.Height);
                refined[idx] = refined[idx] with { BoundingBox = globalLocalBox };
            }
        }

        // Căn chỉnh lại box dấu cách ' ' nằm gọn giữa 2 ký tự liền kề
        for (int i = 0; i < refined.Count; i++)
        {
            if (refined[i].Character != ' ') continue;
            var prevBox = i > 0 ? refined[i - 1].BoundingBox : roiRect;
            var nextBox = i + 1 < refined.Count ? refined[i + 1].BoundingBox : roiRect;
            int sx = prevBox.Right;
            int sw = Math.Max(1, nextBox.Left - prevBox.Right);
            refined[i] = refined[i] with { BoundingBox = new Rect(sx, prevBox.Top, sw, Math.Max(1, prevBox.Height)) };
        }

        return refined;
    }

    private static List<Rect> PruneOutlierGlyphBoxes(List<Rect> boxes, int targetCount)
    {
        if (boxes.Count <= targetCount) return boxes;

        var areas = boxes.Select(b => b.Width * b.Height).ToList();
        double medianArea = Math.Max(1.0, ComputeMedian(areas));
        var mainBoxes = boxes.Where(b => (b.Width * b.Height) >= medianArea * 0.35).ToList();
        if (mainBoxes.Count == 0) mainBoxes = boxes;

        double mainTop = ComputeMedian(mainBoxes.Select(b => b.Top).ToList());
        double mainBottom = ComputeMedian(mainBoxes.Select(b => b.Bottom).ToList());
        double mainHeight = Math.Max(1.0, mainBottom - mainTop);

        double ScoreKeep(Rect b)
        {
            double ov = Math.Max(0.0, Math.Min(b.Bottom, mainBottom) - Math.Max(b.Top, mainTop));
            double ovRatio = ov / Math.Max(1.0, Math.Min(b.Height, mainHeight));
            double areaRatio = Math.Min(1.0, (b.Width * b.Height) / medianArea);
            double verticalPenalty = ovRatio < 0.35 ? -2.0 : 0.0;
            double tinyPenalty = (b.Width * b.Height) < medianArea * 0.28 ? -1.5 : 0.0;
            return verticalPenalty + tinyPenalty + ovRatio * 1.2 + areaRatio * 0.8;
        }

        return boxes
            .OrderByDescending(ScoreKeep)
            .Take(targetCount)
            .OrderBy(b => b.Left)
            .ToList();
    }

    private static List<Rect> ForceSplitWidestGlyphBoxes(List<Rect> boxes, Mat bin, int targetCount)
    {
        var list = new List<Rect>(boxes);
        int safety = targetCount - list.Count + 4;
        while (list.Count < targetCount && safety-- > 0)
        {
            double avgH = list.Average(b => b.Height);
            int minSplittableW = Math.Max(10, (int)Math.Round(avgH * 0.72));
            int widestIdx = -1;
            int maxW = minSplittableW - 1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Width > maxW)
                {
                    maxW = list[i].Width;
                    widestIdx = i;
                }
            }
            if (widestIdx < 0) break;

            var b = list[widestIdx];
            int startX = Math.Max(b.Left + 2, b.Left + (int)Math.Round(b.Width * 0.25));
            int endX = Math.Min(b.Right - 2, b.Left + (int)Math.Round(b.Width * 0.75));
            if (endX <= startX) break;

            int bestCut = (startX + endX) / 2;
            int bestVal = int.MaxValue;
            for (int x = startX; x <= endX; x++)
            {
                int colSum = 0;
                for (int y = b.Top; y < b.Bottom; y++)
                    if (bin.At<byte>(y, x) > 128) colSum++;
                if (colSum < bestVal)
                {
                    bestVal = colSum;
                    bestCut = x;
                }
            }

            var leftTight = TightenBoundingBox(bin, b.Left, b.Top, Math.Max(1, bestCut - b.Left), b.Height);
            var rightTight = TightenBoundingBox(bin, bestCut, b.Top, Math.Max(1, b.Right - bestCut), b.Height);
            if (leftTight.Width < 2 || rightTight.Width < 2) break;

            list.RemoveAt(widestIdx);
            list.Add(leftTight);
            list.Add(rightTight);
        }
        return list;
    }

    private static (DenseTensor<float> Tensor, int ResizedW, int ImgW) BuildPaddleRecTensor(Mat bgrPad, OnnxModelEntry entry)
    {
        int imgC = entry.ReqChannels;
        int imgH = entry.ReqHeight;
        int minW = entry.ReqWidth > 0 ? entry.ReqWidth : 320;

        double ratio = (double)bgrPad.Width / Math.Max(1, bgrPad.Height);
        double maxWhRatio = Math.Max((double)minW / imgH, ratio);
        int imgW = entry.ReqWidth > 0 ? entry.ReqWidth : Math.Clamp((int)Math.Ceiling(imgH * maxWhRatio), minW, 2048);
        int resizedW = Math.Clamp((int)Math.Ceiling(imgH * ratio), 1, imgW);

        using var resized = new Mat();
        Cv2.Resize(bgrPad, resized, new Size(resizedW, imgH), interpolation: imgH < bgrPad.Height ? InterpolationFlags.Area : InterpolationFlags.Linear);

        var tensor = new DenseTensor<float>(new[] { 1, imgC, imgH, imgW });

        if (imgC == 3)
        {
            for (int y = 0; y < imgH; y++)
            {
                for (int x = 0; x < resizedW; x++)
                {
                    var v = resized.At<Vec3b>(y, x);
                    tensor[0, 0, y, x] = (v.Item0 / 255.0f - 0.5f) / 0.5f;
                    tensor[0, 1, y, x] = (v.Item1 / 255.0f - 0.5f) / 0.5f;
                    tensor[0, 2, y, x] = (v.Item2 / 255.0f - 0.5f) / 0.5f;
                }
            }
        }
        else
        {
            using var g = resized.Channels() == 1 ? null : resized.CvtColor(ColorConversionCodes.BGR2GRAY);
            Mat srcG = g ?? resized;
            for (int y = 0; y < imgH; y++)
            {
                for (int x = 0; x < resizedW; x++)
                {
                    tensor[0, 0, y, x] = (srcG.At<byte>(y, x) / 255.0f - 0.5f) / 0.5f;
                }
            }
        }

        return (tensor, resizedW, imgW);
    }

    private static HashSet<char>? BuildAiWhitelistSet(OcrDefinition def)
    {
        string wl = def.CharWhitelist ?? string.Empty;
        if (string.IsNullOrWhiteSpace(wl)) return null;

        // Nếu đang dùng bộ ký tự đầy đủ mặc định -> không khóa argmax để AI tận dụng toàn bộ từ điển
        string trimmed = wl.Trim();
        if (trimmed.Contains("ABCDEFGHIJKLMNOPQRSTUVWXYZ", StringComparison.Ordinal) &&
            trimmed.Contains("abcdefghijklmnopqrstuvwxyz", StringComparison.Ordinal) &&
            trimmed.Contains("0123456789", StringComparison.Ordinal))
            return null;

        if (string.Equals(trimmed, "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-/. :", StringComparison.Ordinal))
            return null;

        var set = new HashSet<char>(wl);
        if (!string.IsNullOrWhiteSpace(def.ExpectedText))
        {
            foreach (char c in def.ExpectedText) set.Add(c);
        }
        return set.Count > 0 ? set : null;
    }

    private static List<OcrCharResult> DecodeCtcOutput(
        Tensor<float> tensor,
        string[] dict,
        HashSet<char>? allowedFilter,
        Rect roiRect,
        int resizedW,
        int imgW,
        int borderPad,
        out double avgConfidence)
    {
        var dims = tensor.Dimensions;
        int timeSteps = dims[1];
        int numClasses = dims[2];

        // Tự động phát hiện output đã softmax (RapidOCR ONNX mặc định có Softmax) hay là raw logits
        bool isAlreadyProb = CheckIsProbabilityDistribution(tensor, numClasses);

        bool[]? allowedIdx = null;
        if (allowedFilter != null)
        {
            allowedIdx = new bool[numClasses];
            allowedIdx[0] = true; // always allow blank
            for (int c = 1; c < numClasses && c < dict.Length; c++)
            {
                string tok = dict[c];
                if (tok.Length == 1 && allowedFilter.Contains(tok[0]))
                    allowedIdx[c] = true;
            }
        }

        double activeSteps = Math.Max(1.0, timeSteps * (resizedW / (double)Math.Max(1, imgW)));
        double paddedWidth = roiRect.Width + 2.0 * borderPad;
        double pxPerStep = paddedWidth / activeSteps;

        var results = new List<OcrCharResult>();
        var confs = new List<double>();
        int prevClass = 0;

        for (int t = 0; t < timeSteps; t++)
        {
            int bestIdx = 0;
            float bestRaw = float.NegativeInfinity;

            for (int c = 0; c < numClasses; c++)
            {
                if (allowedIdx != null && !allowedIdx[c]) continue;
                float val = tensor[0, t, c];
                if (val > bestRaw)
                {
                    bestRaw = val;
                    bestIdx = c;
                }
            }

            if (bestIdx != 0 && bestIdx != prevClass && bestIdx < dict.Length)
            {
                string token = dict[bestIdx];
                if (!string.IsNullOrEmpty(token))
                {
                    double prob = isAlreadyProb
                        ? Math.Clamp(bestRaw, 0.0, 1.0)
                        : ComputeSingleClassSoftmax(tensor, t, bestIdx, numClasses, bestRaw);

                    double rawX = t * pxPerStep - borderPad;
                    int charX = roiRect.X + Math.Clamp((int)Math.Floor(rawX), 0, Math.Max(0, roiRect.Width - 1));
                    int charW = Math.Clamp((int)Math.Ceiling(pxPerStep * 1.4), 2, Math.Max(2, roiRect.Right - charX));
                    var box = new Rect(charX, roiRect.Y, charW, roiRect.Height);

                    foreach (char ch in token)
                    {
                        results.Add(new OcrCharResult(ch, box, Math.Round(prob, 3)));
                        if (ch != ' ') confs.Add(prob);
                    }
                }
            }
            prevClass = bestIdx;
        }

        avgConfidence = confs.Count > 0 ? Math.Clamp(confs.Average(), 0.0, 1.0) : 0.0;
        return results;
    }

    private static bool CheckIsProbabilityDistribution(Tensor<float> tensor, int numClasses)
    {
        double sum = 0.0;
        float minV = float.PositiveInfinity, maxV = float.NegativeInfinity;
        for (int c = 0; c < numClasses; c++)
        {
            float v = tensor[0, 0, c];
            sum += v;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }
        return minV >= -0.02f && maxV <= 1.02f && sum >= 0.92 && sum <= 1.08;
    }

    private static double ComputeSingleClassSoftmax(Tensor<float> tensor, int t, int targetIdx, int numClasses, float maxLogit)
    {
        double sumExp = 0.0;
        for (int c = 0; c < numClasses; c++)
            sumExp += Math.Exp(tensor[0, t, c] - maxLogit);
        if (sumExp <= 0.0) return 0.0;
        return Math.Clamp(Math.Exp(tensor[0, t, targetIdx] - maxLogit) / sumExp, 0.0, 1.0);
    }
}
