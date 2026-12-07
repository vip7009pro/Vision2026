using System;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.HMI;

public static class HmiVectorAssets
{
    private static readonly ConcurrentDictionary<(HmiControlType, bool, HmiColorTheme), DrawingImage> _drawingCache = new();

    public static DrawingImage GetAssetDrawing(HmiControlType type, bool isOn, HmiColorTheme theme = HmiColorTheme.Green)
    {
        return _drawingCache.GetOrAdd((type, isOn, theme), key =>
        {
            var img = CreateUncachedAssetDrawing(key.Item1, key.Item2, key.Item3);
            if (img.CanFreeze)
            {
                img.Freeze();
            }
            return img;
        });
    }

    private static DrawingImage CreateUncachedAssetDrawing(HmiControlType type, bool isOn, HmiColorTheme theme)
    {
        return type switch
        {
            HmiControlType.Lamp => CreateLampDrawing(isOn, theme),
            HmiControlType.Button => CreateButtonDrawing(isOn, theme),
            HmiControlType.Switch => CreateSwitchDrawing(isOn, theme),
            HmiControlType.ValueDisplay => CreateValueDisplayDrawing(isOn, theme),
            HmiControlType.Label => CreateLabelDrawing(theme),
            HmiControlType.NumericDisplay => CreateValueDisplayDrawing(isOn, theme),
            HmiControlType.NumericInput => CreateValueDisplayDrawing(isOn, theme),
            HmiControlType.TextInput => CreateValueDisplayDrawing(isOn, theme),
            HmiControlType.Conveyor => CreateConveyorDrawing(isOn),
            HmiControlType.Cylinder => CreateCylinderDrawing(isOn),
            _ => CreateDefaultBoxDrawing(isOn)
        };
    }

    private static Color GetThemeColor(HmiColorTheme theme)
    {
        return theme switch
        {
            HmiColorTheme.Green => Color.FromRgb(21, 128, 61),
            HmiColorTheme.Red => Color.FromRgb(186, 26, 26),
            HmiColorTheme.Blue => Color.FromRgb(15, 82, 186),
            HmiColorTheme.Amber => Color.FromRgb(180, 83, 9),
            HmiColorTheme.Yellow => Color.FromRgb(202, 138, 4),
            HmiColorTheme.Cyan => Color.FromRgb(8, 145, 178),
            HmiColorTheme.Purple => Color.FromRgb(126, 34, 206),
            HmiColorTheme.Orange => Color.FromRgb(217, 119, 6),
            HmiColorTheme.Magenta => Color.FromRgb(190, 24, 93),
            HmiColorTheme.White => Color.FromRgb(203, 213, 225),
            HmiColorTheme.IndustrialGray => Color.FromRgb(100, 116, 139),
            _ => Color.FromRgb(21, 128, 61)
        };
    }

    private static Color GetThemeColorBright(HmiColorTheme theme)
    {
        return theme switch
        {
            HmiColorTheme.Green => Color.FromRgb(34, 197, 94),
            HmiColorTheme.Red => Color.FromRgb(239, 68, 68),
            HmiColorTheme.Blue => Color.FromRgb(59, 130, 246),
            HmiColorTheme.Amber => Color.FromRgb(245, 158, 11),
            HmiColorTheme.Yellow => Color.FromRgb(250, 204, 21),
            HmiColorTheme.Cyan => Color.FromRgb(34, 211, 238),
            HmiColorTheme.Purple => Color.FromRgb(168, 85, 247),
            HmiColorTheme.Orange => Color.FromRgb(251, 146, 60),
            HmiColorTheme.Magenta => Color.FromRgb(244, 63, 94),
            HmiColorTheme.White => Color.FromRgb(248, 250, 252),
            HmiColorTheme.IndustrialGray => Color.FromRgb(148, 163, 184),
            _ => Color.FromRgb(34, 197, 94)
        };
    }

    private static DrawingImage CreateValueDisplayDrawing(bool isOn, HmiColorTheme theme)
    {
        var group = new DrawingGroup();
        var bgBrush = new SolidColorBrush(Color.FromRgb(30, 36, 48));
        var borderColor = isOn ? GetThemeColorBright(theme) : Color.FromRgb(115, 119, 132);

        group.Children.Add(new GeometryDrawing(
            bgBrush,
            new Pen(new SolidColorBrush(borderColor), 2),
            new RectangleGeometry(new Rect(2, 2, 116, 46), 4, 4)));

        return new DrawingImage(group);
    }

    private static DrawingImage CreateLabelDrawing(HmiColorTheme theme)
    {
        var group = new DrawingGroup();
        Color accent = GetThemeColorBright(theme);
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromArgb(24, 30, 36, 48)),
            new Pen(new SolidColorBrush(Color.FromArgb(90, accent.R, accent.G, accent.B)), 1),
            new RectangleGeometry(new Rect(1, 1, 118, 38), 4, 4)));

        return new DrawingImage(group);
    }

    // ─── 1. Pilot Lamp (Flat Industrial Vector) ───
    private static DrawingImage CreateLampDrawing(bool isOn, HmiColorTheme theme)
    {
        var group = new DrawingGroup();

        // Outer Dark Housing Ring
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(30, 36, 48)),
            new Pen(new SolidColorBrush(Color.FromRgb(115, 119, 132)), 2),
            new EllipseGeometry(new Point(50, 50), 42, 42)));

        Color baseCol = GetThemeColor(theme);
        Color brightCol = GetThemeColorBright(theme);

        if (isOn)
        {
            // Subtle Glow Halo
            group.Children.Add(new GeometryDrawing(
                new SolidColorBrush(Color.FromArgb(65, brightCol.R, brightCol.G, brightCol.B)),
                null,
                new EllipseGeometry(new Point(50, 50), 34, 34)));

            var activeGrad = new RadialGradientBrush(Color.FromRgb(245, 255, 250), brightCol)
            {
                Center = new Point(0.42, 0.38),
                GradientOrigin = new Point(0.42, 0.38),
                RadiusX = 0.65,
                RadiusY = 0.65
            };
            group.Children.Add(new GeometryDrawing(
                activeGrad,
                new Pen(new SolidColorBrush(Color.FromRgb(255, 255, 255)), 1.5),
                new EllipseGeometry(new Point(50, 50), 27, 27)));
        }
        else
        {
            Color dimCol = Color.FromRgb((byte)(baseCol.R * 0.55), (byte)(baseCol.G * 0.55), (byte)(baseCol.B * 0.55));
            group.Children.Add(new GeometryDrawing(
                new SolidColorBrush(dimCol),
                new Pen(new SolidColorBrush(Color.FromRgb(71, 85, 105)), 1.5),
                new EllipseGeometry(new Point(50, 50), 27, 27)));
        }

        return new DrawingImage(group);
    }

    // ─── 2. Industrial Push Button ───
    private static DrawingImage CreateButtonDrawing(bool isOn, HmiColorTheme theme)
    {
        var group = new DrawingGroup();

        // Outer Housing Frame
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(20, 83, 45)),
            new Pen(new SolidColorBrush(Color.FromRgb(115, 119, 132)), 2),
            new RectangleGeometry(new Rect(8, 8, 84, 84), 8, 8)));

        Color baseCol = GetThemeColor(theme);
        Color brightCol = GetThemeColorBright(theme);

        Rect capRect = isOn ? new Rect(14, 14, 72, 72) : new Rect(11, 11, 78, 78);
        Brush capBrush = isOn
            ? new SolidColorBrush(brightCol)
            : new SolidColorBrush(baseCol);

        Color ringCol = isOn ? Color.FromRgb(220, 252, 231) : Color.FromRgb(30, 36, 48);
        group.Children.Add(new GeometryDrawing(
            capBrush,
            new Pen(new SolidColorBrush(ringCol), 2.5),
            new RectangleGeometry(capRect, 6, 6)));

        // Center Status Bar
        Color barColor = isOn ? Color.FromRgb(220, 252, 231) : Color.FromRgb(18, 21, 28);
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(barColor),
            null,
            new RectangleGeometry(new Rect(28, 44, 44, 12), 6, 6)));

        return new DrawingImage(group);
    }

    // ─── 3. Rotary Switch ───
    private static DrawingImage CreateSwitchDrawing(bool isOn, HmiColorTheme theme)
    {
        var group = new DrawingGroup();

        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(30, 36, 48)),
            new Pen(new SolidColorBrush(Color.FromRgb(115, 119, 132)), 2),
            new EllipseGeometry(new Point(50, 50), 40, 40)));

        Color activeCol = GetThemeColorBright(theme);
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            null,
            new EllipseGeometry(new Point(25, 25), 4, 4)));
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(activeCol),
            null,
            new EllipseGeometry(new Point(75, 25), 4, 4)));

        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(18, 21, 28)),
            new Pen(new SolidColorBrush(Color.FromRgb(226, 232, 240)), 1.5),
            new EllipseGeometry(new Point(50, 50), 26, 26)));

        Point pStart = new(50, 50);
        Point pEnd = isOn ? new Point(70, 30) : new Point(30, 30);
        Color pointerColor = isOn ? activeCol : Color.FromRgb(226, 232, 240);

        group.Children.Add(new GeometryDrawing(
            null,
            new Pen(new SolidColorBrush(pointerColor), 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new LineGeometry(pStart, pEnd)));

        return new DrawingImage(group);
    }

    // ─── 4. Conveyor Belt ───
    private static DrawingImage CreateConveyorDrawing(bool isOn)
    {
        var group = new DrawingGroup();

        // Outer Track Capsule
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(42, 50, 68)),
            new Pen(new SolidColorBrush(isOn ? Color.FromRgb(34, 197, 94) : Color.FromRgb(115, 119, 132)), 2),
            new RectangleGeometry(new Rect(8, 18, 184, 44), 22, 22)));

        // 3 Rollers
        var rollerBrush = new SolidColorBrush(Color.FromRgb(18, 21, 28));
        var rollerPen = new Pen(new SolidColorBrush(Color.FromRgb(226, 232, 240)), 2);
        foreach (double cx in new[] { 32.0, 100.0, 168.0 })
        {
            group.Children.Add(new GeometryDrawing(rollerBrush, rollerPen, new EllipseGeometry(new Point(cx, 40), 10, 10)));
        }

        // Motion Bars
        Color barCol = isOn ? Color.FromRgb(34, 197, 94) : Color.FromRgb(115, 119, 132);
        var barPen = new Pen(new SolidColorBrush(barCol), 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        group.Children.Add(new GeometryDrawing(null, barPen, new LineGeometry(new Point(54, 40), new Point(78, 40))));
        group.Children.Add(new GeometryDrawing(null, barPen, new LineGeometry(new Point(122, 40), new Point(146, 40))));

        return new DrawingImage(group);
    }

    // ─── 5. Pneumatic Cylinder ───
    private static DrawingImage CreateCylinderDrawing(bool isOn)
    {
        var group = new DrawingGroup();

        // Cylinder Barrel
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(42, 50, 68)),
            new Pen(new SolidColorBrush(Color.FromRgb(115, 119, 132)), 2),
            new RectangleGeometry(new Rect(10, 20, 96, 40), 4, 4)));

        // Piston Rod
        double rodLength = isOn ? 68 : 34;
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(195, 198, 213)),
            null,
            new RectangleGeometry(new Rect(106, 33, rodLength, 14), 1, 1)));

        // Piston Head
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            new Pen(new SolidColorBrush(Color.FromRgb(115, 119, 132)), 1),
            new RectangleGeometry(new Rect(106 + rodLength, 24, 14, 32), 2, 2)));

        // Sensor Indicator
        Color sensorCol = isOn ? Color.FromRgb(34, 197, 94) : Color.FromRgb(217, 119, 7);
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(sensorCol),
            null,
            new EllipseGeometry(new Point(28, 12), 5, 5)));

        return new DrawingImage(group);
    }

    private static DrawingImage CreateDefaultBoxDrawing(bool isOn)
    {
        var group = new DrawingGroup();
        Color stroke = isOn ? Color.FromRgb(34, 197, 94) : Color.FromRgb(115, 119, 132);
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(30, 36, 48)),
            new Pen(new SolidColorBrush(stroke), 2),
            new RectangleGeometry(new Rect(4, 4, 92, 92), 6, 6)));
        return new DrawingImage(group);
    }
}
