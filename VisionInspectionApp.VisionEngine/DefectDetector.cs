using OpenCvSharp;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.VisionEngine;

public interface IDefectDetector
{
    DefectDetectionResult Detect(Mat image, DefectInspectionConfig config);
}

public sealed record DefectBlob(Rect BoundingBox, double Area, string Type);

public sealed class DefectDetectionResult
{
    public List<DefectBlob> Defects { get; } = new();
}

public sealed class DefectDetector : IDefectDetector
{
    public DefectDetectionResult Detect(Mat image, DefectInspectionConfig config)
    {
        if (image is null)
        {
            throw new ArgumentNullException(nameof(image));
        }

        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var result = new DefectDetectionResult();

        var roiRect = new Rect(
            Math.Clamp(config.InspectRoi.X, 0, Math.Max(0, image.Width - 1)),
            Math.Clamp(config.InspectRoi.Y, 0, Math.Max(0, image.Height - 1)),
            Math.Clamp(config.InspectRoi.Width, 0, image.Width - Math.Clamp(config.InspectRoi.X, 0, Math.Max(0, image.Width - 1))),
            Math.Clamp(config.InspectRoi.Height, 0, image.Height - Math.Clamp(config.InspectRoi.Y, 0, Math.Max(0, image.Height - 1)))
        );

        if (roiRect.Width <= 0 || roiRect.Height <= 0)
        {
            return result;
        }

        using var roi = new Mat(image, roiRect);
        using var gray = roi.Channels() == 1 ? roi.Clone() : roi.CvtColor(ColorConversionCodes.BGR2GRAY);

        DetectWhite(gray, roiRect.Location, config, result);
        DetectBlack(gray, roiRect.Location, config, result);

        return result;
    }

    private static void DetectWhite(Mat gray, Point offset, DefectInspectionConfig config, DefectDetectionResult result)
    {
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, config.ThresholdWhite, 255, ThresholdTypes.Binary);
        ExtractBlobs(mask, offset, config, result, "WHITE");
    }

    private static void DetectBlack(Mat gray, Point offset, DefectInspectionConfig config, DefectDetectionResult result)
    {
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, config.ThresholdBlack, 255, ThresholdTypes.BinaryInv);
        ExtractBlobs(mask, offset, config, result, "BLACK");
    }

    private static void ExtractBlobs(Mat binaryMask, Point offset, DefectInspectionConfig config, DefectDetectionResult result, string type)
    {
        Cv2.FindContours(binaryMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        foreach (var c in contours)
        {
            var area = Cv2.ContourArea(c);
            if (area < config.MinBlobSize || area > config.MaxBlobSize)
            {
                continue;
            }

            var rect = Cv2.BoundingRect(c);
            var global = new Rect(rect.X + offset.X, rect.Y + offset.Y, rect.Width, rect.Height);
            result.Defects.Add(new DefectBlob(global, area, type));
        }
    }
}

