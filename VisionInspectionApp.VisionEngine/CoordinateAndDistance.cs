using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed class CoordinateSystem
{
    public Point2d Offset { get; }

    public CoordinateSystem(Point2d offset)
    {
        Offset = offset;
    }

    public static CoordinateSystem FromOrigin(Point2d originFound, Point2d originTeach)
    {
        var dx = originFound.X - originTeach.X;
        var dy = originFound.Y - originTeach.Y;
        return new CoordinateSystem(new Point2d(dx, dy));
    }

    public Roi TransformRoi(Roi roi)
    {
        return new Roi
        {
            X = (int)Math.Round(roi.X + Offset.X),
            Y = (int)Math.Round(roi.Y + Offset.Y),
            Width = roi.Width,
            Height = roi.Height
        };
    }

    public Point2d TransformPoint(Point2d p)
    {
        return new Point2d(p.X + Offset.X, p.Y + Offset.Y);
    }
}

public sealed class DistanceCalculator
{
    public static double Distance(Point2d a, Point2d b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public DistanceCheckResult CheckDistance(LineDistance spec, Point2d a, Point2d b, double pixelsPerMm)
    {
        return CheckDistance(spec, a, b, pixelsPerMm, pixelsPerMm);
    }

    public DistanceCheckResult CheckDistance(LineDistance spec, Point2d a, Point2d b, double pixelsPerMmX, double pixelsPerMmY)
    {
        double value;
        if (pixelsPerMmX > 0.0001 || pixelsPerMmY > 0.0001)
        {
            value = Geometry2D.DistanceMm(a, b, pixelsPerMmX, pixelsPerMmY);
        }
        else
        {
            value = Distance(a, b);
        }

        var min = spec.Nominal - spec.ToleranceMinus;
        var max = spec.Nominal + spec.TolerancePlus;
        var pass = value >= min && value <= max;
        return new DistanceCheckResult(spec.Name, spec.PointA, spec.PointB, value, spec.Nominal, spec.TolerancePlus, spec.ToleranceMinus, pass);
    }
}

