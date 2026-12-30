using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace VisionInspectionApp.UI.Controls
{
    /// <summary>
    /// Biểu đồ Histogram 256 mức xám (0..255) phục vụ phân ngưỡng Binary,
    /// kèm 2 vạch thẳng đứng đồng bộ 2 chiều cho ngưỡng dưới (Low) và ngưỡng trên (High).
    /// </summary>
    public sealed class BinaryThresholdHistogramControl : FrameworkElement
    {
        private const double LeftMargin = 8.0;
        private const double RightMargin = 8.0;
        private const double TopMargin = 20.0;
        private const double BottomMargin = 18.0;
        private const double HitTestHalfWidth = 8.0;

        public static readonly DependencyProperty HistogramBinsProperty =
            DependencyProperty.Register(
                nameof(HistogramBins),
                typeof(IReadOnlyList<int>),
                typeof(BinaryThresholdHistogramControl),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ThresholdLowProperty =
            DependencyProperty.Register(
                nameof(ThresholdLow),
                typeof(int),
                typeof(BinaryThresholdHistogramControl),
                new FrameworkPropertyMetadata(
                    128,
                    FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

        public static readonly DependencyProperty ThresholdHighProperty =
            DependencyProperty.Register(
                nameof(ThresholdHigh),
                typeof(int),
                typeof(BinaryThresholdHistogramControl),
                new FrameworkPropertyMetadata(
                    255,
                    FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

        public static readonly DependencyProperty InvertBinaryProperty =
            DependencyProperty.Register(
                nameof(InvertBinary),
                typeof(bool),
                typeof(BinaryThresholdHistogramControl),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty IsLogScaleProperty =
            DependencyProperty.Register(
                nameof(IsLogScale),
                typeof(bool),
                typeof(BinaryThresholdHistogramControl),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public IReadOnlyList<int>? HistogramBins
        {
            get => (IReadOnlyList<int>?)GetValue(HistogramBinsProperty);
            set => SetValue(HistogramBinsProperty, value);
        }

        public int ThresholdLow
        {
            get => (int)GetValue(ThresholdLowProperty);
            set => SetValue(ThresholdLowProperty, value);
        }

        public int ThresholdHigh
        {
            get => (int)GetValue(ThresholdHighProperty);
            set => SetValue(ThresholdHighProperty, value);
        }

        public bool InvertBinary
        {
            get => (bool)GetValue(InvertBinaryProperty);
            set => SetValue(InvertBinaryProperty, value);
        }

        public bool IsLogScale
        {
            get => (bool)GetValue(IsLogScaleProperty);
            set => SetValue(IsLogScaleProperty, value);
        }

        private readonly Typeface _typeface = new("Segoe UI");
        private readonly Typeface _monoTypeface = new("Consolas");

        private static readonly Brush BackgroundBrush;
        private static readonly Pen BorderPen;
        private static readonly Pen GridPen;
        private static readonly Brush SelectedRegionBrush;
        private static readonly Brush BarInRangeBrush;
        private static readonly Brush BarOutRangeBrush;
        private static readonly Brush LowColorBrush;
        private static readonly Brush HighColorBrush;
        private static readonly Pen LowLinePen;
        private static readonly Pen HighLinePen;
        private static readonly Brush AxisTextBrush;
        private static readonly Brush EmptyTextBrush;
        private static readonly Brush GradientBarBrush;

        private bool _isDragging;
        private bool _draggingLow;

        static BinaryThresholdHistogramControl()
        {
            BackgroundBrush = new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1E));
            BackgroundBrush.Freeze();

            var borderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            borderBrush.Freeze();
            BorderPen = new Pen(borderBrush, 1.0);
            BorderPen.Freeze();

            var gridBrush = new SolidColorBrush(Color.FromArgb(40, 148, 163, 184));
            gridBrush.Freeze();
            GridPen = new Pen(gridBrush, 0.75) { DashStyle = DashStyles.Dot };
            GridPen.Freeze();

            SelectedRegionBrush = new SolidColorBrush(Color.FromArgb(34, 0x38, 0xBD, 0xF8));
            SelectedRegionBrush.Freeze();

            BarInRangeBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            BarInRangeBrush.Freeze();

            BarOutRangeBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            BarOutRangeBrush.Freeze();

            LowColorBrush = new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE));
            LowColorBrush.Freeze();

            HighColorBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            HighColorBrush.Freeze();

            LowLinePen = new Pen(LowColorBrush, 2.0);
            LowLinePen.Freeze();

            HighLinePen = new Pen(HighColorBrush, 2.0);
            HighLinePen.Freeze();

            AxisTextBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            AxisTextBrush.Freeze();

            EmptyTextBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            EmptyTextBrush.Freeze();

            GradientBarBrush = new LinearGradientBrush(Colors.Black, Colors.White, 0.0);
            GradientBarBrush.Freeze();
        }

        public BinaryThresholdHistogramControl()
        {
            ClipToBounds = true;
            Focusable = true;
            MinHeight = 84;
            SnapsToDevicePixels = true;

            MouseLeftButtonDown += HandleMouseLeftButtonDown;
            MouseMove += HandleMouseMove;
            MouseLeftButtonUp += HandleMouseLeftButtonUp;
            LostMouseCapture += (_, _) => _isDragging = false;
        }

        internal double GetPlotWidth(double controlWidth) => Math.Max(1.0, controlWidth - LeftMargin - RightMargin);

        internal double ValueToX(int value, double controlWidth)
        {
            int clamped = Math.Clamp(value, 0, 255);
            double plotW = GetPlotWidth(controlWidth);
            return LeftMargin + (clamped / 255.0) * plotW;
        }

        internal int XToValue(double x, double controlWidth)
        {
            double plotW = GetPlotWidth(controlWidth);
            double norm = Math.Clamp((x - LeftMargin) / plotW, 0.0, 1.0);
            return (int)Math.Round(norm * 255.0);
        }

        internal double GetLowLineX(double controlWidth)
        {
            int lo = Math.Clamp(Math.Min(ThresholdLow, ThresholdHigh), 0, 255);
            return ValueToX(lo, controlWidth);
        }

        internal double GetHighLineX(double controlWidth)
        {
            int hi = Math.Clamp(Math.Max(ThresholdLow, ThresholdHigh), 0, 255);
            return ValueToX(hi, controlWidth);
        }

        internal void ApplyDragFromX(double x, double controlWidth, bool dragLow)
        {
            int newVal = XToValue(x, controlWidth);
            if (dragLow)
            {
                int currentHigh = Math.Clamp(ThresholdHigh, 0, 255);
                if (newVal > currentHigh)
                {
                    SetCurrentValue(ThresholdHighProperty, newVal);
                }
                SetCurrentValue(ThresholdLowProperty, newVal);
            }
            else
            {
                int currentLow = Math.Clamp(ThresholdLow, 0, 255);
                if (newVal < currentLow)
                {
                    SetCurrentValue(ThresholdLowProperty, newVal);
                }
                SetCurrentValue(ThresholdHighProperty, newVal);
            }
        }

        public double GetSelectedForegroundPercent()
        {
            var bins = HistogramBins;
            if (bins is null || bins.Count < 256)
            {
                return 0.0;
            }

            int lo = Math.Clamp(Math.Min(ThresholdLow, ThresholdHigh), 0, 255);
            int hi = Math.Clamp(Math.Max(ThresholdLow, ThresholdHigh), 0, 255);
            bool inv = InvertBinary;

            long total = 0;
            long fg = 0;
            for (int i = 0; i < 256; i++)
            {
                int v = bins[i] > 0 ? bins[i] : 0;
                total += v;
                bool inRange = i >= lo && i <= hi;
                if (inv ? !inRange : inRange)
                {
                    fg += v;
                }
            }

            return total > 0 ? (fg * 100.0) / total : 0.0;
        }

        private void HandleMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            double w = ActualWidth;
            if (w <= LeftMargin + RightMargin + 1)
            {
                return;
            }

            double x = e.GetPosition(this).X;
            double xLow = GetLowLineX(w);
            double xHigh = GetHighLineX(w);

            double distLow = Math.Abs(x - xLow);
            double distHigh = Math.Abs(x - xHigh);

            if (Math.Abs(xLow - xHigh) < 1.0)
            {
                _draggingLow = x <= xLow;
            }
            else
            {
                _draggingLow = distLow <= distHigh;
            }

            _isDragging = true;
            Focus();
            CaptureMouse();
            ApplyDragFromX(x, w, _draggingLow);
            e.Handled = true;
        }

        private void HandleMouseMove(object sender, MouseEventArgs e)
        {
            double w = ActualWidth;
            if (w <= LeftMargin + RightMargin + 1)
            {
                return;
            }

            double x = e.GetPosition(this).X;
            if (_isDragging)
            {
                ApplyDragFromX(x, w, _draggingLow);
                Cursor = Cursors.SizeWE;
                return;
            }

            double distLow = Math.Abs(x - GetLowLineX(w));
            double distHigh = Math.Abs(x - GetHighLineX(w));
            Cursor = (distLow <= HitTestHalfWidth || distHigh <= HitTestHalfWidth)
                ? Cursors.SizeWE
                : Cursors.Cross;
        }

        private void HandleMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isDragging)
            {
                _isDragging = false;
                ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 40 || h < 40)
            {
                return;
            }

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // 1. Nền biểu đồ & viền bo góc
            dc.DrawRoundedRectangle(BackgroundBrush, BorderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0), 4.0, 4.0);

            double plotW = GetPlotWidth(w);
            double plotH = Math.Max(10.0, h - TopMargin - BottomMargin);
            double plotBottom = TopMargin + plotH;

            int lo = Math.Clamp(Math.Min(ThresholdLow, ThresholdHigh), 0, 255);
            int hi = Math.Clamp(Math.Max(ThresholdLow, ThresholdHigh), 0, 255);
            bool inv = InvertBinary;
            bool logScale = IsLogScale;

            double xLow = ValueToX(lo, w);
            double xHigh = ValueToX(hi, w);

            // 2. Vùng sáng bán trong suốt biểu thị miền sẽ thành màu Trắng (255)
            if (!inv)
            {
                if (xHigh > xLow)
                {
                    dc.DrawRectangle(SelectedRegionBrush, null, new Rect(xLow, TopMargin, xHigh - xLow, plotH));
                }
            }
            else
            {
                if (xLow > LeftMargin)
                {
                    dc.DrawRectangle(SelectedRegionBrush, null, new Rect(LeftMargin, TopMargin, xLow - LeftMargin, plotH));
                }
                if (LeftMargin + plotW > xHigh)
                {
                    dc.DrawRectangle(SelectedRegionBrush, null, new Rect(xHigh, TopMargin, (LeftMargin + plotW) - xHigh, plotH));
                }
            }

            // 3. Lưới ngang (25%, 50%, 75%) và lưới dọc (0, 64, 128, 192, 255)
            for (int row = 1; row <= 3; row++)
            {
                double gy = TopMargin + (plotH * row) / 4.0;
                dc.DrawLine(GridPen, new Point(LeftMargin, gy), new Point(LeftMargin + plotW, gy));
            }

            int[] ticks = { 0, 64, 128, 192, 255 };
            foreach (int t in ticks)
            {
                double gx = ValueToX(t, w);
                dc.DrawLine(GridPen, new Point(gx, TopMargin), new Point(gx, plotBottom));
            }

            // 4. Vẽ 256 cột Histogram
            var bins = HistogramBins;
            int maxBin = 0;
            if (bins is not null && bins.Count >= 256)
            {
                for (int i = 0; i < 256; i++)
                {
                    if (bins[i] > maxBin)
                    {
                        maxBin = bins[i];
                    }
                }
            }

            if (bins is not null && bins.Count >= 256 && maxBin > 0)
            {
                double barW = Math.Max(1.0, plotW / 256.0);
                double denom = logScale ? Math.Log(1.0 + maxBin) : maxBin;
                if (denom <= 0.0) denom = 1.0;

                for (int i = 0; i < 256; i++)
                {
                    int v = bins[i];
                    if (v <= 0)
                    {
                        continue;
                    }

                    double norm = logScale ? (Math.Log(1.0 + v) / denom) : (v / denom);
                    double barH = Math.Clamp(norm, 0.0, 1.0) * plotH;
                    double bx = LeftMargin + (i / 256.0) * plotW;
                    double by = plotBottom - barH;

                    bool inRange = i >= lo && i <= hi;
                    bool isFg = inv ? !inRange : inRange;
                    dc.DrawRectangle(isFg ? BarInRangeBrush : BarOutRangeBrush, null, new Rect(bx, by, barW + 0.35, barH));
                }
            }
            else
            {
                var emptyText = new FormattedText(
                    "Chưa có dữ liệu ảnh",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    _typeface,
                    10.5,
                    EmptyTextBrush,
                    dpi);
                dc.DrawText(
                    emptyText,
                    new Point(LeftMargin + (plotW - emptyText.Width) * 0.5, TopMargin + (plotH - emptyText.Height) * 0.5));
            }

            // 5. Thanh gradient mức xám 0 -> 255 & nhãn trục X
            dc.DrawRectangle(GradientBarBrush, null, new Rect(LeftMargin, plotBottom + 2.0, plotW, 4.0));

            foreach (int t in ticks)
            {
                double tx = ValueToX(t, w);
                var label = new FormattedText(
                    t.ToString(CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    _monoTypeface,
                    9.0,
                    AxisTextBrush,
                    dpi);
                double drawX = tx - label.Width * 0.5;
                drawX = Math.Clamp(drawX, 2.0, Math.Max(2.0, w - label.Width - 2.0));
                dc.DrawText(label, new Point(drawX, plotBottom + 6.5));
            }

            // 6. Vẽ 2 vạch thẳng đứng đồng bộ Low (Cyan) & High (Amber)
            dc.DrawLine(LowLinePen, new Point(xLow, TopMargin - 2.0), new Point(xLow, plotBottom));
            dc.DrawLine(HighLinePen, new Point(xHigh, TopMargin - 2.0), new Point(xHigh, plotBottom));

            DrawThresholdMarkerTriangle(dc, xLow, TopMargin, LowColorBrush);
            DrawThresholdMarkerTriangle(dc, xHigh, TopMargin, HighColorBrush);

            var lowBadge = new FormattedText(
                $"L:{lo}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                _monoTypeface,
                9.5,
                Brushes.Black,
                dpi);
            var highBadge = new FormattedText(
                $"H:{hi}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                _monoTypeface,
                9.5,
                Brushes.Black,
                dpi);

            double lowW = lowBadge.Width + 6.0;
            double highW = highBadge.Width + 6.0;
            double lowLeft = Math.Clamp(xLow - lowW * 0.5, 2.0, Math.Max(2.0, w - lowW - 2.0));
            double highLeft = Math.Clamp(xHigh - highW * 0.5, 2.0, Math.Max(2.0, w - highW - 2.0));

            // Tránh chồng lấn 2 nhãn badge khi L và H nằm gần nhau
            if (lowLeft + lowW + 2.0 > highLeft)
            {
                double mid = 0.5 * (xLow + xHigh);
                lowLeft = Math.Clamp(mid - lowW - 1.0, 2.0, Math.Max(2.0, w - lowW - highW - 4.0));
                highLeft = Math.Clamp(lowLeft + lowW + 2.0, 2.0, Math.Max(2.0, w - highW - 2.0));
            }

            DrawBadge(dc, lowLeft, 2.0, lowW, 13.5, LowColorBrush, lowBadge);
            DrawBadge(dc, highLeft, 2.0, highW, 13.5, HighColorBrush, highBadge);
        }

        private static void DrawThresholdMarkerTriangle(DrawingContext dc, double x, double topY, Brush brush)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(x - 4.0, topY - 4.0), true, true);
                ctx.LineTo(new Point(x + 4.0, topY - 4.0), true, false);
                ctx.LineTo(new Point(x, topY + 2.0), true, false);
            }
            geom.Freeze();
            dc.DrawGeometry(brush, null, geom);
        }

        private static void DrawBadge(DrawingContext dc, double x, double y, double width, double height, Brush bg, FormattedText text)
        {
            dc.DrawRoundedRectangle(bg, null, new Rect(x, y, width, height), 2.5, 2.5);
            dc.DrawText(text, new Point(x + 3.0, y + Math.Max(0.0, (height - text.Height) * 0.5)));
        }
    }
}
