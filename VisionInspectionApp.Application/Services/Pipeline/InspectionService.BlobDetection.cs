using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.Application;

public partial class InspectionService
{
    private static List<BlobInfo> DetectBlobsInCrop(
        Mat crop,
        Roi inspectRoi,
        List<BlobRoiDefinition>? rois,
        BlobPolarity polarity,
        int threshold,
        int minArea,
        int maxArea,
        Point2d centerFound,
        double totalAngle,
        BlobCountingMode countingMode = BlobCountingMode.Separate,
        double scale = 1.0,
        double maxBlobWidth = 0.0,
        double maxBlobLength = 0.0,
        BlobSpecMode specMode = BlobSpecMode.Pixel)
    {
        var blobs = new List<BlobInfo>();
        if (crop is null || crop.Empty())
        {
            return blobs;
        }

        Mat gray = crop;
        using var grayOwned = crop.Channels() == 1 ? null : crop.CvtColor(ColorConversionCodes.BGR2GRAY);
        if (grayOwned is not null)
        {
            gray = grayOwned;
        }

        threshold = Math.Clamp(threshold, 0, 255);
        using var bw = new Mat();
        var thrType = polarity == BlobPolarity.DarkOnLight ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
        Cv2.Threshold(gray, bw, threshold, 255, thrType);

        var hasMulti = rois is not null && rois.Count > 0;
        if (hasMulti)
        {
            using var mask = new Mat(bw.Rows, bw.Cols, MatType.CV_8UC1, Scalar.Black);

            var anyInclude = false;
            foreach (var rr in rois!)
            {
                if (rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                {
                    continue;
                }

                var rx = rr.Roi.X - inspectRoi.X;
                var ry = rr.Roi.Y - inspectRoi.Y;
                var r = new Rect(rx, ry, rr.Roi.Width, rr.Roi.Height);
                r = r.Intersect(new Rect(0, 0, bw.Cols, bw.Rows));
                if (r.Width <= 0 || r.Height <= 0)
                {
                    continue;
                }

                if (rr.Mode == BlobRoiMode.Include)
                {
                    anyInclude = true;
                    using var sub = new Mat(mask, r);
                    sub.SetTo(Scalar.White);
                }
            }

            if (!anyInclude)
            {
                mask.SetTo(Scalar.White);
            }

            foreach (var rr in rois!)
            {
                if (rr.Mode != BlobRoiMode.Exclude || rr.Roi.Width <= 0 || rr.Roi.Height <= 0)
                {
                    continue;
                }

                var rx = rr.Roi.X - inspectRoi.X;
                var ry = rr.Roi.Y - inspectRoi.Y;
                var r = new Rect(rx, ry, rr.Roi.Width, rr.Roi.Height);
                r = r.Intersect(new Rect(0, 0, bw.Cols, bw.Rows));
                if (r.Width <= 0 || r.Height <= 0)
                {
                    continue;
                }

                using var sub = new Mat(mask, r);
                sub.SetTo(Scalar.Black);
            }

            Cv2.BitwiseAnd(bw, mask, bw);
        }

        minArea = Math.Max(0, minArea);
        maxArea = Math.Max(minArea, maxArea);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var nLabels = Cv2.ConnectedComponentsWithStats(
            bw,
            labels,
            stats,
            centroids,
            PixelConnectivity.Connectivity8,
            MatType.CV_32S);

        var candidates = new List<(int Label, int Left, int Top, int Width, int Height, int AreaPx, double Cx, double Cy, Point2d GlobalCentroid, Rect FullRect)>();

        for (var i = 1; i < nLabels; i++)
        {
            var left = stats.Get<int>(i, (int)ConnectedComponentsTypes.Left);
            var top = stats.Get<int>(i, (int)ConnectedComponentsTypes.Top);
            var width = stats.Get<int>(i, (int)ConnectedComponentsTypes.Width);
            var height = stats.Get<int>(i, (int)ConnectedComponentsTypes.Height);
            var areaPx = stats.Get<int>(i, (int)ConnectedComponentsTypes.Area);

            if (specMode == BlobSpecMode.Millimeter)
            {
                // 1. Chế độ Spec mm: Bắt blob theo kích thước W x L (mm)
                // Bỏ qua các blob nhỏ nằm trong dung sai kích thước cho phép (<= Spec Max WxL)
                // Chỉ bắt những blob VƯỢT QUÁ kích thước cho phép (tức là khuyết tật / dị vật / vết bẩn lỗi)
                if (maxBlobWidth > 0 || maxBlobLength > 0)
                {
                    var blobW = width / scale;
                    var blobH = height / scale;

                    var withinTolerance = true;
                    if (maxBlobWidth > 0 && maxBlobLength > 0)
                    {
                        withinTolerance = (blobW <= maxBlobWidth && blobH <= maxBlobLength) ||
                                          (blobH <= maxBlobWidth && blobW <= maxBlobLength);
                    }
                    else if (maxBlobWidth > 0)
                    {
                        withinTolerance = (blobW <= maxBlobWidth || blobH <= maxBlobWidth);
                    }
                    else if (maxBlobLength > 0)
                    {
                        withinTolerance = (blobW <= maxBlobLength || blobH <= maxBlobLength);
                    }

                    if (withinTolerance)
                    {
                        continue; // Nằm trong dung sai cho phép -> bỏ qua, không bắt làm lỗi
                    }
                }
            }
            else
            {
                // 2. Chế độ Spec Pixel: Bắt blob theo diện tích minA, maxA (px)
                if (areaPx < minArea || areaPx > maxArea)
                {
                    continue;
                }
            }

            var cx = centroids.Get<double>(i, 0);
            var cy = centroids.Get<double>(i, 1);

            var globalCentroid = MapToGlobal(new Point2d(cx, cy), inspectRoi.Width, inspectRoi.Height, centerFound, totalAngle);
            var bboxCenterLocal = new Point2d(left + width / 2.0, top + height / 2.0);
            var bboxCenterGlobal = MapToGlobal(bboxCenterLocal, inspectRoi.Width, inspectRoi.Height, centerFound, totalAngle);
            var fullRect = new Rect((int)Math.Round(bboxCenterGlobal.X - width / 2.0), (int)Math.Round(bboxCenterGlobal.Y - height / 2.0), width, height);

            candidates.Add((i, left, top, width, height, areaPx, cx, cy, globalCentroid, fullRect));
        }

        bool[]? isContained = null;
        if (countingMode == BlobCountingMode.ExcludeContained && candidates.Count >= 2)
        {
            isContained = new bool[candidates.Count];
            var hulls = new Point[candidates.Count][];

            for (var i = 0; i < candidates.Count; i++)
            {
                var parent = candidates[i];
                for (var j = 0; j < candidates.Count; j++)
                {
                    if (i == j || isContained[j]) continue;
                    var child = candidates[j];

                    if (child.AreaPx >= parent.AreaPx) continue;

                    // Kiểm tra Bounding Box inclusion với dung sai 1px
                    if (child.Left >= parent.Left - 1 &&
                        child.Top >= parent.Top - 1 &&
                        (child.Left + child.Width) <= (parent.Left + parent.Width + 1) &&
                        (child.Top + child.Height) <= (parent.Top + parent.Height + 1))
                    {
                        if (hulls[i] is null)
                        {
                            hulls[i] = ComputeBlobHull(labels, parent.Left, parent.Top, parent.Width, parent.Height, parent.Label);
                        }

                        var hull = hulls[i];
                        if (hull is not null && hull.Length >= 3)
                        {
                            var ptChild = new Point2f((float)child.Cx, (float)child.Cy);
                            if (Cv2.PointPolygonTest(hull, ptChild, false) >= 0)
                            {
                                isContained[j] = true;
                            }
                        }
                        else
                        {
                            isContained[j] = true;
                        }
                    }
                }
            }
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            if (isContained is not null && isContained[i])
            {
                continue;
            }

            var c = candidates[i];
            blobs.Add(new BlobInfo(c.FullRect, c.GlobalCentroid, c.AreaPx, totalAngle));
        }

        return blobs;
    }

    private static Point[]? ComputeBlobHull(Mat labels, int left, int top, int width, int height, int labelId)
    {
        try
        {
            var r = new Rect(left, top, width, height);
            r = r.Intersect(new Rect(0, 0, labels.Cols, labels.Rows));
            if (r.Width <= 0 || r.Height <= 0) return null;

            using var subLabels = new Mat(labels, r);
            using var mask = new Mat();
            Cv2.Compare(subLabels, labelId, mask, CmpType.EQ);

            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours is null || contours.Length == 0) return null;

            var allPts = contours.SelectMany(pts => pts).Select(pt => new Point(pt.X + left, pt.Y + top)).ToArray();
            if (allPts.Length < 3) return allPts;

            return Cv2.ConvexHull(allPts);
        }
        catch
        {
            return null;
        }
    }

}
