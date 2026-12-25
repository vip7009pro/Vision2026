using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using OpenCvSharp;
using CvPoint = OpenCvSharp.Point;
using CvSize = OpenCvSharp.Size;

namespace VisionInspectionApp.VisionEngine;

internal sealed record OcrFontTemplate(
    char Character,
    Mat BinaryNorm,
    Mat BlurredNorm,
    Mat DistanceMap,
    double AspectRatio,
    int HoleCount,
    bool IsShortLowercase);

internal static class OcrFontLibrary
{
    public const int NormW = 24;
    public const int NormH = 32;
    private const string SupportedChars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-/:._+%#";

    private static readonly HashSet<char> ShortLowercaseSet = new("aceimnorsuvwxz");
    private static readonly Lazy<Dictionary<char, List<OcrFontTemplate>>> _cache = new(BuildLibrary);

    public static Dictionary<char, List<OcrFontTemplate>> Instance => _cache.Value;

    public static int CountHoles(Mat binNorm)
    {
        if (binNorm.Empty()) return 0;
        using var work = binNorm.Clone();
        Cv2.FindContours(work, out var contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
        if (hierarchy == null || hierarchy.Length == 0) return 0;

        int holes = 0;
        for (int i = 0; i < hierarchy.Length; i++)
        {
            if (hierarchy[i].Parent >= 0)
            {
                double area = Cv2.ContourArea(contours[i]);
                if (area >= 2.0) holes++;
            }
        }
        return holes;
    }

    public static Mat NormalizeCharPatch(Mat crop, int canvasW = NormW, int canvasH = NormH)
    {
        var dst = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(0));
        if (crop.Width <= 0 || crop.Height <= 0) return dst;

        int targetInnerW = canvasW - 4;
        int targetInnerH = canvasH - 4;

        double scale = Math.Min((double)targetInnerW / crop.Width, (double)targetInnerH / crop.Height);
        int newW = Math.Clamp((int)Math.Round(crop.Width * scale), 1, targetInnerW);
        int newH = Math.Clamp((int)Math.Round(crop.Height * scale), 1, targetInnerH);

        using var resized = new Mat();
        Cv2.Resize(crop, resized, new CvSize(newW, newH), interpolation: scale < 1.0 ? InterpolationFlags.Area : InterpolationFlags.Linear);
        Cv2.Threshold(resized, resized, 50, 255, ThresholdTypes.Binary);

        int offsetX = (canvasW - newW) / 2;
        int offsetY = (canvasH - newH) / 2;

        using var sub = new Mat(dst, new Rect(offsetX, offsetY, newW, newH));
        resized.CopyTo(sub);
        return dst;
    }

    public static Mat ComputeBlurredFloat(Mat binNorm)
    {
        var blurred = new Mat();
        Cv2.GaussianBlur(binNorm, blurred, new CvSize(3, 3), 0.9);
        return blurred;
    }

    private static OcrFontTemplate CreateTemplate(char ch, Mat rawCrop)
    {
        double aspect = (double)rawCrop.Width / Math.Max(1, rawCrop.Height);
        var binNorm = NormalizeCharPatch(rawCrop, NormW, NormH);
        var blurred = ComputeBlurredFloat(binNorm);

        using var inv = new Mat();
        Cv2.BitwiseNot(binNorm, inv);
        var distMap = new Mat();
        Cv2.DistanceTransform(inv, distMap, DistanceTypes.L2, DistanceTransformMasks.Mask3);

        int holes = CountHoles(binNorm);
        return new OcrFontTemplate(ch, binNorm, blurred, distMap, aspect, holes, ShortLowercaseSet.Contains(ch));
    }

    private static Dictionary<char, List<OcrFontTemplate>> BuildLibrary()
    {
        var dict = new Dictionary<char, List<OcrFontTemplate>>();
        foreach (char c in SupportedChars)
            dict[c] = new List<OcrFontTemplate>(6);

        // 1. Always include HersheySimplex (matches OpenCV synthetic text and clean CAD vector markings)
        AddHersheyFonts(dict, HersheyFonts.HersheySimplex, new[] { 2, 3 });

        // 2. Add top industrial TrueType fonts on Windows for real camera & printed label accuracy
        bool addedTrueType = false;
        if (OperatingSystem.IsWindows())
        {
            addedTrueType = TryAddWindowsTrueTypeFonts(dict);
        }

        // Fallback to HersheyDuplex if GDI/TrueType unavailable
        if (!addedTrueType)
        {
            AddHersheyFonts(dict, HersheyFonts.HersheyDuplex, new[] { 2 });
        }

        return dict;
    }

    private static void AddHersheyFonts(Dictionary<char, List<OcrFontTemplate>> dict, HersheyFonts font, int[] thicknesses)
    {
        foreach (char c in SupportedChars)
        {
            string s = c.ToString();
            foreach (int th in thicknesses)
            {
                using var canvas = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(0));
                var size = Cv2.GetTextSize(s, font, 2.0, th, out _);
                int x = Math.Max(2, (120 - size.Width) / 2);
                int y = Math.Min(115, (120 + size.Height) / 2);

                Cv2.PutText(canvas, s, new CvPoint(x, y), font, 2.0, Scalar.All(255), th, LineTypes.AntiAlias);

                using var nonZero = new Mat();
                Cv2.FindNonZero(canvas, nonZero);
                if (nonZero.Total() > 0)
                {
                    var glyphRect = Cv2.BoundingRect(nonZero);
                    using var cropped = new Mat(canvas, glyphRect);
                    dict[c].Add(CreateTemplate(c, cropped));
                }
            }
        }
    }

    private static bool TryAddWindowsTrueTypeFonts(Dictionary<char, List<OcrFontTemplate>> dict)
    {
#pragma warning disable CA1416
        (string Family, FontStyle Style)[] fontSpecs =
        {
            ("Arial", FontStyle.Regular),
            ("Arial", FontStyle.Bold),
            ("Consolas", FontStyle.Regular),
            ("Segoe UI", FontStyle.Regular)
        };

        int loadedFonts = 0;
        foreach (var (family, style) in fontSpecs)
        {
            try
            {
                using var font = new Font(family, 52f, style, GraphicsUnit.Pixel);
                if (!string.Equals(font.FontFamily.Name, family, StringComparison.OrdinalIgnoreCase) && loadedFonts > 0)
                    continue;

                foreach (char c in SupportedChars)
                {
                    using var crop = RenderTrueTypeGlyphCrop(c, font);
                    if (crop != null && !crop.Empty())
                    {
                        dict[c].Add(CreateTemplate(c, crop));
                    }
                }
                loadedFonts++;
            }
            catch
            {
                // Ignore missing individual fonts
            }
        }

        return loadedFonts > 0;
#pragma warning restore CA1416
    }

#pragma warning disable CA1416
    private static Mat? RenderTrueTypeGlyphCrop(char c, Font font)
    {
        const int size = 112;
        using var bmp = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString(c.ToString(), font, Brushes.White, new RectangleF(0, 0, size, size), sf);
        }

        var rect = new Rectangle(0, 0, size, size);
        var bmpData = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            using var mat = new Mat(size, size, MatType.CV_8UC1);
            int srcStride = bmpData.Stride;
            byte[] rowBuf = new byte[srcStride];
            for (int y = 0; y < size; y++)
            {
                Marshal.Copy(IntPtr.Add(bmpData.Scan0, y * srcStride), rowBuf, 0, srcStride);
                for (int x = 0; x < size; x++)
                {
                    byte lum = rowBuf[x * 3 + 1]; // Green channel (grayscale white on black)
                    mat.Set(y, x, lum >= 100 ? (byte)255 : (byte)0);
                }
            }

            using var nonZero = new Mat();
            Cv2.FindNonZero(mat, nonZero);
            if (nonZero.Total() == 0) return null;

            var glyphRect = Cv2.BoundingRect(nonZero);
            if (glyphRect.Width < 2 || glyphRect.Height < 2) return null;
            return new Mat(mat, glyphRect).Clone();
        }
        finally
        {
            bmp.UnlockBits(bmpData);
        }
    }
#pragma warning restore CA1416
}
