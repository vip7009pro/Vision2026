using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.Controls;

/// <summary>
/// Bản đồ Khuyết tật Cuộn thời gian thực theo Số thứ tự con hàng chạy từ TRÁI sang PHẢI (#1 ➔ #N),
/// trục dọc hiển thị vị trí tương đối trên sản phẩm (0% ➔ 100%).
/// Hỗ trợ hover tooltip và click chọn chấm NG đồng bộ 2 chiều với bảng &amp; khung chi tiết lỗi.
/// </summary>
public sealed class RollDefectMapControl : FrameworkElement
{
    private const double LeftMargin = 48.0;
    private const double RightMargin = 20.0;
    private const double TopMargin = 32.0;
    private const double BottomMargin = 30.0;
    private const double HitRadiusPx = 16.0;
    private const int DownsampleThreshold = 2500;

    public static readonly DependencyProperty SessionProperty =
        DependencyProperty.Register(
            nameof(Session),
            typeof(RollSession),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DefectsSnapshotProperty =
        DependencyProperty.Register(
            nameof(DefectsSnapshot),
            typeof(IReadOnlyList<RollDefectItem>),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TotalPartsInspectedProperty =
        DependencyProperty.Register(
            nameof(TotalPartsInspected),
            typeof(long),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DataRevisionProperty =
        DependencyProperty.Register(
            nameof(DataRevision),
            typeof(long),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedDefectProperty =
        DependencyProperty.Register(
            nameof(SelectedDefect),
            typeof(RollDefectItem),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>
    /// [Giữ tương thích ngược] Không dùng để vẽ chính khi chạy chế độ STT con hàng.
    /// </summary>
    public static readonly DependencyProperty CurrentWebPositionMmProperty =
        DependencyProperty.Register(
            nameof(CurrentWebPositionMm),
            typeof(double),
            typeof(RollDefectMapControl),
            new FrameworkPropertyMetadata(0.0));

    public RollSession? Session
    {
        get => (RollSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    public IReadOnlyList<RollDefectItem>? DefectsSnapshot
    {
        get => (IReadOnlyList<RollDefectItem>?)GetValue(DefectsSnapshotProperty);
        set => SetValue(DefectsSnapshotProperty, value);
    }

    public long TotalPartsInspected
    {
        get => (long)GetValue(TotalPartsInspectedProperty);
        set => SetValue(TotalPartsInspectedProperty, value);
    }

    public long DataRevision
    {
        get => (long)GetValue(DataRevisionProperty);
        set => SetValue(DataRevisionProperty, value);
    }

    public RollDefectItem? SelectedDefect
    {
        get => (RollDefectItem?)GetValue(SelectedDefectProperty);
        set => SetValue(SelectedDefectProperty, value);
    }

    public double CurrentWebPositionMm
    {
        get => (double)GetValue(CurrentWebPositionMmProperty);
        set => SetValue(CurrentWebPositionMmProperty, value);
    }

    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly SolidColorBrush RejectBrush = CreateFrozenBrush(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush WarnBrush = CreateFrozenBrush(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush InfoBrush = CreateFrozenBrush(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush InspectedFillBrush = CreateFrozenBrush(Color.FromArgb(24, 56, 189, 248));
    private static readonly SolidColorBrush NgColHighlightBrush = CreateFrozenBrush(Color.FromArgb(28, 239, 68, 68));
    private static readonly SolidColorBrush ScanBadgeBrush = CreateFrozenBrush(Color.FromRgb(0, 180, 216));
    private static readonly SolidColorBrush WhiteTextBrush = CreateFrozenBrush(Colors.White);
    private static readonly SolidColorBrush FallbackBgBrush = CreateFrozenBrush(Color.FromRgb(15, 23, 42));
    private static readonly SolidColorBrush FallbackRibbonBrush = CreateFrozenBrush(Color.FromRgb(30, 41, 59));
    private static readonly SolidColorBrush FallbackBorderBrush = CreateFrozenBrush(Color.FromRgb(51, 65, 85));
    private static readonly SolidColorBrush FallbackMutedTextBrush = CreateFrozenBrush(Color.FromRgb(148, 163, 184));

    private static readonly Pen DefectOutlinePen = CreateFrozenPen(Color.FromArgb(220, 255, 255, 255), 0.9);
    private static readonly Pen ScanLinePen = CreateFrozenPen(Color.FromRgb(0, 180, 216), 2.0);
    private static readonly Pen SelectedRingPen = CreateFrozenPen(Color.FromRgb(250, 204, 21), 2.4);
    private static readonly Pen SelectedGuidePen = CreateFrozenDashedPen(Color.FromArgb(140, 250, 204, 21), 1.0);
    private static readonly Pen HoverRingPen = CreateFrozenPen(Color.FromArgb(220, 255, 255, 255), 2.0);
    private static readonly Pen VerticalGridPen = CreateFrozenPen(Color.FromArgb(40, 148, 163, 184), 1.0);
    private static readonly Pen HorizontalGridPen = CreateFrozenDashedPen(Color.FromArgb(45, 148, 163, 184), 1.0);

    private readonly ToolTip _toolTip = new();
    private RollDefectItem? _hoveredDefect;

    public RollDefectMapControl()
    {
        ToolTip = _toolTip;
        _toolTip.IsOpen = false;
        Cursor = Cursors.Cross;
        MouseMove += HandleMouseMove;
        MouseLeftButtonDown += HandleMouseLeftButtonDown;
        MouseLeave += (_, _) =>
        {
            _toolTip.IsOpen = false;
            Cursor = Cursors.Cross;
            if (_hoveredDefect != null)
            {
                _hoveredDefect = null;
                InvalidateVisual();
            }
        };
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen CreateFrozenDashedPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness)
        {
            DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0)
        };
        pen.Freeze();
        return pen;
    }

    /// <summary>
    /// Tính bước chia số nguyên đẹp ({1, 2, 5} × 10^k) cho trục STT con hàng.
    /// </summary>
    internal static long ComputeNiceIntegerStep(long maxParts, int maxTicks = 10)
    {
        if (maxParts <= 1) return 1;
        int ticks = Math.Max(2, maxTicks);
        double raw = maxParts / (double)ticks;
        if (raw <= 1.0) return 1;

        double exp = Math.Floor(Math.Log10(raw));
        double magnitude = Math.Pow(10.0, exp);
        double normalized = raw / magnitude;

        double nice;
        if (normalized <= 1.0) nice = 1.0;
        else if (normalized <= 2.0) nice = 2.0;
        else if (normalized <= 5.0) nice = 5.0;
        else nice = 10.0;

        return Math.Max(1L, (long)Math.Round(nice * magnitude));
    }

    private static long ResolvePartIndex(RollDefectItem defect) =>
        defect.PartIndex > 0 ? defect.PartIndex : Math.Max(1L, defect.FrameIndex);

    private IReadOnlyList<RollDefectItem> GetSafeDefects()
    {
        if (DefectsSnapshot != null) return DefectsSnapshot;
        return Array.Empty<RollDefectItem>();
    }

    private long GetEffectiveTotalParts()
    {
        if (TotalPartsInspected > 0) return TotalPartsInspected;
        return Session?.TotalPartsInspected ?? 0;
    }

    private bool TryGetPlotRect(out double plotW, out double plotH, out long totalParts, out long displayMaxParts)
    {
        plotW = ActualWidth - LeftMargin - RightMargin;
        plotH = ActualHeight - TopMargin - BottomMargin;
        totalParts = GetEffectiveTotalParts();

        var defects = GetSafeDefects();
        long maxDefectPart = 0;
        if (totalParts == 0 && defects.Count > 0)
        {
            for (int i = 0; i < defects.Count; i++)
            {
                long p = ResolvePartIndex(defects[i]);
                if (p > maxDefectPart) maxDefectPart = p;
            }
            totalParts = maxDefectPart;
        }

        displayMaxParts = Math.Max(10L, totalParts);
        return plotW >= 16 && plotH >= 16;
    }

    /// <summary>
    /// Quy đổi vị trí lỗi sang tọa độ canvas: Trái ➔ Phải (#1 ➔ #N trên trục X), Trên ➔ Dưới (0% ➔ 100% trên trục Y).
    /// </summary>
    internal static Point ComputeDefectPoint(RollDefectItem defect, double plotW, double plotH, long displayMaxParts)
    {
        long partIdx = Math.Clamp(ResolvePartIndex(defect), 1L, displayMaxParts);
        double normPos = Math.Clamp(defect.NormalizedX, 0.03, 0.97);
        double posX = LeftMargin + (((partIdx - 0.5) / displayMaxParts) * plotW);
        double posY = TopMargin + (normPos * plotH);
        return new Point(posX, posY);
    }

    private RollDefectItem? HitTestDefect(Point pt)
    {
        var defects = GetSafeDefects();
        if (defects.Count == 0 || !TryGetPlotRect(out double plotW, out double plotH, out _, out long displayMaxParts))
        {
            return null;
        }

        RollDefectItem? closest = null;
        double minDistSq = HitRadiusPx * HitRadiusPx;

        for (int i = defects.Count - 1; i >= 0; i--)
        {
            var defect = defects[i];
            var p = ComputeDefectPoint(defect, plotW, plotH, displayMaxParts);
            double dx = pt.X - p.X;
            double dy = pt.Y - p.Y;
            double distSq = (dx * dx) + (dy * dy);
            if (distSq <= minDistSq)
            {
                minDistSq = distSq;
                closest = defect;
            }
        }

        return closest;
    }

    private void HandleMouseMove(object sender, MouseEventArgs e)
    {
        var hovered = HitTestDefect(e.GetPosition(this));
        Cursor = hovered != null ? Cursors.Hand : Cursors.Cross;

        if (!ReferenceEquals(hovered, _hoveredDefect))
        {
            _hoveredDefect = hovered;
            InvalidateVisual();
        }

        if (hovered != null)
        {
            long partIdx = ResolvePartIndex(hovered);
            string detailLine = string.IsNullOrWhiteSpace(hovered.DetailMessage)
                ? string.Empty
                : $"Chi tiết: {hovered.DetailMessage}\n";
            _toolTip.Content =
                $"Con hàng: #{partIdx:N0}\n" +
                $"Loại lỗi: [{hovered.DefectType}] ({hovered.Severity})\n" +
                detailLine +
                $"Vị trí trên ảnh: {hovered.HorizontalPosDisplay}\n" +
                $"Kích thước: {hovered.SizePxDisplay}\n" +
                $"Thời gian: {hovered.LocalTimeDisplay}\n" +
                "(Click để xem chi tiết đầy đủ)";
            _toolTip.IsOpen = true;
        }
        else
        {
            _toolTip.IsOpen = false;
        }
    }

    private void HandleMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var hit = HitTestDefect(e.GetPosition(this));
        SelectedDefect = hit;
        if (hit != null)
        {
            e.Handled = true;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var bgBrush = (Brush?)TryFindResource("PanelBackgroundBrush") ?? FallbackBgBrush;
        var ribbonBrush = (Brush?)TryFindResource("PanelAltBackgroundBrush") ?? FallbackRibbonBrush;
        var borderBrush = (Brush?)TryFindResource("BorderBrush") ?? FallbackBorderBrush;
        var textBrush = (Brush?)TryFindResource("TextMutedBrush") ?? FallbackMutedTextBrush;

        var borderPen = new Pen(borderBrush, 1.0);
        borderPen.Freeze();

        dc.DrawRectangle(bgBrush, null, new Rect(0, 0, w, h));

        if (!TryGetPlotRect(out double plotW, out double plotH, out long totalParts, out long displayMaxParts))
        {
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var defects = GetSafeDefects();

        // 1. Khung vùng bản đồ cuộn
        dc.DrawRectangle(ribbonBrush, borderPen, new Rect(LeftMargin, TopMargin, plotW, plotH));

        // 2. Tô nhẹ vùng đã kiểm tra từ trái sang phải (#1 .. #totalParts)
        double scanX = LeftMargin;
        if (totalParts > 0)
        {
            double inspectedW = (Math.Min(totalParts, displayMaxParts) / (double)displayMaxParts) * plotW;
            dc.DrawRectangle(InspectedFillBrush, null, new Rect(LeftMargin, TopMargin, inspectedW, plotH));
            scanX = LeftMargin + inspectedW;
        }

        // 3. Lưới ngang (trục Y: vị trí trên sản phẩm 0% .. 100%)
        double[] yTicks = { 0.0, 0.25, 0.5, 0.75, 1.0 };
        foreach (double t in yTicks)
        {
            double y = TopMargin + (t * plotH);
            if (t > 0.0 && t < 1.0)
            {
                dc.DrawLine(HorizontalGridPen, new Point(LeftMargin, y), new Point(LeftMargin + plotW, y));
            }

            var yLabel = new FormattedText(
                $"{t * 100.0:F0}%",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.0,
                textBrush,
                dpi);
            dc.DrawText(yLabel, new Point(Math.Max(4.0, LeftMargin - yLabel.Width - 6.0), y - (yLabel.Height / 2.0)));
        }

        // 4. Lưới dọc (trục X: STT con hàng #1 .. #displayMaxParts)
        int maxTicks = Math.Clamp((int)(plotW / 75.0), 4, 14);
        long step = ComputeNiceIntegerStep(displayMaxParts, maxTicks);
        double lastLabelRight = double.NegativeInfinity;

        void DrawPartTick(long partNumber, bool forceLabel)
        {
            double x = partNumber == 1
                ? LeftMargin
                : LeftMargin + ((partNumber / (double)displayMaxParts) * plotW);

            dc.DrawLine(VerticalGridPen, new Point(x, TopMargin), new Point(x, TopMargin + plotH));

            var ft = new FormattedText(
                $"#{partNumber:N0}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.0,
                textBrush,
                dpi);

            double labelLeft = Math.Clamp(x - (ft.Width / 2.0), 2.0, Math.Max(2.0, w - ft.Width - 2.0));
            double minGap = Math.Max(38.0, ft.Width + 10.0);
            if (forceLabel || (labelLeft >= lastLabelRight + 10.0 && (x - (lastLabelRight - (ft.Width / 2.0))) >= minGap))
            {
                dc.DrawText(ft, new Point(labelLeft, TopMargin + plotH + 6.0));
                lastLabelRight = labelLeft + ft.Width;
            }
        }

        DrawPartTick(1, forceLabel: true);
        for (long p = step; p < displayMaxParts; p += step)
        {
            if (p <= 1) continue;
            DrawPartTick(p, forceLabel: false);
        }

        if (displayMaxParts > 1)
        {
            var maxFt = new FormattedText(
                $"#{displayMaxParts:N0}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.0,
                textBrush,
                dpi);
            double maxLeft = Math.Clamp((LeftMargin + plotW) - (maxFt.Width / 2.0), 2.0, Math.Max(2.0, w - maxFt.Width - 2.0));
            dc.DrawLine(VerticalGridPen, new Point(LeftMargin + plotW, TopMargin), new Point(LeftMargin + plotW, TopMargin + plotH));
            if (maxLeft >= lastLabelRight + 10.0)
            {
                dc.DrawText(maxFt, new Point(maxLeft, TopMargin + plotH + 6.0));
            }
        }

        // 5. Dải tô sáng cột NG khi số con hàng hiển thị còn nhỏ (<= 250)
        if (defects.Count > 0 && displayMaxParts <= 250)
        {
            double colW = Math.Max(2.0, plotW / displayMaxParts);
            var ngParts = new HashSet<long>();
            for (int i = 0; i < defects.Count; i++)
            {
                long pIdx = Math.Clamp(ResolvePartIndex(defects[i]), 1L, displayMaxParts);
                if (ngParts.Add(pIdx))
                {
                    double colLeft = LeftMargin + (((pIdx - 1) / (double)displayMaxParts) * plotW);
                    dc.DrawRectangle(NgColHighlightBrush, null, new Rect(colLeft, TopMargin, colW, plotH));
                }
            }
        }

        // 6. Vạch đứng chỉ con hàng hiện tại (#N) kèm pill badge ở phía trên
        if (totalParts > 0)
        {
            dc.DrawLine(ScanLinePen, new Point(scanX, TopMargin - 4), new Point(scanX, TopMargin + plotH + 4));

            var badgeFt = new FormattedText(
                $"#{totalParts:N0}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                9.5,
                WhiteTextBrush,
                dpi);
            double badgeW = badgeFt.Width + 12;
            double badgeH = badgeFt.Height + 4;
            double badgeX = Math.Clamp(scanX - (badgeW / 2.0), LeftMargin, Math.Max(LeftMargin, w - badgeW - 4.0));
            double badgeY = Math.Max(2.0, TopMargin - badgeH - 4.0);
            var badgeRect = new Rect(badgeX, badgeY, badgeW, badgeH);
            dc.DrawRoundedRectangle(ScanBadgeBrush, null, badgeRect, 4, 4);
            dc.DrawText(badgeFt, new Point(badgeRect.X + ((badgeRect.Width - badgeFt.Width) / 2.0), badgeRect.Y + 2));
        }

        // 7. Vẽ các chấm vết lỗi (tự downsample khi > 2.500 điểm để giữ render < 2ms)
        if (defects.Count > 0)
        {
            bool useDownsample = defects.Count > DownsampleThreshold;
            Dictionary<long, DefectSeverity>? buckets = useDownsample ? new Dictionary<long, DefectSeverity>() : null;

            for (int i = 0; i < defects.Count; i++)
            {
                var defect = defects[i];
                var pt = ComputeDefectPoint(defect, plotW, plotH, displayMaxParts);

                if (buckets != null)
                {
                    int bx = (int)Math.Round(pt.X / 2.0);
                    int by = (int)Math.Round(pt.Y / 2.0);
                    long key = ((long)bx << 32) | (uint)by;
                    if (!buckets.TryGetValue(key, out var existing) || defect.Severity > existing)
                    {
                        buckets[key] = defect.Severity;
                    }
                    continue;
                }

                var fill = defect.Severity >= DefectSeverity.Reject
                    ? RejectBrush
                    : (defect.Severity == DefectSeverity.Warning ? WarnBrush : InfoBrush);
                double radius = defect.Severity >= DefectSeverity.Reject ? 4.5 : 3.5;
                dc.DrawEllipse(fill, DefectOutlinePen, pt, radius, radius);
            }

            if (buckets != null)
            {
                foreach (var kv in buckets)
                {
                    int bx = (int)(kv.Key >> 32);
                    int by = (int)(kv.Key & 0xFFFFFFFF);
                    var pt = new Point(bx * 2.0, by * 2.0);
                    var fill = kv.Value >= DefectSeverity.Reject
                        ? RejectBrush
                        : (kv.Value == DefectSeverity.Warning ? WarnBrush : InfoBrush);
                    double radius = kv.Value >= DefectSeverity.Reject ? 3.5 : 2.8;
                    dc.DrawEllipse(fill, null, pt, radius, radius);
                }
            }
        }

        // 8. Highlight vết lỗi đang hover
        if (_hoveredDefect != null)
        {
            var hp = ComputeDefectPoint(_hoveredDefect, plotW, plotH, displayMaxParts);
            dc.DrawEllipse(null, HoverRingPen, hp, 7.5, 7.5);
        }

        // 9. Highlight vết lỗi đang chọn (SelectedDefect) kèm đường gióng mờ
        var selected = SelectedDefect;
        if (selected != null)
        {
            var sp = ComputeDefectPoint(selected, plotW, plotH, displayMaxParts);
            dc.DrawLine(SelectedGuidePen, new Point(LeftMargin, sp.Y), new Point(LeftMargin + plotW, sp.Y));
            dc.DrawLine(SelectedGuidePen, new Point(sp.X, TopMargin), new Point(sp.X, TopMargin + plotH));
            dc.DrawEllipse(null, SelectedRingPen, sp, 9.0, 9.0);
        }

        // 10. Trạng thái trống
        if (totalParts == 0 && defects.Count == 0)
        {
            var emptyFt = new FormattedText(
                "Chưa có dữ liệu con hàng.\nChạy kiểm tra (Run Once / Chạy liên tục) để bắt đầu vẽ bản đồ từ trái sang phải (#1 ➔ #N).",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                12.5,
                textBrush,
                dpi)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = Math.Max(120, plotW - 40)
            };

            dc.DrawText(emptyFt, new Point(LeftMargin + ((plotW - emptyFt.Width) / 2.0), TopMargin + ((plotH - emptyFt.Height) / 2.0)));
        }
    }
}
