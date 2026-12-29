using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OpenCvSharp;
using VisionInspectionApp.Models;
using ZXing;
using ZXing.Common;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Phân tích đặc trưng ảnh bằng OpenCV để hỗ trợ AI chọn ROI, loại tool và thông số gợi ý,
/// đồng thời tạo ảnh JPEG nén có lưới tọa độ pixel gốc để gửi vào LLM Multimodal / MCP image block.
/// </summary>
public static class ImageFeatureAnalyzer
{
    public sealed record BlobSummary(int X, int Y, int Width, int Height, int Area, double CenterX, double CenterY, double Circularity);
    public sealed record CircleSummary(double CenterX, double CenterY, double Radius);
    public sealed record LineSummary(int X1, int Y1, int X2, int Y2, double Length);
    public sealed record CodeSummary(string Format, string Text);

    public static string AnalyzeToJson(Mat source, Roi? roi = null, int maxBlobs = 20)
    {
        if (source == null || source.IsDisposed || source.Empty())
        {
            return JsonSerializer.Serialize(new { error = "Ảnh nguồn trống hoặc chưa được nạp." });
        }

        maxBlobs = Math.Clamp(maxBlobs, 1, 100);

        int offsetX = 0;
        int offsetY = 0;
        Rect cropRect = new(0, 0, source.Width, source.Height);

        if (roi != null && roi.Width > 0 && roi.Height > 0)
        {
            int x = Math.Clamp(roi.X, 0, Math.Max(0, source.Width - 1));
            int y = Math.Clamp(roi.Y, 0, Math.Max(0, source.Height - 1));
            int w = Math.Clamp(roi.Width, 1, source.Width - x);
            int h = Math.Clamp(roi.Height, 1, source.Height - y);
            cropRect = new Rect(x, y, w, h);
            offsetX = x;
            offsetY = y;
        }

        using var work = (cropRect.Width == source.Width && cropRect.Height == source.Height)
            ? source.Clone()
            : new Mat(source, cropRect).Clone();

        using var gray = work.Channels() == 1
            ? work.Clone()
            : work.CvtColor(work.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);

        Cv2.MeanStdDev(gray, out var meanScalar, out var stdScalar);
        double meanBrightness = Math.Round(meanScalar.Val0, 2);
        double stdBrightness = Math.Round(stdScalar.Val0, 2);

        using var otsuLight = new Mat();
        double otsuThreshold = Cv2.Threshold(gray, otsuLight, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        using var otsuDark = new Mat();
        Cv2.BitwiseNot(otsuLight, otsuDark);

        var lightBlobs = ExtractTopBlobs(otsuLight, offsetX, offsetY, maxBlobs);
        var darkBlobs = ExtractTopBlobs(otsuDark, offsetX, offsetY, maxBlobs);

        var circles = ExtractCircles(gray, offsetX, offsetY, 10);
        var lines = ExtractLines(gray, offsetX, offsetY, 10);
        var codes = DetectCodesQuick(gray);

        var result = new
        {
            width = source.Width,
            height = source.Height,
            channels = source.Channels(),
            analyzedRoi = new { x = cropRect.X, y = cropRect.Y, width = cropRect.Width, height = cropRect.Height },
            meanBrightness,
            stdBrightness,
            otsuThreshold = Math.Round(otsuThreshold, 1),
            darkBlobCount = darkBlobs.TotalCount,
            darkBlobs = darkBlobs.Top,
            lightBlobCount = lightBlobs.TotalCount,
            lightBlobs = lightBlobs.Top,
            circles,
            strongLines = lines,
            codes
        };

        return JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }

    public static string EncodeImageWithGridBase64(
        Mat source,
        int maxDimension,
        bool drawGrid,
        IEnumerable<(string Label, Roi Roi, Scalar Color)>? overlayRois,
        out int sentWidth,
        out int sentHeight)
    {
        if (source == null || source.IsDisposed || source.Empty())
        {
            sentWidth = 0;
            sentHeight = 0;
            return string.Empty;
        }

        maxDimension = Math.Clamp(maxDimension, 320, 2048);

        using var bgr = source.Channels() switch
        {
            1 => source.CvtColor(ColorConversionCodes.GRAY2BGR),
            4 => source.CvtColor(ColorConversionCodes.BGRA2BGR),
            _ => source.Clone()
        };

        int origW = bgr.Width;
        int origH = bgr.Height;
        double scale = Math.Min(1.0, (double)maxDimension / Math.Max(origW, origH));
        sentWidth = Math.Max(1, (int)Math.Round(origW * scale));
        sentHeight = Math.Max(1, (int)Math.Round(origH * scale));

        using var resized = scale < 0.999
            ? bgr.Resize(new Size(sentWidth, sentHeight), 0, 0, InterpolationFlags.Area)
            : bgr.Clone();

        if (drawGrid)
        {
            DrawPixelCoordinateGrid(resized, origW, origH, scale);
        }

        if (overlayRois != null)
        {
            foreach (var (label, roi, color) in overlayRois)
            {
                if (roi == null || roi.Width <= 0 || roi.Height <= 0) continue;
                int x = (int)Math.Round(roi.X * scale);
                int y = (int)Math.Round(roi.Y * scale);
                int w = Math.Max(1, (int)Math.Round(roi.Width * scale));
                int h = Math.Max(1, (int)Math.Round(roi.Height * scale));
                Cv2.Rectangle(resized, new Rect(x, y, w, h), color, 2);
                if (!string.IsNullOrWhiteSpace(label))
                {
                    int ly = Math.Max(14, y - 4);
                    Cv2.PutText(resized, label, new Point(Math.Max(2, x), ly), HersheyFonts.HersheySimplex, 0.45, Scalar.Black, 3);
                    Cv2.PutText(resized, label, new Point(Math.Max(2, x), ly), HersheyFonts.HersheySimplex, 0.45, color, 1);
                }
            }
        }

        var encodeParams = new ImageEncodingParam(ImwriteFlags.JpegQuality, 82);
        Cv2.ImEncode(".jpg", resized, out var bytes, encodeParams);
        return Convert.ToBase64String(bytes);
    }

    private static (int TotalCount, List<BlobSummary> Top) ExtractTopBlobs(Mat binary, int offsetX, int offsetY, int maxBlobs)
    {
        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double maxWholeArea = binary.Width * binary.Height * 0.95;

        var list = new List<BlobSummary>();
        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < 16 || area > maxWholeArea) continue;

            var rect = Cv2.BoundingRect(c);
            double perimeter = Cv2.ArcLength(c, true);
            double circularity = perimeter > 0.01 ? (4.0 * Math.PI * area) / (perimeter * perimeter) : 0.0;
            list.Add(new BlobSummary(
                rect.X + offsetX,
                rect.Y + offsetY,
                rect.Width,
                rect.Height,
                (int)Math.Round(area),
                Math.Round(rect.X + offsetX + rect.Width / 2.0, 1),
                Math.Round(rect.Y + offsetY + rect.Height / 2.0, 1),
                Math.Round(Math.Clamp(circularity, 0.0, 1.0), 3)));
        }

        var top = list.OrderByDescending(b => b.Area).Take(maxBlobs).ToList();
        return (list.Count, top);
    }

    private static List<CircleSummary> ExtractCircles(Mat gray, int offsetX, int offsetY, int maxCount)
    {
        var list = new List<CircleSummary>();
        try
        {
            double scale = Math.Min(1.0, 800.0 / Math.Max(gray.Width, gray.Height));
            using var small = scale < 0.999 ? gray.Resize(new Size(), scale, scale, InterpolationFlags.Area) : gray.Clone();
            using var blurred = new Mat();
            Cv2.GaussianBlur(small, blurred, new Size(5, 5), 1.5);

            double minDist = Math.Max(15, Math.Min(small.Width, small.Height) / 10.0);
            int maxRadius = Math.Min(small.Width, small.Height) / 2;
            var circles = Cv2.HoughCircles(blurred, HoughModes.Gradient, 1.2, minDist, param1: 100, param2: 35, minRadius: 6, maxRadius: maxRadius);
            foreach (var c in circles.OrderByDescending(x => x.Radius).Take(maxCount))
            {
                list.Add(new CircleSummary(
                    Math.Round(c.Center.X / scale + offsetX, 1),
                    Math.Round(c.Center.Y / scale + offsetY, 1),
                    Math.Round(c.Radius / scale, 1)));
            }
        }
        catch { }

        return list;
    }

    private static List<LineSummary> ExtractLines(Mat gray, int offsetX, int offsetY, int maxCount)
    {
        var list = new List<LineSummary>();
        try
        {
            double scale = Math.Min(1.0, 800.0 / Math.Max(gray.Width, gray.Height));
            using var small = scale < 0.999 ? gray.Resize(new Size(), scale, scale, InterpolationFlags.Area) : gray.Clone();
            using var edges = new Mat();
            Cv2.Canny(small, edges, 60, 180);

            double minLen = Math.Max(30, Math.Min(small.Width, small.Height) * 0.12);
            var segs = Cv2.HoughLinesP(edges, 1.0, Math.PI / 180.0, 60, minLineLength: minLen, maxLineGap: 10);
            foreach (var s in segs
                .Select(seg =>
                {
                    int x1 = (int)Math.Round(seg.P1.X / scale + offsetX);
                    int y1 = (int)Math.Round(seg.P1.Y / scale + offsetY);
                    int x2 = (int)Math.Round(seg.P2.X / scale + offsetX);
                    int y2 = (int)Math.Round(seg.P2.Y / scale + offsetY);
                    double len = Math.Sqrt((x2 - x1) * (double)(x2 - x1) + (y2 - y1) * (double)(y2 - y1));
                    return new LineSummary(x1, y1, x2, y2, Math.Round(len, 1));
                })
                .OrderByDescending(l => l.Length)
                .Take(maxCount))
            {
                list.Add(s);
            }
        }
        catch { }

        return list;
    }

    private static List<CodeSummary> DetectCodesQuick(Mat gray)
    {
        var list = new List<CodeSummary>();
        try
        {
            int stride = (int)gray.Step();
            byte[] data = new byte[stride * gray.Height];
            System.Runtime.InteropServices.Marshal.Copy(gray.Data, data, 0, data.Length);
            var lum = new RGBLuminanceSource(data, gray.Width, gray.Height, RGBLuminanceSource.BitmapFormat.Gray8);
            var reader = new BarcodeReaderGeneric
            {
                AutoRotate = true,
                Options = new DecodingOptions { TryHarder = false }
            };
            var results = reader.DecodeMultiple(lum);
            if (results != null)
            {
                foreach (var r in results.Take(5))
                {
                    if (!string.IsNullOrWhiteSpace(r?.Text))
                    {
                        list.Add(new CodeSummary(r.BarcodeFormat.ToString(), r.Text));
                    }
                }
            }
        }
        catch { }

        return list;
    }

    private static void DrawPixelCoordinateGrid(Mat canvas, int origW, int origH, double scale)
    {
        int step = PickGridStep(Math.Max(origW, origH));
        var lineColor = new Scalar(0, 220, 220);
        var textColor = new Scalar(0, 255, 255);

        for (int x = step; x < origW; x += step)
        {
            int sx = (int)Math.Round(x * scale);
            Cv2.Line(canvas, new Point(sx, 0), new Point(sx, canvas.Height - 1), lineColor, 1, LineTypes.Link8);
            Cv2.PutText(canvas, x.ToString(), new Point(sx + 2, 13), HersheyFonts.HersheySimplex, 0.36, Scalar.Black, 2);
            Cv2.PutText(canvas, x.ToString(), new Point(sx + 2, 13), HersheyFonts.HersheySimplex, 0.36, textColor, 1);
        }

        for (int y = step; y < origH; y += step)
        {
            int sy = (int)Math.Round(y * scale);
            Cv2.Line(canvas, new Point(0, sy), new Point(canvas.Width - 1, sy), lineColor, 1, LineTypes.Link8);
            Cv2.PutText(canvas, y.ToString(), new Point(3, Math.Max(13, sy - 3)), HersheyFonts.HersheySimplex, 0.36, Scalar.Black, 2);
            Cv2.PutText(canvas, y.ToString(), new Point(3, Math.Max(13, sy - 3)), HersheyFonts.HersheySimplex, 0.36, textColor, 1);
        }

        string corner = $"ORIG {origW}x{origH}px";
        Cv2.PutText(canvas, corner, new Point(6, Math.Max(18, canvas.Height - 8)), HersheyFonts.HersheySimplex, 0.45, Scalar.Black, 3);
        Cv2.PutText(canvas, corner, new Point(6, Math.Max(18, canvas.Height - 8)), HersheyFonts.HersheySimplex, 0.45, new Scalar(0, 255, 160), 1);
    }

    private static int PickGridStep(int maxDim) => maxDim switch
    {
        <= 400 => 50,
        <= 900 => 100,
        <= 1800 => 200,
        <= 3600 => 400,
        _ => 500
    };
}
