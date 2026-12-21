using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed class PatternMatcher
{
    private readonly struct GrayMat : IDisposable
    {
        public GrayMat(Mat mat, Mat? owned)
        {
            Mat = mat;
            _owned = owned;
        }

        public Mat Mat { get; }
        private readonly Mat? _owned;

        public void Dispose()
        {
            _owned?.Dispose();
        }
    }

    public MatchResult Match(Mat image, PointDefinition definition, PreprocessSettings? preprocess)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        var roiRect = ToRect(definition.SearchRoi, image.Width, image.Height);
        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            throw new ArgumentException($"Invalid SearchRoi for point '{definition.Name}'.");
        }

        if (string.IsNullOrWhiteSpace(definition.TemplateImageFile) || !File.Exists(definition.TemplateImageFile))
        {
            throw new FileNotFoundException($"Template file not found for point '{definition.Name}'.", definition.TemplateImageFile);
        }

        using var templ = Cv2.ImRead(definition.TemplateImageFile, ImreadModes.Grayscale);
        using var templGray = EnsureGrayBorrowed(templ);
        return Match(image, definition, templGray.Mat, preprocess);
    }

    public MatchResult Match(Mat image, PointDefinition definition, Mat templateGray, PreprocessSettings? preprocess)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        if (templateGray is null)
        {
            throw new ArgumentNullException(nameof(templateGray));
        }

        var roiRect = ToRect(definition.SearchRoi, image.Width, image.Height);
        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            throw new ArgumentException($"Invalid SearchRoi for point '{definition.Name}'.");
        }

        using var roi = new Mat(image, roiRect);

        using var roiGray = EnsureGrayBorrowed(roi);

        if (definition.OriginAlgorithm == OriginAlgorithm.FeatureBased)
        {
            return MatchByFeatureBased(roiGray.Mat, templateGray, definition, 0.0, preprocess, roiRect);
        }
        
        if (definition.OriginAlgorithm == OriginAlgorithm.TemplateMatch)
        {
            using var tPrep = PreprocessTemplateForMatch(templateGray, preprocess);
            var (maxV, maxL) = MatchTemplatePyramid(roiGray.Mat, tPrep, TemplateMatchModes.CCoeffNormed);
            var cInRoi = new Point2d(maxL.X + tPrep.Width / 2.0, maxL.Y + tPrep.Height / 2.0);
            var g = new Point2d(cInRoi.X + roiRect.X, cInRoi.Y + roiRect.Y);
            var mRect = new Rect(roiRect.X + maxL.X, roiRect.Y + maxL.Y, tPrep.Width, tPrep.Height);
            return new MatchResult(g, maxV, 0.0, mRect);
        }

        using var templPrep = PreprocessTemplateForMatch(templateGray, preprocess);

        if (roiGray.Mat.Width < templPrep.Width || roiGray.Mat.Height < templPrep.Height)
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, 0.0, roiRect);
        }

        var (maxVal, maxLoc) = MatchTemplatePyramid(roiGray.Mat, templPrep, TemplateMatchModes.CCoeffNormed);

        var centerInRoi = new Point2d(maxLoc.X + templPrep.Width / 2.0, maxLoc.Y + templPrep.Height / 2.0);
        var global = new Point2d(centerInRoi.X + roiRect.X, centerInRoi.Y + roiRect.Y);
        var matchRect = new Rect(roiRect.X + maxLoc.X, roiRect.Y + maxLoc.Y, templPrep.Width, templPrep.Height);
        return new MatchResult(global, maxVal, 0.0, matchRect);
    }

    public MatchResult MatchWithFixedRotation(Mat image, PointDefinition definition, double angleDeg, PreprocessSettings? preprocess)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        var roiRect = ToRect(definition.SearchRoi, image.Width, image.Height);
        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            throw new ArgumentException($"Invalid SearchRoi for point '{definition.Name}'.");
        }

        if (definition.ShapeModel is not null
            && definition.ShapeModel.TemplateWidth > 0
            && definition.ShapeModel.TemplateHeight > 0
            && definition.ShapeModel.Features is not null
            && definition.ShapeModel.Features.Count > 0)
        {
            using var dummyTemplate = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(0));
            return MatchWithFixedRotation(image, definition, dummyTemplate, angleDeg, preprocess);
        }

        if (string.IsNullOrWhiteSpace(definition.TemplateImageFile) || !File.Exists(definition.TemplateImageFile))
        {
            throw new FileNotFoundException($"Template file not found for point '{definition.Name}'.", definition.TemplateImageFile);
        }

        using var templ0 = Cv2.ImRead(definition.TemplateImageFile, ImreadModes.Grayscale);
        using var templGray0 = EnsureGrayBorrowed(templ0);
        return MatchWithFixedRotation(image, definition, templGray0.Mat, angleDeg, preprocess);
    }

    public MatchResult MatchWithFixedRotation(Mat image, PointDefinition definition, Mat templateGray, double angleDeg, PreprocessSettings? preprocess)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        if (templateGray is null)
        {
            throw new ArgumentNullException(nameof(templateGray));
        }

        var roiRect = ToRect(definition.SearchRoi, image.Width, image.Height);
        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            throw new ArgumentException($"Invalid SearchRoi for point '{definition.Name}'.");
        }

        using var roi = new Mat(image, roiRect);

        using var roiGray = EnsureGrayBorrowed(roi);

        if (definition.OriginAlgorithm == OriginAlgorithm.FeatureBased)
        {
            return MatchByFeatureBased(roiGray.Mat, templateGray, definition, angleDeg, preprocess, roiRect);
        }

        if (definition.OriginAlgorithm == OriginAlgorithm.TemplateMatch)
        {
            // Bypass ShapeModel
        }
        else if (definition.ShapeModel is not null
            && definition.ShapeModel.TemplateWidth > 0
            && definition.ShapeModel.TemplateHeight > 0
            && definition.ShapeModel.Features is not null
            && definition.ShapeModel.Features.Count > 0)
        {
            var m = MatchByShapeModel(roiGray.Mat, definition.ShapeModel, angleDeg);
            var globalPos = new Point2d(m.Position.X + roiRect.X, m.Position.Y + roiRect.Y);
            var mr = new Rect(
                roiRect.X + m.MatchRect.X,
                roiRect.Y + m.MatchRect.Y,
                m.MatchRect.Width,
                m.MatchRect.Height);
            return new MatchResult(globalPos, m.Score, angleDeg, mr);
        }

        using var templPrep = PreprocessTemplateForMatch(templateGray, preprocess);

        if (Math.Abs(angleDeg) < 0.1)
        {
            if (roiGray.Mat.Width < templPrep.Width || roiGray.Mat.Height < templPrep.Height)
            {
                var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
                return new MatchResult(centerFallback, 0.0, angleDeg, roiRect);
            }
            var (maxV, maxL) = MatchTemplatePyramid(roiGray.Mat, templPrep, TemplateMatchModes.CCoeffNormed);
            var centerInRoi = new Point2d(maxL.X + templPrep.Width / 2.0, maxL.Y + templPrep.Height / 2.0);
            var global = new Point2d(centerInRoi.X + roiRect.X, centerInRoi.Y + roiRect.Y);
            var matchRect = new Rect(roiRect.X + maxL.X, roiRect.Y + maxL.Y, templPrep.Width, templPrep.Height);
            return new MatchResult(global, maxV, angleDeg, matchRect);
        }

        // To avoid clipping during rotation, we extract a larger ROI from the original image.
        int diag = (int)Math.Ceiling(Math.Sqrt(roiRect.Width * roiRect.Width + roiRect.Height * roiRect.Height));
        int padX = (diag - roiRect.Width) / 2;
        int padY = (diag - roiRect.Height) / 2;

        var paddedRect = new Rect(roiRect.X - padX, roiRect.Y - padY, roiRect.Width + 2 * padX, roiRect.Height + 2 * padY);
        
        var imgRect = new Rect(0, 0, image.Width, image.Height);
        var safePaddedRect = paddedRect.Intersect(imgRect);
        
        using var paddedRoi = new Mat(image, safePaddedRect);
        using var paddedRoiGray = EnsureGrayBorrowed(paddedRoi);

        var centerInSafePadded = new Point2f(
            (float)(roiRect.X + roiRect.Width / 2.0 - safePaddedRect.X),
            (float)(roiRect.Y + roiRect.Height / 2.0 - safePaddedRect.Y)
        );

        using var M = Cv2.GetRotationMatrix2D(centerInSafePadded, angleDeg, 1.0);
        
        using var unrotatedPadded = new Mat();
        Cv2.WarpAffine(paddedRoiGray.Mat, unrotatedPadded, M, paddedRoiGray.Mat.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.Black);

        var cropRectInPadded = new Rect(
            (int)(centerInSafePadded.X - roiRect.Width / 2.0),
            (int)(centerInSafePadded.Y - roiRect.Height / 2.0),
            roiRect.Width,
            roiRect.Height
        );

        var safeCropRect = cropRectInPadded.Intersect(new Rect(0, 0, unrotatedPadded.Width, unrotatedPadded.Height));

        using var unrotatedRoi = new Mat(unrotatedPadded, safeCropRect);

        if (unrotatedRoi.Width < templPrep.Width || unrotatedRoi.Height < templPrep.Height)
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, angleDeg, roiRect);
        }

        var (maxVal, maxLoc) = MatchTemplatePyramid(unrotatedRoi, templPrep, TemplateMatchModes.CCoeffNormed);
        
        var centerInCrop = new Point2d(maxLoc.X + templPrep.Width / 2.0, maxLoc.Y + templPrep.Height / 2.0);
        var unrotatedCenter = new Point2d(centerInCrop.X + safeCropRect.X, centerInCrop.Y + safeCropRect.Y);
        
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        
        var dx = unrotatedCenter.X - centerInSafePadded.X;
        var dy = unrotatedCenter.Y - centerInSafePadded.Y;
        
        var rotatedCenterInPadded = new Point2d(
            centerInSafePadded.X + dx * cos - dy * sin,
            centerInSafePadded.Y + dx * sin + dy * cos
        );

        var globalCenter = new Point2d(rotatedCenterInPadded.X + safePaddedRect.X, rotatedCenterInPadded.Y + safePaddedRect.Y);
        var globalMatchRect = new Rect(
            (int)(globalCenter.X - templPrep.Width / 2.0),
            (int)(globalCenter.Y - templPrep.Height / 2.0),
            templPrep.Width,
            templPrep.Height
        );

        return new MatchResult(globalCenter, maxVal, angleDeg, globalMatchRect);
    }

    
    private MatchResult MatchByFeatureBased(Mat roiGray, Mat templateGray, PointDefinition definition, double angleDeg, PreprocessSettings? preprocess, Rect roiRect)
    {
        using var templPrep = PreprocessTemplateForMatch(templateGray, preprocess);
        
        using var detector = OpenCvSharp.Features2D.SIFT.Create();
        using var des1 = new Mat();
        using var des2 = new Mat();
        
        detector.DetectAndCompute(templPrep, null, out KeyPoint[] keypoints1, des1);
        detector.DetectAndCompute(roiGray, null, out KeyPoint[] keypoints2, des2);
        
        if (des1.Empty() || des2.Empty() || des1.Rows < 4 || des2.Rows < 4)
        {
            return FallbackToTemplateMatch(roiGray, templateGray, definition, angleDeg, preprocess, roiRect);
        }
        
        using var bf = new BFMatcher(NormTypes.L2, crossCheck: true);
        var matches = bf.Match(des1, des2);
        
        var goodMatches = matches.Where(m => m.Distance < 300).OrderBy(m => m.Distance).Take(50).ToArray();
        
        if (goodMatches.Length < 4)
        {
            return FallbackToTemplateMatch(roiGray, templateGray, definition, angleDeg, preprocess, roiRect);
        }
        
        var pts1 = goodMatches.Select(m => new Point2d(keypoints1[m.QueryIdx].Pt.X, keypoints1[m.QueryIdx].Pt.Y)).ToArray();
        var pts2 = goodMatches.Select(m => new Point2d(keypoints2[m.TrainIdx].Pt.X, keypoints2[m.TrainIdx].Pt.Y)).ToArray();
        
        using var inliers = new Mat();
        using var H = Cv2.FindHomography(InputArray.Create(pts1), InputArray.Create(pts2), HomographyMethods.LMedS, 3.0, inliers);
        
        if (H.Empty())
        {
            return FallbackToTemplateMatch(roiGray, templateGray, definition, angleDeg, preprocess, roiRect);
        }
        
        var actualAngleDeg = Math.Atan2(H.At<double>(1, 0), H.At<double>(0, 0)) * 180.0 / Math.PI;

        var pad = 4;
        using var H_warped = Mat.Eye(3, 3, MatType.CV_64FC1).ToMat();
        var h00 = H.At<double>(0, 0);
        var h01 = H.At<double>(0, 1);
        var h02 = H.At<double>(0, 2);
        var h10 = H.At<double>(1, 0);
        var h11 = H.At<double>(1, 1);
        var h12 = H.At<double>(1, 2);

        H_warped.Set<double>(0, 0, h00);
        H_warped.Set<double>(0, 1, h01);
        H_warped.Set<double>(0, 2, h02 - pad * (h00 + h01));
        H_warped.Set<double>(1, 0, h10);
        H_warped.Set<double>(1, 1, h11);
        H_warped.Set<double>(1, 2, h12 - pad * (h10 + h11));
        H_warped.Set<double>(2, 0, 0.0);
        H_warped.Set<double>(2, 1, 0.0);
        H_warped.Set<double>(2, 2, 1.0);

        using var warped = new Mat();
        Cv2.WarpPerspective(roiGray, warped, H_warped, new Size(templPrep.Width + 2 * pad, templPrep.Height + 2 * pad), InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
        
        var maxVal = 0.0;
        using var res = new Mat();
        Cv2.MatchTemplate(warped, templPrep, res, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(res, out _, out maxVal, out _, out var maxLoc);

        var offsetX = maxLoc.X - pad;
        var offsetY = maxLoc.Y - pad;

        var objCenter = new Point2d[] { new Point2d(templPrep.Width / 2.0 + offsetX, templPrep.Height / 2.0 + offsetY) };
        var sceneCenter = Cv2.PerspectiveTransform(objCenter, H);
        
        var centerInRoi = sceneCenter[0];
        var global = new Point2d(centerInRoi.X + roiRect.X, centerInRoi.Y + roiRect.Y);
        
        var objCorners = new Point2d[] {
            new Point2d(0, 0),
            new Point2d(templPrep.Width, 0),
            new Point2d(templPrep.Width, templPrep.Height),
            new Point2d(0, templPrep.Height)
        };
        var sceneCorners = Cv2.PerspectiveTransform(objCorners, H);
        var minX = sceneCorners.Min(p => p.X);
        var maxX = sceneCorners.Max(p => p.X);
        var minY = sceneCorners.Min(p => p.Y);
        var maxY = sceneCorners.Max(p => p.Y);
        
        var matchRect = new Rect((int)(roiRect.X + minX), (int)(roiRect.Y + minY), (int)(maxX - minX), (int)(maxY - minY));
        
        var featurePoints = new System.Collections.Generic.List<Point2d>();
        for (int i = 0; i < pts2.Length; i++)
        {
            byte isInlierVal = 0;
            if (inliers.Rows == 1 && i < inliers.Cols)
            {
                isInlierVal = inliers.At<byte>(0, i);
            }
            else if (inliers.Cols == 1 && i < inliers.Rows)
            {
                isInlierVal = inliers.At<byte>(i, 0);
            }
            else if (i < inliers.Total())
            {
                isInlierVal = inliers.Get<byte>(i);
            }

            if (isInlierVal != 0)
            {
                featurePoints.Add(new Point2d(pts2[i].X + roiRect.X, pts2[i].Y + roiRect.Y));
            }
        }

        return new MatchResult(global, maxVal, actualAngleDeg, matchRect, featurePoints);
    }

    private MatchResult FallbackToTemplateMatch(Mat roiGray, Mat templateGray, PointDefinition definition, double angleDeg, PreprocessSettings? preprocess, Rect roiRect)
    {
        using var tPrep = PreprocessTemplateForMatch(templateGray, preprocess);
        using var templGrayRot = RotateWithPadding(tPrep, angleDeg);
        var crop = ContentRectFromNonZero(templGrayRot, pad: 0);
        if (crop.Width <= 0 || crop.Height <= 0) {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, angleDeg, roiRect);
        }
        using var templCrop = new Mat(templGrayRot, crop);
        var cw = Math.Min(templCrop.Width, roiGray.Width);
        var ch = Math.Min(templCrop.Height, roiGray.Height);
        var cx = (templCrop.Width - cw) / 2;
        var cy = (templCrop.Height - ch) / 2;
        using var t2 = new Mat(templCrop, new Rect(cx, cy, cw, ch));
        var (maxV, maxL) = MatchTemplatePyramid(roiGray, t2, TemplateMatchModes.CCoeffNormed);
        var cInRoi = new Point2d(maxL.X + t2.Width / 2.0, maxL.Y + t2.Height / 2.0);
        var g = new Point2d(cInRoi.X + roiRect.X, cInRoi.Y + roiRect.Y);
        var mRect = new Rect(roiRect.X + maxL.X, roiRect.Y + maxL.Y, t2.Width, t2.Height);
        return new MatchResult(g, maxV, angleDeg, mRect);
    }

    private static MatchResult MatchByShapeModel(Mat roiGray, ShapeModelDefinition model, double angleDeg)
    {
        if (roiGray is null) throw new ArgumentNullException(nameof(roiGray));
        if (model is null) throw new ArgumentNullException(nameof(model));

        var tplW = model.TemplateWidth;
        var tplH = model.TemplateHeight;
        if (tplW <= 0 || tplH <= 0) return new MatchResult(new Point2d(roiGray.Width / 2.0, roiGray.Height / 2.0), 0.0, angleDeg, new Rect(0, 0, 0, 0));

        var maxX = roiGray.Width - tplW;
        var maxY = roiGray.Height - tplH;
        if (maxX < 0 || maxY < 0) return new MatchResult(new Point2d(roiGray.Width / 2.0, roiGray.Height / 2.0), 0.0, angleDeg, new Rect(0, 0, 0, 0));

        var binCount = Math.Clamp(model.BinCount, 8, 64);
        var binShift = (int)Math.Round(angleDeg / 360.0 * binCount);
        binShift %= binCount;
        if (binShift < 0) binShift += binCount;

        var a = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);

        var rotated = new List<(int Dx, int Dy, int Bin, int Weight)>(model.Features.Count);
        var totalWeight = 0;
        foreach (var f in model.Features)
        {
            var rdx = (int)Math.Round(f.Dx * cos - f.Dy * sin);
            var rdy = (int)Math.Round(f.Dx * sin + f.Dy * cos);
            var b = (f.Bin + binShift) % binCount;
            var w = Math.Max(1, f.Weight);
            rotated.Add((rdx, rdy, b, w));
            totalWeight += w;
        }

        if (totalWeight <= 0) totalWeight = 1;

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(roiGray, gx, MatType.CV_32F, 1, 0, ksize: 3);
        Cv2.Sobel(roiGray, gy, MatType.CV_32F, 0, 1, ksize: 3);

        var edgeByBin = new List<Point>[binCount];
        for (var i = 0; i < binCount; i++) edgeByBin[i] = new List<Point>(1024);

        for (var y = 1; y < roiGray.Height - 1; y++)
        {
            for (var x = 1; x < roiGray.Width - 1; x++)
            {
                var dx = gx.At<float>(y, x);
                var dy = gy.At<float>(y, x);
                var mag = MathF.Sqrt(dx * dx + dy * dy);
                if (mag < 20.0f) continue;

                var ang = MathF.Atan2(dy, dx);
                if (ang < 0) ang += MathF.Tau;
                var bin = (int)MathF.Floor(ang * binCount / MathF.Tau);
                if (bin < 0) bin = 0;
                if (bin >= binCount) bin = binCount - 1;
                edgeByBin[bin].Add(new Point(x, y));
            }
        }

        var accW = maxX + 1;
        var accH = maxY + 1;
        var acc = new int[accW * accH];

        var cx = tplW / 2;
        var cy = tplH / 2;

        for (var i = 0; i < rotated.Count; i++)
        {
            var rf = rotated[i];
            var tx = cx + rf.Dx;
            var ty = cy + rf.Dy;

            if (tx < 0 || ty < 0 || tx >= tplW || ty >= tplH) continue;

            var pts = edgeByBin[rf.Bin];
            for (var p = 0; p < pts.Count; p++)
            {
                var ip = pts[p];
                var ox = ip.X - tx;
                var oy = ip.Y - ty;
                if ((uint)ox > (uint)maxX || (uint)oy > (uint)maxY) continue;
                acc[oy * accW + ox] += rf.Weight;
            }
        }

        var best = -1;
        var bestIdx = 0;
        for (var i = 0; i < acc.Length; i++)
        {
            var v = acc[i];
            if (v > best)
            {
                best = v;
                bestIdx = i;
            }
        }

        var bestX = bestIdx % accW;
        var bestY = bestIdx / accW;
        var score = (double)best / totalWeight;
        var center = new Point2d(bestX + tplW / 2.0, bestY + tplH / 2.0);
        var rect = new Rect(bestX, bestY, tplW, tplH);

        var featurePoints = new System.Collections.Generic.List<Point2d>(rotated.Count);
        foreach (var rf in rotated)
        {
            featurePoints.Add(new Point2d(center.X + rf.Dx, center.Y + rf.Dy));
        }

        return new MatchResult(center, score, angleDeg, rect, featurePoints);
    }

    private static List<Point>[] BuildEdgeByBinFromSobel(Mat roiGray, int binCount, float magThreshold)
    {
        if (roiGray is null) throw new ArgumentNullException(nameof(roiGray));
        if (binCount < 1) throw new ArgumentOutOfRangeException(nameof(binCount));

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(roiGray, gx, MatType.CV_32F, 1, 0, ksize: 3);
        Cv2.Sobel(roiGray, gy, MatType.CV_32F, 0, 1, ksize: 3);

        var edgeByBin = new List<Point>[binCount];
        for (var i = 0; i < binCount; i++) edgeByBin[i] = new List<Point>(1024);

        for (var y = 1; y < roiGray.Height - 1; y++)
        {
            for (var x = 1; x < roiGray.Width - 1; x++)
            {
                var dx = gx.At<float>(y, x);
                var dy = gy.At<float>(y, x);
                var mag = MathF.Sqrt(dx * dx + dy * dy);
                if (mag < magThreshold) continue;

                var ang = MathF.Atan2(dy, dx);
                if (ang < 0) ang += MathF.Tau;
                var bin = (int)MathF.Floor(ang * binCount / MathF.Tau);
                if (bin < 0) bin = 0;
                if (bin >= binCount) bin = binCount - 1;
                edgeByBin[bin].Add(new Point(x, y));
            }
        }

        return edgeByBin;
    }

    private static (double Score, Point2d Center, Rect MatchRect) ScoreByShapeModel(
        List<Point>[] edgeByBin,
        int roiWidth,
        int roiHeight,
        ShapeModelDefinition model,
        double angleDeg,
        int[] accScratch)
    {
        var tplW = model.TemplateWidth;
        var tplH = model.TemplateHeight;
        if (tplW <= 0 || tplH <= 0) return (0.0, new Point2d(roiWidth / 2.0, roiHeight / 2.0), new Rect(0, 0, 0, 0));

        var maxX = roiWidth - tplW;
        var maxY = roiHeight - tplH;
        if (maxX < 0 || maxY < 0) return (0.0, new Point2d(roiWidth / 2.0, roiHeight / 2.0), new Rect(0, 0, 0, 0));

        var binCount = Math.Clamp(model.BinCount, 8, 64);
        var binShift = (int)Math.Round(angleDeg / 360.0 * binCount);
        binShift %= binCount;
        if (binShift < 0) binShift += binCount;

        var a = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);

        var accW = maxX + 1;
        var accH = maxY + 1;
        var accLen = accW * accH;
        if (accScratch.Length < accLen)
        {
            accScratch = new int[accLen];
        }
        else
        {
            Array.Clear(accScratch, 0, accLen);
        }

        var cx = tplW / 2;
        var cy = tplH / 2;

        var totalWeight = 0;
        foreach (var f in model.Features)
        {
            var w = Math.Max(1, f.Weight);
            totalWeight += w;
        }
        if (totalWeight <= 0) totalWeight = 1;

        // Group model features by their target bin after rotation
        // This makes the inner loop much faster
        var featuresByBin = new List<(int tx, int ty, int w)>[binCount];
        for (int i = 0; i < binCount; i++) featuresByBin[i] = new List<(int tx, int ty, int w)>();

        foreach (var f in model.Features)
        {
            var rdx = (int)Math.Round(f.Dx * cos - f.Dy * sin);
            var rdy = (int)Math.Round(f.Dx * sin + f.Dy * cos);
            var b = (f.Bin + binShift) % binCount;
            var w = Math.Max(1, f.Weight);

            var tx = cx + rdx;
            var ty = cy + rdy;
            if (tx < 0 || ty < 0 || tx >= tplW || ty >= tplH) continue;
            
            featuresByBin[b].Add((tx, ty, w));
        }

        // Optimized voting loop
        for (var b = 0; b < binCount; b++)
        {
            var feats = featuresByBin[b];
            if (feats.Count == 0) continue;
            
            var pts = edgeByBin[b];
            if (pts.Count == 0) continue;

            for (var p = 0; p < pts.Count; p++)
            {
                var ip = pts[p];
                for (var fi = 0; fi < feats.Count; fi++)
                {
                    var f = feats[fi];
                    var ox = ip.X - f.tx;
                    var oy = ip.Y - f.ty;
                    if ((uint)ox > (uint)maxX || (uint)oy > (uint)maxY) continue;
                    accScratch[oy * accW + ox] += f.w;
                }
            }
        }

        var best = -1;
        var bestIdx = 0;
        for (var i = 0; i < accLen; i++)
        {
            var v = accScratch[i];
            if (v > best)
            {
                best = v;
                bestIdx = i;
            }
        }

        var bestX = bestIdx % accW;
        var bestY = bestIdx / accW;
        
        // Sum a 3x3 neighborhood around the peak to account for rotation discretization
        var localSum = 0;
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var nx = bestX + dx;
                var ny = bestY + dy;
                if ((uint)nx < (uint)accW && (uint)ny < (uint)accH)
                {
                    localSum += accScratch[ny * accW + nx];
                }
            }
        }

        var score = Math.Min(1.0, (double)localSum / totalWeight);
        var center = new Point2d(bestX + tplW / 2.0, bestY + tplH / 2.0);
        var rect = new Rect(bestX, bestY, tplW, tplH);
        return (score, center, rect);
    }

    public MatchResult MatchWithRotation(Mat image, PointDefinition definition, PreprocessSettings? preprocess, double minAngleDeg = -10.0, double maxAngleDeg = 10.0, double stepDeg = 1.0)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        var roiRect = ToRect(definition.SearchRoi, image.Width, image.Height);
        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            throw new ArgumentException($"Invalid SearchRoi for point '{definition.Name}'.");
        }

        if (string.IsNullOrWhiteSpace(definition.TemplateImageFile) || !File.Exists(definition.TemplateImageFile))
        {
            throw new FileNotFoundException($"Template file not found for point '{definition.Name}'.", definition.TemplateImageFile);
        }

        using var templ0 = Cv2.ImRead(definition.TemplateImageFile, ImreadModes.Grayscale);
        using var templGray0 = EnsureGrayBorrowed(templ0);
        return MatchWithRotation(image, definition, templGray0.Mat, preprocess, minAngleDeg, maxAngleDeg, stepDeg);
    }

    private readonly OriginMatcher _originMatcher = new();

    public MatchResult MatchWithRotation(Mat image, PointDefinition definition, Mat templateGray, PreprocessSettings? preprocess, double minAngleDeg = -10.0, double maxAngleDeg = 10.0, double stepDeg = 1.0)
    {
        return _originMatcher.MatchWithRotation(image, definition, templateGray, preprocess, minAngleDeg, maxAngleDeg, stepDeg);
    }

    private static Mat RotateTemplateCentered(Mat src, double angleDeg)
    {
        if (Math.Abs(angleDeg) < 1e-6)
        {
            return src.Clone();
        }

        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Abs(Math.Cos(rad));
        double sin = Math.Abs(Math.Sin(rad));

        int origW = src.Width;
        int origH = src.Height;

        int newW = (int)Math.Ceiling(origW * cos + origH * sin);
        int newH = (int)Math.Ceiling(origW * sin + origH * cos);

        Point2f center = new Point2f(origW / 2.0f, origH / 2.0f);
        using var rotMat = Cv2.GetRotationMatrix2D(center, -angleDeg, 1.0);

        rotMat.Set(0, 2, rotMat.At<double>(0, 2) + (newW - origW) / 2.0);
        rotMat.Set(1, 2, rotMat.At<double>(1, 2) + (newH - origH) / 2.0);

        var dst = new Mat(new Size(newW, newH), src.Type(), Scalar.Black);
        Cv2.WarpAffine(src, dst, rotMat, new Size(newW, newH), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.Black);
        return dst;
    }


    private MatchResult MatchByPyramidFast(Mat roiGray, Mat templateGray, PointDefinition def, PreprocessSettings? preprocess, double minAngleDeg, double maxAngleDeg, double stepDeg, Rect roiRect)
    {
        if (roiGray.Empty() || templateGray.Empty())
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, 0.0, roiRect);
        }

        if (stepDeg <= 0.000001) stepDeg = def.AngleStep > 0 ? def.AngleStep : 1.0;

        using var templPrep = PreprocessTemplateForMatch(templateGray, preprocess);

        // Build feature images for matching
        using var roiFeatureMat = new Mat();
        using var templFeatureMat = new Mat();

        if (def.OriginAlgorithm == OriginAlgorithm.MvpShapeMatch)
        {
            int edgeThresh = def.MvpEdgeThreshold > 0 ? def.MvpEdgeThreshold : 19;
            using var roiCanny = new Mat();
            Cv2.Canny(roiGray, roiCanny, edgeThresh, edgeThresh * 2.5);
            Cv2.GaussianBlur(roiCanny, roiFeatureMat, new Size(5, 5), 1.5);

            using var templCanny = new Mat();
            Cv2.Canny(templPrep, templCanny, edgeThresh, edgeThresh * 2.5);

            if (def.MvpEraserMask != null && def.MvpEraserMask.Length > 0)
            {
                try
                {
                    using var decodedMask = Cv2.ImDecode(def.MvpEraserMask, ImreadModes.Grayscale);
                    if (decodedMask != null && !decodedMask.Empty() && decodedMask.Width == templCanny.Width && decodedMask.Height == templCanny.Height)
                    {
                        Cv2.BitwiseAnd(templCanny, decodedMask, templCanny);
                    }
                }
                catch
                {
                }
            }

            Cv2.GaussianBlur(templCanny, templFeatureMat, new Size(5, 5), 1.5);
        }
        else if (def.OriginAlgorithm == OriginAlgorithm.ShapePyramid || def.OriginAlgorithm == OriginAlgorithm.ShapeBased)
        {
            using var gxR = new Mat(); using var gyR = new Mat();
            Cv2.Sobel(roiGray, gxR, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(roiGray, gyR, MatType.CV_32F, 0, 1, 3);
            using var magR = new Mat();
            Cv2.Magnitude(gxR, gyR, magR);
            using var mag8R = new Mat();
            magR.ConvertTo(mag8R, MatType.CV_8U);
            Cv2.GaussianBlur(mag8R, roiFeatureMat, new Size(5, 5), 1.5);

            using var gxT = new Mat(); using var gyT = new Mat();
            Cv2.Sobel(templPrep, gxT, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(templPrep, gyT, MatType.CV_32F, 0, 1, 3);
            using var magT = new Mat();
            Cv2.Magnitude(gxT, gyT, magT);
            using var mag8T = new Mat();
            magT.ConvertTo(mag8T, MatType.CV_8U);
            Cv2.GaussianBlur(mag8T, templFeatureMat, new Size(5, 5), 1.5);
        }
        else
        {
            roiGray.CopyTo(roiFeatureMat);
            templPrep.CopyTo(templFeatureMat);
        }

        // Determine maximum pyramid level (Level 0: 1/1, Level 1: 1/2, Level 2: 1/4)
        int maxPyramidLevel = 2;
        if (def.OriginAlgorithm == OriginAlgorithm.MvpShapeMatch && def.MvpMaxPyramidLayers > 0)
        {
            maxPyramidLevel = Math.Clamp(def.MvpMaxPyramidLayers - 1, 0, 4);
        }
        else
        {
            if (templFeatureMat.Width < 128 || templFeatureMat.Height < 128) maxPyramidLevel = 1;
            if (templFeatureMat.Width < 40 || templFeatureMat.Height < 40) maxPyramidLevel = 0;
        }

        while (maxPyramidLevel > 0 && (templFeatureMat.Width / (1 << maxPyramidLevel) < 12 || templFeatureMat.Height / (1 << maxPyramidLevel) < 12))
        {
            maxPyramidLevel--;
        }

        Mat[] pyrRoi = new Mat[maxPyramidLevel + 1];
        Mat[] pyrTempl = new Mat[maxPyramidLevel + 1];

        pyrRoi[0] = roiFeatureMat.Clone();
        pyrTempl[0] = templFeatureMat.Clone();

        for (int l = 1; l <= maxPyramidLevel; l++)
        {
            pyrRoi[l] = new Mat();
            pyrTempl[l] = new Mat();
            Cv2.PyrDown(pyrRoi[l - 1], pyrRoi[l]);
            Cv2.PyrDown(pyrTempl[l - 1], pyrTempl[l]);
        }

        try
        {
            // Level maxPyramidLevel: Coarse angle sweep
            int coarseLvl = maxPyramidLevel;
            double coarseScale = 1.0 / (1 << coarseLvl);
            double coarseStep = Math.Max(stepDeg * 2.0, 2.0);

            double bestCoarseScore = double.NegativeInfinity;
            double bestCoarseAngle = 0.0;
            Point2d bestCoarseCenter = new Point2d(pyrRoi[coarseLvl].Width / 2.0, pyrRoi[coarseLvl].Height / 2.0);

            double angle = minAngleDeg;
            while (angle <= maxAngleDeg + 0.000001)
            {
                using var templRot = RotateTemplateCentered(pyrTempl[coarseLvl], angle);
                var crop = ContentRectFromNonZero(templRot, pad: 2);
                if (crop.Width > 0 && crop.Height > 0 && pyrRoi[coarseLvl].Width >= crop.Width && pyrRoi[coarseLvl].Height >= crop.Height)
                {
                    using var templCropped = new Mat(templRot, crop);
                    using var resMat = new Mat();
                    Cv2.MatchTemplate(pyrRoi[coarseLvl], templCropped, resMat, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(resMat, out _, out var maxVal, out _, out var maxLoc);

                    if (maxVal > bestCoarseScore)
                    {
                        bestCoarseScore = maxVal;
                        bestCoarseAngle = angle;
                        bestCoarseCenter = new Point2d(maxLoc.X + (templRot.Width / 2.0 - crop.X), maxLoc.Y + (templRot.Height / 2.0 - crop.Y));
                    }
                }
                angle += coarseStep;
            }

            if (double.IsNegativeInfinity(bestCoarseScore))
            {
                var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
                return new MatchResult(centerFallback, 0.0, 0.0, roiRect);
            }

            // Refine through intermediate & fine pyramid levels
            double bestAngle = bestCoarseAngle;
            Point2d bestCenterInRoi = new Point2d(bestCoarseCenter.X / coarseScale, bestCoarseCenter.Y / coarseScale);
            double bestScore = bestCoarseScore;

            double currAngleSearchRange = coarseStep;

            for (int lvl = maxPyramidLevel - 1; lvl >= 0; lvl--)
            {
                double lvlScale = 1.0 / (1 << lvl);
                double lvlStep = (lvl == 0) ? stepDeg : Math.Max(stepDeg, 1.0);

                Point2d expectedCenterInLvl = new Point2d(bestCenterInRoi.X * lvlScale, bestCenterInRoi.Y * lvlScale);
                double lvlBestScore = double.NegativeInfinity;
                double lvlBestAngle = bestAngle;
                Point2d lvlBestCenter = expectedCenterInLvl;

                double angleStart = Math.Max(minAngleDeg, bestAngle - currAngleSearchRange);
                double angleEnd = Math.Min(maxAngleDeg, bestAngle + currAngleSearchRange);

                int searchRadiusPx = (lvl == 0) ? 16 : 24;

                angle = angleStart;
                while (angle <= angleEnd + 0.000001)
                {
                    using var templRot = RotateTemplateCentered(pyrTempl[lvl], angle);
                    var crop = ContentRectFromNonZero(templRot, pad: 2);
                    if (crop.Width > 0 && crop.Height > 0 && pyrRoi[lvl].Width >= crop.Width && pyrRoi[lvl].Height >= crop.Height)
                    {
                        using var templCropped = new Mat(templRot, crop);

                        int expectedTopLeftX = (int)Math.Round(expectedCenterInLvl.X - (templRot.Width / 2.0 - crop.X));
                        int expectedTopLeftY = (int)Math.Round(expectedCenterInLvl.Y - (templRot.Height / 2.0 - crop.Y));

                        int subX = Math.Max(0, expectedTopLeftX - searchRadiusPx);
                        int subY = Math.Max(0, expectedTopLeftY - searchRadiusPx);
                        int subW = Math.Min(pyrRoi[lvl].Width - subX, templCropped.Width + searchRadiusPx * 2);
                        int subH = Math.Min(pyrRoi[lvl].Height - subY, templCropped.Height + searchRadiusPx * 2);

                        if (subW >= templCropped.Width && subH >= templCropped.Height)
                        {
                            using var subRoi = new Mat(pyrRoi[lvl], new Rect(subX, subY, subW, subH));
                            using var resMat = new Mat();
                            Cv2.MatchTemplate(subRoi, templCropped, resMat, TemplateMatchModes.CCoeffNormed);
                            Cv2.MinMaxLoc(resMat, out _, out var maxVal, out _, out var maxLoc);

                            if (maxVal > lvlBestScore)
                            {
                                lvlBestScore = maxVal;
                                lvlBestAngle = angle;
                                lvlBestCenter = new Point2d(subX + maxLoc.X + (templRot.Width / 2.0 - crop.X), subY + maxLoc.Y + (templRot.Height / 2.0 - crop.Y));
                            }
                        }
                    }
                    angle += lvlStep;
                }

                if (!double.IsNegativeInfinity(lvlBestScore))
                {
                    bestScore = lvlBestScore;
                    bestAngle = lvlBestAngle;
                    bestCenterInRoi = new Point2d(lvlBestCenter.X / lvlScale, lvlBestCenter.Y / lvlScale);
                }
                currAngleSearchRange = lvlStep * 1.5;
            }

            // For Shape/Edge matching algorithms (MvpShapeMatch, ShapeBased, ShapePyramid), bestScore is already accurately computed at Level 0 (pyrRoi[0]) on feature matrices without zero-padded black corner corruption.
            if (def.OriginAlgorithm == OriginAlgorithm.TemplateMatch || def.OriginAlgorithm == OriginAlgorithm.TemplateMatchPyramid)
            {
                try
                {
                    using var templRot = RotateTemplateCentered(templPrep, bestAngle);
                    var crop = ContentRectFromNonZero(templRot, pad: 2);
                    if (crop.Width > 0 && crop.Height > 0)
                    {
                        using var templCropped = new Mat(templRot, crop);
                        int expectedTopLeftX = (int)Math.Round(bestCenterInRoi.X - (templRot.Width / 2.0 - crop.X));
                        int expectedTopLeftY = (int)Math.Round(bestCenterInRoi.Y - (templRot.Height / 2.0 - crop.Y));

                        int subX = Math.Max(0, expectedTopLeftX - 6);
                        int subY = Math.Max(0, expectedTopLeftY - 6);
                        int subW = Math.Min(roiGray.Width - subX, templCropped.Width + 12);
                        int subH = Math.Min(roiGray.Height - subY, templCropped.Height + 12);

                        if (subW >= templCropped.Width && subH >= templCropped.Height)
                        {
                            using var subRoi = new Mat(roiGray, new Rect(subX, subY, subW, subH));
                            using var resScore = new Mat();
                            Cv2.MatchTemplate(subRoi, templCropped, resScore, TemplateMatchModes.CCoeffNormed);
                            Cv2.MinMaxLoc(resScore, out _, out double maxScore, out _, out Point maxLoc);
                            if (!double.IsNaN(maxScore) && maxScore > 0)
                            {
                                bestScore = maxScore;
                                bestCenterInRoi = new Point2d(subX + maxLoc.X + (templRot.Width / 2.0 - crop.X), subY + maxLoc.Y + (templRot.Height / 2.0 - crop.Y));
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            var globalPos = new Point2d(bestCenterInRoi.X + roiRect.X, bestCenterInRoi.Y + roiRect.Y);
            var matchRect = new Rect((int)Math.Round(globalPos.X - templateGray.Width / 2.0), (int)Math.Round(globalPos.Y - templateGray.Height / 2.0), templateGray.Width, templateGray.Height);

            return new MatchResult(globalPos, Math.Clamp(bestScore, 0.0, 1.0), bestAngle, matchRect);
        }
        finally
        {
            for (int l = 0; l <= maxPyramidLevel; l++)
            {
                pyrRoi[l]?.Dispose();
                pyrTempl[l]?.Dispose();
            }
        }
    }


    private MatchResult MatchByTemplateSweep(Mat roiGray, Mat templateGray, PreprocessSettings? preprocess, double minAngleDeg, double maxAngleDeg, double stepDeg, Rect roiRect)
    {
        using var templPrep0 = PreprocessTemplateForMatch(templateGray, preprocess);

        using var roiEdges = new Mat();
        using var templEdges0 = new Mat();
        Cv2.Canny(roiGray, roiEdges, 50, 150);
        Cv2.Canny(templPrep0, templEdges0, 50, 150);

        if (roiGray.Width < templPrep0.Width || roiGray.Height < templPrep0.Height)
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, 0.0, roiRect);
        }

        var bestAngleScore = double.NegativeInfinity;
        var bestAngle = 0.0;
        var bestCrop = new Rect(0, 0, templEdges0.Width, templEdges0.Height);

        var angle = minAngleDeg;
        if (stepDeg <= 0.000001)
        {
            stepDeg = 1.0;
        }

        while (angle <= maxAngleDeg + 0.000001)
        {
            using var templEdgesRot = RotateWithPadding(templEdges0, angle);
            var crop = ContentRectFromNonZero(templEdgesRot, pad: 2);
            if (crop.Width <= 0 || crop.Height <= 0)
            {
                angle += stepDeg;
                continue;
            }

            using var templEdges = new Mat(templEdgesRot, crop);

            if (roiEdges.Width < templEdges.Width || roiEdges.Height < templEdges.Height)
            {
                angle += stepDeg;
                continue;
            }

            var (maxVal, _) = MatchTemplatePyramid(roiEdges, templEdges, TemplateMatchModes.CCoeffNormed);

            if (maxVal > bestAngleScore)
            {
                bestAngleScore = maxVal;
                bestAngle = angle;
                bestCrop = crop;
            }

            angle += stepDeg;
        }

        if (double.IsNegativeInfinity(bestAngleScore))
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, 0.0, roiRect);
        }

        using var bestTemplGrayRot = RotateWithPadding(templPrep0, bestAngle);
        if (bestCrop.Width <= 0 || bestCrop.Height <= 0
            || bestCrop.X < 0 || bestCrop.Y < 0
            || bestCrop.X + bestCrop.Width > bestTemplGrayRot.Width
            || bestCrop.Y + bestCrop.Height > bestTemplGrayRot.Height)
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, bestAngle, roiRect);
        }

        using var bestTemplGray = new Mat(bestTemplGrayRot, bestCrop);
        if (roiGray.Width < bestTemplGray.Width || roiGray.Height < bestTemplGray.Height)
        {
            var centerFallback = new Point2d(roiRect.X + roiRect.Width / 2.0, roiRect.Y + roiRect.Height / 2.0);
            return new MatchResult(centerFallback, 0.0, bestAngle, roiRect);
        }

        var (maxValGray, maxLocGray) = MatchTemplatePyramid(roiGray, bestTemplGray, TemplateMatchModes.CCoeffNormed);

        var w = templateGray.Width;
        var h = templateGray.Height;
        var diag = (int)Math.Ceiling(Math.Sqrt(w * w + h * h));
        diag = Math.Max(diag, Math.Max(w, h));
        var px = (diag - w) / 2;
        var py = (diag - h) / 2;
        double cxInCrop = (px + w / 2.0) - bestCrop.X;
        double cyInCrop = (py + h / 2.0) - bestCrop.Y;
        var centerInRoi = new Point2d(maxLocGray.X + cxInCrop, maxLocGray.Y + cyInCrop);
        
        var global = new Point2d(centerInRoi.X + roiRect.X, centerInRoi.Y + roiRect.Y);
        var matchRect = new Rect(roiRect.X + maxLocGray.X, roiRect.Y + maxLocGray.Y, bestTemplGray.Width, bestTemplGray.Height);
        return new MatchResult(global, maxValGray, bestAngle, matchRect);
    }


    private static (double MaxVal, Point MaxLoc) MatchTemplatePyramid(Mat imageGray, Mat templGray, TemplateMatchModes mode)
    {
        if (imageGray is null) throw new ArgumentNullException(nameof(imageGray));
        if (templGray is null) throw new ArgumentNullException(nameof(templGray));
        if (imageGray.Empty() || templGray.Empty()) return (0.0, new Point(0, 0));

        // Heuristic pyramid settings:
        // - 2 levels typically give large speedups while preserving accuracy.
        // - Refine windows are small to reduce total scanned pixels.
        const int levels = 2;
        const int refineRadius = 32;

        var pred = new Point(0, 0);

        for (var level = levels; level >= 0; level--)
        {
            var scale = 1.0 / (1 << level);

            using var imgL = new Mat();
            using var tplL = new Mat();
            var imgSize = new Size(Math.Max(1, (int)Math.Round(imageGray.Width * scale)), Math.Max(1, (int)Math.Round(imageGray.Height * scale)));
            var tplSize = new Size(Math.Max(1, (int)Math.Round(templGray.Width * scale)), Math.Max(1, (int)Math.Round(templGray.Height * scale)));
            Cv2.Resize(imageGray, imgL, imgSize, 0, 0, InterpolationFlags.Area);
            Cv2.Resize(templGray, tplL, tplSize, 0, 0, InterpolationFlags.Area);

            Mat actualTpl = tplL;
            Mat? tempTpl = null;

            if (imgL.Width < actualTpl.Width || imgL.Height < actualTpl.Height)
            {
                var cw = Math.Min(actualTpl.Width, imgL.Width);
                var ch = Math.Min(actualTpl.Height, imgL.Height);
                var cx = (actualTpl.Width - cw) / 2;
                var cy = (actualTpl.Height - ch) / 2;
                tempTpl = new Mat(actualTpl, new Rect(cx, cy, cw, ch));
                actualTpl = tempTpl;
            }

            Rect search;
            if (level == levels)
            {
                search = new Rect(0, 0, imgL.Width, imgL.Height);
            }
            else
            {
                var px = pred.X * 2;
                var py = pred.Y * 2;
                var r = refineRadius;

                var sx = Math.Clamp(px - r, 0, Math.Max(0, imgL.Width - 1));
                var sy = Math.Clamp(py - r, 0, Math.Max(0, imgL.Height - 1));

                // Ensure search window large enough to fit template.
                var sw = Math.Min(imgL.Width - sx, actualTpl.Width + 2 * r);
                var sh = Math.Min(imgL.Height - sy, actualTpl.Height + 2 * r);

                if (sw < actualTpl.Width) sw = actualTpl.Width;
                if (sh < actualTpl.Height) sh = actualTpl.Height;

                search = new Rect(sx, sy, sw, sh);
                search = search.Intersect(new Rect(0, 0, imgL.Width, imgL.Height));
            }

            using var searchMat = new Mat(imgL, search);
            using var res = new Mat();
            Cv2.MatchTemplate(searchMat, actualTpl, res, mode);
            Cv2.MinMaxLoc(res, out _, out var maxVal, out _, out var maxLoc);

            pred = new Point(maxLoc.X + search.X, maxLoc.Y + search.Y);
            
            tempTpl?.Dispose();

            if (level == 0)
            {
                return (maxVal, pred);
            }
        }

        return (0.0, new Point(0, 0));
    }

    private static GrayMat EnsureGrayBorrowed(Mat src)
    {
        if (src.Channels() == 1)
        {
            return new GrayMat(src, owned: null);
        }

        var gray = new Mat();
        Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
        return new GrayMat(gray, owned: gray);
    }

    private static Mat PreprocessTemplateForMatch(Mat templGrayOrBgr, PreprocessSettings? settings)
    {
        using var gray = EnsureGrayBorrowed(templGrayOrBgr);
        if (settings is null)
        {
            return gray.Mat.Clone();
        }

        var prep = new ImagePreprocessor();
        using var processed = prep.Run(gray.Mat, settings);

        if (processed.Channels() == 1)
        {
            return processed.Clone();
        }

        var processedGray = new Mat();
        Cv2.CvtColor(processed, processedGray, ColorConversionCodes.BGR2GRAY);
        return processedGray;
    }

    private static Mat RotateSameSize(Mat templGray, double angleDeg)
    {
        var center = new Point2f(templGray.Width / 2f, templGray.Height / 2f);
        using var m = Cv2.GetRotationMatrix2D(center, -angleDeg, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(templGray, dst, m, new Size(templGray.Width, templGray.Height), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.Black);
        return dst;
    }

    private static Mat RotateWithPadding(Mat templGray, double angleDeg)
    {
        var w = templGray.Width;
        var h = templGray.Height;
        var diag = (int)Math.Ceiling(Math.Sqrt(w * w + h * h));
        diag = Math.Max(diag, Math.Max(w, h));

        var padded = new Mat(new Size(diag, diag), MatType.CV_8UC1, Scalar.Black);
        var x = (diag - w) / 2;
        var y = (diag - h) / 2;
        using (var roi = new Mat(padded, new Rect(x, y, w, h)))
        {
            templGray.CopyTo(roi);
        }

        if (Math.Abs(angleDeg) < 1e-6)
        {
            return padded;
        }

        var center = new Point2f(x + w / 2f, y + h / 2f);
        using var m = Cv2.GetRotationMatrix2D(center, -angleDeg, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(padded, dst, m, new Size(diag, diag), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.Black);
        padded.Dispose();
        return dst;
    }

    private static Rect ContentRectFromNonZero(Mat srcGray, int pad)
    {
        if (srcGray.Empty())
        {
            return new Rect(0, 0, 0, 0);
        }

        using var nz = new Mat();
        Cv2.FindNonZero(srcGray, nz);
        if (nz.Empty())
        {
            return new Rect(0, 0, 0, 0);
        }

        var r = Cv2.BoundingRect(nz);
        var x = Math.Max(0, r.X - pad);
        var y = Math.Max(0, r.Y - pad);
        var right = Math.Min(srcGray.Width, r.X + r.Width + pad);
        var bottom = Math.Min(srcGray.Height, r.Y + r.Height + pad);
        var w = Math.Max(0, right - x);
        var h = Math.Max(0, bottom - y);
        return new Rect(x, y, w, h);
    }

    private static Rect ToRect(Roi roi, int imgW, int imgH)
    {
        var x = Math.Clamp(roi.X, 0, Math.Max(0, imgW - 1));
        var y = Math.Clamp(roi.Y, 0, Math.Max(0, imgH - 1));
        var w = Math.Clamp(roi.Width, 0, imgW - x);
        var h = Math.Clamp(roi.Height, 0, imgH - y);
        return new Rect(x, y, w, h);
    }
}

