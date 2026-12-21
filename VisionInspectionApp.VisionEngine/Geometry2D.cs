using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public interface IMeasurement
{
    string Name { get; }
}

public static class Geometry2D
{
    private static double Dot(Point2d a, Point2d b)
    {
        return a.X * b.X + a.Y * b.Y;
    }

    public static double Distance(Point2d a, Point2d b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static double DistanceMm(Point2d a, Point2d b, double ppmX, double ppmY)
    {
        if (ppmX <= 0.0001 && ppmY <= 0.0001)
            return Distance(a, b);

        var effPpmX = ppmX > 0.0001 ? ppmX : (ppmY > 0.0001 ? ppmY : 1.0);
        var effPpmY = ppmY > 0.0001 ? ppmY : (ppmX > 0.0001 ? ppmX : 1.0);
        var dxMm = (b.X - a.X) / effPpmX;
        var dyMm = (b.Y - a.Y) / effPpmY;
        return Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
    }

    public static (double Dist, Point2d ClosestOnSegment) PointToSegmentDistance(Point2d p, Point2d a, Point2d b)
    {
        var ab = b - a;
        var ap = p - a;
        var ab2 = Dot(ab, ab);
        if (ab2 <= 1e-12)
        {
            return (Distance(p, a), a);
        }

        var t = Dot(ap, ab) / ab2;
        if (t < 0) t = 0;
        if (t > 1) t = 1;
        var proj = new Point2d(a.X + t * ab.X, a.Y + t * ab.Y);
        return (Distance(p, proj), proj);
    }

    public static (double Dist, Point2d ClosestA, Point2d ClosestB) SegmentToSegmentDistance(Point2d a1, Point2d a2, Point2d b1, Point2d b2)
    {
        // Compute minimum of point-to-segment distances (good enough for 2D segments for our use case).
        var (d1, c1) = PointToSegmentDistance(a1, b1, b2);
        var (d2, c2) = PointToSegmentDistance(a2, b1, b2);
        var (d3, c3) = PointToSegmentDistance(b1, a1, a2);
        var (d4, c4) = PointToSegmentDistance(b2, a1, a2);

        var min = d1;
        var ca = a1;
        var cb = c1;

        if (d2 < min)
        {
            min = d2;
            ca = a2;
            cb = c2;
        }

        if (d3 < min)
        {
            min = d3;
            ca = c3;
            cb = b1;
        }

        if (d4 < min)
        {
            min = d4;
            ca = c4;
            cb = b2;
        }

        return (min, ca, cb);
    }

    public static Point2d Rotate(Point2d pt, Point2d origin, double angleDeg)
    {
        if (Math.Abs(angleDeg) < 0.0001) return pt;
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var dx = pt.X - origin.X;
        var dy = pt.Y - origin.Y;
        var x = dx * cos - dy * sin;
        var y = dx * sin + dy * cos;
        return new Point2d(x + origin.X, y + origin.Y);
    }

    public static Mat ExtractStraightRoi(Mat source, Roi roiTeach, Point2d originTeach, Point2d originFound, double angleDeg, out Point2d centerFound)
    {
        var centerTeach = new Point2d(roiTeach.X + roiTeach.Width / 2.0, roiTeach.Y + roiTeach.Height / 2.0);
        var centerRot = Rotate(centerTeach, originTeach, angleDeg);
        var dx = originFound.X - originTeach.X;
        var dy = originFound.Y - originTeach.Y;
        centerFound = new Point2d(centerRot.X + dx, centerRot.Y + dy);

        double totalAngleDeg = angleDeg + roiTeach.Angle;

        if (Math.Abs(totalAngleDeg) < 0.001)
        {
            var rx = (int)Math.Round(centerFound.X - roiTeach.Width / 2.0);
            var ry = (int)Math.Round(centerFound.Y - roiTeach.Height / 2.0);
            var rect = new Rect(rx, ry, roiTeach.Width, roiTeach.Height).Intersect(new Rect(0, 0, source.Width, source.Height));
            if (rect.Width <= 0 || rect.Height <= 0) return new Mat();
            return new Mat(source, rect).Clone();
        }

        int diag = (int)Math.Ceiling(Math.Sqrt(roiTeach.Width * roiTeach.Width + roiTeach.Height * roiTeach.Height));
        var bbox = new Rect((int)(centerFound.X - diag / 2.0), (int)(centerFound.Y - diag / 2.0), diag, diag);
        var safeBbox = bbox.Intersect(new Rect(0, 0, source.Width, source.Height));
        if (safeBbox.Width <= 0 || safeBbox.Height <= 0) return new Mat();

        using var subSource = new Mat(source, safeBbox);
        var centerInBbox = new Point2f((float)(centerFound.X - safeBbox.X), (float)(centerFound.Y - safeBbox.Y));

        using var M = Cv2.GetRotationMatrix2D(centerInBbox, totalAngleDeg, 1.0);
        var tx = diag / 2.0 - centerInBbox.X;
        var ty = diag / 2.0 - centerInBbox.Y;
        M.Set(0, 2, M.Get<double>(0, 2) + tx);
        M.Set(1, 2, M.Get<double>(1, 2) + ty);
        using var rotatedBbox = new Mat();
        Cv2.WarpAffine(subSource, rotatedBbox, M, new Size(diag, diag), InterpolationFlags.Linear, BorderTypes.Replicate);

        var patch = new Mat();
        var centerInDst = new Point2f((float)(diag / 2.0), (float)(diag / 2.0));
        Cv2.GetRectSubPix(rotatedBbox, new Size(roiTeach.Width, roiTeach.Height), centerInDst, patch);
        return patch;
    }

    public static Point2d MapToGlobal(Point2d ptLocal, double w, double h, Point2d centerFound, double totalAngleDeg)
    {
        var ptCenter = new Point2d(ptLocal.X - w / 2.0, ptLocal.Y - h / 2.0);
        var ptRot = Rotate(ptCenter, new Point2d(0, 0), totalAngleDeg);
        return new Point2d(ptRot.X + centerFound.X, ptRot.Y + centerFound.Y);
    }

    public static (double DistPx, Point2d SegmentPt, Point2d LinePt) CalculateSegmentLineDistance(
        LineDetectResult la,
        LineDetectResult lb,
        SegmentLineDistanceMode mode,
        SegmentLineExtensionMode extensionMode,
        Roi? searchRoiA,
        Point2d originTeach,
        Point2d originFound,
        double angleDeg)
    {
        var segP1 = la.P1;
        var segP2 = la.P2;

        if (extensionMode == SegmentLineExtensionMode.ExtendToSearchRoiBounds && searchRoiA is not null && searchRoiA.Width > 0 && searchRoiA.Height > 0)
        {
            var dir = segP2 - segP1;
            if (dir.X * dir.X + dir.Y * dir.Y > 1e-9)
            {
                var roiCenter = new Point2d(searchRoiA.X + searchRoiA.Width / 2.0, searchRoiA.Y + searchRoiA.Height / 2.0);
                if (originFound.X != 0 || originFound.Y != 0)
                {
                    var rotC = Rotate(roiCenter, originTeach, angleDeg);
                    roiCenter = new Point2d(rotC.X + (originFound.X - originTeach.X), rotC.Y + (originFound.Y - originTeach.Y));
                }
                var totalAngle = angleDeg + searchRoiA.Angle;
                var halfW = searchRoiA.Width / 2.0;
                var halfH = searchRoiA.Height / 2.0;

                var rad = totalAngle * Math.PI / 180.0;
                var cos = Math.Cos(rad);
                var sin = Math.Sin(rad);

                Point2d ToLocal(Point2d g)
                {
                    var dx = g.X - roiCenter.X;
                    var dy = g.Y - roiCenter.Y;
                    return new Point2d(dx * cos + dy * sin, -dx * sin + dy * cos);
                }

                Point2d ToGlobal(Point2d loc)
                {
                    var gx = roiCenter.X + loc.X * cos - loc.Y * sin;
                    var gy = roiCenter.Y + loc.X * sin + loc.Y * cos;
                    return new Point2d(gx, gy);
                }

                var locP1 = ToLocal(segP1);
                var locP2 = ToLocal(segP2);
                var locDir = locP2 - locP1;

                if (Math.Abs(locDir.X) > 1e-9 || Math.Abs(locDir.Y) > 1e-9)
                {
                    var ts = new List<double>();
                    if (Math.Abs(locDir.X) > 1e-9)
                    {
                        var tLeft = (-halfW - locP1.X) / locDir.X;
                        var yLeft = locP1.Y + tLeft * locDir.Y;
                        if (yLeft >= -halfH - 1e-3 && yLeft <= halfH + 1e-3) ts.Add(tLeft);

                        var tRight = (halfW - locP1.X) / locDir.X;
                        var yRight = locP1.Y + tRight * locDir.Y;
                        if (yRight >= -halfH - 1e-3 && yRight <= halfH + 1e-3) ts.Add(tRight);
                    }

                    if (Math.Abs(locDir.Y) > 1e-9)
                    {
                        var tTop = (-halfH - locP1.Y) / locDir.Y;
                        var xTop = locP1.X + tTop * locDir.X;
                        if (xTop >= -halfW - 1e-3 && xTop <= halfW + 1e-3) ts.Add(tTop);

                        var tBottom = (halfH - locP1.Y) / locDir.Y;
                        var xBottom = locP1.X + tBottom * locDir.X;
                        if (xBottom >= -halfW - 1e-3 && xBottom <= halfW + 1e-3) ts.Add(tBottom);
                    }

                    if (ts.Count >= 2)
                    {
                        var minT = ts.Min();
                        var maxT = ts.Max();
                        var extLoc1 = new Point2d(locP1.X + minT * locDir.X, locP1.Y + minT * locDir.Y);
                        var extLoc2 = new Point2d(locP1.X + maxT * locDir.X, locP1.Y + maxT * locDir.Y);
                        segP1 = ToGlobal(extLoc1);
                        segP2 = ToGlobal(extLoc2);
                    }
                }
            }
        }

        static Point2d ClosestPointOnInfiniteLine(Point2d p, Point2d q1, Point2d q2)
        {
            var v = q2 - q1;
            var len2 = v.X * v.X + v.Y * v.Y;
            if (len2 <= 1e-12) return q1;
            var t = ((p.X - q1.X) * v.X + (p.Y - q1.Y) * v.Y) / len2;
            return new Point2d(q1.X + t * v.X, q1.Y + t * v.Y);
        }

        if (mode == SegmentLineDistanceMode.MidpointToInfiniteLine)
        {
            var mid = new Point2d((segP1.X + segP2.X) * 0.5, (segP1.Y + segP2.Y) * 0.5);
            var proj = ClosestPointOnInfiniteLine(mid, lb.P1, lb.P2);
            return (Distance(mid, proj), mid, proj);
        }

        var c1 = ClosestPointOnInfiniteLine(segP1, lb.P1, lb.P2);
        var c2 = ClosestPointOnInfiniteLine(segP2, lb.P1, lb.P2);
        var d1 = Distance(segP1, c1);
        var d2 = Distance(segP2, c2);

        if (mode == SegmentLineDistanceMode.ClosestPointOnSegmentToInfiniteLine)
        {
            var vLine = lb.P2 - lb.P1;
            var cross1 = (lb.P2.X - lb.P1.X) * (segP1.Y - lb.P1.Y) - (lb.P2.Y - lb.P1.Y) * (segP1.X - lb.P1.X);
            var cross2 = (lb.P2.X - lb.P1.X) * (segP2.Y - lb.P1.Y) - (lb.P2.Y - lb.P1.Y) * (segP2.X - lb.P1.X);
            if (cross1 * cross2 <= 0 && (Math.Abs(cross1) > 1e-9 || Math.Abs(cross2) > 1e-9))
            {
                var denom = (segP2.X - segP1.X) * vLine.Y - (segP2.Y - segP1.Y) * vLine.X;
                if (Math.Abs(denom) > 1e-9)
                {
                    var tSeg = ((lb.P1.X - segP1.X) * vLine.Y - (lb.P1.Y - segP1.Y) * vLine.X) / denom;
                    var inter = new Point2d(segP1.X + tSeg * (segP2.X - segP1.X), segP1.Y + tSeg * (segP2.Y - segP1.Y));
                    return (0.0, inter, inter);
                }
            }

            return d1 <= d2 ? (d1, segP1, c1) : (d2, segP2, c2);
        }

        return d1 >= d2 ? (d1, segP1, c1) : (d2, segP2, c2);
    }
}

