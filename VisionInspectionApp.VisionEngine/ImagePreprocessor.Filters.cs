using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed partial class ImagePreprocessor
{
    private static Mat ApplyColorRangeFilter(Mat src, PreprocessSettings settings)
    {
        int hMin = Math.Clamp(settings.ColorRangeHueMin, 0, 179);
        int hMax = Math.Clamp(settings.ColorRangeHueMax, 0, 179);
        int sMin = Math.Clamp(settings.ColorRangeSatMin, 0, 255);
        int sMax = Math.Clamp(settings.ColorRangeSatMax, sMin, 255);
        int vMin = Math.Clamp(settings.ColorRangeValMin, 0, 255);
        int vMax = Math.Clamp(settings.ColorRangeValMax, vMin, 255);

        using var hsv = new Mat();
        Cv2.CvtColor(src, hsv, ColorConversionCodes.BGR2HSV);

        var mask = new Mat();
        if (hMin <= hMax)
        {
            Cv2.InRange(hsv, new Scalar(hMin, sMin, vMin), new Scalar(hMax, sMax, vMax), mask);
        }
        else
        {
            // Hỗ trợ dải màu đỏ vòng qua 179 -> 0 trên vòng tròn Hue
            using var m1 = new Mat();
            using var m2 = new Mat();
            Cv2.InRange(hsv, new Scalar(hMin, sMin, vMin), new Scalar(179, sMax, vMax), m1);
            Cv2.InRange(hsv, new Scalar(0, sMin, vMin), new Scalar(hMax, sMax, vMax), m2);
            Cv2.BitwiseOr(m1, m2, mask);
        }

        if (settings.ColorRangeInvert)
        {
            Cv2.BitwiseNot(mask, mask);
        }

        if (settings.ColorRangeOutputBinary)
        {
            return mask;
        }

        var masked = new Mat(src.Size(), src.Type(), Scalar.All(0));
        src.CopyTo(masked, mask);
        mask.Dispose();
        return masked;
    }

    private static Mat ApplyLut256(Mat src, byte[] lut)
    {
        using var lutMat = new Mat(1, 256, MatType.CV_8UC1);
        Marshal.Copy(lut, 0, lutMat.Data, 256);
        var dst = new Mat();
        Cv2.LUT(src, lutMat, dst);
        return dst;
    }

    private static Mat ApplyBrightnessContrast(Mat src, double contrastAlpha, double brightnessBeta)
    {
        double alpha = Math.Clamp(contrastAlpha, 0.05, 5.0);
        double beta = Math.Clamp(brightnessBeta, -255.0, 255.0);
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double val = (i - 128.0) * alpha + 128.0 + beta;
            lut[i] = (byte)Math.Clamp(Math.Round(val), 0, 255);
        }
        return ApplyLut256(src, lut);
    }

    private static Mat ApplyIntensityLevels(Mat src, int blackPoint, int whitePoint)
    {
        int bp = Math.Clamp(blackPoint, 0, 254);
        int wp = Math.Clamp(whitePoint, bp + 1, 255);
        double span = wp - bp;
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double val = (i - bp) * 255.0 / span;
            lut[i] = (byte)Math.Clamp(Math.Round(val), 0, 255);
        }
        return ApplyLut256(src, lut);
    }

    private static Mat ApplyContrastStretch(Mat gray, double lowPercentile, double highPercentile)
    {
        double lowPct = Math.Clamp(lowPercentile, 0.0, 49.5);
        double highPct = Math.Clamp(highPercentile, lowPct + 0.1, 100.0);

        using var hist = new Mat();
        Cv2.CalcHist(new[] { gray }, new[] { 0 }, null, hist, 1, new[] { 256 }, new[] { new Rangef(0, 256) });

        double total = (double)gray.Rows * gray.Cols;
        double lowTarget = total * (lowPct / 100.0);
        double highTarget = total * (highPct / 100.0);

        int lowBin = 0;
        int highBin = 255;
        double acc = 0.0;
        bool foundLow = false;
        for (int i = 0; i < 256; i++)
        {
            acc += hist.At<float>(i);
            if (!foundLow && acc >= lowTarget)
            {
                lowBin = i;
                foundLow = true;
            }
            if (acc >= highTarget)
            {
                highBin = i;
                break;
            }
        }

        if (highBin <= lowBin)
        {
            return gray.Clone();
        }

        return ApplyIntensityLevels(gray, lowBin, highBin);
    }

    private static Mat ApplySigmoidContrast(Mat src, double gain, double cutoff)
    {
        double g = Math.Clamp(gain, 0.1, 25.0);
        double c = Math.Clamp(cutoff, 0.01, 0.99);
        double s0 = 1.0 / (1.0 + Math.Exp(-g * (0.0 - c)));
        double s1 = 1.0 / (1.0 + Math.Exp(-g * (1.0 - c)));
        double denom = Math.Max(1e-9, s1 - s0);

        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            double s = 1.0 / (1.0 + Math.Exp(-g * (x - c)));
            double normalized = (s - s0) / denom;
            lut[i] = (byte)Math.Clamp(Math.Round(normalized * 255.0), 0, 255);
        }
        return ApplyLut256(src, lut);
    }

    private static Mat ApplyExtendedIllumination(Mat gray, IlluminationCorrectionPreset preset, int kernelSize)
    {
        int k = MakeOddAtLeast3(kernelSize);
        int minDim = Math.Min(gray.Width, gray.Height);

        if (preset == IlluminationCorrectionPreset.TopHatIllumination ||
            preset == IlluminationCorrectionPreset.BlackHatIllumination)
        {
            bool isTopHat = preset == IlluminationCorrectionPreset.TopHatIllumination;
            if (k <= 21 && k < minDim)
            {
                using var elem = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(k, k));
                var dst = new Mat();
                Cv2.MorphologyEx(gray, dst, isTopHat ? MorphTypes.TopHat : MorphTypes.BlackHat, elem);
                return dst;
            }

            // Downscale-Morph-Upscale để xử lý cực nhanh kể cả kernel 101..401 trên ảnh lớn
            int scaleByKernel = Math.Max(1, (int)Math.Round(k / 11.0));
            int scaleByDim = Math.Max(1, Math.Max(gray.Width, gray.Height) / 320);
            int scale = Math.Clamp(Math.Max(scaleByKernel, scaleByDim), 2, 32);

            int sw = Math.Max(8, gray.Width / scale);
            int sh = Math.Max(8, gray.Height / scale);

            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);

            int smallMinDim = Math.Min(sw, sh);
            int smallK = Math.Max(3, (k / scale) | 1);
            if (smallK >= smallMinDim)
            {
                smallK = Math.Max(3, (smallMinDim - 1) | 1);
            }

            using var smallElem = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(smallK, smallK));
            using var smallMorph = new Mat();
            Cv2.MorphologyEx(small, smallMorph, isTopHat ? MorphTypes.Open : MorphTypes.Close, smallElem);

            using var bg = new Mat();
            Cv2.Resize(smallMorph, bg, gray.Size(), 0, 0, InterpolationFlags.Linear);

            var result = new Mat();
            if (isTopHat)
            {
                Cv2.Subtract(gray, bg, result);
            }
            else
            {
                Cv2.Subtract(bg, gray, result);
            }
            return result;
        }

        if (preset == IlluminationCorrectionPreset.RetinexSSR)
        {
            using var bg = EstimateBackground(gray, k);
            using var fImg = new Mat();
            using var fBg = new Mat();
            gray.ConvertTo(fImg, MatType.CV_32F);
            bg.ConvertTo(fBg, MatType.CV_32F);
            Cv2.Add(fImg, Scalar.All(1.0), fImg);
            Cv2.Add(fBg, Scalar.All(1.0), fBg);

            using var logImg = new Mat();
            using var logBg = new Mat();
            Cv2.Log(fImg, logImg);
            Cv2.Log(fBg, logBg);

            using var diff = new Mat();
            Cv2.Subtract(logImg, logBg, diff);

            var dst = new Mat();
            Cv2.Normalize(diff, dst, 0, 255, NormTypes.MinMax, MatType.CV_8U);
            return dst;
        }

        // DivisiveNormalize: (I - localMean) / (localStd + 10) * 40 + 128
        int maxK = Math.Max(3, (minDim - 1) | 1);
        int localK = Math.Min(k, maxK);
        var kSize = new Size(localK, localK);

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32F);

        using var mean = new Mat();
        Cv2.Blur(fSrc, mean, kSize);

        using var fSq = new Mat();
        Cv2.Multiply(fSrc, fSrc, fSq);

        using var sqMean = new Mat();
        Cv2.Blur(fSq, sqMean, kSize);

        using var meanSq = new Mat();
        Cv2.Multiply(mean, mean, meanSq);

        using var varMat = new Mat();
        Cv2.Subtract(sqMean, meanSq, varMat);
        Cv2.Max(varMat, Scalar.All(0.0), varMat);

        using var std = new Mat();
        Cv2.Sqrt(varMat, std);
        Cv2.Add(std, Scalar.All(10.0), std);

        using var centered = new Mat();
        Cv2.Subtract(fSrc, mean, centered);

        using var normF = new Mat();
        Cv2.Divide(centered, std, normF, 40.0);
        Cv2.Add(normF, Scalar.All(128.0), normF);

        var divDst = new Mat();
        normF.ConvertTo(divDst, MatType.CV_8U);
        return divDst;
    }

    private static Mat ApplyBoxBlur(Mat src, int kernelSize)
    {
        int k = MakeOddAtLeast3(kernelSize);
        int maxK = Math.Max(3, (Math.Min(src.Width, src.Height) - 1) | 1);
        if (k > maxK) k = maxK;

        var dst = new Mat();
        Cv2.Blur(src, dst, new Size(k, k));
        return dst;
    }

    private static Mat ApplyGuidedFilter(Mat gray, int radius, double eps)
    {
        int r = Math.Clamp(radius, 1, 50);
        int maxR = Math.Max(1, (Math.Min(gray.Width, gray.Height) - 2) / 2);
        if (r > maxR) r = maxR;
        int k = 2 * r + 1;
        var kSize = new Size(k, k);

        using var I = new Mat();
        gray.ConvertTo(I, MatType.CV_32F);

        using var meanI = new Mat();
        Cv2.Blur(I, meanI, kSize);

        using var II = new Mat();
        Cv2.Multiply(I, I, II);

        using var meanII = new Mat();
        Cv2.Blur(II, meanII, kSize);

        using var meanISq = new Mat();
        Cv2.Multiply(meanI, meanI, meanISq);

        using var varI = new Mat();
        Cv2.Subtract(meanII, meanISq, varI);
        Cv2.Max(varI, Scalar.All(0.0), varI);

        using var denom = new Mat();
        Cv2.Add(varI, Scalar.All(Math.Max(0.1, eps)), denom);

        using var a = new Mat();
        Cv2.Divide(varI, denom, a);

        using var aMeanI = new Mat();
        Cv2.Multiply(a, meanI, aMeanI);

        using var b = new Mat();
        Cv2.Subtract(meanI, aMeanI, b);

        using var meanA = new Mat();
        using var meanB = new Mat();
        Cv2.Blur(a, meanA, kSize);
        Cv2.Blur(b, meanB, kSize);

        using var qProd = new Mat();
        Cv2.Multiply(meanA, I, qProd);

        using var q = new Mat();
        Cv2.Add(qProd, meanB, q);

        var dst = new Mat();
        q.ConvertTo(dst, MatType.CV_8U);
        return dst;
    }

    private static Mat ApplyNlMeansDenoise(Mat gray, double h, int templateWindow, int searchWindow)
    {
        float hf = (float)Math.Clamp(h, 1.0, 30.0);
        int tw = MakeOddAtLeast3(Math.Clamp(templateWindow, 3, 11));
        int sw = MakeOddAtLeast3(Math.Clamp(searchWindow, 7, 31));
        if (sw < tw) sw = tw;

        var dst = new Mat();
        Cv2.FastNlMeansDenoising(gray, dst, hf, tw, sw);
        return dst;
    }

    private static Mat ApplySharpen(Mat src, PreprocessSharpenMethod method, double amount, int radius, int threshold)
    {
        double amt = Math.Clamp(amount, 0.1, 5.0);
        int k = MakeOddAtLeast3(Math.Clamp(radius, 3, 31));
        int maxK = Math.Max(3, (Math.Min(src.Width, src.Height) - 1) | 1);
        if (k > maxK) k = maxK;

        if (method == PreprocessSharpenMethod.LaplacianSharpen)
        {
            using var lap = new Mat();
            Cv2.Laplacian(src, lap, MatType.CV_16S, 3, 1.0);
            using var fSrc = new Mat();
            using var fLap = new Mat();
            src.ConvertTo(fSrc, MatType.CV_32F);
            lap.ConvertTo(fLap, MatType.CV_32F);
            using var sharpF = new Mat();
            Cv2.AddWeighted(fSrc, 1.0, fLap, -amt * 0.5, 0, sharpF);
            var dstLap = new Mat();
            sharpF.ConvertTo(dstLap, MatType.CV_8U);
            return dstLap;
        }

        using var blurred = new Mat();
        if (method == PreprocessSharpenMethod.Emphasize)
        {
            Cv2.Blur(src, blurred, new Size(k, k));
        }
        else
        {
            Cv2.GaussianBlur(src, blurred, new Size(k, k), 0);
        }

        var sharpened = new Mat();
        Cv2.AddWeighted(src, 1.0 + amt, blurred, -amt, 0, sharpened);

        if (method == PreprocessSharpenMethod.UnsharpMask && threshold > 0)
        {
            using var diff = new Mat();
            Cv2.Absdiff(src, blurred, diff);
            using var diffGray = diff.Channels() > 1 ? diff.CvtColor(ColorConversionCodes.BGR2GRAY) : diff.Clone();
            using var mask = new Mat();
            Cv2.Threshold(diffGray, mask, threshold, 255, ThresholdTypes.Binary);
            var maskedDst = src.Clone();
            sharpened.CopyTo(maskedDst, mask);
            sharpened.Dispose();
            return maskedDst;
        }

        return sharpened;
    }

    private static Mat ApplyDoG(Mat gray, double sigma1, double sigma2, bool normalize)
    {
        double s1 = Math.Clamp(sigma1, 0.3, 20.0);
        double s2 = Math.Clamp(sigma2, 0.5, 30.0);
        if (Math.Abs(s2 - s1) < 0.05) s2 = s1 + 0.5;

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32F);

        using var g1 = new Mat();
        using var g2 = new Mat();
        Cv2.GaussianBlur(fSrc, g1, new Size(0, 0), s1);
        Cv2.GaussianBlur(fSrc, g2, new Size(0, 0), s2);

        using var diff = new Mat();
        Cv2.Subtract(g1, g2, diff);

        var dst = new Mat();
        if (normalize)
        {
            Cv2.Normalize(diff, dst, 0, 255, NormTypes.MinMax, MatType.CV_8U);
        }
        else
        {
            Cv2.Add(diff, Scalar.All(128.0), diff);
            diff.ConvertTo(dst, MatType.CV_8U);
        }
        return dst;
    }

    private static Mat ApplyGaborFilter(Mat gray, int kSize, double sigma, double thetaDeg, double lambda, double gamma)
    {
        int k = MakeOddAtLeast3(Math.Clamp(kSize, 3, 51));
        double sig = Math.Clamp(sigma, 0.5, 20.0);
        double theta = thetaDeg * Math.PI / 180.0;
        double lam = Math.Clamp(lambda, 2.0, 50.0);
        double gam = Math.Clamp(gamma, 0.1, 2.0);

        using var kernel = Cv2.GetGaborKernel(new Size(k, k), sig, theta, lam, gam, 0, MatType.CV_32F);
        double meanVal = Cv2.Mean(kernel).Val0;
        Cv2.Subtract(kernel, Scalar.All(meanVal), kernel);
        double sumAbs = Cv2.Norm(kernel, NormTypes.L1);
        if (sumAbs > 1e-6)
        {
            Cv2.Multiply(kernel, Scalar.All(2.0 / sumAbs), kernel);
        }

        using var fDst = new Mat();
        Cv2.Filter2D(gray, fDst, MatType.CV_32F, kernel);
        var dst = new Mat();
        Cv2.ConvertScaleAbs(fDst, dst);
        return dst;
    }

    private static Mat ApplyGradient(Mat current, PreprocessGradientType gradType, int gk, double scale)
    {
        if (gradType == PreprocessGradientType.Sobel)
        {
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Sobel(current, gx, MatType.CV_16S, 1, 0, gk, scale);
            Cv2.Sobel(current, gy, MatType.CV_16S, 0, 1, gk, scale);
            using var ax = new Mat();
            using var ay = new Mat();
            Cv2.ConvertScaleAbs(gx, ax);
            Cv2.ConvertScaleAbs(gy, ay);
            var grad = new Mat();
            Cv2.AddWeighted(ax, 0.5, ay, 0.5, 0, grad);
            return grad;
        }
        if (gradType == PreprocessGradientType.SobelX)
        {
            using var gx = new Mat();
            Cv2.Sobel(current, gx, MatType.CV_16S, 1, 0, gk, scale);
            var ax = new Mat();
            Cv2.ConvertScaleAbs(gx, ax);
            return ax;
        }
        if (gradType == PreprocessGradientType.SobelY)
        {
            using var gy = new Mat();
            Cv2.Sobel(current, gy, MatType.CV_16S, 0, 1, gk, scale);
            var ay = new Mat();
            Cv2.ConvertScaleAbs(gy, ay);
            return ay;
        }
        if (gradType == PreprocessGradientType.Scharr)
        {
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Scharr(current, gx, MatType.CV_16S, 1, 0, scale);
            Cv2.Scharr(current, gy, MatType.CV_16S, 0, 1, scale);
            using var ax = new Mat();
            using var ay = new Mat();
            Cv2.ConvertScaleAbs(gx, ax);
            Cv2.ConvertScaleAbs(gy, ay);
            var grad = new Mat();
            Cv2.AddWeighted(ax, 0.5, ay, 0.5, 0, grad);
            return grad;
        }
        if (gradType == PreprocessGradientType.ScharrX)
        {
            using var gx = new Mat();
            Cv2.Scharr(current, gx, MatType.CV_16S, 1, 0, scale);
            var ax = new Mat();
            Cv2.ConvertScaleAbs(gx, ax);
            return ax;
        }
        if (gradType == PreprocessGradientType.ScharrY)
        {
            using var gy = new Mat();
            Cv2.Scharr(current, gy, MatType.CV_16S, 0, 1, scale);
            var ay = new Mat();
            Cv2.ConvertScaleAbs(gy, ay);
            return ay;
        }
        if (gradType == PreprocessGradientType.Laplacian)
        {
            using var lap16 = new Mat();
            Cv2.Laplacian(current, lap16, MatType.CV_16S, gk, scale);
            var lap = new Mat();
            Cv2.ConvertScaleAbs(lap16, lap);
            return lap;
        }
        if (gradType == PreprocessGradientType.LoG)
        {
            int bk = MakeOddAtLeast3(gk);
            using var blurred = new Mat();
            Cv2.GaussianBlur(current, blurred, new Size(bk, bk), 0);
            using var lap16 = new Mat();
            Cv2.Laplacian(blurred, lap16, MatType.CV_16S, bk, scale);
            var lap = new Mat();
            Cv2.ConvertScaleAbs(lap16, lap);
            return lap;
        }
        if (gradType == PreprocessGradientType.Prewitt)
        {
            using var kx = Mat.FromPixelData(3, 3, MatType.CV_32F, new float[] { -1, 0, 1, -1, 0, 1, -1, 0, 1 });
            using var ky = Mat.FromPixelData(3, 3, MatType.CV_32F, new float[] { -1, -1, -1, 0, 0, 0, 1, 1, 1 });
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Filter2D(current, gx, MatType.CV_16S, kx);
            Cv2.Filter2D(current, gy, MatType.CV_16S, ky);
            using var ax = new Mat();
            using var ay = new Mat();
            Cv2.ConvertScaleAbs(gx, ax, scale);
            Cv2.ConvertScaleAbs(gy, ay, scale);
            var grad = new Mat();
            Cv2.AddWeighted(ax, 0.5, ay, 0.5, 0, grad);
            return grad;
        }
        if (gradType == PreprocessGradientType.RobertsCross)
        {
            using var kx = Mat.FromPixelData(2, 2, MatType.CV_32F, new float[] { 1, 0, 0, -1 });
            using var ky = Mat.FromPixelData(2, 2, MatType.CV_32F, new float[] { 0, 1, -1, 0 });
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Filter2D(current, gx, MatType.CV_16S, kx);
            Cv2.Filter2D(current, gy, MatType.CV_16S, ky);
            using var ax = new Mat();
            using var ay = new Mat();
            Cv2.ConvertScaleAbs(gx, ax, scale);
            Cv2.ConvertScaleAbs(gy, ay, scale);
            var grad = new Mat();
            Cv2.AddWeighted(ax, 0.5, ay, 0.5, 0, grad);
            return grad;
        }

        // MorphGradient
        using var kMat = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(gk, gk));
        var mGrad = new Mat();
        Cv2.MorphologyEx(current, mGrad, MorphTypes.Gradient, kMat);
        return mGrad;
    }

    private static Mat ApplyAutoCanny(Mat gray, double sigma)
    {
        using var hist = new Mat();
        Cv2.CalcHist(new[] { gray }, new[] { 0 }, null, hist, 1, new[] { 256 }, new[] { new Rangef(0, 256) });

        double halfTotal = ((double)gray.Rows * gray.Cols) * 0.5;
        double acc = 0;
        double median = 128.0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist.At<float>(i);
            if (acc >= halfTotal)
            {
                median = i;
                break;
            }
        }

        double s = Math.Clamp(sigma, 0.05, 0.95);
        double lower = Math.Max(0, (1.0 - s) * median);
        double upper = Math.Min(255, (1.0 + s) * median);
        if (upper <= lower + 1.0)
        {
            lower = Math.Max(0, median * 0.5);
            upper = Math.Min(255, Math.Max(lower + 10.0, median * 1.5));
        }

        var edges = new Mat();
        Cv2.Canny(gray, edges, lower, upper);
        return edges;
    }

    private static (Mat Mean, Mat Std) ComputeLocalMeanAndStd(Mat gray, int maskW, int maskH, out int mw, out int mh)
    {
        mw = Math.Max(3, maskW % 2 == 0 ? maskW + 1 : maskW);
        mh = Math.Max(3, maskH % 2 == 0 ? maskH + 1 : maskH);
        mw = Math.Min(mw, Math.Max(3, (gray.Width - 1) | 1));
        mh = Math.Min(mh, Math.Max(3, (gray.Height - 1) | 1));
        var kSize = new Size(mw, mh);

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32F);

        var mean = new Mat();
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

        var stdDev = new Mat();
        Cv2.Sqrt(variance, stdDev);
        return (mean, stdDev);
    }

    private static Mat ApplyNiblack(Mat gray, int maskW, int maskH, double k, bool invert)
    {
        var (mean, stdDev) = ComputeLocalMeanAndStd(gray, maskW, maskH, out _, out _);
        using (mean)
        using (stdDev)
        {
            using var kStd = new Mat();
            Cv2.Multiply(stdDev, Scalar.All(k), kStd);

            using var thresh = new Mat();
            Cv2.Add(mean, kStd, thresh);

            using var thresh8U = new Mat();
            thresh.ConvertTo(thresh8U, MatType.CV_8U);

            var binary = new Mat();
            Cv2.Compare(gray, thresh8U, binary, invert ? CmpType.LE : CmpType.GE);
            return binary;
        }
    }

    private static Mat ApplyWolf(Mat gray, int maskW, int maskH, double k, bool invert)
    {
        Cv2.MinMaxLoc(gray, out double minVal, out _);
        var (mean, stdDev) = ComputeLocalMeanAndStd(gray, maskW, maskH, out _, out _);
        using (mean)
        using (stdDev)
        {
            Cv2.MinMaxLoc(stdDev, out _, out double maxStd);
            double r = maxStd > 1e-3 ? maxStd : 1.0;

            // T = (1 - k) * mean + k * minVal + k * (std / R) * (mean - minVal)
            using var meanMinusMin = new Mat();
            Cv2.Subtract(mean, Scalar.All(minVal), meanMinusMin);

            using var stdRatio = new Mat();
            Cv2.Divide(stdDev, Scalar.All(r), stdRatio);

            using var wolfTerm = new Mat();
            Cv2.Multiply(stdRatio, meanMinusMin, wolfTerm);
            Cv2.Multiply(wolfTerm, Scalar.All(k), wolfTerm);

            using var baseTerm = new Mat();
            Cv2.Multiply(mean, Scalar.All(1.0 - k), baseTerm);
            Cv2.Add(baseTerm, Scalar.All(k * minVal), baseTerm);

            using var thresh = new Mat();
            Cv2.Add(baseTerm, wolfTerm, thresh);

            using var thresh8U = new Mat();
            thresh.ConvertTo(thresh8U, MatType.CV_8U);

            var binary = new Mat();
            Cv2.Compare(gray, thresh8U, binary, invert ? CmpType.LE : CmpType.GE);
            return binary;
        }
    }

    private static Mat ApplyBradley(Mat gray, int maskW, int maskH, double tPercent, bool invert)
    {
        int mw = Math.Max(3, maskW % 2 == 0 ? maskW + 1 : maskW);
        int mh = Math.Max(3, maskH % 2 == 0 ? maskH + 1 : maskH);
        mw = Math.Min(mw, Math.Max(3, (gray.Width - 1) | 1));
        mh = Math.Min(mh, Math.Max(3, (gray.Height - 1) | 1));

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32F);

        using var mean = new Mat();
        Cv2.Blur(fSrc, mean, new Size(mw, mh));

        double factor = 1.0 - Math.Clamp(tPercent, 0.0, 90.0) / 100.0;
        using var thresh = new Mat();
        Cv2.Multiply(mean, Scalar.All(factor), thresh);

        using var thresh8U = new Mat();
        thresh.ConvertTo(thresh8U, MatType.CV_8U);

        var binary = new Mat();
        Cv2.Compare(gray, thresh8U, binary, invert ? CmpType.LE : CmpType.GE);
        return binary;
    }

    private static unsafe Mat ApplyHysteresisThreshold(Mat gray, int threshLow, int threshHigh, bool invert)
    {
        int lo = Math.Clamp(Math.Min(threshLow, threshHigh), 0, 255);
        int hi = Math.Clamp(Math.Max(threshLow, threshHigh), 0, 255);

        using var weak = new Mat();
        using var strong = new Mat();
        Cv2.Threshold(gray, weak, lo, 255, ThresholdTypes.Binary);
        Cv2.Threshold(gray, strong, hi, 255, ThresholdTypes.Binary);

        using var labels = new Mat();
        int numLabels = Cv2.ConnectedComponents(weak, labels, PixelConnectivity.Connectivity8, MatType.CV_32S);
        if (numLabels <= 1)
        {
            var empty = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.All(invert ? 255 : 0));
            return empty;
        }

        bool[] keep = new bool[numLabels];
        int rows = gray.Rows;
        int cols = gray.Cols;

        for (int y = 0; y < rows; y++)
        {
            int* lblRow = (int*)labels.Ptr(y);
            byte* strRow = (byte*)strong.Ptr(y);
            for (int x = 0; x < cols; x++)
            {
                if (strRow[x] != 0)
                {
                    int lbl = lblRow[x];
                    if ((uint)lbl < (uint)numLabels)
                    {
                        keep[lbl] = true;
                    }
                }
            }
        }

        var dst = new Mat(gray.Size(), MatType.CV_8UC1);
        for (int y = 0; y < rows; y++)
        {
            int* lblRow = (int*)labels.Ptr(y);
            byte* dstRow = (byte*)dst.Ptr(y);
            for (int x = 0; x < cols; x++)
            {
                int lbl = lblRow[x];
                bool isFg = lbl > 0 && (uint)lbl < (uint)numLabels && keep[lbl];
                if (invert) isFg = !isFg;
                dstRow[x] = isFg ? (byte)255 : (byte)0;
            }
        }
        return dst;
    }

    private static Mat ApplyMorphSkeleton(Mat src, MorphShapes shape)
    {
        using var img = new Mat();
        Cv2.Threshold(src, img, 127, 255, ThresholdTypes.Binary);

        var skel = new Mat(img.Size(), MatType.CV_8UC1, Scalar.All(0));
        using var eroded = new Mat();
        using var temp = new Mat();
        using var elem = Cv2.GetStructuringElement(shape, new Size(3, 3));

        for (int i = 0; i < 64; i++)
        {
            Cv2.Erode(img, eroded, elem);
            Cv2.Dilate(eroded, temp, elem);
            Cv2.Subtract(img, temp, temp);
            Cv2.BitwiseOr(skel, temp, skel);
            eroded.CopyTo(img);
            if (Cv2.CountNonZero(img) == 0)
            {
                break;
            }
        }
        return skel;
    }

    private static Mat ApplyFillHoles(Mat src)
    {
        using var bin = new Mat();
        Cv2.Threshold(src, bin, 127, 255, ThresholdTypes.Binary);

        using var padded = new Mat(bin.Rows + 2, bin.Cols + 2, MatType.CV_8UC1, Scalar.All(0));
        using (var inner = new Mat(padded, new Rect(1, 1, bin.Cols, bin.Rows)))
        {
            bin.CopyTo(inner);
        }

        Cv2.FloodFill(padded, new Point(0, 0), new Scalar(255));

        using var floodInner = new Mat(padded, new Rect(1, 1, bin.Cols, bin.Rows));
        using var invFlood = new Mat();
        Cv2.BitwiseNot(floodInner, invFlood);

        var dst = new Mat();
        Cv2.BitwiseOr(bin, invFlood, dst);
        return dst;
    }

    private static unsafe Mat ApplyAreaFilter(Mat src, int minPx, int maxPx)
    {
        using var bin = new Mat();
        Cv2.Threshold(src, bin, 127, 255, ThresholdTypes.Binary);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int numLabels = Cv2.ConnectedComponentsWithStats(bin, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
        if (numLabels <= 1)
        {
            return new Mat(src.Size(), MatType.CV_8UC1, Scalar.All(0));
        }

        int effMin = Math.Max(0, minPx);
        int effMax = maxPx <= 0 ? int.MaxValue : Math.Max(effMin, maxPx);

        bool[] keep = new bool[numLabels];
        for (int i = 1; i < numLabels; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            keep[i] = area >= effMin && area <= effMax;
        }

        var dst = new Mat(src.Size(), MatType.CV_8UC1);
        int rows = src.Rows;
        int cols = src.Cols;
        for (int y = 0; y < rows; y++)
        {
            int* lblRow = (int*)labels.Ptr(y);
            byte* srcRow = (byte*)src.Ptr(y);
            byte* dstRow = (byte*)dst.Ptr(y);
            for (int x = 0; x < cols; x++)
            {
                int lbl = lblRow[x];
                dstRow[x] = (lbl > 0 && (uint)lbl < (uint)numLabels && keep[lbl]) ? srcRow[x] : (byte)0;
            }
        }
        return dst;
    }
}
