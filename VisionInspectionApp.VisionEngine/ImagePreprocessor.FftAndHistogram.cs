using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public sealed partial class ImagePreprocessor
{
    /// <summary>
    /// Chạy pipeline Preprocess và đồng thời trích xuất biểu đồ Histogram (256 bin)
    /// của ảnh xám ngay trước bước phân ngưỡng Threshold.
    /// </summary>
    public Mat RunWithPreThresholdHistogram(
        Mat inputBgrOrGray,
        PreprocessSettings settings,
        out int[] preThresholdHistogram,
        List<PreprocessRoiDefinition>? rois = null,
        Point2d? originTeach = null,
        Point2d? originFound = null,
        double originAngleDeg = 0.0)
    {
        var result = RunCore(
            inputBgrOrGray,
            settings,
            rois,
            originTeach,
            originFound,
            originAngleDeg,
            capturePreThresholdHistogram: true,
            out var hist);
        preThresholdHistogram = hist ?? new int[256];
        return result;
    }

    /// <summary>
    /// Tính histogram 256 mức xám (0..255) từ ảnh xám hoặc BGR.
    /// </summary>
    public static int[] ComputeGrayscaleHistogram256(Mat src)
    {
        var bins = new int[256];
        if (src is null || src.Empty())
        {
            return bins;
        }

        using var grayOwned = src.Channels() > 1 ? new Mat() : null;
        Mat gray = grayOwned ?? src;
        if (grayOwned is not null)
        {
            Cv2.CvtColor(src, grayOwned, ColorConversionCodes.BGR2GRAY);
        }

        using var hist = new Mat();
        Cv2.CalcHist(
            new[] { gray },
            new[] { 0 },
            null,
            hist,
            1,
            new[] { 256 },
            new[] { new Rangef(0, 256) });

        for (int i = 0; i < 256; i++)
        {
            float v = hist.At<float>(i);
            bins[i] = v > 0f ? (int)Math.Round(v) : 0;
        }

        return bins;
    }

    private static int GetEvenOptimalDftSize(int n)
    {
        int s = Cv2.GetOptimalDFTSize(Math.Max(2, n));
        if ((s & 1) != 0)
        {
            s = Cv2.GetOptimalDFTSize(s + 1);
            if ((s & 1) != 0)
            {
                s += 1;
            }
        }
        return s;
    }

    private static double EvaluateLowPassGain(double dPct, double cutoffPct, PreprocessFftWindowType window, int order)
    {
        double fc = Math.Clamp(cutoffPct, 0.5, 100.0);
        return window switch
        {
            PreprocessFftWindowType.Ideal => dPct <= fc ? 1.0 : 0.0,
            PreprocessFftWindowType.Butterworth => 1.0 / (1.0 + Math.Pow(dPct / fc, 2.0 * order)),
            _ => Math.Exp(-(dPct * dPct) / (2.0 * fc * fc))
        };
    }

    private static double EvaluateBandPassGain(double dPct, double lowPct, double highPct, PreprocessFftWindowType window, int order)
    {
        if (dPct < 1e-9)
        {
            return 0.0;
        }

        double d1 = Math.Clamp(Math.Min(lowPct, highPct), 0.5, 99.5);
        double d2 = Math.Clamp(Math.Max(lowPct, highPct), d1 + 0.5, 100.0);

        if (window == PreprocessFftWindowType.Ideal)
        {
            return (dPct >= d1 && dPct <= d2) ? 1.0 : 0.0;
        }

        double dc = 0.5 * (d1 + d2);
        if (window == PreprocessFftWindowType.Gaussian)
        {
            double sigma = Math.Max(0.5, 0.5 * (d2 - d1));
            double diff = (dPct - dc) / sigma;
            return Math.Exp(-0.5 * diff * diff);
        }

        // Butterworth BandPass
        double bw = Math.Max(0.5, d2 - d1);
        double denom = dPct * dPct - dc * dc;
        if (Math.Abs(denom) < 1e-9)
        {
            return 1.0;
        }
        double ratio = (dPct * bw) / denom;
        return 1.0 - (1.0 / (1.0 + Math.Pow(ratio, 2.0 * order)));
    }

    private static unsafe Mat ApplyFftFilter(Mat gray, PreprocessSettings settings)
    {
        if (gray.Rows < 2 || gray.Cols < 2)
        {
            return gray.Clone();
        }

        int origRows = gray.Rows;
        int origCols = gray.Cols;
        int optH = GetEvenOptimalDftSize(origRows);
        int optW = GetEvenOptimalDftSize(origCols);

        using var fSrc = new Mat();
        gray.ConvertTo(fSrc, MatType.CV_32FC1);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(
            fSrc,
            padded,
            0,
            optH - origRows,
            0,
            optW - origCols,
            BorderTypes.Reflect101);

        using var zeros = new Mat(optH, optW, MatType.CV_32FC1, Scalar.All(0));
        using var complexI = new Mat();
        Cv2.Merge(new[] { padded, zeros }, complexI);

        Cv2.Dft(complexI, complexI);

        double[] nyqX2 = new double[optW];
        int halfW = optW / 2;
        for (int x = 0; x < optW; x++)
        {
            int fx = x <= halfW ? x : optW - x;
            double nx = (2.0 * fx) / optW;
            nyqX2[x] = nx * nx;
        }

        double[] nyqY2 = new double[optH];
        int halfH = optH / 2;
        for (int y = 0; y < optH; y++)
        {
            int fy = y <= halfH ? y : optH - y;
            double ny = (2.0 * fy) / optH;
            nyqY2[y] = ny * ny;
        }

        var filterType = settings.FftFilterType;
        var windowType = settings.FftWindowType;
        int order = Math.Clamp(settings.FftButterworthOrder, 1, 10);
        double cutLow = Math.Clamp(settings.FftCutoffLow, 0.5, 100.0);
        double cutHigh = Math.Clamp(settings.FftCutoffHigh, 1.0, 100.0);

        if (filterType == PreprocessFftFilterType.AutoNotch)
        {
            double dcProtectPct = Math.Clamp(settings.FftCutoffLow, 1.0, 100.0);
            double strength = Math.Clamp(settings.FftNotchStrength, 1.0, 10.0);

            // Tạo phổ log-magnitude đã dịch tâm để phát hiện đỉnh nhiễu tuần hoàn
            using var logMag = new Mat(optH, optW, MatType.CV_32FC1);
            for (int sy = 0; sy < optH; sy++)
            {
                int y = (sy + halfH) % optH;
                float* compRow = (float*)complexI.Ptr(y);
                float* magRow = (float*)logMag.Ptr(sy);
                for (int sx = 0; sx < optW; sx++)
                {
                    int x = (sx + halfW) % optW;
                    float re = compRow[x * 2];
                    float im = compRow[x * 2 + 1];
                    double mag = Math.Sqrt((double)re * re + (double)im * im);
                    magRow[sx] = (float)Math.Log(1.0 + mag);
                }
            }

            int blurK = Math.Min(11, Math.Max(3, (Math.Min(optH, optW) - 1) | 1));
            using var localBg = new Mat();
            Cv2.Blur(logMag, localBg, new Size(blurK, blurK));

            using var residual = new Mat();
            Cv2.Subtract(logMag, localBg, residual);

            // Tính mean/std của residual ngoài vùng bảo vệ DC
            double sum = 0.0;
            double sumSq = 0.0;
            long count = 0;
            for (int sy = 0; sy < optH; sy++)
            {
                int y = (sy + halfH) % optH;
                double ry2 = nyqY2[y];
                float* resRow = (float*)residual.Ptr(sy);
                for (int sx = 0; sx < optW; sx++)
                {
                    int x = (sx + halfW) % optW;
                    double dPct = Math.Sqrt(nyqX2[x] + ry2) * 100.0;
                    if (dPct <= dcProtectPct)
                    {
                        continue;
                    }
                    double v = resRow[sx];
                    sum += v;
                    sumSq += v * v;
                    count++;
                }
            }

            if (count > 0)
            {
                double mean = sum / count;
                double variance = Math.Max(0.0, (sumSq / count) - (mean * mean));
                double std = Math.Sqrt(variance);
                double spikeThresh = mean + strength * Math.Max(std, 1e-6);

                using var spikeMask = new Mat(optH, optW, MatType.CV_8UC1, Scalar.All(0));
                for (int sy = 0; sy < optH; sy++)
                {
                    int y = (sy + halfH) % optH;
                    double ry2 = nyqY2[y];
                    float* resRow = (float*)residual.Ptr(sy);
                    byte* maskRow = (byte*)spikeMask.Ptr(sy);
                    for (int sx = 0; sx < optW; sx++)
                    {
                        int x = (sx + halfW) % optW;
                        double dPct = Math.Sqrt(nyqX2[x] + ry2) * 100.0;
                        if (dPct > dcProtectPct && resRow[sx] > spikeThresh)
                        {
                            maskRow[sx] = 255;
                        }
                    }
                }

                using var dilateElem = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
                using var dilated = new Mat();
                Cv2.Dilate(spikeMask, dilated, dilateElem);

                using var attRaw = new Mat();
                dilated.ConvertTo(attRaw, MatType.CV_32FC1, 1.0 / 255.0);

                using var att = new Mat();
                Cv2.GaussianBlur(attRaw, att, new Size(7, 7), 0);

                for (int sy = 0; sy < optH; sy++)
                {
                    int y = (sy + halfH) % optH;
                    double ry2 = nyqY2[y];
                    float* attRow = (float*)att.Ptr(sy);
                    float* compRow = (float*)complexI.Ptr(y);
                    for (int sx = 0; sx < optW; sx++)
                    {
                        int x = (sx + halfW) % optW;
                        double dPct = Math.Sqrt(nyqX2[x] + ry2) * 100.0;
                        if (dPct <= dcProtectPct)
                        {
                            continue;
                        }
                        float gain = Math.Clamp(1.0f - attRow[sx], 0.0f, 1.0f);
                        compRow[x * 2] *= gain;
                        compRow[x * 2 + 1] *= gain;
                    }
                }
            }
        }
        else
        {
            for (int y = 0; y < optH; y++)
            {
                double ry2 = nyqY2[y];
                float* compRow = (float*)complexI.Ptr(y);
                for (int x = 0; x < optW; x++)
                {
                    double dPct = Math.Sqrt(nyqX2[x] + ry2) * 100.0;
                    double gain = filterType switch
                    {
                        PreprocessFftFilterType.LowPass => EvaluateLowPassGain(dPct, cutLow, windowType, order),
                        PreprocessFftFilterType.HighPass => dPct < 1e-9 ? 0.0 : 1.0 - EvaluateLowPassGain(dPct, cutLow, windowType, order),
                        PreprocessFftFilterType.BandPass => EvaluateBandPassGain(dPct, cutLow, cutHigh, windowType, order),
                        PreprocessFftFilterType.BandStop => dPct < 1e-9 ? 1.0 : 1.0 - EvaluateBandPassGain(dPct, cutLow, cutHigh, windowType, order),
                        _ => 1.0
                    };

                    float g = (float)gain;
                    compRow[x * 2] *= g;
                    compRow[x * 2 + 1] *= g;
                }
            }
        }

        using var invSpatial = new Mat();
        Cv2.Dft(complexI, invSpatial, DftFlags.Inverse | DftFlags.Scale | DftFlags.RealOutput);

        using var cropped = new Mat(invSpatial, new Rect(0, 0, origCols, origRows));

        bool dcSuppressed = filterType is PreprocessFftFilterType.HighPass or PreprocessFftFilterType.BandPass;
        var dst = new Mat();
        if (settings.FftNormalizeOutput)
        {
            Cv2.Normalize(cropped, dst, 0, 255, NormTypes.MinMax, MatType.CV_8U);
        }
        else if (dcSuppressed)
        {
            using var shifted = new Mat();
            Cv2.Add(cropped, Scalar.All(128.0), shifted);
            shifted.ConvertTo(dst, MatType.CV_8U);
        }
        else
        {
            cropped.ConvertTo(dst, MatType.CV_8U);
        }

        return dst;
    }
}
