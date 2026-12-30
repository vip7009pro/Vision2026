using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionInspectionApp.Models;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel
    {
        public IEnumerable<PreprocessFftFilterType> AvailableFftFilterTypes => Enum.GetValues<PreprocessFftFilterType>();
        public IEnumerable<PreprocessFftWindowType> AvailableFftWindowTypes => Enum.GetValues<PreprocessFftWindowType>();

        // --- FFT visibility & dynamic label helpers ---
        public bool IsFftWindowTypeVisible => FftFilterType != PreprocessFftFilterType.AutoNotch;

        public bool IsFftCutoffHighVisible =>
            FftFilterType == PreprocessFftFilterType.BandPass ||
            FftFilterType == PreprocessFftFilterType.BandStop;

        public bool IsFftButterworthOrderVisible =>
            FftFilterType != PreprocessFftFilterType.AutoNotch &&
            FftWindowType == PreprocessFftWindowType.Butterworth;

        public bool IsFftNotchStrengthVisible => FftFilterType == PreprocessFftFilterType.AutoNotch;

        public string FftCutoffLowLabel => FftFilterType switch
        {
            PreprocessFftFilterType.AutoNotch => "Vùng bảo vệ DC (% Nyquist, 0.5 - 100):",
            PreprocessFftFilterType.BandPass or PreprocessFftFilterType.BandStop => "Tần số cắt dưới (% Nyquist, 0.5 - 99):",
            _ => "Tần số cắt (% Nyquist, 0.5 - 100):"
        };

        // --- FFT Properties ---
        public bool UseFftFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseFftFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseFftFilter == value) return;
                s.UseFftFilter = value;
                NotifyPreprocessPropertyChanged(nameof(UseFftFilter));
            }
        }

        public PreprocessFftFilterType FftFilterType
        {
            get => GetActivePreprocessSettingsForUi()?.FftFilterType ?? PreprocessFftFilterType.LowPass;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.FftFilterType == value) return;
                s.FftFilterType = value;
                NotifyPreprocessPropertyChanged(nameof(FftFilterType));
                OnPropertyChanged(nameof(IsFftWindowTypeVisible));
                OnPropertyChanged(nameof(IsFftCutoffHighVisible));
                OnPropertyChanged(nameof(IsFftButterworthOrderVisible));
                OnPropertyChanged(nameof(IsFftNotchStrengthVisible));
                OnPropertyChanged(nameof(FftCutoffLowLabel));
            }
        }

        public PreprocessFftWindowType FftWindowType
        {
            get => GetActivePreprocessSettingsForUi()?.FftWindowType ?? PreprocessFftWindowType.Gaussian;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.FftWindowType == value) return;
                s.FftWindowType = value;
                NotifyPreprocessPropertyChanged(nameof(FftWindowType));
                OnPropertyChanged(nameof(IsFftButterworthOrderVisible));
            }
        }

        public double FftCutoffLow
        {
            get => GetActivePreprocessSettingsForUi()?.FftCutoffLow ?? 15.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.5, 100.0);
                if (Math.Abs(s.FftCutoffLow - v) < 1e-6) return;
                s.FftCutoffLow = v;
                if ((s.FftFilterType == PreprocessFftFilterType.BandPass || s.FftFilterType == PreprocessFftFilterType.BandStop)
                    && s.FftCutoffHigh <= v)
                {
                    s.FftCutoffHigh = Math.Clamp(v + 1.0, 1.0, 100.0);
                    OnPropertyChanged(nameof(FftCutoffHigh));
                }
                NotifyPreprocessPropertyChanged(nameof(FftCutoffLow));
            }
        }

        public double FftCutoffHigh
        {
            get => GetActivePreprocessSettingsForUi()?.FftCutoffHigh ?? 50.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 1.0, 100.0);
                if (Math.Abs(s.FftCutoffHigh - v) < 1e-6) return;
                s.FftCutoffHigh = v;
                if ((s.FftFilterType == PreprocessFftFilterType.BandPass || s.FftFilterType == PreprocessFftFilterType.BandStop)
                    && s.FftCutoffLow >= v)
                {
                    s.FftCutoffLow = Math.Clamp(v - 1.0, 0.5, 99.5);
                    OnPropertyChanged(nameof(FftCutoffLow));
                }
                NotifyPreprocessPropertyChanged(nameof(FftCutoffHigh));
            }
        }

        public int FftButterworthOrder
        {
            get => GetActivePreprocessSettingsForUi()?.FftButterworthOrder ?? 2;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 1, 10);
                if (s.FftButterworthOrder == v) return;
                s.FftButterworthOrder = v;
                NotifyPreprocessPropertyChanged(nameof(FftButterworthOrder));
            }
        }

        public double FftNotchStrength
        {
            get => GetActivePreprocessSettingsForUi()?.FftNotchStrength ?? 3.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 1.0, 10.0);
                if (Math.Abs(s.FftNotchStrength - v) < 1e-6) return;
                s.FftNotchStrength = v;
                NotifyPreprocessPropertyChanged(nameof(FftNotchStrength));
            }
        }

        public bool FftNormalizeOutput
        {
            get => GetActivePreprocessSettingsForUi()?.FftNormalizeOutput ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.FftNormalizeOutput == value) return;
                s.FftNormalizeOutput = value;
                NotifyPreprocessPropertyChanged(nameof(FftNormalizeOutput));
            }
        }

        // --- Binary Threshold Histogram ---
        private int[]? _binaryThresholdHistogramBins;
        private bool _isBinaryHistogramLogScale;

        public int[]? BinaryThresholdHistogramBins
        {
            get => _binaryThresholdHistogramBins;
            set
            {
                if (ReferenceEquals(_binaryThresholdHistogramBins, value)) return;
                _binaryThresholdHistogramBins = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }

        public bool IsBinaryHistogramLogScale
        {
            get => _isBinaryHistogramLogScale;
            set
            {
                if (_isBinaryHistogramLogScale == value) return;
                _isBinaryHistogramLogScale = value;
                OnPropertyChanged();
            }
        }

        public string BinaryThresholdHistogramSummaryText
        {
            get
            {
                int lo = Math.Clamp(Math.Min(ThresholdLow, ThresholdHigh), 0, 255);
                int hi = Math.Clamp(Math.Max(ThresholdLow, ThresholdHigh), 0, 255);
                var bins = _binaryThresholdHistogramBins;
                if (bins is null || bins.Length < 256)
                {
                    return $"📊 L: {lo} | H: {hi}";
                }

                long total = 0;
                long fg = 0;
                bool inv = InvertBinary;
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

                if (total <= 0)
                {
                    return $"📊 L: {lo} | H: {hi}";
                }

                double pct = (fg * 100.0) / total;
                return $"📊 L: {lo} | H: {hi} • Trắng: {pct:0.0}%";
            }
        }

        internal void UpdateBinaryThresholdHistogramFromMat(Mat rawInput)
        {
            if (rawInput is null || rawInput.Empty() || _config is null || _preprocessor is null)
            {
                BinaryThresholdHistogramBins = null;
                return;
            }

            PreprocessSettings settings;
            if (SelectedNode is not null && string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                var preDef = _config.PreprocessNodes?.Find(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                settings = preDef?.Settings ?? _config.Preprocess;
            }
            else
            {
                settings = _config.Preprocess;
            }

            using var _ = _preprocessor.RunWithPreThresholdHistogram(rawInput, settings, out var histBins);
            BinaryThresholdHistogramBins = histBins;
        }

        private void RaisePreprocessFftAndHistogramPropertiesChanged()
        {
            OnPropertyChanged(nameof(UseFftFilter));
            OnPropertyChanged(nameof(FftFilterType));
            OnPropertyChanged(nameof(FftWindowType));
            OnPropertyChanged(nameof(FftCutoffLow));
            OnPropertyChanged(nameof(FftCutoffHigh));
            OnPropertyChanged(nameof(FftButterworthOrder));
            OnPropertyChanged(nameof(FftNotchStrength));
            OnPropertyChanged(nameof(FftNormalizeOutput));
            OnPropertyChanged(nameof(IsFftWindowTypeVisible));
            OnPropertyChanged(nameof(IsFftCutoffHighVisible));
            OnPropertyChanged(nameof(IsFftButterworthOrderVisible));
            OnPropertyChanged(nameof(IsFftNotchStrengthVisible));
            OnPropertyChanged(nameof(FftCutoffLowLabel));
            OnPropertyChanged(nameof(BinaryThresholdHistogramBins));
            OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
        }
    }
}
