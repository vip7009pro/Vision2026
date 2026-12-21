using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed record MatchResult(Point2d Position, double Score, double AngleDeg, Rect MatchRect, System.Collections.Generic.List<Point2d>? FeaturePoints = null);

public static class ShapeModelTrainer
{
    public static ShapeModelDefinition Train(Mat templateGray, int featureCount = 300, int binCount = 16)
    {
        if (templateGray is null) throw new ArgumentNullException(nameof(templateGray));
        if (templateGray.Empty()) return new ShapeModelDefinition();

        featureCount = Math.Clamp(featureCount, 50, 2000);
        binCount = Math.Clamp(binCount, 8, 64);

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(templateGray, gx, MatType.CV_32F, 1, 0, ksize: 3);
        Cv2.Sobel(templateGray, gy, MatType.CV_32F, 0, 1, ksize: 3);

        var w = templateGray.Width;
        var h = templateGray.Height;
        if (w <= 0 || h <= 0) return new ShapeModelDefinition();

        var cx = w / 2;
        var cy = h / 2;

        var candidates = new List<(float Mag, int X, int Y, int Bin)>(w * h / 8);

        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var dx = gx.At<float>(y, x);
                var dy = gy.At<float>(y, x);
                var mag = MathF.Sqrt(dx * dx + dy * dy);
                if (mag < 20.0f) continue;

                var a = MathF.Atan2(dy, dx);
                if (a < 0) a += MathF.Tau;
                var bin = (int)MathF.Floor(a * binCount / MathF.Tau);
                if (bin < 0) bin = 0;
                if (bin >= binCount) bin = binCount - 1;
                candidates.Add((mag, x, y, bin));
            }
        }

        candidates.Sort((a, b) => b.Mag.CompareTo(a.Mag));

        var model = new ShapeModelDefinition
        {
            TemplateWidth = w,
            TemplateHeight = h,
            BinCount = binCount
        };

        var minDist2 = 9;
        for (var i = 0; i < candidates.Count && model.Features.Count < featureCount; i++)
        {
            var c = candidates[i];
            var keep = true;
            for (var j = 0; j < model.Features.Count; j++)
            {
                var f = model.Features[j];
                var fx = f.Dx + cx;
                var fy = f.Dy + cy;
                var ddx = c.X - fx;
                var ddy = c.Y - fy;
                if (ddx * ddx + ddy * ddy < minDist2)
                {
                    keep = false;
                    break;
                }
            }

            if (!keep) continue;

            var dx0 = c.X - cx;
            var dy0 = c.Y - cy;
            var weight = (int)Math.Clamp(c.Mag, 1.0f, 255.0f);
            model.Features.Add(new ShapeFeatureDefinition
            {
                Dx = dx0,
                Dy = dy0,
                Bin = c.Bin,
                Weight = weight
            });
        }

        model.FeatureCount = model.Features.Count;
        return model;
    }
}

public static class MvpShapeTrainer
{
    public static List<Point[]> ExtractContours(Mat gray, int edgeThresh, int lengthThresh, Mat? eraserMask = null)
    {
        if (gray is null || gray.Empty()) return new List<Point[]>();

        using var prep = gray.Channels() == 1 ? gray.Clone() : gray.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var canny = new Mat();
        Cv2.Canny(prep, canny, edgeThresh, edgeThresh * 2.5);

        if (eraserMask is not null && !eraserMask.Empty() && eraserMask.Width == canny.Width && eraserMask.Height == canny.Height)
        {
            Cv2.BitwiseAnd(canny, eraserMask, canny);
        }

        Cv2.FindContours(canny, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);

        var result = new List<Point[]>();
        foreach (var c in contours)
        {
            if (c.Length >= lengthThresh)
            {
                result.Add(c);
            }
        }
        return result;
    }

    public static Mat RenderContourOverlay(Mat image, List<Point[]> contours, Scalar? contourColor = null)
    {
        if (image is null || image.Empty()) return new Mat();
        Mat bgr = image.Channels() == 3 ? image.Clone() : image.CvtColor(ColorConversionCodes.GRAY2BGR);

        var color = contourColor ?? Scalar.FromRgb(0, 255, 0); // Vivid Green #00FF00
        Cv2.DrawContours(bgr, contours, -1, color, 1, LineTypes.AntiAlias);
        return bgr;
    }
}

