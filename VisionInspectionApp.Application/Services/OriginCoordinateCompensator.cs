using System;
using System.Collections.Generic;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Bù trừ (biến đổi cứng 2D: tịnh tiến + xoay) toàn bộ tọa độ / ROI của các tool khác trong Job
/// khi người dùng thay đổi vị trí hoặc góc xoay của Origin template.
///
/// Công thức trùng khớp 100% với phép biến đổi runtime trong <c>InspectionService.Helpers</c>:
///   P_new = Rotate(P_old, O_old, dAngle) + (O_new - O_old)
///   Angle_new = Angle_old + dAngle
/// nhờ đó vị trí tương đối của mọi tool so với Origin (và vị trí bám trên sản phẩm) được bảo toàn tuyệt đối.
/// </summary>
public static class OriginCoordinateCompensator
{
    /// <summary>
    /// Áp dụng bù trừ tọa độ cho tất cả các tool khác (trừ Origin và Crop đầu vào) trong <paramref name="config"/>.
    /// Trả về tổng số phần tử ROI / điểm đã được cập nhật.
    /// </summary>
    public static int CompensateAllTools(
        VisionConfig? config,
        double oldOriginX,
        double oldOriginY,
        double oldAngleDeg,
        double newOriginX,
        double newOriginY,
        double newAngleDeg)
    {
        if (config is null)
        {
            return 0;
        }

        double dx = newOriginX - oldOriginX;
        double dy = newOriginY - oldOriginY;
        double deltaAngleDeg = newAngleDeg - oldAngleDeg;

        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6 && Math.Abs(deltaAngleDeg) < 1e-6)
        {
            return 0;
        }

        int updated = 0;

        // 1. Points
        if (config.Points is not null)
        {
            foreach (var p in config.Points)
            {
                if (p is null) continue;
                updated += TransformRoiInPlace(p.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                updated += TransformRoiInPlace(p.TemplateRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                if (p.WorldPosition is not null && (Math.Abs(p.WorldPosition.X) > 1e-6 || Math.Abs(p.WorldPosition.Y) > 1e-6))
                {
                    var (nx, ny) = TransformPoint(p.WorldPosition.X, p.WorldPosition.Y, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    p.WorldPosition.X = Math.Round(nx, 3);
                    p.WorldPosition.Y = Math.Round(ny, 3);
                    updated++;
                }
                if (Math.Abs(p.MvpOriginX) > 1e-6 || Math.Abs(p.MvpOriginY) > 1e-6)
                {
                    var (nx, ny) = TransformPoint(p.MvpOriginX, p.MvpOriginY, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    p.MvpOriginX = Math.Round(nx, 3);
                    p.MvpOriginY = Math.Round(ny, 3);
                }
            }
        }

        // 2. Lines
        if (config.Lines is not null)
        {
            foreach (var l in config.Lines)
            {
                if (l is null) continue;
                updated += TransformRoiInPlace(l.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 3. Calipers
        if (config.Calipers is not null)
        {
            foreach (var c in config.Calipers)
            {
                if (c is null) continue;
                updated += TransformRoiInPlace(c.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 4. BlobDetections
        if (config.BlobDetections is not null)
        {
            foreach (var b in config.BlobDetections)
            {
                if (b is null) continue;
                updated += TransformRoiInPlace(b.InspectRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                if (b.Rois is not null)
                {
                    foreach (var br in b.Rois)
                    {
                        if (br is null) continue;
                        updated += TransformRoiInPlace(br.Roi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    }
                }
            }
        }

        // 5. LinePairDetections
        if (config.LinePairDetections is not null)
        {
            foreach (var lpd in config.LinePairDetections)
            {
                if (lpd is null) continue;
                updated += TransformRoiInPlace(lpd.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 6. EdgePairDetections
        if (config.EdgePairDetections is not null)
        {
            foreach (var epd in config.EdgePairDetections)
            {
                if (epd is null) continue;
                updated += TransformRoiInPlace(epd.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 7. CircleFinders
        if (config.CircleFinders is not null)
        {
            foreach (var cf in config.CircleFinders)
            {
                if (cf is null) continue;
                updated += TransformRoiInPlace(cf.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 8. CodeDetections
        if (config.CodeDetections is not null)
        {
            foreach (var cd in config.CodeDetections)
            {
                if (cd is null) continue;
                updated += TransformRoiInPlace(cd.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 9. OCRs
        if (config.Ocrs is not null)
        {
            foreach (var ocr in config.Ocrs)
            {
                if (ocr is null) continue;
                updated += TransformRoiInPlace(ocr.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 10. SurfaceCompares
        if (config.SurfaceCompares is not null)
        {
            foreach (var sc in config.SurfaceCompares)
            {
                if (sc is null) continue;
                updated += TransformRoiInPlace(sc.TemplateRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                updated += TransformRoiInPlace(sc.InspectRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                if (sc.Rois is not null)
                {
                    foreach (var sr in sc.Rois)
                    {
                        if (sr is null) continue;
                        updated += TransformRoiInPlace(sr.Roi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    }
                }
            }
        }

        // 11. ContourCompares
        if (config.ContourCompares is not null)
        {
            foreach (var cc in config.ContourCompares)
            {
                if (cc is null) continue;
                updated += TransformRoiInPlace(cc.TemplateRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                updated += TransformRoiInPlace(cc.InspectRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 12. ColorDiffs
        if (config.ColorDiffs is not null)
        {
            foreach (var col in config.ColorDiffs)
            {
                if (col is null) continue;
                updated += TransformRoiInPlace(col.InspectRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                updated += TransformRoiInPlace(col.RefRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 13. ObjectCountings
        if (config.ObjectCountings is not null)
        {
            foreach (var oc in config.ObjectCountings)
            {
                if (oc is null) continue;
                updated += TransformRoiInPlace(oc.SearchRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                updated += TransformRoiInPlace(oc.TemplateRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
            }
        }

        // 14. PreprocessNodes (Masking ROIs có FollowOrigin = true)
        if (config.PreprocessNodes is not null)
        {
            foreach (var pn in config.PreprocessNodes)
            {
                if (pn?.Rois is null) continue;
                foreach (var pr in pn.Rois)
                {
                    if (pr is null || !pr.FollowOrigin) continue;

                    if (pr.Shape == PreprocessRoiShape.Rectangle)
                    {
                        if (pr.Width > 0 && pr.Height > 0)
                        {
                            double cx = pr.X + pr.Width / 2.0;
                            double cy = pr.Y + pr.Height / 2.0;
                            var (nx, ny) = TransformPoint(cx, cy, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                            pr.X = (int)Math.Round(nx - pr.Width / 2.0);
                            pr.Y = (int)Math.Round(ny - pr.Height / 2.0);
                            pr.Angle = Math.Round(pr.Angle + deltaAngleDeg, 2);
                            updated++;
                        }
                    }
                    else if (pr.Shape == PreprocessRoiShape.Circle)
                    {
                        if (pr.CircleRadius > 0)
                        {
                            var (nx, ny) = TransformPoint(pr.CircleCenterX, pr.CircleCenterY, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                            pr.CircleCenterX = (int)Math.Round(nx);
                            pr.CircleCenterY = (int)Math.Round(ny);
                            updated++;
                        }
                    }
                    else if (pr.Shape == PreprocessRoiShape.Polygon && pr.PolygonPoints is not null && pr.PolygonPoints.Count > 0)
                    {
                        foreach (var pt in pr.PolygonPoints)
                        {
                            if (pt is null) continue;
                            var (nx, ny) = TransformPoint(pt.X, pt.Y, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                            pt.X = Math.Round(nx, 2);
                            pt.Y = Math.Round(ny, 2);
                        }
                        updated++;
                    }
                }
            }
        }

        // 15. DefectConfig (legacy defect inspection ROI)
        if (config.DefectConfig is not null)
        {
            updated += TransformRoiInPlace(config.DefectConfig.InspectRoi, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
        }

        // 16. CreatePoints / CreateLines / CreateRects / CreateCircles (chỉ phần tọa độ nhập tay không gắn PointRef)
        if (config.CreatePoints is not null)
        {
            foreach (var cp in config.CreatePoints)
            {
                if (cp is null || !string.IsNullOrWhiteSpace(cp.PointRef)) continue;
                var (nx, ny) = TransformPoint(cp.X, cp.Y, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                cp.X = Math.Round(nx, 2);
                cp.Y = Math.Round(ny, 2);
                updated++;
            }
        }

        if (config.CreateLines is not null)
        {
            foreach (var cl in config.CreateLines)
            {
                if (cl is null) continue;
                if (cl.Mode == CreateLineMode.TwoPoints)
                {
                    if (string.IsNullOrWhiteSpace(cl.Point1Ref))
                    {
                        var (nx, ny) = TransformPoint(cl.X1, cl.Y1, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                        cl.X1 = Math.Round(nx, 2);
                        cl.Y1 = Math.Round(ny, 2);
                        updated++;
                    }
                    if (string.IsNullOrWhiteSpace(cl.Point2Ref))
                    {
                        var (nx, ny) = TransformPoint(cl.X2, cl.Y2, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                        cl.X2 = Math.Round(nx, 2);
                        cl.Y2 = Math.Round(ny, 2);
                        updated++;
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(cl.PointRef))
                    {
                        var (nx, ny) = TransformPoint(cl.X, cl.Y, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                        cl.X = Math.Round(nx, 2);
                        cl.Y = Math.Round(ny, 2);
                        cl.Angle = Math.Round(cl.Angle + deltaAngleDeg, 2);
                        updated++;
                    }
                }
            }
        }

        if (config.CreateRects is not null)
        {
            foreach (var cr in config.CreateRects)
            {
                if (cr is null || !string.IsNullOrWhiteSpace(cr.PointRef)) continue;
                var (nx, ny) = TransformPoint(cr.X, cr.Y, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                cr.X = Math.Round(nx, 2);
                cr.Y = Math.Round(ny, 2);
                cr.Angle = Math.Round(cr.Angle + deltaAngleDeg, 2);
                updated++;
            }
        }

        if (config.CreateCircles is not null)
        {
            foreach (var cc in config.CreateCircles)
            {
                if (cc is null) continue;
                if (string.IsNullOrWhiteSpace(cc.CenterPointRef))
                {
                    var (nx, ny) = TransformPoint(cc.CenterX, cc.CenterY, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    cc.CenterX = Math.Round(nx, 2);
                    cc.CenterY = Math.Round(ny, 2);
                    updated++;
                }
                if (cc.Mode == CreateCircleMode.TwoPoints && string.IsNullOrWhiteSpace(cc.BoundaryPointRef))
                {
                    var (nx, ny) = TransformPoint(cc.BoundaryX, cc.BoundaryY, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);
                    cc.BoundaryX = Math.Round(nx, 2);
                    cc.BoundaryY = Math.Round(ny, 2);
                    updated++;
                }
            }
        }

        return updated;
    }

    public static (double X, double Y) TransformPoint(
        double px,
        double py,
        double oldOriginX,
        double oldOriginY,
        double newOriginX,
        double newOriginY,
        double deltaAngleDeg)
    {
        double dx0 = px - oldOriginX;
        double dy0 = py - oldOriginY;

        double rx, ry;
        if (Math.Abs(deltaAngleDeg) < 1e-6)
        {
            rx = dx0;
            ry = dy0;
        }
        else
        {
            double rad = deltaAngleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            rx = dx0 * cos - dy0 * sin;
            ry = dx0 * sin + dy0 * cos;
        }

        return (rx + newOriginX, ry + newOriginY);
    }

    public static int TransformRoiInPlace(
        Roi? roi,
        double oldOriginX,
        double oldOriginY,
        double newOriginX,
        double newOriginY,
        double deltaAngleDeg)
    {
        if (roi is null || roi.Width <= 0 || roi.Height <= 0)
        {
            return 0;
        }

        double cx = roi.X + roi.Width / 2.0;
        double cy = roi.Y + roi.Height / 2.0;
        var (nx, ny) = TransformPoint(cx, cy, oldOriginX, oldOriginY, newOriginX, newOriginY, deltaAngleDeg);

        roi.X = (int)Math.Round(nx - roi.Width / 2.0);
        roi.Y = (int)Math.Round(ny - roi.Height / 2.0);
        roi.Angle = Math.Round(roi.Angle + deltaAngleDeg, 2);
        return 1;
    }
}
