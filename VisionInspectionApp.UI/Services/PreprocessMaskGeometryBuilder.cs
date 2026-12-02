using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Tạo WPF Geometry biểu diễn vùng ảnh bị che (masked out) bởi danh sách ROI của node Preprocess.
/// Dùng để hiển thị lớp phủ tím trong suốt trên Preview mà không cần tô pixel trực tiếp vào ảnh.
/// </summary>
public static class PreprocessMaskGeometryBuilder
{
    /// <summary>Màu phủ tím bán trong suốt (~40% opacity) cho vùng che đen để nhìn xuyên được chi tiết bên dưới.</summary>
    public static readonly Brush MaskFillBrush = CreateFrozenBrush(0x66, 0x9C, 0x27, 0xB0);

    /// <summary>Màu phủ xanh lá cây bán trong suốt (~40% opacity) cho vùng che trắng để phân biệt với vùng che đen.</summary>
    public static readonly Brush WhiteMaskFillBrush = CreateFrozenBrush(0x66, 0x4C, 0xAF, 0x50);

    /// <summary>Màu viền tím sáng cho ROI ở chế độ Exclude.</summary>
    public static readonly Brush ExcludeStrokeBrush = CreateFrozenBrush(0xFF, 0xC0, 0x5C, 0xFF);

    public static Brush GetMaskFillBrush(PreprocessMaskColor maskColor)
        => maskColor == PreprocessMaskColor.White ? WhiteMaskFillBrush : MaskFillBrush;

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public static Geometry? BuildMaskedRegion(
        IReadOnlyList<PreprocessRoiDefinition>? rois,
        double imageWidth,
        double imageHeight,
        Func<Point2d, Point2d>? poseTransform = null,
        double poseAngleDeg = 0.0)
    {
        if (rois is null || rois.Count == 0 || imageWidth <= 0 || imageHeight <= 0)
        {
            return null;
        }

        var imageRect = new System.Windows.Rect(0, 0, imageWidth, imageHeight);
        bool hasIncludes = rois.Any(r => r.Mode == PreprocessRoiMode.Include);
        Geometry kept = hasIncludes ? new PathGeometry() : new RectangleGeometry(imageRect);

        foreach (var roi in rois)
        {
            var shape = BuildRoiShapeGeometry(roi, poseTransform, poseAngleDeg);
            if (shape is null)
            {
                continue;
            }

            var combineMode = roi.Mode == PreprocessRoiMode.Include
                ? GeometryCombineMode.Union
                : GeometryCombineMode.Exclude;
            kept = Geometry.Combine(kept, shape, combineMode, null);
        }

        var masked = Geometry.Combine(new RectangleGeometry(imageRect), kept, GeometryCombineMode.Exclude, null);
        if (masked.IsEmpty())
        {
            return null;
        }

        masked.Freeze();
        return masked;
    }

    private static Geometry? BuildRoiShapeGeometry(
        PreprocessRoiDefinition roi,
        Func<Point2d, Point2d>? poseTransform,
        double poseAngleDeg)
    {
        bool applyPose = roi.FollowOrigin && poseTransform is not null;

        if (roi.Shape == PreprocessRoiShape.Circle)
        {
            var center = applyPose
                ? poseTransform!(new Point2d(roi.CircleCenterX, roi.CircleCenterY))
                : new Point2d(roi.CircleCenterX, roi.CircleCenterY);
            double radius = Math.Max(1.0, roi.CircleRadius);
            return new EllipseGeometry(new System.Windows.Point(center.X, center.Y), radius, radius);
        }

        if (roi.Shape == PreprocessRoiShape.Polygon)
        {
            if (roi.PolygonPoints is null || roi.PolygonPoints.Count < 3)
            {
                return null;
            }

            var stream = new StreamGeometry();
            using (var ctx = stream.Open())
            {
                for (int i = 0; i < roi.PolygonPoints.Count; i++)
                {
                    var p = roi.PolygonPoints[i];
                    var pt = applyPose
                        ? poseTransform!(new Point2d(p.X, p.Y))
                        : new Point2d(p.X, p.Y);
                    var wpfPt = new System.Windows.Point(pt.X, pt.Y);
                    if (i == 0)
                    {
                        ctx.BeginFigure(wpfPt, isFilled: true, isClosed: true);
                    }
                    else
                    {
                        ctx.LineTo(wpfPt, isStroked: true, isSmoothJoin: false);
                    }
                }
            }
            stream.Freeze();
            return stream;
        }

        // Rectangle / Rotated Rectangle
        double cxTeach = roi.X + roi.Width / 2.0;
        double cyTeach = roi.Y + roi.Height / 2.0;
        var centerFound = applyPose
            ? poseTransform!(new Point2d(cxTeach, cyTeach))
            : new Point2d(cxTeach, cyTeach);
        double totalAngle = roi.Angle + (applyPose ? poseAngleDeg : 0.0);
        double w = Math.Max(1.0, roi.Width);
        double h = Math.Max(1.0, roi.Height);

        var rectGeo = new RectangleGeometry(new System.Windows.Rect(centerFound.X - w / 2.0, centerFound.Y - h / 2.0, w, h));
        if (Math.Abs(totalAngle) > 1e-4)
        {
            rectGeo.Transform = new RotateTransform(totalAngle, centerFound.X, centerFound.Y);
        }
        return rectGeo;
    }
}
