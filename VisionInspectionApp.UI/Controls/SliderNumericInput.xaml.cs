using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VisionInspectionApp.UI.Controls
{
    /// <summary>
    /// Control kết hợp Slider kéo và TextBox nhập trực tiếp ngay bên cạnh, đồng bộ 2 chiều theo thời gian thực.
    /// </summary>
    public partial class SliderNumericInput : UserControl
    {
        private bool _isSyncingSlider;
        private bool _isSyncingTextBox;
        private bool _isUserTyping;

        public Slider InnerSlider => PART_Slider;
        public TextBox InnerTextBox => PART_TextBox;

        public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
            nameof(Label),
            typeof(string),
            typeof(SliderNumericInput),
            new PropertyMetadata(string.Empty, OnAppearancePropertyChanged));

        public string Label
        {
            get => (string)GetValue(LabelProperty);
            set => SetValue(LabelProperty, value);
        }

        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(SliderNumericInput),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnValuePropertyChanged));

        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
            nameof(Minimum),
            typeof(double),
            typeof(SliderNumericInput),
            new PropertyMetadata(0.0, OnRangePropertyChanged));

        public double Minimum
        {
            get => (double)GetValue(MinimumProperty);
            set => SetValue(MinimumProperty, value);
        }

        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
            nameof(Maximum),
            typeof(double),
            typeof(SliderNumericInput),
            new PropertyMetadata(100.0, OnRangePropertyChanged));

        public double Maximum
        {
            get => (double)GetValue(MaximumProperty);
            set => SetValue(MaximumProperty, value);
        }

        public static readonly DependencyProperty TickFrequencyProperty = DependencyProperty.Register(
            nameof(TickFrequency),
            typeof(double),
            typeof(SliderNumericInput),
            new PropertyMetadata(1.0, OnRangePropertyChanged));

        public double TickFrequency
        {
            get => (double)GetValue(TickFrequencyProperty);
            set => SetValue(TickFrequencyProperty, value);
        }

        public static readonly DependencyProperty SmallChangeProperty = DependencyProperty.Register(
            nameof(SmallChange),
            typeof(double),
            typeof(SliderNumericInput),
            new PropertyMetadata(1.0, OnRangePropertyChanged));

        public double SmallChange
        {
            get => (double)GetValue(SmallChangeProperty);
            set => SetValue(SmallChangeProperty, value);
        }

        public static readonly DependencyProperty IsSnapToTickEnabledProperty = DependencyProperty.Register(
            nameof(IsSnapToTickEnabled),
            typeof(bool),
            typeof(SliderNumericInput),
            new PropertyMetadata(false, OnRangePropertyChanged));

        public bool IsSnapToTickEnabled
        {
            get => (bool)GetValue(IsSnapToTickEnabledProperty);
            set => SetValue(IsSnapToTickEnabledProperty, value);
        }

        public static readonly DependencyProperty IsIntegerProperty = DependencyProperty.Register(
            nameof(IsInteger),
            typeof(bool),
            typeof(SliderNumericInput),
            new PropertyMetadata(false, OnAppearancePropertyChanged));

        public bool IsInteger
        {
            get => (bool)GetValue(IsIntegerProperty);
            set => SetValue(IsIntegerProperty, value);
        }

        public static readonly DependencyProperty SnapOddProperty = DependencyProperty.Register(
            nameof(SnapOdd),
            typeof(bool),
            typeof(SliderNumericInput),
            new PropertyMetadata(false, OnAppearancePropertyChanged));

        public bool SnapOdd
        {
            get => (bool)GetValue(SnapOddProperty);
            set => SetValue(SnapOddProperty, value);
        }

        public static readonly DependencyProperty StringFormatProperty = DependencyProperty.Register(
            nameof(StringFormat),
            typeof(string),
            typeof(SliderNumericInput),
            new PropertyMetadata("0.##", OnAppearancePropertyChanged));

        public string StringFormat
        {
            get => (string)GetValue(StringFormatProperty);
            set => SetValue(StringFormatProperty, value);
        }

        public static readonly DependencyProperty TextBoxWidthProperty = DependencyProperty.Register(
            nameof(TextBoxWidth),
            typeof(double),
            typeof(SliderNumericInput),
            new PropertyMetadata(56.0, OnAppearancePropertyChanged));

        public double TextBoxWidth
        {
            get => (double)GetValue(TextBoxWidthProperty);
            set => SetValue(TextBoxWidthProperty, value);
        }

        public SliderNumericInput()
        {
            InitializeComponent();
            SyncRangeToSlider();
            SyncValueToControls(Value, updateTextBox: true);
            UpdateAppearance();
        }

        private static void OnValuePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SliderNumericInput ctrl)
            {
                ctrl.SyncValueToControls((double)e.NewValue, updateTextBox: !ctrl._isUserTyping);
            }
        }

        private static void OnRangePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SliderNumericInput ctrl)
            {
                ctrl.SyncRangeToSlider();
                ctrl.SyncValueToControls(ctrl.Value, updateTextBox: !ctrl._isUserTyping);
            }
        }

        private static void OnAppearancePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SliderNumericInput ctrl)
            {
                ctrl.UpdateAppearance();
                if (!ctrl._isUserTyping)
                {
                    ctrl.SyncTextBox(ctrl.Value);
                }
            }
        }

        private void UpdateAppearance()
        {
            PART_Label.Text = Label ?? string.Empty;
            PART_Label.Visibility = string.IsNullOrWhiteSpace(Label) ? Visibility.Collapsed : Visibility.Visible;
            PART_TextBoxColumn.Width = new GridLength(Math.Max(36.0, TextBoxWidth));
        }

        private void SyncRangeToSlider()
        {
            _isSyncingSlider = true;
            try
            {
                double min = Minimum;
                double max = Maximum < min ? min : Maximum;
                PART_Slider.Minimum = min;
                PART_Slider.Maximum = max;
                PART_Slider.TickFrequency = TickFrequency > 0 ? TickFrequency : 1.0;
                PART_Slider.SmallChange = SmallChange > 0 ? SmallChange : (TickFrequency > 0 ? TickFrequency : 1.0);
                PART_Slider.LargeChange = Math.Max(PART_Slider.SmallChange * 5.0, (max - min) / 10.0);
                PART_Slider.IsSnapToTickEnabled = IsSnapToTickEnabled;
            }
            finally
            {
                _isSyncingSlider = false;
            }
        }

        private void SyncValueToControls(double val, bool updateTextBox)
        {
            double clamped = ClampToRange(val);

            _isSyncingSlider = true;
            try
            {
                if (Math.Abs(PART_Slider.Value - clamped) > 1e-9)
                {
                    PART_Slider.Value = clamped;
                }
            }
            finally
            {
                _isSyncingSlider = false;
            }

            if (updateTextBox)
            {
                SyncTextBox(val);
            }
        }

        private void SyncTextBox(double val)
        {
            _isSyncingTextBox = true;
            try
            {
                string formatted = FormatValue(val);
                if (!string.Equals(PART_TextBox.Text, formatted, StringComparison.Ordinal))
                {
                    PART_TextBox.Text = formatted;
                }
            }
            finally
            {
                _isSyncingTextBox = false;
            }
        }

        private double ClampToRange(double val)
        {
            double min = Minimum;
            double max = Maximum < min ? min : Maximum;
            if (double.IsNaN(val) || double.IsInfinity(val)) return min;
            return Math.Clamp(val, min, max);
        }

        private double CoerceNumericValue(double val)
        {
            double min = Minimum;
            double max = Maximum < min ? min : Maximum;
            if (double.IsNaN(val) || double.IsInfinity(val)) return min;

            double v = Math.Clamp(val, min, max);
            if (IsInteger || SnapOdd)
            {
                v = Math.Round(v);
            }
            if (SnapOdd)
            {
                int iv = (int)v;
                if (iv % 2 == 0)
                {
                    if (iv + 1 <= max) iv += 1;
                    else if (iv - 1 >= min) iv -= 1;
                }
                v = iv;
            }
            else if (IsSnapToTickEnabled && TickFrequency > 0)
            {
                double steps = Math.Round((v - min) / TickFrequency);
                v = Math.Clamp(min + steps * TickFrequency, min, max);
            }
            return v;
        }

        private string FormatValue(double val)
        {
            double v = (IsInteger || SnapOdd) ? Math.Round(val) : val;
            string fmt = string.IsNullOrWhiteSpace(StringFormat) ? "0.##" : StringFormat;
            return v.ToString(fmt, CultureInfo.InvariantCulture);
        }

        private void PART_Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isSyncingSlider || _isUserTyping)
            {
                return;
            }

            double coerced = CoerceNumericValue(e.NewValue);
            if (Math.Abs(coerced - e.NewValue) > 1e-6)
            {
                _isSyncingSlider = true;
                try
                {
                    PART_Slider.Value = coerced;
                }
                finally
                {
                    _isSyncingSlider = false;
                }
            }

            if (Math.Abs(Value - coerced) > 1e-9)
            {
                SetCurrentValue(ValueProperty, coerced);
            }
            SyncTextBox(coerced);
        }

        private static bool TryParseFlexible(string? raw, out double result)
        {
            result = 0.0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string normalized = raw.Trim().Replace(',', '.');
            if (normalized is "-" or "+" or "." or "-." or "+.") return false;
            return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                && !double.IsNaN(result)
                && !double.IsInfinity(result);
        }

        private static bool IsIntermediateTypingText(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return true;
            string t = raw.Trim();
            if (t is "-" or "+" or "." or "," or "-." or "-," or "+." or "+,") return true;
            if (t.EndsWith(".", StringComparison.Ordinal) || t.EndsWith(",", StringComparison.Ordinal)) return true;
            if (string.Equals(t, "-0", StringComparison.Ordinal)) return true;
            return false;
        }

        private void PART_TextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingTextBox)
            {
                return;
            }

            string raw = PART_TextBox.Text;
            if (IsIntermediateTypingText(raw))
            {
                return;
            }

            if (!TryParseFlexible(raw, out double parsed))
            {
                return;
            }

            double min = Minimum;
            double max = Maximum < min ? min : Maximum;
            if (parsed < min)
            {
                // Cho phép người dùng gõ tiếp các chữ số tiếp theo (ví dụ đang gõ "1" để thành "15" khi Min = 10)
                return;
            }

            double target = parsed > max ? max : parsed;
            if (IsInteger)
            {
                target = Math.Round(target);
            }

            _isUserTyping = true;
            try
            {
                _isSyncingSlider = true;
                try
                {
                    PART_Slider.Value = target;
                }
                finally
                {
                    _isSyncingSlider = false;
                }

                if (Math.Abs(Value - target) > 1e-9)
                {
                    SetCurrentValue(ValueProperty, target);
                }
            }
            finally
            {
                _isUserTyping = false;
            }
        }

        private void CommitTextBoxValue()
        {
            if (TryParseFlexible(PART_TextBox.Text, out double parsed))
            {
                double coerced = CoerceNumericValue(parsed);
                if (Math.Abs(Value - coerced) > 1e-9)
                {
                    SetCurrentValue(ValueProperty, coerced);
                }
                SyncValueToControls(coerced, updateTextBox: true);
            }
            else
            {
                SyncValueToControls(Value, updateTextBox: true);
            }
        }

        private void PART_TextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitTextBoxValue();
        }

        private void PART_TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitTextBoxValue();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                SyncValueToControls(Value, updateTextBox: true);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up || e.Key == Key.Down)
            {
                double step = TickFrequency > 0 ? TickFrequency : (SmallChange > 0 ? SmallChange : 1.0);
                if (SnapOdd && step < 2.0) step = 2.0;
                double delta = e.Key == Key.Up ? step : -step;
                double next = CoerceNumericValue(Value + delta);
                SetCurrentValue(ValueProperty, next);
                SyncValueToControls(next, updateTextBox: true);
                e.Handled = true;
            }
        }

        private void PART_TextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            PART_TextBox.SelectAll();
        }

        private void PART_TextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!PART_TextBox.IsKeyboardFocusWithin)
            {
                PART_TextBox.Focus();
                e.Handled = true;
            }
        }
    }
}
