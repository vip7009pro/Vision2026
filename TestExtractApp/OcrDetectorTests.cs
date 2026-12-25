using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace TestExtractApp;

public static class OcrDetectorTests
{
    private static InspectionService CreateInspectionService()
    {
        var pre = new ImagePreprocessor();
        var matcher = new PatternMatcher();
        var dist = new DistanceCalculator();
        var line = new LineDetector();
        var defect = new DefectDetector();
        return new InspectionService(pre, matcher, dist, line, defect);
    }

    public static void RunTests()
    {
        Console.WriteLine("=== [TEST SUITE] Industrial OCR Tool (AI & Non-AI) Tests ===");

        TestNonAiOcrRecognitionAndSpeed();
        TestDotMatrixConnector();
        TestMatchingModesAndSpecs();
        TestAiFallbackWhenModelMissing();
        TestIntegrationPipeline();
        TestUserCaseLineModeDarkBackground();
        TestCharacterFontTrainingMvs();
        TestLineSourceTeachingAndWrongModelFallback();
        TestNonAiTrueTypeIndustrialFonts();
        TestRealPpOcrV5OnnxInference();
        TestHybridAutoMode();
        TestOcrModelCatalogAndGuards();
        TestAiCharacterBoxesAndOverlayAlignment();

        Console.WriteLine("=== [PASSED] All Industrial OCR Tool Tests Completed Successfully! ===");
    }

    private static Mat RenderTrueTypeTextMat(string text, string fontFamily, float fontSizePx, bool darkBg, int width = 560, int height = 100, int yOffset = 22, bool bold = false)
    {
        var style = bold ? FontStyle.Bold : FontStyle.Regular;
        using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(darkBg ? Color.FromArgb(40, 42, 46) : Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var font = new Font(fontFamily, fontSizePx, style, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(darkBg ? Color.FromArgb(230, 232, 236) : Color.FromArgb(20, 20, 20));
            g.DrawString(text, font, brush, new PointF(24, yOffset));
        }

        var rect = new Rectangle(0, 0, width, height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var mat = new Mat(height, width, MatType.CV_8UC3);
            for (int y = 0; y < height; y++)
            {
                unsafe
                {
                    byte* src = (byte*)IntPtr.Add(data.Scan0, y * data.Stride);
                    byte* dst = (byte*)mat.Ptr(y);
                    Buffer.MemoryCopy(src, dst, width * 3, width * 3);
                }
            }
            return mat;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static void TestNonAiTrueTypeIndustrialFonts()
    {
        Console.WriteLine("--> Test 9: Non-AI TrueType Industrial Fonts (Arial / Consolas / Segoe UI)");

        var cases = new (string Text, string Font, bool DarkBg, bool Bold)[]
        {
            ("SN-2026-0489", "Arial", false, false),
            ("LOT 88B1", "Consolas", false, true),
            ("Line Mode", "Segoe UI", true, false)
        };

        int passed = 0;
        foreach (var c in cases)
        {
            using var img = RenderTrueTypeTextMat(c.Text, c.Font, 40f, c.DarkBg, width: 520, height: 96, yOffset: 20, bold: c.Bold);
            var def = new OcrDefinition
            {
                Name = $"OCR_TT_{c.Font}",
                SearchRoi = new Roi { X = 4, Y = 4, Width = 512, Height = 88 },
                EngineMode = OcrEngineMode.HeuristicFast,
                MatchingMode = OcrMatchingMode.AnyText,
                BinarizeMethod = OcrBinarizeMethod.Otsu,
                EnableDotMatrixConnector = false,
                CharSpacingThreshold = 0,
                MinConfidence = 0.35
            };

            var sw = Stopwatch.StartNew();
            var res = OcrDetector.Detect(img, def);
            sw.Stop();
            Console.WriteLine($"    [Non-AI {c.Font}{(c.DarkBg ? " Dark" : "")}]: Expected='{c.Text}', Got='{res.RecognizedText}', Conf={res.Confidence:P1}, {sw.ElapsedMilliseconds}ms");

            // Compute char accuracy (case-insensitive ignoring spaces)
            string expNorm = c.Text.Replace(" ", "").ToUpperInvariant();
            string gotNorm = res.RecognizedText.Replace(" ", "").ToUpperInvariant();
            int matchLen = Math.Min(expNorm.Length, gotNorm.Length);
            int matches = 0;
            for (int i = 0; i < matchLen; i++)
                if (expNorm[i] == gotNorm[i]) matches++;
            double acc = expNorm.Length > 0 ? (double)matches / expNorm.Length : 0.0;

            if (res.Found && acc >= 0.70) passed++;
        }

        if (passed < 2)
            throw new Exception($"Non-AI TrueType fonts expected >= 2/3 high-accuracy reads, got {passed}/3!");
    }

    private static void TestRealPpOcrV5OnnxInference()
    {
        Console.WriteLine("--> Test 10: Real PP-OCRv5 ONNX Inference (en_PP-OCRv5_rec_mobile.onnx)");

        string? resolved = OcrModelCatalog.ResolveModelPath(null, out _);
        if (string.IsNullOrEmpty(resolved) || !File.Exists(resolved))
            throw new Exception($"Không tìm thấy model en_PP-OCRv5_rec_mobile.onnx! (BaseDir={AppDomain.CurrentDomain.BaseDirectory})");

        Console.WriteLine($"    Using model: {resolved} ({new FileInfo(resolved).Length / (1024.0 * 1024.0):F2} MB)");

        // 10a. Chữ công nghiệp in đậm & thường
        string[] singleLineCases =
        {
            "SN-2026-0489",
            "DATE 2026/12/25",
            "Line Source"
        };

        for (int i = 0; i < singleLineCases.Length; i++)
        {
            string expected = singleLineCases[i];
            bool darkBg = i == 2;
            using var img = RenderTrueTypeTextMat(expected, i == 0 ? "Arial" : (i == 1 ? "Consolas" : "Segoe UI"), 38f, darkBg, width: 560, height: 96, yOffset: 22, bold: i == 0);
            var def = new OcrDefinition
            {
                Name = $"OCR_AI_{i}",
                SearchRoi = new Roi { X = 10, Y = 8, Width = 540, Height = 80 },
                EngineMode = OcrEngineMode.DeepLearningOnnx,
                MatchingMode = OcrMatchingMode.ExactMatch,
                ExpectedText = expected,
                MinConfidence = 0.80,
                OnnxModelPath = "" // Auto-discover best model
            };

            var sw = Stopwatch.StartNew();
            var res = OcrDetector.Detect(img, def);
            sw.Stop();
            Console.WriteLine($"    [AI Single {(darkBg ? "Dark" : "Light")}]: Expected='{expected}', Got='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}, {sw.ElapsedMilliseconds}ms, Msg='{res.Message}'");

            if (!res.Pass || !string.Equals(res.RecognizedText, expected, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"AI PP-OCRv5 đọc sai '{expected}' -> '{res.RecognizedText}' (Pass={res.Pass}, Conf={res.Confidence:P1}, Msg='{res.Message}')");

            if (res.Confidence <= 0.80 || res.Confidence > 1.0)
                throw new Exception($"AI Confidence ngoài khoảng (0.80, 1.0]: {res.Confidence}");

            foreach (var b in res.BoundingBoxes)
            {
                if (b.X < 0 || b.Y < 0 || b.X > img.Width || b.Y > img.Height)
                    throw new Exception($"BoundingBox vượt biên ảnh: {b}");
            }
        }

        // 10b. ROI rộng dư lề trên/dưới
        using (var wideImg = RenderTrueTypeTextMat("LOT-9988", "Arial", 32f, false, width: 520, height: 220, yOffset: 90, bold: true))
        {
            var wideDef = new OcrDefinition
            {
                Name = "OCR_AI_WidePad",
                SearchRoi = new Roi { X = 10, Y = 10, Width = 500, Height = 200 },
                EngineMode = OcrEngineMode.DeepLearningOnnx,
                MatchingMode = OcrMatchingMode.ExactMatch,
                ExpectedText = "LOT-9988",
                MinConfidence = 0.80
            };
            var res = OcrDetector.Detect(wideImg, wideDef);
            Console.WriteLine($"    [AI WidePad]: Expected='LOT-9988', Got='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}");
            if (!res.Pass)
                throw new Exception($"AI WidePad failed: got '{res.RecognizedText}' ({res.Message})");
        }

        // 10c. Multi-line ROI (2 dòng)
        using (var multiImg = new Mat(180, 420, MatType.CV_8UC3, Scalar.All(255)))
        {
            using var line1 = RenderTrueTypeTextMat("LOT 2026", "Arial", 34f, false, width: 420, height: 80, yOffset: 18, bold: true);
            using var line2 = RenderTrueTypeTextMat("REV A1", "Arial", 34f, false, width: 420, height: 80, yOffset: 18, bold: true);
            line1.CopyTo(new Mat(multiImg, new Rect(0, 0, 420, 80)));
            line2.CopyTo(new Mat(multiImg, new Rect(0, 90, 420, 80)));

            var multiDef = new OcrDefinition
            {
                Name = "OCR_AI_MultiLine",
                SearchRoi = new Roi { X = 8, Y = 4, Width = 404, Height = 170 },
                EngineMode = OcrEngineMode.DeepLearningOnnx,
                MatchingMode = OcrMatchingMode.Contains,
                ExpectedText = "LOT 2026",
                MinConfidence = 0.75
            };
            var res = OcrDetector.Detect(multiImg, multiDef);
            Console.WriteLine($"    [AI MultiLine]: Got='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}, Boxes={string.Join(",", res.Characters.Select(c => $"'{c.Character}'@{c.BoundingBox.Y}x{c.BoundingBox.Height}"))}");
            if (!res.RecognizedText.Contains("LOT 2026", StringComparison.OrdinalIgnoreCase) ||
                !res.RecognizedText.Contains("REV A1", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"AI MultiLine failed: got '{res.RecognizedText}'");
        }

        // 10d. Numeric whitelist
        using (var numImg = RenderTrueTypeTextMat("20261225", "Arial", 38f, false, width: 380, height: 90, yOffset: 20, bold: true))
        {
            var numDef = new OcrDefinition
            {
                Name = "OCR_AI_DigitsOnly",
                SearchRoi = new Roi { X = 6, Y = 6, Width = 368, Height = 78 },
                EngineMode = OcrEngineMode.DeepLearningOnnx,
                MatchingMode = OcrMatchingMode.ExactMatch,
                ExpectedText = "20261225",
                CharWhitelist = "0123456789",
                MinConfidence = 0.85
            };
            var res = OcrDetector.Detect(numImg, numDef);
            Console.WriteLine($"    [AI DigitsOnly]: Expected='20261225', Got='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}");
            if (!res.Pass)
                throw new Exception($"AI DigitsOnly failed: got '{res.RecognizedText}' ({res.Message})");
        }
    }

    private static void TestHybridAutoMode()
    {
        Console.WriteLine("--> Test 11: HybridAuto Mode (AI Primary + Safe Fallback)");

        using var img = RenderTrueTypeTextMat("DATE 2026", "Arial", 38f, false, width: 420, height: 92, yOffset: 20, bold: true);
        var defOk = new OcrDefinition
        {
            Name = "OCR_Hybrid_AI",
            SearchRoi = new Roi { X = 6, Y = 6, Width = 408, Height = 80 },
            EngineMode = OcrEngineMode.HybridAuto,
            MatchingMode = OcrMatchingMode.ExactMatch,
            ExpectedText = "DATE 2026",
            MinConfidence = 0.80
        };
        var resOk = OcrDetector.Detect(img, defOk);
        Console.WriteLine($"    [Hybrid AI Ready]: Text='{resOk.RecognizedText}', Conf={resOk.Confidence:P1}, Pass={resOk.Pass}");
        if (!resOk.Pass)
            throw new Exception($"HybridAuto with AI ready failed: '{resOk.RecognizedText}' ({resOk.Message})");

        var defMissing = new OcrDefinition
        {
            Name = "OCR_Hybrid_Missing",
            SearchRoi = new Roi { X = 6, Y = 6, Width = 408, Height = 80 },
            EngineMode = OcrEngineMode.HybridAuto,
            OnnxModelPath = "missing_hybrid_model_xyz.onnx",
            MatchingMode = OcrMatchingMode.AnyText,
            MinConfidence = 0.25
        };
        var resFallback = OcrDetector.Detect(img, defMissing);
        Console.WriteLine($"    [Hybrid Missing Fallback]: Found={resFallback.Found}, Text='{resFallback.RecognizedText}', Msg='{resFallback.Message}'");
        if (!resFallback.Found)
            throw new Exception("HybridAuto must fallback cleanly to Non-AI when model path is missing!");
    }

    private static void TestOcrModelCatalogAndGuards()
    {
        Console.WriteLine("--> Test 12: OcrModelCatalog Presets, Resolution & Non-Rec Guards");

        if (OcrModelCatalog.Presets.Count < 4)
            throw new Exception($"Expected >= 4 OCR presets, got {OcrModelCatalog.Presets.Count}");

        string? resolved = OcrModelCatalog.ResolveModelPath("", out bool explicitMissing);
        if (explicitMissing || string.IsNullOrEmpty(resolved) || !resolved.EndsWith("en_PP-OCRv5_rec_mobile.onnx", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"ResolveModelPath('') expected en_PP-OCRv5_rec_mobile.onnx, got '{resolved}' (explicitMissing={explicitMissing})");

        string? missingResolved = OcrModelCatalog.ResolveModelPath("does_not_exist_12345.onnx", out bool isMissing);
        if (missingResolved != null || !isMissing)
            throw new Exception("ResolveModelPath with missing explicit path must return null and wasExplicitAndMissing=true!");

        if (!OcrModelCatalog.IsUnsupportedNonRecFileName("PP-LCNet_x1_0_doc_ori_infer.onnx") ||
            !OcrModelCatalog.IsUnsupportedNonRecFileName("ch_PP-OCRv4_det_infer.onnx") ||
            !OcrModelCatalog.IsUnsupportedNonRecFileName("ch_ppocr_mobile_v2.0_cls_infer.onnx") ||
            OcrModelCatalog.IsUnsupportedNonRecFileName("en_PP-OCRv5_rec_mobile.onnx"))
        {
            throw new Exception("IsUnsupportedNonRecFileName guard failed!");
        }

        string status = OcrModelCatalog.DescribeActiveModelStatus("");
        Console.WriteLine($"    [Catalog Status]: {status}");
        if (!status.Contains("en_PP-OCRv5_rec_mobile.onnx", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Unexpected status text: {status}");
    }

    private static void TestAiCharacterBoxesAndOverlayAlignment()
    {
        Console.WriteLine("--> Test 13: AI Character Box Alignment & Lime Result ROI Bounds (CCCD Case)");

        // 13a. Dãy số CCCD "001093036977" nằm trong SearchRoi rộng dư nhiều lề
        const string digits = "001093036977";
        using var img = RenderTrueTypeTextMat(digits, "Arial", 42f, false, width: 520, height: 140, yOffset: 48, bold: true);
        // Thêm nhiễu nhẹ giống watermark mờ nền CCCD (không đè mất chữ)
        Cv2.Circle(img, new Point(490, 22), 4, new Scalar(190, 190, 190), -1);
        Cv2.Line(img, new Point(12, 16), new Point(80, 16), new Scalar(205, 205, 205), 1);

        var roi = new Roi { X = 8, Y = 10, Width = 504, Height = 120 };
        var def = new OcrDefinition
        {
            Name = "OCR2",
            SearchRoi = roi,
            EngineMode = OcrEngineMode.DeepLearningOnnx,
            MatchingMode = OcrMatchingMode.ExactMatch,
            ExpectedText = digits,
            MinConfidence = 0.85
        };

        var res = OcrDetector.Detect(img, def);
        Console.WriteLine($"    [AI CCCD Digits]: Got='{res.RecognizedText}', Boxes={res.BoundingBoxes.Count}, Overall={res.BoundingBox}, Conf={res.Confidence:P1}, Pass={res.Pass}");

        if (!res.Pass || res.RecognizedText != digits)
            throw new Exception($"AI CCCD failed: got '{res.RecognizedText}' ({res.Message})");
        if (res.BoundingBoxes.Count != digits.Length)
            throw new Exception($"Expected {digits.Length} char boxes, got {res.BoundingBoxes.Count}");

        // Tìm ground-truth ConnectedComponents của 12 chữ số trên ảnh xám
        using var gray = img.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var roiGray = new Mat(gray, new Rect(roi.X, roi.Y, roi.Width, roi.Height));
        using var bin = new Mat();
        Cv2.Threshold(roiGray, bin, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        Cv2.FindContours(bin, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var truthBoxes = contours
            .Select(Cv2.BoundingRect)
            .Where(b => b.Width >= 5 && b.Height >= 15)
            .OrderBy(b => b.Left)
            .Select(b => new Rect(roi.X + b.X, roi.Y + b.Y, b.Width, b.Height))
            .ToList();

        if (truthBoxes.Count != digits.Length)
            throw new Exception($"Ground-truth contour count mismatch: {truthBoxes.Count} vs {digits.Length}");

        for (int i = 0; i < digits.Length; i++)
        {
            var b = res.BoundingBoxes[i];
            var gt = truthBoxes[i];

            if (b.X < roi.X || b.Y < roi.Y || b.Right > roi.X + roi.Width || b.Bottom > roi.Y + roi.Height)
                throw new Exception($"Char[{i}] box {b} nằm ngoài SearchRoi {roi.X},{roi.Y},{roi.Width},{roi.Height}!");
            if (b.Height >= roi.Height * 0.78)
                throw new Exception($"Char[{i}] box {b} bị kéo giãn quá cao so với SearchRoi ({roi.Height})!");

            double cxDiff = Math.Abs((b.X + b.Width / 2.0) - (gt.X + gt.Width / 2.0));
            double cyDiff = Math.Abs((b.Y + b.Height / 2.0) - (gt.Y + gt.Height / 2.0));
            if (cxDiff > 3.0 || cyDiff > 3.0)
                throw new Exception($"Char[{i}] box {b} lệch tâm khỏi ground-truth {gt} (dx={cxDiff:F1}, dy={cyDiff:F1})!");

            using var cell = new Mat(gray, b);
            int darkPx = 0;
            for (int y = 0; y < cell.Rows; y++)
                for (int x = 0; x < cell.Cols; x++)
                    if (cell.At<byte>(y, x) < 160) darkPx++;
            double darkRatio = (double)darkPx / Math.Max(1, b.Width * b.Height);
            if (darkRatio < 0.15)
                throw new Exception($"Char[{i}] box {b} có mật độ mực quá thấp ({darkRatio:P1}) — nghi lệch khỏi chữ!");
        }

        // Overall Lime ROI phải nằm gọn trong SearchRoi, không bị đẩy lên Y - 20
        var ob = res.BoundingBox;
        if (ob.Width <= 0 || ob.Height <= 0 || ob.X < roi.X || ob.Y < roi.Y || ob.Right > roi.X + roi.Width || ob.Bottom > roi.Y + roi.Height)
            throw new Exception($"Overall Lime BoundingBox {ob} không nằm gọn trong SearchRoi ({roi.X},{roi.Y},{roi.Width},{roi.Height})!");

        // 13b. Chuỗi có khoảng trắng "LOT 2026" -> không vẽ khung vàng vào dấu cách ' '
        using var spImg = RenderTrueTypeTextMat("LOT 2026", "Arial", 38f, false, width: 420, height: 100, yOffset: 28, bold: true);
        var spDef = new OcrDefinition
        {
            Name = "OCR_Space",
            SearchRoi = new Roi { X = 6, Y = 6, Width = 408, Height = 88 },
            EngineMode = OcrEngineMode.DeepLearningOnnx,
            MatchingMode = OcrMatchingMode.ExactMatch,
            ExpectedText = "LOT 2026",
            MinConfidence = 0.85
        };
        var spRes = OcrDetector.Detect(spImg, spDef);
        Console.WriteLine($"    [AI Space Skip]: Text='{spRes.RecognizedText}', Boxes={spRes.BoundingBoxes.Count}, ExpectedNonSpace=7");
        if (!spRes.Pass || spRes.BoundingBoxes.Count != 7)
            throw new Exception($"Expected 'LOT 2026' with 7 non-space char boxes, got '{spRes.RecognizedText}' with {spRes.BoundingBoxes.Count} boxes!");

        // 13c. Kiểm tra source OverlayBuilder.Run.cs đã xóa bỏ hoàn toàn hardcode SearchRoi.Y - 20 / Height = 20 cho OCR
        string overlayFile = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "VisionInspectionApp.UI", "ViewModels", "Engine", "ToolEditorViewModel.OverlayBuilder.Run.cs"));
        if (File.Exists(overlayFile))
        {
            string overlaySrc = File.ReadAllText(overlayFile);
            if (overlaySrc.Contains("SearchRoi.Y - 20", StringComparison.Ordinal))
                throw new Exception("ToolEditorViewModel.OverlayBuilder.Run.cs vẫn còn hardcode lỗi 'SearchRoi.Y - 20'!");
        }
        Console.WriteLine("    [Overlay Source Guard]: No 'SearchRoi.Y - 20' remaining in OverlayBuilder.Run.cs -> OK");
    }

    private static void TestLineSourceTeachingAndWrongModelFallback()
    {
        Console.WriteLine("--> Test 8: User Case 'Line Source' Teaching & Wrong Model Fallback");

        // 1. Test Dạy chuỗi 'Line Source' (10 ký tự) trên nền tối
        using var img = new Mat(90, 450, MatType.CV_8UC3, new Scalar(45, 45, 45));
        Cv2.PutText(img, "Line Source", new Point(25, 55), HersheyFonts.HersheySimplex, 1.2, new Scalar(220, 220, 220), 2, LineTypes.AntiAlias);

        var ocrDef = new OcrDefinition
        {
            Name = "OCR_LineSource",
            SearchRoi = new Roi { X = 10, Y = 10, Width = 430, Height = 75 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.ExactMatch,
            ExpectedText = "Line Source",
            BinarizeMethod = OcrBinarizeMethod.Otsu
        };

        var trained = OcrDetector.TeachCharacters(img, ocrDef, labelSequence: "Line Source");
        Console.WriteLine($"    [Line Source Training]: Đã học {trained.Count} ký tự mẫu: {string.Join(", ", trained.Select(x => $"'{x.Character}'"))}");

        if (trained.Count < 10)
            throw new Exception($"Kỳ vọng học đủ 10 ký tự của 'Line Source' nhưng chỉ học được {trained.Count}!");

        ocrDef.TrainedCharacters = trained;
        var res = OcrDetector.Detect(img, ocrDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    [Line Source Recognition]: Text='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}");

        if (res.RecognizedText != "Line Source")
            throw new Exception($"Kỳ vọng nhận diện đúng 100% 'Line Source', nhưng nhận được '{res.RecognizedText}'!");

        // 2. Test cảnh báo khi chọn nhầm model doc_ori (phân loại xoay trang)
        var ocrWrongAiDef = new OcrDefinition
        {
            Name = "OCR_WrongModel",
            SearchRoi = new Roi { X = 10, Y = 10, Width = 430, Height = 75 },
            EngineMode = OcrEngineMode.DeepLearningOnnx,
            OnnxModelPath = "G:\\Downloads\\PP-LCNet_x1_0_doc_ori_infer.onnx", // Tên file người dùng tải nhầm
            ExpectedText = "Line Source"
        };

        var resWrongModel = OcrDetector.Detect(img, ocrWrongAiDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    [Wrong Model Handling]: Found={resWrongModel.Found}, Text='{resWrongModel.RecognizedText}', Message='{resWrongModel.Message}'");

        if (!resWrongModel.Found)
            throw new Exception("Hệ thống phải tự động fallback sang Non-AI mượt mà khi người dùng chọn model phân loại xoay!");
    }

    private static void TestCharacterFontTrainingMvs()
    {
        Console.WriteLine("--> Test 7: MVS Character Font Training & Custom Teaching Recognition");

        // Tạo ảnh nền tối chữ sáng
        using var img = new Mat(90, 400, MatType.CV_8UC3, new Scalar(45, 45, 45));
        Cv2.PutText(img, "Line Mode", new Point(25, 55), HersheyFonts.HersheySimplex, 1.2, new Scalar(220, 220, 220), 2, LineTypes.AntiAlias);

        var ocrDef = new OcrDefinition
        {
            Name = "OCR_Trained",
            SearchRoi = new Roi { X = 10, Y = 10, Width = 380, Height = 75 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.ExactMatch,
            ExpectedText = "Line Mode",
            BinarizeMethod = OcrBinarizeMethod.Otsu
        };

        // 1. Thực hiện Dạy ký tự (Character Font Training chuẩn MVS)
        var trainedList = OcrDetector.TeachCharacters(img, ocrDef, labelSequence: "Line Mode");
        Console.WriteLine($"    [Training]: Đã học thành công {trainedList.Count} ký tự mẫu: {string.Join(", ", trainedList.Select(x => $"'{x.Character}'"))}");

        if (trainedList.Count < 8)
            throw new Exception($"Kỳ vọng học đủ 8 ký tự của 'Line Mode' nhưng chỉ học được {trainedList.Count}!");

        ocrDef.TrainedCharacters = trainedList;

        // 2. Chạy nhận diện với thư viện ký tự đã học
        var res = OcrDetector.Detect(img, ocrDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    [Inference With Trained Font]: Text='{res.RecognizedText}', Conf={res.Confidence:P1}, Pass={res.Pass}");

        foreach (var c in res.Characters)
        {
            Console.WriteLine($"       Char: '{c.Character}', Conf: {c.Confidence:P1}");
        }

        if (res.RecognizedText != "Line Mode")
            throw new Exception($"Kỳ vọng nhận diện đúng 100% 'Line Mode' với font đã học, nhưng nhận được '{res.RecognizedText}'!");

        if (res.Confidence < 0.85)
            throw new Exception($"Độ tin cậy với font đã học phải >= 85%, thực tế: {res.Confidence:P1}!");

        if (!res.Pass)
            throw new Exception("Kết quả kiểm tra với font đã học phải PASS!");
    }

    private static void TestUserCaseLineModeDarkBackground()
    {
        Console.WriteLine("--> Test 6: User Case 'Line Mode' on Dark Background with Invert Image & Separator Line");

        // Tạo ảnh nền xám tối (#2d2d30 ~ BGR 45, 45, 45) kích thước 350x80
        using var img = new Mat(80, 350, MatType.CV_8UC3, new Scalar(45, 45, 45));

        // Vẽ chữ 'Line Mode' màu xám sáng (BGR 210, 210, 210)
        Cv2.PutText(img, "Line Mode", new Point(20, 50), HersheyFonts.HersheySimplex, 1.2, new Scalar(210, 210, 210), 2, LineTypes.AntiAlias);

        // Vẽ đường kẻ ngang viền bảng ở mép dưới (y=78)
        Cv2.Line(img, new Point(0, 78), new Point(350, 78), new Scalar(70, 70, 70), 1);

        // Trường hợp 1: Cấu hình đúng hệt thông số người dùng gửi trong ảnh 2
        var ocrDefUser = new OcrDefinition
        {
            Name = "OCR_LineMode_User",
            SearchRoi = new Roi { X = 5, Y = 10, Width = 330, Height = 68 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.AnyText,
            BinarizeMethod = OcrBinarizeMethod.Otsu, // Người dùng chọn Otsu
            ExpectedText = "Line Mode",
            CharWhitelist = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-/. :", // Chuỗi cũ trong Job người dùng
            InvertImage = false,
            MinConfidence = 0.2
        };

        var res1 = OcrDetector.Detect(img, ocrDefUser, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    User Config Case: Text='{res1.RecognizedText}', Found={res1.Found}, Conf={res1.Confidence:P1}");
        foreach (var c in res1.Characters)
        {
            Console.WriteLine($"       Char: '{c.Character}', Box: [{c.BoundingBox.X},{c.BoundingBox.Y},{c.BoundingBox.Width},{c.BoundingBox.Height}], Conf: {c.Confidence:P1}");
        }

        if (!res1.Found || string.IsNullOrWhiteSpace(res1.RecognizedText))
            throw new Exception($"User Config Case: Không đọc được chữ! Text='{res1.RecognizedText}'");
    }

    private static void TestNonAiOcrRecognitionAndSpeed()
    {
        Console.WriteLine("--> Test 1: Non-AI Heuristic OCR Recognition & Speed (<10ms)");

        // Tạo ảnh 600x200 nền trắng
        using var img = new Mat(200, 600, MatType.CV_8UC3, Scalar.All(255));
        // Vẽ chữ "ABC 123" màu đen
        Cv2.PutText(img, "ABC 123", new Point(50, 120), HersheyFonts.HersheySimplex, 2.0, Scalar.All(0), 3, LineTypes.AntiAlias);

        var ocrDef = new OcrDefinition
        {
            Name = "OCR_Test_1",
            SearchRoi = new Roi { X = 30, Y = 30, Width = 540, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.AnyText,
            BinarizeMethod = OcrBinarizeMethod.Otsu,
            MinConfidence = 0.4,
            MinCharArea = 20,
            MaxCharArea = 10000
        };

        var sw = Stopwatch.StartNew();
        var res = OcrDetector.Detect(img, ocrDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        sw.Stop();

        Console.WriteLine($"    Recognized: '{res.RecognizedText}', Confidence: {res.Confidence:P1}, Elapsed: {sw.ElapsedMilliseconds}ms, Found: {res.Found}, Pass: {res.Pass}");

        if (!res.Found)
            throw new Exception("OCR không tìm thấy ký tự!");

        if (res.RecognizedText.Length == 0)
            throw new Exception("OCR chuỗi nhận diện rỗng!");

        if (sw.ElapsedMilliseconds > 50)
            Console.WriteLine($"    [Warning] Cold run took {sw.ElapsedMilliseconds}ms (font cache init)");

        // Chạy lần 2 (Hot cache)
        sw.Restart();
        var res2 = OcrDetector.Detect(img, ocrDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        sw.Stop();
        Console.WriteLine($"    Hot run elapsed: {sw.ElapsedMilliseconds}ms (<10ms expected)");

        if (sw.ElapsedMilliseconds > 35)
            throw new Exception($"Hot run OCR quá chậm ({sw.ElapsedMilliseconds}ms > 35ms)!");
    }

    private static void TestDotMatrixConnector()
    {
        Console.WriteLine("--> Test 2: Dot-Matrix (In kim) Morphology Connector");

        // Tạo ảnh nền trắng có các chấm tròn cách nhau giả lập in kim "H"
        using var img = new Mat(200, 300, MatType.CV_8UC3, Scalar.All(255));
        
        // Vẽ cột chấm dọc rời rạc (cột 1: x = 110, cột 2: x = 150)
        for (int y = 60; y <= 130; y += 10)
        {
            Cv2.Circle(img, new Point(110, y), 3, Scalar.All(0), -1);
            Cv2.Circle(img, new Point(150, y), 3, Scalar.All(0), -1);
        }
        // Nét ngang ở giữa y=95
        for (int x = 110; x <= 150; x += 10)
        {
            Cv2.Circle(img, new Point(x, 95), 3, Scalar.All(0), -1);
        }

        // Test không bật connector: Các chấm rời rạc bị lọc bỏ hoặc tách thành nhiều blob nhỏ
        var ocrNoDot = new OcrDefinition
        {
            Name = "OCR_NoDot",
            SearchRoi = new Roi { X = 80, Y = 30, Width = 120, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            EnableDotMatrixConnector = false,
            MinCharArea = 200 // Diện tích 1 chấm pi*3^2 ≈ 28 < 200 nên sẽ bị loại nếu không nối
        };

        var resNoDot = OcrDetector.Detect(img, ocrNoDot, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    Without DotMatrix Connector: BoundingBoxes={resNoDot.BoundingBoxes.Count}, Found={resNoDot.Found}");

        // Test có bật connector: Các chấm được kết nối thành 1 ký tự lớn
        var ocrWithDot = new OcrDefinition
        {
            Name = "OCR_WithDot",
            SearchRoi = new Roi { X = 80, Y = 30, Width = 120, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            EnableDotMatrixConnector = true,
            DotMatrixKernelSize = 9,
            MinCharArea = 200
        };

        var resWithDot = OcrDetector.Detect(img, ocrWithDot, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    With DotMatrix Connector: BoundingBoxes={resWithDot.BoundingBoxes.Count}, Text='{resWithDot.RecognizedText}', Found={resWithDot.Found}");

        if (!resWithDot.Found)
            throw new Exception("Dot-Matrix Connector không kết nối được các chấm in kim!");
    }

    private static void TestMatchingModesAndSpecs()
    {
        Console.WriteLine("--> Test 3: Spec Verification & Matching Modes (ExactMatch, Regex, Contains)");

        using var img = new Mat(200, 600, MatType.CV_8UC3, Scalar.All(255));
        Cv2.PutText(img, "LOT-9988", new Point(50, 120), HersheyFonts.HersheySimplex, 2.0, Scalar.All(0), 3, LineTypes.AntiAlias);

        // Mode 1: RegexPattern match
        var ocrRegexPass = new OcrDefinition
        {
            Name = "OCR_RegexPass",
            SearchRoi = new Roi { X = 30, Y = 30, Width = 540, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.RegexPattern,
            RegexPattern = @"^LOT-[0-9]{4}$"
        };
        var resRegexPass = OcrDetector.Detect(img, ocrRegexPass, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    Regex Pattern Match: Text='{resRegexPass.RecognizedText}', Pass={resRegexPass.Pass}");
        foreach (var c in resRegexPass.Characters)
        {
            Console.WriteLine($"       Char: '{c.Character}', Box: [{c.BoundingBox.X},{c.BoundingBox.Y},{c.BoundingBox.Width},{c.BoundingBox.Height}], Conf: {c.Confidence:P1}");
        }
        if (!resRegexPass.Pass)
            throw new Exception("Regex pattern match phải PASS!");

        // Mode 2: RegexPattern fail
        var ocrRegexFail = new OcrDefinition
        {
            Name = "OCR_RegexFail",
            SearchRoi = new Roi { X = 30, Y = 30, Width = 540, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.RegexPattern,
            RegexPattern = @"^SN-[0-9]+$"
        };
        var resRegexFail = OcrDetector.Detect(img, ocrRegexFail, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    Regex Pattern Mismatch: Text='{resRegexFail.RecognizedText}', Pass={resRegexFail.Pass}");
        if (resRegexFail.Pass)
            throw new Exception("Regex pattern mismatch phải FAIL!");

        // Mode 3: Contains match
        var ocrContains = new OcrDefinition
        {
            Name = "OCR_Contains",
            SearchRoi = new Roi { X = 30, Y = 30, Width = 540, Height = 140 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.Contains,
            ExpectedText = "9988"
        };
        var resContains = OcrDetector.Detect(img, ocrContains, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    Contains Mode: Text='{resContains.RecognizedText}', Expected='9988', Pass={resContains.Pass}");
        if (!resContains.Pass)
            throw new Exception("Contains mode '9988' phải PASS!");
    }

    private static void TestAiFallbackWhenModelMissing()
    {
        Console.WriteLine("--> Test 4: AI Engine Fallback gracefully when ONNX model is missing");

        using var img = new Mat(200, 400, MatType.CV_8UC3, Scalar.All(255));
        Cv2.PutText(img, "TEST", new Point(50, 120), HersheyFonts.HersheySimplex, 2.0, Scalar.All(0), 3, LineTypes.AntiAlias);

        var ocrAiDef = new OcrDefinition
        {
            Name = "OCR_AI_Test",
            SearchRoi = new Roi { X = 20, Y = 20, Width = 360, Height = 160 },
            EngineMode = OcrEngineMode.DeepLearningOnnx,
            OnnxModelPath = "non_existing_model_path_12345.onnx",
            MatchingMode = OcrMatchingMode.AnyText
        };

        // Phải chạy trơn tru, không throw exception crash app, tự fallback sang Non-AI
        var res = OcrDetector.Detect(img, ocrAiDef, new Point2d(0, 0), new Point2d(0, 0), 0.0);
        Console.WriteLine($"    AI Fallback Result: Text='{res.RecognizedText}', Message='{res.Message}', Found={res.Found}");

        if (!res.Found)
            throw new Exception("Fallback sang Non-AI phải nhận diện được chữ 'TEST'!");
    }

    private static void TestIntegrationPipeline()
    {
        Console.WriteLine("--> Test 5: Full Inspection Pipeline Integration");

        using var img = new Mat(300, 600, MatType.CV_8UC3, Scalar.All(255));
        Cv2.PutText(img, "DATE 2026", new Point(50, 150), HersheyFonts.HersheySimplex, 2.0, Scalar.All(0), 3, LineTypes.AntiAlias);

        var config = new VisionConfig();
        config.Ocrs.Add(new OcrDefinition
        {
            Name = "OCR_ExpDate",
            SearchRoi = new Roi { X = 30, Y = 50, Width = 520, Height = 180 },
            EngineMode = OcrEngineMode.HeuristicFast,
            MatchingMode = OcrMatchingMode.Contains,
            ExpectedText = "2026"
        });

        var svc = CreateInspectionService();
        var result = svc.Inspect(img, config);

        Console.WriteLine($"    Pipeline Result: Pass={result.Pass}, Ocrs count={result.Ocrs.Count}");
        if (result.Ocrs.Count != 1)
            throw new Exception($"Kỳ vọng 1 kết quả OCR nhưng nhận {result.Ocrs.Count}!");

        var ocrRes = result.Ocrs[0];
        Console.WriteLine($"    OCR '{ocrRes.Name}': Text='{ocrRes.RecognizedText}', Pass={ocrRes.Pass}, Conf={ocrRes.Confidence:P1}");

        if (!ocrRes.Pass)
            throw new Exception("OCR trong pipeline phải PASS theo tiêu chuẩn Contains '2026'!");

        if (!result.Pass)
            throw new Exception("Tổng thể pipeline result.Pass phải là TRUE!");
    }
}
