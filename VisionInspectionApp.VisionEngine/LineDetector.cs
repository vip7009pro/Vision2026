using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed class LineDetector
{
    public LineDetectResult DetectLongestLine(
        Mat image,
        Roi searchRoi,
        int canny1,
        int canny2,
        int houghThreshold,
        int minLineLength,
        int maxLineGap,
        Point2d originTeach = default,
        Point2d originFound = default,
        double originAngleDeg = 0.0)
    {
        if (image is null || image.Empty() || searchRoi.Width <= 0 || searchRoi.Height <= 0)
        {
            return new LineDetectResult(string.Empty, default, default, 0.0, false);
        }

        using var patch = Geometry2D.ExtractStraightRoi(image, searchRoi, originTeach, originFound, originAngleDeg, out var centerFound);
        if (patch.Empty() || patch.Width <= 0 || patch.Height <= 0)
        {
            return new LineDetectResult(string.Empty, default, default, 0.0, false);
        }

        using var gray = patch.Channels() == 1 ? patch.Clone() : patch.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var edges = new Mat();

        int c1 = canny1 > 0 ? canny1 : 50;
        int c2 = canny2 > 0 ? canny2 : 150;
        Cv2.Canny(gray, edges, c1, c2);

        int hThr = Math.Max(5, houghThreshold);
        int minLen = Math.Max(5, minLineLength);
        int maxGap = Math.Max(1, maxLineGap);

        var lines = Cv2.HoughLinesP(
            edges,
            1,
            Math.PI / 180.0,
            hThr,
            minLineLength: minLen,
            maxLineGap: maxGap);

        if (lines is null || lines.Length == 0)
        {
            // Adaptive fallback for faint or short lines
            lines = Cv2.HoughLinesP(
                edges,
                1,
                Math.PI / 180.0,
                Math.Max(5, hThr / 2),
                minLineLength: Math.Max(5, minLen / 2),
                maxLineGap: maxGap * 2);
        }

        if (lines is null || lines.Length == 0)
        {
            return new LineDetectResult(string.Empty, default, default, 0.0, false);
        }

        LineSegmentPoint best = lines[0];
        var bestLen = 0.0;
        foreach (var l in lines)
        {
            var p1 = new Point2d(l.P1.X, l.P1.Y);
            var p2 = new Point2d(l.P2.X, l.P2.Y);
            var len = Geometry2D.Distance(p1, p2);
            if (len > bestLen)
            {
                bestLen = len;
                best = l;
            }
        }

        double totalAngleDeg = originAngleDeg + searchRoi.Angle;
        var pLocal1 = new Point2d(best.P1.X, best.P1.Y);
        var pLocal2 = new Point2d(best.P2.X, best.P2.Y);
        var gp1 = Geometry2D.MapToGlobal(pLocal1, patch.Width, patch.Height, centerFound, totalAngleDeg);
        var gp2 = Geometry2D.MapToGlobal(pLocal2, patch.Width, patch.Height, centerFound, totalAngleDeg);
        var totalLen = Geometry2D.Distance(gp1, gp2);

        return new LineDetectResult(string.Empty, gp1, gp2, totalLen, true);
    }

    public List<LineDetectResult> DetectTopLines(
        Mat image,
        Roi searchRoi,
        int canny1,
        int canny2,
        int houghThreshold,
        int minLineLength,
        int maxLineGap,
        int topN,
        Point2d originTeach = default,
        Point2d originFound = default,
        double originAngleDeg = 0.0)
    {
        if (image is null || image.Empty() || searchRoi.Width <= 0 || searchRoi.Height <= 0)
        {
            return new List<LineDetectResult>();
        }

        topN = Math.Clamp(topN, 1, 20);

        using var patch = Geometry2D.ExtractStraightRoi(image, searchRoi, originTeach, originFound, originAngleDeg, out var centerFound);
        if (patch.Empty() || patch.Width <= 0 || patch.Height <= 0)
        {
            return new List<LineDetectResult>();
        }

        using var gray = patch.Channels() == 1 ? patch.Clone() : patch.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var edges = new Mat();

        int c1 = canny1 > 0 ? canny1 : 50;
        int c2 = canny2 > 0 ? canny2 : 150;
        Cv2.Canny(gray, edges, c1, c2);

        int hThr = Math.Max(5, houghThreshold);
        int minLen = Math.Max(5, minLineLength);
        int maxGap = Math.Max(1, maxLineGap);

        var lines = Cv2.HoughLinesP(
            edges,
            1,
            Math.PI / 180.0,
            hThr,
            minLineLength: minLen,
            maxLineGap: maxGap);

        if (lines is null || lines.Length == 0)
        {
            lines = Cv2.HoughLinesP(
                edges,
                1,
                Math.PI / 180.0,
                Math.Max(5, hThr / 2),
                minLineLength: Math.Max(5, minLen / 2),
                maxLineGap: maxGap * 2);
        }

        if (lines is null || lines.Length == 0)
        {
            return new List<LineDetectResult>();
        }

        double totalAngleDeg = originAngleDeg + searchRoi.Angle;
        var tmp = new List<LineDetectResult>(lines.Length);
        foreach (var l in lines)
        {
            var pLocal1 = new Point2d(l.P1.X, l.P1.Y);
            var pLocal2 = new Point2d(l.P2.X, l.P2.Y);
            var gp1 = Geometry2D.MapToGlobal(pLocal1, patch.Width, patch.Height, centerFound, totalAngleDeg);
            var gp2 = Geometry2D.MapToGlobal(pLocal2, patch.Width, patch.Height, centerFound, totalAngleDeg);
            var len = Geometry2D.Distance(gp1, gp2);
            tmp.Add(new LineDetectResult(string.Empty, gp1, gp2, len, true));
        }

        return tmp
            .OrderByDescending(x => x.LengthPx)
            .Take(topN)
            .ToList();
    }

    private static (Point2d P1, Point2d P2, bool Ok) ClipInfiniteLineToRect(Point2d p1, Point2d p2, Rect rect)
    {
        var xmin = rect.X;
        var xmax = rect.X + rect.Width;
        var ymin = rect.Y;
        var ymax = rect.Y + rect.Height;

        var dx = p2.X - p1.X;
        var dy = p2.Y - p1.Y;
        if (Math.Abs(dx) < 1e-12 && Math.Abs(dy) < 1e-12)
        {
            return (p1, p2, false);
        }

        var pts = new System.Collections.Generic.List<Point2d>(4);

        if (Math.Abs(dx) > 1e-12)
        {
            var t = (xmin - p1.X) / dx;
            var y = p1.Y + t * dy;
            if (y >= ymin && y <= ymax) pts.Add(new Point2d(xmin, y));

            t = (xmax - p1.X) / dx;
            y = p1.Y + t * dy;
            if (y >= ymin && y <= ymax) pts.Add(new Point2d(xmax, y));
        }

        if (Math.Abs(dy) > 1e-12)
        {
            var t = (ymin - p1.Y) / dy;
            var x = p1.X + t * dx;
            if (x >= xmin && x <= xmax) pts.Add(new Point2d(x, ymin));

            t = (ymax - p1.Y) / dy;
            x = p1.X + t * dx;
            if (x >= xmin && x <= xmax) pts.Add(new Point2d(x, ymax));
        }

        if (pts.Count < 2)
        {
            return (p1, p2, false);
        }

        var bestA = pts[0];
        var bestB = pts[1];
        var bestDist = Geometry2D.Distance(bestA, bestB);
        for (int i = 0; i < pts.Count; i++)
        {
            for (int j = i + 1; j < pts.Count; j++)
            {
                var d = Geometry2D.Distance(pts[i], pts[j]);
                if (d > bestDist)
                {
                    bestDist = d;
                    bestA = pts[i];
                    bestB = pts[j];
                }
            }
        }

        return (bestA, bestB, true);
    }
}

public sealed record DistanceCheckResult(string Name, string PointA, string PointB, double Value, double Nominal, double TolPlus, double TolMinus, bool Pass);

public sealed record LineDetectResult(string Name, Point2d P1, Point2d P2, double LengthPx, bool Found);

public sealed record SegmentDistanceResult(
    string Name,
    string RefA,
    string RefB,
    double Value,
    double Nominal,
    double TolPlus,
    double TolMinus,
    bool Pass,
    Point2d ClosestA,
    Point2d ClosestB);

