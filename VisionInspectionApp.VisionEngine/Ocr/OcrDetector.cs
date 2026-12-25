using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed record OcrCharResult(char Character, Rect BoundingBox, double Confidence);

public sealed record OcrResult(
    string Name,
    bool Found,
    string Text,
    double Confidence,
    Rect BoundingBox,
    double Angle,
    bool Pass,
    string ExpectedSpec,
    List<OcrCharResult> Characters,
    string ErrorReason)
{
    public string RecognizedText => Text;
    public string Message => ErrorReason;
    public List<Rect> BoundingBoxes => Characters?
        .Where(c => c.Character != ' ' && c.BoundingBox.Width > 0 && c.BoundingBox.Height > 0)
        .Select(c => c.BoundingBox)
        .ToList() ?? new List<Rect>();

    public OcrResult(string name, bool found, string text, List<Rect> boundingBoxes, double confidence, bool pass, string expectedSpec, string message)
        : this(name, found, text, confidence, default, 0.0, pass, expectedSpec, boundingBoxes?.Select(b => new OcrCharResult('?', b, confidence)).ToList() ?? new(), message)
    {
    }
}

public static partial class OcrDetector
{
    public static OcrResult Detect(
        Mat matBgrOrGray,
        OcrDefinition def,
        Point2d originTeach = default,
        Point2d originFound = default,
        double originAngleDeg = 0.0,
        ImagePreprocessor? preprocessor = null,
        PreprocessSettings? preprocessSettings = null)
    {
        if (matBgrOrGray is null || matBgrOrGray.Empty() || def is null || def.SearchRoi.Width <= 0 || def.SearchRoi.Height <= 0)
        {
            return new OcrResult(
                def?.Name ?? string.Empty,
                Found: false,
                Text: string.Empty,
                Confidence: 0.0,
                BoundingBox: default,
                Angle: 0.0,
                Pass: false,
                ExpectedSpec: def?.ExpectedText ?? string.Empty,
                Characters: new List<OcrCharResult>(),
                ErrorReason: "Ảnh đầu vào hoặc Search ROI không hợp lệ");
        }

        double totalAngleDeg = originAngleDeg + def.SearchRoi.Angle;

        // 1. Trích xuất ROI duỗi thẳng theo góc Origin và góc SearchRoi (ROI First)
        using var patch = Geometry2D.ExtractStraightRoi(matBgrOrGray, def.SearchRoi, originTeach, originFound, originAngleDeg, out var centerFound);
        if (patch.Empty() || patch.Width < 8 || patch.Height < 8)
        {
            return new OcrResult(
                def.Name,
                Found: false,
                Text: string.Empty,
                Confidence: 0.0,
                BoundingBox: default,
                Angle: totalAngleDeg,
                Pass: false,
                ExpectedSpec: def.ExpectedText ?? string.Empty,
                Characters: new List<OcrCharResult>(),
                ErrorReason: "Vùng ROI rỗng hoặc quá nhỏ");
        }

        // 2. Tiền xử lý nếu có cấu hình Tool Preprocess
        Mat processedPatch = patch;
        using var preprocessedOwned = (preprocessor != null && preprocessSettings != null)
            ? preprocessor.Run(patch, preprocessSettings)
            : null;
        if (preprocessedOwned != null && !preprocessedOwned.Empty())
        {
            processedPatch = preprocessedOwned;
        }

        using var patchGrayOwned = processedPatch.Channels() == 1 ? null : processedPatch.CvtColor(ColorConversionCodes.BGR2GRAY);
        Mat gray = patchGrayOwned ?? processedPatch;

        // 3. Định tuyến chính xác cả 3 chế độ: AI Deep Learning, HybridAuto, Non-AI Heuristic
        OcrResult result = def.Engine switch
        {
            OcrEngineMode.DeepLearningOnnx => RunAiOcr(processedPatch, gray, def, totalAngleDeg, centerFound),
            OcrEngineMode.HybridAuto => RunHybridOcr(processedPatch, gray, def, totalAngleDeg, centerFound),
            _ => RunNonAiOcr(gray, def, totalAngleDeg, centerFound)
        };

        return MapResultToGlobal(result, patch.Width, patch.Height, centerFound, totalAngleDeg);
    }

    private static OcrResult RunHybridOcr(Mat processedPatch, Mat gray, OcrDefinition def, double totalAngleDeg, Point2d centerFound)
    {
        string? resolvedPath = OcrModelCatalog.ResolveModelPath(def.OnnxModelPath, out _);
        if (string.IsNullOrEmpty(resolvedPath))
        {
            var nonAiOnly = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
            string note = string.IsNullOrWhiteSpace(nonAiOnly.ErrorReason)
                ? "[Hybrid: Không tìm thấy model AI -> Dùng Non-AI]"
                : $"{nonAiOnly.ErrorReason} [Hybrid: Dùng Non-AI]";
            return nonAiOnly with { ErrorReason = note };
        }

        double minConfNorm = NormalizeConfidenceThreshold(def.MinConfidence);
        var aiRes = RunAiOcr(processedPatch, gray, def, totalAngleDeg, centerFound);

        // Nếu AI đạt tiêu chuẩn và độ tin cậy cao -> trả về ngay (tiết kiệm thời gian, không chạy thừa Non-AI)
        if (aiRes.Found && aiRes.Pass && aiRes.Confidence >= Math.Max(0.75, minConfNorm))
        {
            return aiRes;
        }

        // Nếu AI lỗi, chưa chắc chắn hoặc người dùng đã dạy font riêng -> chạy thêm Non-AI và chọn bản tốt hơn
        bool hasTrained = def.TrainedCharacters != null && def.TrainedCharacters.Count > 0;
        if (!aiRes.Found || !aiRes.Pass || aiRes.Confidence < 0.75 || hasTrained)
        {
            var nonAiRes = RunNonAiOcr(gray, def, totalAngleDeg, centerFound);
            return ChooseBetterResult(aiRes, nonAiRes);
        }

        return aiRes;
    }

    private static OcrResult ChooseBetterResult(OcrResult primary, OcrResult secondary)
    {
        if (primary.Pass && !secondary.Pass) return primary;
        if (secondary.Pass && !primary.Pass) return secondary;
        if (primary.Found && !secondary.Found) return primary;
        if (secondary.Found && !primary.Found) return secondary;
        return secondary.Confidence > primary.Confidence + 0.03 ? secondary : primary;
    }

    private static OcrResult MapResultToGlobal(OcrResult localRes, int patchW, int patchH, Point2d centerFound, double totalAngleDeg)
    {
        if (localRes.Characters.Count == 0 && localRes.BoundingBox.Width <= 0)
            return localRes;

        var globalChars = new List<OcrCharResult>(localRes.Characters.Count);
        foreach (var c in localRes.Characters)
        {
            var b = c.BoundingBox;
            var centerLocal = new Point2d(b.X + b.Width / 2.0, b.Y + b.Height / 2.0);
            var centerGlobal = Geometry2D.MapToGlobal(centerLocal, patchW, patchH, centerFound, totalAngleDeg);
            var globalBox = new Rect(
                (int)Math.Round(centerGlobal.X - b.Width / 2.0),
                (int)Math.Round(centerGlobal.Y - b.Height / 2.0),
                b.Width,
                b.Height);
            globalChars.Add(new OcrCharResult(c.Character, globalBox, c.Confidence));
        }

        Rect globalOverallBox = default;
        if (localRes.BoundingBox.Width > 0 && localRes.BoundingBox.Height > 0)
        {
            var ob = localRes.BoundingBox;
            var obCenterLocal = new Point2d(ob.X + ob.Width / 2.0, ob.Y + ob.Height / 2.0);
            var obCenterGlobal = Geometry2D.MapToGlobal(obCenterLocal, patchW, patchH, centerFound, totalAngleDeg);
            globalOverallBox = new Rect(
                (int)Math.Round(obCenterGlobal.X - ob.Width / 2.0),
                (int)Math.Round(obCenterGlobal.Y - ob.Height / 2.0),
                ob.Width,
                ob.Height);
        }

        return localRes with
        {
            Characters = globalChars,
            BoundingBox = globalOverallBox
        };
    }

    private static double NormalizeConfidenceThreshold(double raw)
    {
        if (double.IsNaN(raw) || raw < 0.0) return 0.0;
        return raw > 1.0 ? Math.Clamp(raw / 100.0, 0.0, 1.0) : raw;
    }

    private static OcrResult EvaluateSpec(
        OcrDefinition def,
        List<OcrCharResult> characters,
        double angleDeg,
        Rect boundingBox,
        string? initialError = null,
        bool preserveExplicitSpaces = false)
    {
        string text = preserveExplicitSpaces
            ? AssembleExplicitSpaceText(characters)
            : AssembleSegmentedText(def, characters);

        bool found = !string.IsNullOrWhiteSpace(text);

        // Tính confidence trung bình trên các ký tự không phải khoảng trắng, luôn đảm bảo thang [0..1]
        var scoredChars = characters.Where(c => c.Character != ' ').ToList();
        double avgConf = scoredChars.Count > 0
            ? Math.Clamp(Math.Round(scoredChars.Average(c => NormalizeConfidenceValue(c.Confidence)), 3), 0.0, 1.0)
            : 0.0;

        bool pass = false;
        string error = initialError ?? string.Empty;

        if (!found)
        {
            return new OcrResult(
                def.Name,
                Found: false,
                Text: string.Empty,
                Confidence: 0.0,
                BoundingBox: boundingBox,
                Angle: angleDeg,
                Pass: false,
                ExpectedSpec: def.ExpectedText ?? string.Empty,
                Characters: characters,
                ErrorReason: string.IsNullOrWhiteSpace(error) ? "Không nhận diện được ký tự nào" : error);
        }

        double minConfNorm = NormalizeConfidenceThreshold(def.MinConfidence);
        bool confPass = avgConf >= minConfNorm;

        switch (def.MatchingMode)
        {
            case OcrMatchingMode.AnyText:
                pass = confPass;
                if (!confPass) error = $"Độ tin cậy ({avgConf:P1}) dưới ngưỡng cho phép ({minConfNorm:P1})";
                break;

            case OcrMatchingMode.ExactMatch:
                bool exact = string.Equals(text, def.ExpectedText?.Trim(), StringComparison.OrdinalIgnoreCase);
                pass = exact && confPass;
                if (!exact) error = $"Chuỗi không khớp: Nhận diện '{text}', Kỳ vọng '{def.ExpectedText}'";
                else if (!confPass) error = $"Độ tin cậy ({avgConf:P1}) dưới ngưỡng ({minConfNorm:P1})";
                break;

            case OcrMatchingMode.Contains:
                bool contains = !string.IsNullOrWhiteSpace(def.ExpectedText) && text.Contains(def.ExpectedText.Trim(), StringComparison.OrdinalIgnoreCase);
                pass = contains && confPass;
                if (!contains) error = $"Chuỗi '{text}' không chứa '{def.ExpectedText}'";
                else if (!confPass) error = $"Độ tin cậy ({avgConf:P1}) dưới ngưỡng ({minConfNorm:P1})";
                break;

            case OcrMatchingMode.RegexPattern:
                bool regexMatch = false;
                try
                {
                    if (!string.IsNullOrWhiteSpace(def.RegexPattern))
                    {
                        regexMatch = Regex.IsMatch(text, def.RegexPattern);
                    }
                }
                catch (Exception ex)
                {
                    error = $"Lỗi biểu thức Regex: {ex.Message}";
                }

                pass = regexMatch && confPass;
                if (!regexMatch && string.IsNullOrWhiteSpace(error)) error = $"Chuỗi '{text}' không khớp định dạng Regex '{def.RegexPattern}'";
                else if (!confPass) error = $"Độ tin cậy ({avgConf:P1}) dưới ngưỡng ({minConfNorm:P1})";
                break;
        }

        return new OcrResult(
            def.Name,
            Found: true,
            Text: text,
            Confidence: avgConf,
            BoundingBox: boundingBox,
            Angle: angleDeg,
            Pass: pass,
            ExpectedSpec: !string.IsNullOrWhiteSpace(def.ExpectedText) ? def.ExpectedText : def.RegexPattern,
            Characters: characters,
            ErrorReason: error);
    }

    private static double NormalizeConfidenceValue(double val)
    {
        if (double.IsNaN(val) || val < 0.0) return 0.0;
        return val > 1.0 ? Math.Clamp(val / 100.0, 0.0, 1.0) : val;
    }

    private static string AssembleExplicitSpaceText(List<OcrCharResult> characters)
    {
        if (characters.Count == 0) return string.Empty;
        var sb = new StringBuilder(characters.Count);
        foreach (var ch in characters)
        {
            sb.Append(ch.Character);
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static string AssembleSegmentedText(OcrDefinition def, List<OcrCharResult> characters)
    {
        if (characters.Count == 0) return string.Empty;
        if (characters.Any(c => c.Character == ' '))
            return AssembleExplicitSpaceText(characters);

        double avgHeight = characters.Average(c => c.BoundingBox.Height);
        double avgWidth = characters.Average(c => c.BoundingBox.Width);

        int spacingThreshold;
        if (def.CharSpacingThreshold > 0)
        {
            spacingThreshold = def.CharSpacingThreshold;
        }
        else
        {
            // Auto adaptive word spacing from median intra-word gap distribution
            var sameLineGaps = new List<int>();
            for (int i = 1; i < characters.Count; i++)
            {
                var prev = characters[i - 1].BoundingBox;
                var curr = characters[i].BoundingBox;
                bool isNewLine = curr.Left < prev.Left - avgWidth * 0.5 || curr.Top > prev.Bottom - avgHeight * 0.15;
                if (!isNewLine)
                {
                    int gap = curr.Left - prev.Right;
                    if (gap >= 0 && gap < avgHeight * 0.65)
                        sameLineGaps.Add(gap);
                }
            }

            double medianInnerGap = sameLineGaps.Count > 0 ? ComputeMedian(sameLineGaps) : avgHeight * 0.14;
            double autoThreshold = Math.Max(avgHeight * 0.44, medianInnerGap * 2.35);
            spacingThreshold = (int)Math.Round(Math.Clamp(autoThreshold, Math.Max(6.0, avgHeight * 0.34), Math.Max(10.0, avgHeight * 0.85)));
        }

        var sb = new StringBuilder(characters.Count + 8);
        for (int i = 0; i < characters.Count; i++)
        {
            if (i > 0)
            {
                var prevBox = characters[i - 1].BoundingBox;
                var currBox = characters[i].BoundingBox;
                bool isNewLine = currBox.Left < prevBox.Left - avgWidth * 0.5 || currBox.Top > prevBox.Bottom - avgHeight * 0.15;
                int spaceGap = currBox.Left - prevBox.Right;
                if (isNewLine || spaceGap >= spacingThreshold)
                {
                    sb.Append(' ');
                }
            }
            sb.Append(characters[i].Character);
        }

        return sb.ToString().Trim();
    }

    private static double ComputeMedian(List<int> values)
    {
        if (values.Count == 0) return 0.0;
        values.Sort();
        int mid = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[mid - 1] + values[mid]) / 2.0
            : values[mid];
    }
}
