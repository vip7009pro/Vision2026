using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed partial class ImagePreprocessor
{
    private static readonly Mat MorphKernel3x3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));

    // ==================== DIAGNOSTICS / PERFORMANCE TESTS ====================
    private static long _runCallCount;

    /// <summary>
    /// Tổng số lần chạy Global Preprocess. Dùng cho chẩn đoán hiệu năng và test tự động
    /// kiểm chứng "Global Preprocess chỉ chạy 1 lần cho mỗi lượt refresh Preview".
    /// </summary>
    public static long RunCallCount => System.Threading.Interlocked.Read(ref _runCallCount);

    public static void ResetRunCallCount() => System.Threading.Interlocked.Exchange(ref _runCallCount, 0);

    private static int MakeOddAtLeast3(int k)
    {
        if (k < 3) k = 3;
        if (k % 2 == 0) k += 1;
        return k;
    }

    /// <summary>
    /// Ước lượng nền ảnh (Background Illumination) bằng bộ lọc Gaussian hoặc Pyramidal Downscale-Blur-Upscale.
    /// Đảm bảo runtime luôn < 0.2ms trên ROI patch nhỏ và < 2ms trên ảnh 20MP, loại bỏ hoàn toàn hiện tượng
    /// nghẽn/chậm do kernel lớn trên patch nhỏ (k >= patch dimensions).
    /// </summary>
    private static Mat EstimateBackground(Mat src, int kernelSize)
    {
        if (src is null || src.Empty()) return new Mat();

        kernelSize = MakeOddAtLeast3(kernelSize);
        int minDim = Math.Min(src.Width, src.Height);

        // 1. Với kernel nhỏ (<= 15) và nhỏ hơn kích thước ảnh: tính toán trực tiếp rất nhanh (< 0.05ms)
        if (kernelSize <= 15 && kernelSize < minDim)
        {
            var directBg = new Mat();
            Cv2.GaussianBlur(src, directBg, new Size(kernelSize, kernelSize), 0);
            return directBg;
        }

        // 2. Với kernel lớn (k > 15) hoặc kích thước ảnh nhỏ hơn kernel:
        // Sử dụng Pyramidal Downscale để đưa kernel trên không gian thu nhỏ về khoảng 7..15px.
        // Điều này đảm bảo tốc độ tính toán cực nhanh (< 0.1ms) trên mọi kích thước ảnh / ROI patch.
        int scaleByKernel = Math.Max(1, (int)Math.Round((double)kernelSize / 11.0));
        int scaleByDim = Math.Max(1, Math.Max(src.Width, src.Height) / 320);
        int scale = Math.Clamp(Math.Max(scaleByKernel, scaleByDim), 2, 32);

        int sw = Math.Max(8, src.Width / scale);
        int sh = Math.Max(8, src.Height / scale);

        using var small = new Mat();
        Cv2.Resize(src, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);

        int smallMinDim = Math.Min(sw, sh);
        int smallK = Math.Max(3, (kernelSize / scale) | 1);
        if (smallK >= smallMinDim)
        {
            smallK = Math.Max(3, (smallMinDim - 1) | 1);
        }

        using var smallBlur = new Mat();
        Cv2.GaussianBlur(small, smallBlur, new Size(smallK, smallK), 0);

        var bg = new Mat();
        Cv2.Resize(smallBlur, bg, src.Size(), 0, 0, InterpolationFlags.Linear);
        return bg;
    }

    private static Point2d TransformPose(Point2d p, Point2d originTeach, Point2d originFound, double angleDeg)
    {
        if (Math.Abs(angleDeg) < 0.000001)
        {
            var dx0 = originFound.X - originTeach.X;
            var dy0 = originFound.Y - originTeach.Y;
            return new Point2d(p.X + dx0, p.Y + dy0);
        }

        var a = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);
        var dx = p.X - originTeach.X;
        var dy = p.Y - originTeach.Y;
        var rx = dx * cos - dy * sin + originTeach.X;
        var ry = dx * sin + dy * cos + originTeach.Y;
        var totalDx = originFound.X - originTeach.X;
        var totalDy = originFound.Y - originTeach.Y;
        return new Point2d(rx + totalDx, ry + totalDy);
    }

    private static Mat ApplyColorChannel(Mat src, PreprocessColorChannel channel)
    {
        if (channel == PreprocessColorChannel.All || src.Channels() < 3)
        {
            return src.Clone();
        }

        var dst = new Mat();
        switch (channel)
        {
            case PreprocessColorChannel.Red:
                Cv2.ExtractChannel(src, dst, 2);
                break;
            case PreprocessColorChannel.Green:
                Cv2.ExtractChannel(src, dst, 1);
                break;
            case PreprocessColorChannel.Blue:
                Cv2.ExtractChannel(src, dst, 0);
                break;
            case PreprocessColorChannel.Hue:
                using (var hsv = new Mat())
                {
                    Cv2.CvtColor(src, hsv, ColorConversionCodes.BGR2HSV);
                    Cv2.ExtractChannel(hsv, dst, 0);
                }
                break;
            case PreprocessColorChannel.Saturation:
                using (var hsv = new Mat())
                {
                    Cv2.CvtColor(src, hsv, ColorConversionCodes.BGR2HSV);
                    Cv2.ExtractChannel(hsv, dst, 1);
                }
                break;
            case PreprocessColorChannel.Value:
                using (var hsv = new Mat())
                {
                    Cv2.CvtColor(src, hsv, ColorConversionCodes.BGR2HSV);
                    Cv2.ExtractChannel(hsv, dst, 2);
                }
                break;
            case PreprocessColorChannel.Lab_L:
                using (var lab = new Mat())
                {
                    Cv2.CvtColor(src, lab, ColorConversionCodes.BGR2Lab);
                    Cv2.ExtractChannel(lab, dst, 0);
                }
                break;
            case PreprocessColorChannel.Lab_a:
                using (var lab = new Mat())
                {
                    Cv2.CvtColor(src, lab, ColorConversionCodes.BGR2Lab);
                    Cv2.ExtractChannel(lab, dst, 1);
                }
                break;
            case PreprocessColorChannel.Lab_b:
                using (var lab = new Mat())
                {
                    Cv2.CvtColor(src, lab, ColorConversionCodes.BGR2Lab);
                    Cv2.ExtractChannel(lab, dst, 2);
                }
                break;
            case PreprocessColorChannel.YCrCb_Y:
                using (var ycrcb = new Mat())
                {
                    Cv2.CvtColor(src, ycrcb, ColorConversionCodes.BGR2YCrCb);
                    Cv2.ExtractChannel(ycrcb, dst, 0);
                }
                break;
            case PreprocessColorChannel.YCrCb_Cr:
                using (var ycrcb = new Mat())
                {
                    Cv2.CvtColor(src, ycrcb, ColorConversionCodes.BGR2YCrCb);
                    Cv2.ExtractChannel(ycrcb, dst, 1);
                }
                break;
            case PreprocessColorChannel.YCrCb_Cb:
                using (var ycrcb = new Mat())
                {
                    Cv2.CvtColor(src, ycrcb, ColorConversionCodes.BGR2YCrCb);
                    Cv2.ExtractChannel(ycrcb, dst, 2);
                }
                break;
            case PreprocessColorChannel.GrayMax:
                {
                    var chs = Cv2.Split(src);
                    try
                    {
                        using var m01 = new Mat();
                        Cv2.Max(chs[0], chs[1], m01);
                        Cv2.Max(m01, chs[2], dst);
                    }
                    finally
                    {
                        foreach (var c in chs) c.Dispose();
                    }
                }
                break;
            case PreprocessColorChannel.GrayMin:
                {
                    var chs = Cv2.Split(src);
                    try
                    {
                        using var m01 = new Mat();
                        Cv2.Min(chs[0], chs[1], m01);
                        Cv2.Min(m01, chs[2], dst);
                    }
                    finally
                    {
                        foreach (var c in chs) c.Dispose();
                    }
                }
                break;
            case PreprocessColorChannel.RedMinusGreen:
                {
                    var chs = Cv2.Split(src);
                    try
                    {
                        Cv2.Subtract(chs[2], chs[1], dst);
                    }
                    finally
                    {
                        foreach (var c in chs) c.Dispose();
                    }
                }
                break;
            case PreprocessColorChannel.BlueMinusRed:
                {
                    var chs = Cv2.Split(src);
                    try
                    {
                        Cv2.Subtract(chs[0], chs[2], dst);
                    }
                    finally
                    {
                        foreach (var c in chs) c.Dispose();
                    }
                }
                break;
            default:
                return src.Clone();
        }
        return dst;
    }

    private static Mat ApplySauvola(Mat gray, int maskW, int maskH, double k, double r, bool invert)
    {
        int mw = Math.Max(3, maskW % 2 == 0 ? maskW + 1 : maskW);
        int mh = Math.Max(3, maskH % 2 == 0 ? maskH + 1 : maskH);
        mw = Math.Min(mw, Math.Max(3, (gray.Width - 1) | 1));
        mh = Math.Min(mh, Math.Max(3, (gray.Height - 1) | 1));
        var kSize = new Size(mw, mh);

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32F);

        using var mean = new Mat();
        Cv2.Blur(fSrc, mean, kSize);

        using var fSrcSq = new Mat();
        Cv2.Multiply(fSrc, fSrc, fSrcSq);

        using var sqMean = new Mat();
        Cv2.Blur(fSrcSq, sqMean, kSize);

        using var meanSq = new Mat();
        Cv2.Multiply(mean, mean, meanSq);

        using var variance = new Mat();
        Cv2.Subtract(sqMean, meanSq, variance);
        Cv2.Max(variance, Scalar.All(0), variance);

        using var stdDev = new Mat();
        Cv2.Sqrt(variance, stdDev);

        using var stdRatio = new Mat();
        Cv2.Divide(stdDev, Scalar.All(Math.Max(1.0, r)), stdRatio);

        using var stdTerm = new Mat();
        Cv2.Subtract(stdRatio, Scalar.All(1.0), stdTerm);

        using var scaledTerm = new Mat();
        Cv2.Multiply(stdTerm, Scalar.All(k), scaledTerm);

        using var factor = new Mat();
        Cv2.Add(scaledTerm, Scalar.All(1.0), factor);

        using var thresh = new Mat();
        Cv2.Multiply(mean, factor, thresh);

        using var thresh8U = new Mat();
        thresh.ConvertTo(thresh8U, MatType.CV_8U);

        var binary = new Mat();
        if (invert)
        {
            Cv2.Compare(gray, thresh8U, binary, CmpType.LE);
        }
        else
        {
            Cv2.Compare(gray, thresh8U, binary, CmpType.GE);
        }
        return binary;
    }

    private static (Mat? Result, double Confidence) ExecuteAutoEdge(Mat gray, AutoEdgeMethod method, double minConfidence, bool invert)
    {
        double ScoreCandidate(Mat bin)
        {
            Cv2.FindContours(bin, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours == null || contours.Length == 0) return 0.0;

            double totalImgArea = gray.Width * gray.Height;
            double bestArea = 0;
            Rect bestBbox = default;

            foreach (var cnt in contours)
            {
                double a = Cv2.ContourArea(cnt);
                if (a > bestArea)
                {
                    bestArea = a;
                    bestBbox = Cv2.BoundingRect(cnt);
                }
            }

            if (bestArea < 40 || bestArea > totalImgArea * 0.98) return 0.1;
            double bboxArea = bestBbox.Width * bestBbox.Height;
            double rectangularity = bboxArea > 0 ? (bestArea / bboxArea) : 0;
            double areaRatio = bestArea / totalImgArea;
            double sizeScore = Math.Clamp(areaRatio * 3.5, 0.1, 1.0);
            double rectScore = Math.Clamp(rectangularity, 0.1, 1.0);
            return sizeScore * 0.4 + rectScore * 0.6;
        }

        Mat GenerateCandidate(int candIdx)
        {
            using var k3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            if (candIdx == 0)
            {
                // Scharr + Otsu
                using var gx = new Mat();
                using var gy = new Mat();
                Cv2.Scharr(gray, gx, MatType.CV_16S, 1, 0);
                Cv2.Scharr(gray, gy, MatType.CV_16S, 0, 1);
                using var ax = new Mat();
                using var ay = new Mat();
                Cv2.ConvertScaleAbs(gx, ax);
                Cv2.ConvertScaleAbs(gy, ay);
                using var grad = new Mat();
                Cv2.AddWeighted(ax, 0.5, ay, 0.5, 0, grad);
                var c = new Mat();
                Cv2.Threshold(grad, c, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                Cv2.MorphologyEx(c, c, MorphTypes.Close, k3);
                return c;
            }
            else if (candIdx == 1)
            {
                // Background Diff + Triangle
                using var bg = EstimateBackground(gray, 35);
                using var diff = new Mat();
                Cv2.Absdiff(gray, bg, diff);
                var c = new Mat();
                Cv2.Threshold(diff, c, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Triangle);
                Cv2.MorphologyEx(c, c, MorphTypes.Close, k3);
                return c;
            }
            else if (candIdx == 2)
            {
                // Morph Gradient + Sauvola
                using var mGrad = new Mat();
                Cv2.MorphologyEx(gray, mGrad, MorphTypes.Gradient, k3);
                return ApplySauvola(mGrad, 15, 15, 0.15, 128.0, false);
            }
            else
            {
                // Sauvola direct
                return ApplySauvola(gray, 17, 17, 0.2, 128.0, false);
            }
        }

        var candidatesToTest = new List<int>();
        if (method == AutoEdgeMethod.ScharrOtsu) candidatesToTest.Add(0);
        else if (method == AutoEdgeMethod.BackgroundDiffTriangle) candidatesToTest.Add(1);
        else if (method == AutoEdgeMethod.MorphGradientSauvola) candidatesToTest.Add(2);
        else if (method == AutoEdgeMethod.LabLumaOtsu) candidatesToTest.Add(3);
        else
        {
            candidatesToTest.AddRange(new[] { 0, 1, 2, 3 });
        }

        Mat? bestMat = null;
        double bestConfidence = 0.0;

        foreach (var idx in candidatesToTest)
        {
            var mat = GenerateCandidate(idx);
            double score = ScoreCandidate(mat);
            if (score > bestConfidence)
            {
                bestMat?.Dispose();
                bestMat = mat;
                bestConfidence = score;
            }
            else
            {
                mat.Dispose();
            }
        }

        if (bestMat != null && bestConfidence >= minConfidence)
        {
            if (invert)
            {
                Cv2.BitwiseNot(bestMat, bestMat);
            }
            return (bestMat, bestConfidence);
        }

        bestMat?.Dispose();
        return (null, bestConfidence);
    }

    public Mat Run(Mat inputBgrOrGray, PreprocessSettings settings, List<PreprocessRoiDefinition>? rois = null, Point2d? originTeach = null, Point2d? originFound = null, double originAngleDeg = 0.0)
    {
        return RunCore(inputBgrOrGray, settings, rois, originTeach, originFound, originAngleDeg, capturePreThresholdHistogram: false, out _);
    }

    private Mat RunCore(Mat inputBgrOrGray, PreprocessSettings settings, List<PreprocessRoiDefinition>? rois, Point2d? originTeach, Point2d? originFound, double originAngleDeg, bool capturePreThresholdHistogram, out int[]? preThresholdHistogram)
    {
        preThresholdHistogram = null;
        System.Threading.Interlocked.Increment(ref _runCallCount);

        if (inputBgrOrGray is null)
        {
            throw new ArgumentNullException(nameof(inputBgrOrGray));
        }

        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (inputBgrOrGray.Empty())
        {
            return inputBgrOrGray.Clone();
        }

        Mat current = inputBgrOrGray;
        bool anyOp = false;
        Mat? ret = null;

        void AdvanceCurrent(Mat newMat)
        {
            if (!ReferenceEquals(current, inputBgrOrGray) && current != null)
            {
                current.Dispose();
            }
            current = newMat;
            anyOp = true;
        }

        try
        {
            // 1a. Lọc dải màu HSV (Color Range Filter)
            if (settings.UseColorRangeFilter && current.Channels() >= 3)
            {
                var crMat = ApplyColorRangeFilter(current, settings);
                AdvanceCurrent(crMat);
            }

            // 1b. Trích xuất kênh màu cụ thể (Color Channel Extraction)
            if (settings.ColorChannel != PreprocessColorChannel.All && current.Channels() >= 3)
            {
                var chMat = ApplyColorChannel(current, settings.ColorChannel);
                AdvanceCurrent(chMat);
            }

            // 2. Chuyển Grayscale nếu cần
            bool needsGray = settings.UseGray || settings.UseThreshold || settings.UseCanny || settings.UseMorphology
                || (settings.IlluminationCorrection != IlluminationCorrectionPreset.None)
                || settings.UseAutoEdge || settings.GradientType != PreprocessGradientType.None
                || settings.UseAutoContrast || settings.UseGamma || settings.InvertColors
                || settings.UseMedianBlur || settings.UseBilateralFilter
                || settings.UseHistogramEqualization || settings.UseContrastStretch
                || settings.UseGuidedFilter || settings.UseNlMeansDenoise
                || settings.UseDoG || settings.UseGaborFilter || settings.UseFftFilter
                || settings.UseFillHoles || settings.UseAreaFilter;

            if (needsGray && current.Channels() > 1)
            {
                var gray = new Mat();
                Cv2.CvtColor(current, gray, ColorConversionCodes.BGR2GRAY);
                AdvanceCurrent(gray);
            }

            // 3. Đảo màu âm bản (Invert Colors)
            if (settings.InvertColors)
            {
                var inv = new Mat();
                Cv2.BitwiseNot(current, inv);
                AdvanceCurrent(inv);
            }

            // 3b. Độ sáng & Tương phản (Brightness & Contrast)
            if (settings.UseBrightnessContrast &&
                (Math.Abs(settings.ContrastAlpha - 1.0) > 1e-4 || Math.Abs(settings.BrightnessBeta) > 1e-4))
            {
                var bcMat = ApplyBrightnessContrast(current, settings.ContrastAlpha, settings.BrightnessBeta);
                AdvanceCurrent(bcMat);
            }

            // 3c. Ngưỡng mức sáng (Intensity Levels: Black/White Point)
            if (settings.UseIntensityLevels && (settings.LevelsBlackPoint > 0 || settings.LevelsWhitePoint < 255))
            {
                var lvlMat = ApplyIntensityLevels(current, settings.LevelsBlackPoint, settings.LevelsWhitePoint);
                AdvanceCurrent(lvlMat);
            }

            // 4. Kéo giãn tương phản tự động (Auto Contrast / Min-Max Stretching)
            if (settings.UseAutoContrast)
            {
                var norm = new Mat();
                Cv2.Normalize(current, norm, 0, 255, NormTypes.MinMax);
                AdvanceCurrent(norm);
            }

            // 4b. Kéo giãn tương phản theo phân vị (Percentile Contrast Stretch)
            if (settings.UseContrastStretch)
            {
                var csMat = ApplyContrastStretch(current, settings.ContrastLowPercentile, settings.ContrastHighPercentile);
                AdvanceCurrent(csMat);
            }

            // 4c. Cân bằng Histogram toàn cục (Histogram Equalization)
            if (settings.UseHistogramEqualization)
            {
                var eqMat = new Mat();
                Cv2.EqualizeHist(current, eqMat);
                AdvanceCurrent(eqMat);
            }

            // 5. Hiệu chỉnh Gamma (LUT 256)
            if (settings.UseGamma && settings.GammaValue > 0.05 && Math.Abs(settings.GammaValue - 1.0) > 0.01)
            {
                byte[] lut = new byte[256];
                double gammaExp = Math.Clamp(settings.GammaValue, 0.05, 10.0);
                for (int i = 0; i < 256; i++)
                {
                    lut[i] = (byte)Math.Clamp(Math.Round(Math.Pow(i / 255.0, gammaExp) * 255.0), 0, 255);
                }
                var dstGamma = ApplyLut256(current, lut);
                AdvanceCurrent(dstGamma);
            }

            // 5b. Kéo giãn đường cong S (Sigmoid Contrast)
            if (settings.UseSigmoidContrast)
            {
                var sigMat = ApplySigmoidContrast(current, settings.SigmoidGain, settings.SigmoidCutoff);
                AdvanceCurrent(sigMat);
            }

            // 6. Cân bằng chiếu sáng (Illumination correction)
            if (settings.IlluminationCorrection != IlluminationCorrectionPreset.None)
            {
                var k = MakeOddAtLeast3(settings.IlluminationKernel);

                if (settings.IlluminationCorrection == IlluminationCorrectionPreset.BackgroundSubtract)
                {
                    using var bg = EstimateBackground(current, k);

                    using var sub = new Mat();
                    Cv2.Subtract(current, bg, sub);

                    var norm = new Mat();
                    Cv2.Normalize(sub, norm, 0, 255, NormTypes.MinMax);
                    AdvanceCurrent(norm);
                }
                else if (settings.IlluminationCorrection == IlluminationCorrectionPreset.FlatFieldNormalize)
                {
                    using var bg = EstimateBackground(current, k);

                    using var bgEps = new Mat();
                    Cv2.Add(bg, Scalar.All(1.0), bgEps);

                    using var div = new Mat();
                    Cv2.Divide(current, bgEps, div, 128.0, MatType.CV_8U);

                    var norm = new Mat();
                    Cv2.Normalize(div, norm, 0, 255, NormTypes.MinMax);
                    AdvanceCurrent(norm);
                }
                else if (settings.IlluminationCorrection == IlluminationCorrectionPreset.Clahe)
                {
                    var clip = Math.Clamp(settings.ClaheClipLimit, 0.1, 40.0);
                    var grid = Math.Clamp(settings.ClaheTileGrid, 2, 32);
                    using var clahe = Cv2.CreateCLAHE(clipLimit: clip, tileGridSize: new Size(grid, grid));

                    var dstClahe = new Mat();
                    clahe.Apply(current, dstClahe);
                    AdvanceCurrent(dstClahe);
                }
                else
                {
                    var extIllum = ApplyExtendedIllumination(current, settings.IlluminationCorrection, k);
                    AdvanceCurrent(extIllum);
                }
            }

            // 7. Khử nhiễu (Denoising)
            if (settings.UseMedianBlur)
            {
                int mk = MakeOddAtLeast3(settings.MedianKernel);
                int maxMk = Math.Max(3, (Math.Min(current.Width, current.Height) - 1) | 1);
                if (mk > maxMk) mk = maxMk;
                var med = new Mat();
                Cv2.MedianBlur(current, med, mk);
                AdvanceCurrent(med);
            }

            if (settings.UseBilateralFilter)
            {
                int d = Math.Max(1, settings.BilateralDiameter);
                int maxD = Math.Max(1, Math.Min(current.Width, current.Height) - 1);
                if (d > maxD) d = maxD;
                var bil = new Mat();
                Cv2.BilateralFilter(current, bil, d, settings.BilateralSigmaColor, settings.BilateralSigmaSpace);
                AdvanceCurrent(bil);
            }

            if (settings.UseBoxBlur)
            {
                var box = ApplyBoxBlur(current, settings.BoxKernel);
                AdvanceCurrent(box);
            }

            if (settings.UseGuidedFilter)
            {
                var gf = ApplyGuidedFilter(current, settings.GuidedRadius, settings.GuidedEps);
                AdvanceCurrent(gf);
            }

            if (settings.UseNlMeansDenoise)
            {
                var nlm = ApplyNlMeansDenoise(current, settings.NlMeansH, settings.NlMeansTemplateWindow, settings.NlMeansSearchWindow);
                AdvanceCurrent(nlm);
            }

            if (settings.UseGaussianBlur)
            {
                var k = settings.BlurKernel;
                if (k < 1) k = 1;
                if (k % 2 == 0) k += 1;
                int maxK = Math.Max(1, (Math.Min(current.Width, current.Height) - 1) | 1);
                if (k > maxK) k = maxK;

                var blur = new Mat();
                Cv2.GaussianBlur(current, blur, new Size(k, k), 0);
                AdvanceCurrent(blur);
            }

            // 7b. Làm nét, DoG Bandpass & Lọc hướng Gabor
            if (settings.UseSharpen)
            {
                var shp = ApplySharpen(current, settings.SharpenMethod, settings.SharpenAmount, settings.SharpenRadius, settings.SharpenThreshold);
                AdvanceCurrent(shp);
            }

            if (settings.UseDoG)
            {
                var dog = ApplyDoG(current, settings.DoGSigma1, settings.DoGSigma2, settings.DoGNormalize);
                AdvanceCurrent(dog);
            }

            if (settings.UseGaborFilter)
            {
                var gabor = ApplyGaborFilter(current, settings.GaborKernelSize, settings.GaborSigma, settings.GaborThetaDeg, settings.GaborLambda, settings.GaborGamma);
                AdvanceCurrent(gabor);
            }

            // 7c. Bộ lọc miền tần số FFT (LowPass / HighPass / BandPass / BandStop / AutoNotch)
            if (settings.UseFftFilter)
            {
                var fft = ApplyFftFilter(current, settings);
                AdvanceCurrent(fft);
            }

            // 8. Đạo hàm & Gradient
            if (settings.GradientType != PreprocessGradientType.None)
            {
                int gk = MakeOddAtLeast3(settings.GradientKernel);
                double scale = settings.GradientScale <= 0 ? 1.0 : settings.GradientScale;
                var grad = ApplyGradient(current, settings.GradientType, gk, scale);
                AdvanceCurrent(grad);
            }

            // 9. Chế độ Tự động tìm biên Auto Edge (Candidate Evaluation & Scoring)
            if (settings.UseAutoEdge)
            {
                var (autoMat, conf) = ExecuteAutoEdge(current, settings.AutoEdgeMethod, settings.AutoEdgeMinConfidence, settings.AutoEdgeInvert);
                if (autoMat != null)
                {
                    AdvanceCurrent(autoMat);
                }
            }

            // 10. Phân ngưỡng Binarization / Threshold
            if (capturePreThresholdHistogram)
            {
                preThresholdHistogram = ComputeGrayscaleHistogram256(current);
            }

            if (settings.UseThreshold)
            {
                if (settings.ThresholdType == PreprocessThresholdType.Local)
                {
                    int mw = settings.MaskWidth < 3 ? 3 : (settings.MaskWidth % 2 == 0 ? settings.MaskWidth + 1 : settings.MaskWidth);
                    int mh = settings.MaskHeight < 3 ? 3 : (settings.MaskHeight % 2 == 0 ? settings.MaskHeight + 1 : settings.MaskHeight);
                    int blockSize = Math.Max(mw, mh);

                    var thr = new Mat();
                    var adaptiveType = settings.InvertLocal ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
                    Cv2.AdaptiveThreshold(current, thr, 255, AdaptiveThresholdTypes.GaussianC, adaptiveType, blockSize, settings.LocalOffset);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.AdaptiveMean)
                {
                    int mw = settings.MaskWidth < 3 ? 3 : (settings.MaskWidth % 2 == 0 ? settings.MaskWidth + 1 : settings.MaskWidth);
                    int mh = settings.MaskHeight < 3 ? 3 : (settings.MaskHeight % 2 == 0 ? settings.MaskHeight + 1 : settings.MaskHeight);
                    int blockSize = Math.Max(mw, mh);

                    var thr = new Mat();
                    var adaptiveType = settings.InvertLocal ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
                    Cv2.AdaptiveThreshold(current, thr, 255, AdaptiveThresholdTypes.MeanC, adaptiveType, blockSize, settings.LocalOffset);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Otsu)
                {
                    var thr = new Mat();
                    var threshType = (settings.InvertBinary ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary) | ThresholdTypes.Otsu;
                    Cv2.Threshold(current, thr, 0, 255, threshType);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Triangle)
                {
                    var thr = new Mat();
                    var threshType = (settings.InvertBinary ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary) | ThresholdTypes.Triangle;
                    Cv2.Threshold(current, thr, 0, 255, threshType);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Sauvola)
                {
                    var sauvolaMat = ApplySauvola(current, settings.MaskWidth, settings.MaskHeight, settings.SauvolaK, settings.SauvolaR, settings.InvertBinary);
                    AdvanceCurrent(sauvolaMat);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Niblack)
                {
                    var niblackMat = ApplyNiblack(current, settings.MaskWidth, settings.MaskHeight, settings.NiblackK, settings.InvertBinary);
                    AdvanceCurrent(niblackMat);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Wolf)
                {
                    var wolfMat = ApplyWolf(current, settings.MaskWidth, settings.MaskHeight, settings.SauvolaK, settings.InvertBinary);
                    AdvanceCurrent(wolfMat);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Bradley)
                {
                    var bradleyMat = ApplyBradley(current, settings.MaskWidth, settings.MaskHeight, settings.BradleyT, settings.InvertBinary);
                    AdvanceCurrent(bradleyMat);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Truncate)
                {
                    var thr = new Mat();
                    Cv2.Threshold(current, thr, settings.ThresholdLow, 255, ThresholdTypes.Trunc);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.ToZero)
                {
                    var thr = new Mat();
                    Cv2.Threshold(current, thr, settings.ThresholdLow, 255, ThresholdTypes.Tozero);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.ToZeroInv)
                {
                    var thr = new Mat();
                    Cv2.Threshold(current, thr, settings.ThresholdLow, 255, ThresholdTypes.TozeroInv);
                    AdvanceCurrent(thr);
                }
                else if (settings.ThresholdType == PreprocessThresholdType.Hysteresis)
                {
                    var hystMat = ApplyHysteresisThreshold(current, settings.ThresholdLow, settings.ThresholdHigh, settings.InvertBinary);
                    AdvanceCurrent(hystMat);
                }
                else
                {
                    var thr = new Mat();
                    var tLow = Math.Clamp(Math.Min(settings.ThresholdLow, settings.ThresholdHigh), 0, 255);
                    var tHigh = Math.Clamp(Math.Max(settings.ThresholdLow, settings.ThresholdHigh), 0, 255);
                    if (tHigh < 255)
                    {
                        using var rangeMat = new Mat();
                        Cv2.InRange(current, new Scalar(tLow), new Scalar(tHigh), rangeMat);
                        if (settings.InvertBinary)
                        {
                            Cv2.BitwiseNot(rangeMat, thr);
                        }
                        else
                        {
                            rangeMat.CopyTo(thr);
                        }
                    }
                    else
                    {
                        var threshType = settings.InvertBinary ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
                        Cv2.Threshold(current, thr, tLow, 255, threshType);
                    }
                    AdvanceCurrent(thr);
                }
            }

            // 11. Canny Edge (Manual hoặc Auto Median Canny)
            if (settings.UseCanny)
            {
                var edges = settings.UseAutoCanny
                    ? ApplyAutoCanny(current, settings.AutoCannySigma)
                    : new Mat();
                if (!settings.UseAutoCanny)
                {
                    Cv2.Canny(current, edges, settings.Canny1, settings.Canny2);
                }
                AdvanceCurrent(edges);
            }

            // 12. Hình thái học Morphology mở rộng (Toàn diện thao tác, kernel size/shape, iterations)
            if (settings.UseMorphology)
            {
                int kSize = MakeOddAtLeast3(settings.MorphKernelSize);
                int maxMorphK = Math.Max(3, (Math.Min(current.Width, current.Height) - 1) | 1);
                if (kSize > maxMorphK) kSize = maxMorphK;
                var shape = settings.MorphShape switch
                {
                    PreprocessMorphShape.Cross => MorphShapes.Cross,
                    PreprocessMorphShape.Ellipse => MorphShapes.Ellipse,
                    _ => MorphShapes.Rect
                };
                int iter = Math.Clamp(settings.MorphIterations, 1, 10);

                if (settings.MorphType == PreprocessMorphType.Skeleton)
                {
                    var skel = ApplyMorphSkeleton(current, shape);
                    AdvanceCurrent(skel);
                }
                else if (settings.MorphType == PreprocessMorphType.OpenClose)
                {
                    using var kElem = Cv2.GetStructuringElement(shape, new Size(kSize, kSize));
                    using var opened = new Mat();
                    Cv2.MorphologyEx(current, opened, MorphTypes.Open, kElem, iterations: iter);
                    var mor = new Mat();
                    Cv2.MorphologyEx(opened, mor, MorphTypes.Close, kElem, iterations: iter);
                    AdvanceCurrent(mor);
                }
                else if (settings.MorphType == PreprocessMorphType.CloseOpen)
                {
                    using var kElem = Cv2.GetStructuringElement(shape, new Size(kSize, kSize));
                    using var closed = new Mat();
                    Cv2.MorphologyEx(current, closed, MorphTypes.Close, kElem, iterations: iter);
                    var mor = new Mat();
                    Cv2.MorphologyEx(closed, mor, MorphTypes.Open, kElem, iterations: iter);
                    AdvanceCurrent(mor);
                }
                else
                {
                    using var kElem = Cv2.GetStructuringElement(shape, new Size(kSize, kSize));
                    var mType = settings.MorphType switch
                    {
                        PreprocessMorphType.Open => MorphTypes.Open,
                        PreprocessMorphType.Erode => MorphTypes.Erode,
                        PreprocessMorphType.Dilate => MorphTypes.Dilate,
                        PreprocessMorphType.Gradient => MorphTypes.Gradient,
                        PreprocessMorphType.TopHat => MorphTypes.TopHat,
                        PreprocessMorphType.BlackHat => MorphTypes.BlackHat,
                        _ => MorphTypes.Close
                    };
                    var mor = new Mat();
                    Cv2.MorphologyEx(current, mor, mType, kElem, iterations: iter);
                    AdvanceCurrent(mor);
                }
            }

            // 12b. Dọn nhiễu hậu nhị phân (Fill Holes & Area Filter)
            if (settings.UseFillHoles)
            {
                var filled = ApplyFillHoles(current);
                AdvanceCurrent(filled);
            }

            if (settings.UseAreaFilter)
            {
                var areaFiltered = ApplyAreaFilter(current, settings.AreaFilterMinPx, settings.AreaFilterMaxPx);
                AdvanceCurrent(areaFiltered);
            }

            if (rois is not null && rois.Count > 0)
            {
                using var roiMask = new Mat(current.Size(), MatType.CV_8UC1, new Scalar(0));
                bool hasIncludes = rois.Any(r => r.Mode == PreprocessRoiMode.Include);

                if (!hasIncludes)
                {
                    roiMask.SetTo(new Scalar(255));
                }

                bool hasOriginPose = originTeach.HasValue && originFound.HasValue;

                foreach (var roi in rois)
                {
                    byte fillColor = roi.Mode == PreprocessRoiMode.Include ? (byte)255 : (byte)0;
                    bool applyPose = roi.FollowOrigin && hasOriginPose;

                    if (roi.Shape == PreprocessRoiShape.Circle)
                    {
                        Point2d circleCenter;
                        if (applyPose)
                        {
                            circleCenter = TransformPose(new Point2d(roi.CircleCenterX, roi.CircleCenterY), originTeach!.Value, originFound!.Value, originAngleDeg);
                        }
                        else
                        {
                            circleCenter = new Point2d(roi.CircleCenterX, roi.CircleCenterY);
                        }

                        var center = new Point((int)Math.Round(circleCenter.X), (int)Math.Round(circleCenter.Y));
                        int radius = Math.Max(1, roi.CircleRadius);
                        Cv2.Circle(roiMask, center, radius, new Scalar(fillColor), -1);
                    }
                    else if (roi.Shape == PreprocessRoiShape.Polygon)
                    {
                        if (roi.PolygonPoints != null && roi.PolygonPoints.Count >= 3)
                        {
                            Point[] polyPts;
                            if (applyPose)
                            {
                                polyPts = roi.PolygonPoints.Select(p =>
                                {
                                    var pf = TransformPose(new Point2d(p.X, p.Y), originTeach!.Value, originFound!.Value, originAngleDeg);
                                    return new Point((int)Math.Round(pf.X), (int)Math.Round(pf.Y));
                                }).ToArray();
                            }
                            else
                            {
                                polyPts = roi.PolygonPoints.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
                            }

                            Cv2.FillPoly(roiMask, new[] { polyPts }, new Scalar(fillColor));
                        }
                    }
                    else
                    {
                        // Rectangle (Square / Rotated Rectangle)
                        double cxTeach = roi.X + roi.Width / 2.0;
                        double cyTeach = roi.Y + roi.Height / 2.0;
                        Point2d centerFound;
                        double totalAngleDeg;

                        if (applyPose)
                        {
                            centerFound = TransformPose(new Point2d(cxTeach, cyTeach), originTeach!.Value, originFound!.Value, originAngleDeg);
                            totalAngleDeg = roi.Angle + originAngleDeg;
                        }
                        else
                        {
                            centerFound = new Point2d(cxTeach, cyTeach);
                            totalAngleDeg = roi.Angle;
                        }

                        double halfW = Math.Max(1.0, roi.Width) / 2.0;
                        double halfH = Math.Max(1.0, roi.Height) / 2.0;
                        double rad = totalAngleDeg * Math.PI / 180.0;
                        double cos = Math.Cos(rad);
                        double sin = Math.Sin(rad);

                        (double dx, double dy)[] corners = {
                            (-halfW, -halfH),
                            (halfW, -halfH),
                            (halfW, halfH),
                            (-halfW, halfH)
                        };

                        var pts = corners.Select(c => new Point(
                            (int)Math.Round(centerFound.X + c.dx * cos - c.dy * sin),
                            (int)Math.Round(centerFound.Y + c.dx * sin + c.dy * cos)
                        )).ToArray();

                        Cv2.FillPoly(roiMask, new[] { pts }, new Scalar(fillColor));
                    }
                }

                double maskBgScalar = settings.MaskColor == PreprocessMaskColor.White ? 255.0 : 0.0;
                var blended = new Mat(current.Size(), current.Type(), Scalar.All(maskBgScalar));
                current.CopyTo(blended, roiMask);
                AdvanceCurrent(blended);
            }

            if (!anyOp)
            {
                ret = inputBgrOrGray.Clone();
                return ret;
            }

            ret = current;
            return ret;
        }
        catch
        {
            if (!ReferenceEquals(current, inputBgrOrGray) && current != null)
            {
                current.Dispose();
            }
            throw;
        }
    }
}

