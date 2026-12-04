using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace VisionInspectionApp.UI.Converters
{
    public class ToolToIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string toolName)
            {
                // Using Segoe MDL2 Assets or Segoe Fluent Icons unicode characters
                return toolName switch
                {
                    "ImageSource" => "\uE722", // Camera
                    "Preprocess" => "\uE71C", // Filter
                    "Origin" => "\uE81E", // MapPin
                    "Point" or "CreatePoint" => "\uE71A", // Location
                    "Line" or "CreateLine" => "\uE74C", // Edit / Line
                    "CreateRect" => "\uE739", // Rectangle
                    "Caliper" => "\uE928", // Ruler
                    "LinePairDetection" => "\uE8A5", // Parallel lines
                    "EdgePairDetect" => "\uE8A5",
                    "CircleFinder" or "CreateCircle" => "\uEA3A", // Circle
                    "Diameter" => "\uE9CE", // Diameter
                    "Distance" => "\uE8CB", // Distance
                    "LineLineDistance" => "\uE8CB",
                    "PointLineDistance" => "\uE8CB",
                    "SegmentLineDistance" => "\uE8CB",
                    "Angle" => "\uE995", // Angle
                    "EdgePair" => "\uE8A5",
                    "Condition" => "\uE81C", // Logic/Function
                    "Text" => "\uE8D2", // Text
                    "BlobDetection" => "\uE9A3", // Drops / Blob
                    "SurfaceCompare" => "\uE7B6", // Compare
                    "ContourCompare" => "\uE91F", // Shapes / Contour
                    "ObjectCounting" or "ObjectCouting" => "\uE8EF", // Number / Counting list
                    "CodeDetection" => "\uED14", // QRCode
                    "OCR" => "\uE8C1", // Characters
                    "Crop" => "\uE7A8", // Crop
                    "ColorDiff" => "\uE790", // Color
                    "ImgArithmetic" => "\uE710", // Arithmetic
                    "ImageOutput" or "OutputImage" => "\uE74E", // Save
                    "ResultView" => "\uE9D2", // Diagnostic / Result
                    "DbNode" => "\uE8F1", // Database
                    "ResultTransfer" => "\uE8AB", // Transfer
                    "PlcRead" => "\uE9A1", // Download / Read
                    "PlcWrite" => "\uE9A2", // Upload / Write
                    "PlcWait" => "\uE825", // Timer / Wait
                    "PlcTrigger" => "\uE8D6", // Lightning / Trigger
                    "PlcBatchRead" => "\uE9A1",
                    "PlcBatchWrite" => "\uE9A2",
                    _ => "\uE734" // Default (Star or general)
                };
            }
            return "\uE734";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    public class ToolToColorConverter : IValueConverter
    {
        private static readonly ConcurrentDictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SolidColorBrush FallbackBrush = CreateFrozenBrush("#3B82F6");

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string toolName && !string.IsNullOrWhiteSpace(toolName))
            {
                return BrushCache.GetOrAdd(toolName, static key =>
                {
                    var hex = key switch
                    {
                        "ImageSource" => "#0284C7",
                        "Preprocess" => "#0078D7",
                        "Origin" => "#D13438",
                        "Point" or "CreatePoint" => "#107C10",
                        "Line" or "CreateLine" => "#00B7C3",
                        "CreateRect" => "#0D9488",
                        "CreateCircle" => "#0891B2",
                        "Caliper" => "#8764B8",
                        "LinePairDetection" or "EdgePairDetect" or "EdgePair" => "#7C3AED",
                        "CircleFinder" => "#00B7C3",
                        "Diameter" => "#06B6D4",
                        "Distance" or "LineLineDistance" or "PointLineDistance" or "SegmentLineDistance" => "#2563EB",
                        "Angle" => "#4F46E5",
                        "Condition" => "#D83B01",
                        "Text" => "#5C2D91",
                        "CodeDetection" => "#038387",
                        "OCR" => "#0D9488",
                        "BlobDetection" => "#C239B3",
                        "SurfaceCompare" => "#0078D7",
                        "ContourCompare" => "#9333EA",
                        "ObjectCounting" or "ObjectCouting" => "#E67E22",
                        "Crop" => "#6366F1",
                        "ColorDiff" => "#EC4899",
                        "ImgArithmetic" => "#8B5CF6",
                        "ImageOutput" or "OutputImage" => "#16A34A",
                        "ResultView" => "#F97316",
                        "DbNode" => "#0F766E",
                        "ResultTransfer" => "#EA580C",
                        "PlcRead" => "#00897B",
                        "PlcWrite" => "#D81B60",
                        "PlcWait" => "#F57C00",
                        "PlcTrigger" => "#7B1FA2",
                        "PlcBatchRead" => "#00796B",
                        "PlcBatchWrite" => "#C2185B",
                        _ => "#3B82F6"
                    };
                    return CreateFrozenBrush(hex);
                });
            }
            return FallbackBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    public class EnumToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value != null && parameter != null)
            {
                var checkValue = value.ToString();
                var paramValue = parameter.ToString();
                return string.Equals(checkValue, paramValue, StringComparison.OrdinalIgnoreCase)
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
            return System.Windows.Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }

    public class ColorToBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is Color c)
            {
                return new SolidColorBrush(c);
            }
            return Brushes.Transparent;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is SolidColorBrush b) return b.Color;
            return Colors.Transparent;
        }
    }

    public class InverseBoolToVisConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool b)
            {
                return b ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            }
            return System.Windows.Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
