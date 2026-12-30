using System;
using System.Collections.Generic;
using System.Windows.Input;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel
    {
        public ICommand ResetPreprocessSettingsCommand { get; private set; } = null!;

        public IEnumerable<PreprocessSharpenMethod> AvailableSharpenMethods => Enum.GetValues<PreprocessSharpenMethod>();

        // --- Illumination visibility helpers ---
        public bool IsIlluminationClaheVisible => IlluminationCorrection == IlluminationCorrectionPreset.Clahe;

        public bool IsIlluminationKernelVisible =>
            IlluminationCorrection != IlluminationCorrectionPreset.None &&
            IlluminationCorrection != IlluminationCorrectionPreset.Clahe;

        // --- Threshold visibility helpers ---
        public bool IsThresholdBinaryOrHysteresis =>
            ThresholdType == PreprocessThresholdType.Binary ||
            ThresholdType == PreprocessThresholdType.Hysteresis;

        public bool IsThresholdSingleValue =>
            ThresholdType == PreprocessThresholdType.Truncate ||
            ThresholdType == PreprocessThresholdType.ToZero ||
            ThresholdType == PreprocessThresholdType.ToZeroInv;

        public bool IsThresholdAdaptiveLocal =>
            ThresholdType == PreprocessThresholdType.Local ||
            ThresholdType == PreprocessThresholdType.AdaptiveMean;

        public bool IsThresholdSauvolaOrWolf =>
            ThresholdType == PreprocessThresholdType.Sauvola ||
            ThresholdType == PreprocessThresholdType.Wolf;

        public bool IsThresholdNiblack => ThresholdType == PreprocessThresholdType.Niblack;

        public bool IsThresholdBradley => ThresholdType == PreprocessThresholdType.Bradley;

        public bool IsThresholdInvertVisible =>
            ThresholdType != PreprocessThresholdType.Truncate &&
            ThresholdType != PreprocessThresholdType.ToZero &&
            ThresholdType != PreprocessThresholdType.ToZeroInv;

        // --- Sharpen visibility helper ---
        public bool IsSharpenUnsharpMask => SharpenMethod == PreprocessSharpenMethod.UnsharpMask;

        // --- Tóm tắt nhanh các bộ lọc đang bật ---
        public string ActivePreprocessSummaryText
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return "Chưa chọn cấu hình";

                var parts = new List<string>();
                if (s.UseColorRangeFilter) parts.Add("HSV Filter");
                if (s.ColorChannel != PreprocessColorChannel.All) parts.Add(s.ColorChannel.ToString());
                if (s.UseGray) parts.Add("Gray");
                if (s.InvertColors) parts.Add("Invert");
                if (s.UseBrightnessContrast) parts.Add("Bright/Contrast");
                if (s.UseIntensityLevels) parts.Add("Levels");
                if (s.UseAutoContrast) parts.Add("AutoContrast");
                if (s.UseContrastStretch) parts.Add("Stretch");
                if (s.UseHistogramEqualization) parts.Add("HistEq");
                if (s.UseGamma) parts.Add($"Gamma({s.GammaValue:0.##})");
                if (s.UseSigmoidContrast) parts.Add("Sigmoid");
                if (s.IlluminationCorrection != IlluminationCorrectionPreset.None) parts.Add(s.IlluminationCorrection.ToString());
                if (s.UseGaussianBlur) parts.Add("Gaussian");
                if (s.UseMedianBlur) parts.Add("Median");
                if (s.UseBoxBlur) parts.Add("BoxBlur");
                if (s.UseBilateralFilter) parts.Add("Bilateral");
                if (s.UseGuidedFilter) parts.Add("Guided");
                if (s.UseNlMeansDenoise) parts.Add("NLMeans");
                if (s.UseSharpen) parts.Add(s.SharpenMethod.ToString());
                if (s.UseDoG) parts.Add("DoG");
                if (s.UseGaborFilter) parts.Add($"Gabor({s.GaborThetaDeg:0}°)");
                if (s.UseFftFilter) parts.Add($"FFT:{s.FftFilterType}");
                if (s.GradientType != PreprocessGradientType.None) parts.Add(s.GradientType.ToString());
                if (s.UseAutoEdge) parts.Add("AutoEdge");
                if (s.UseThreshold) parts.Add($"Thresh:{s.ThresholdType}");
                if (s.UseCanny) parts.Add(s.UseAutoCanny ? "AutoCanny" : "Canny");
                if (s.UseMorphology) parts.Add($"Morph:{s.MorphType}");
                if (s.UseFillHoles) parts.Add("FillHoles");
                if (s.UseAreaFilter) parts.Add("AreaFilter");

                return parts.Count == 0 ? "Không lọc (Ảnh gốc)" : string.Join(" • ", parts);
            }
        }

        // --- Brightness & Contrast ---
        public bool UseBrightnessContrast
        {
            get => GetActivePreprocessSettingsForUi()?.UseBrightnessContrast ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseBrightnessContrast == value) return;
                s.UseBrightnessContrast = value;
                NotifyPreprocessPropertyChanged(nameof(UseBrightnessContrast));
            }
        }

        public double ContrastAlpha
        {
            get => GetActivePreprocessSettingsForUi()?.ContrastAlpha ?? 1.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.1, 5.0);
                if (Math.Abs(s.ContrastAlpha - v) < 1e-6) return;
                s.ContrastAlpha = v;
                NotifyPreprocessPropertyChanged(nameof(ContrastAlpha));
            }
        }

        public double BrightnessBeta
        {
            get => GetActivePreprocessSettingsForUi()?.BrightnessBeta ?? 0.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, -255.0, 255.0);
                if (Math.Abs(s.BrightnessBeta - v) < 1e-6) return;
                s.BrightnessBeta = v;
                NotifyPreprocessPropertyChanged(nameof(BrightnessBeta));
            }
        }

        // --- Intensity Levels (Black / White Point) ---
        public bool UseIntensityLevels
        {
            get => GetActivePreprocessSettingsForUi()?.UseIntensityLevels ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseIntensityLevels == value) return;
                s.UseIntensityLevels = value;
                NotifyPreprocessPropertyChanged(nameof(UseIntensityLevels));
            }
        }

        public int LevelsBlackPoint
        {
            get => GetActivePreprocessSettingsForUi()?.LevelsBlackPoint ?? 0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 254);
                if (s.LevelsBlackPoint == v) return;
                s.LevelsBlackPoint = v;
                if (s.LevelsWhitePoint <= v)
                {
                    s.LevelsWhitePoint = Math.Min(255, v + 1);
                    OnPropertyChanged(nameof(LevelsWhitePoint));
                }
                NotifyPreprocessPropertyChanged(nameof(LevelsBlackPoint));
            }
        }

        public int LevelsWhitePoint
        {
            get => GetActivePreprocessSettingsForUi()?.LevelsWhitePoint ?? 255;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 1, 255);
                if (s.LevelsWhitePoint == v) return;
                s.LevelsWhitePoint = v;
                if (s.LevelsBlackPoint >= v)
                {
                    s.LevelsBlackPoint = Math.Max(0, v - 1);
                    OnPropertyChanged(nameof(LevelsBlackPoint));
                }
                NotifyPreprocessPropertyChanged(nameof(LevelsWhitePoint));
            }
        }

        // --- Histogram Equalization / Percentile Contrast Stretch / Sigmoid ---
        public bool UseHistogramEqualization
        {
            get => GetActivePreprocessSettingsForUi()?.UseHistogramEqualization ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseHistogramEqualization == value) return;
                s.UseHistogramEqualization = value;
                NotifyPreprocessPropertyChanged(nameof(UseHistogramEqualization));
            }
        }

        public bool UseContrastStretch
        {
            get => GetActivePreprocessSettingsForUi()?.UseContrastStretch ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseContrastStretch == value) return;
                s.UseContrastStretch = value;
                NotifyPreprocessPropertyChanged(nameof(UseContrastStretch));
            }
        }

        public double ContrastLowPercentile
        {
            get => GetActivePreprocessSettingsForUi()?.ContrastLowPercentile ?? 1.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.0, 49.0);
                if (Math.Abs(s.ContrastLowPercentile - v) < 1e-6) return;
                s.ContrastLowPercentile = v;
                NotifyPreprocessPropertyChanged(nameof(ContrastLowPercentile));
            }
        }

        public double ContrastHighPercentile
        {
            get => GetActivePreprocessSettingsForUi()?.ContrastHighPercentile ?? 99.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 51.0, 100.0);
                if (Math.Abs(s.ContrastHighPercentile - v) < 1e-6) return;
                s.ContrastHighPercentile = v;
                NotifyPreprocessPropertyChanged(nameof(ContrastHighPercentile));
            }
        }

        public bool UseSigmoidContrast
        {
            get => GetActivePreprocessSettingsForUi()?.UseSigmoidContrast ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseSigmoidContrast == value) return;
                s.UseSigmoidContrast = value;
                NotifyPreprocessPropertyChanged(nameof(UseSigmoidContrast));
            }
        }

        public double SigmoidGain
        {
            get => GetActivePreprocessSettingsForUi()?.SigmoidGain ?? 5.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.5, 20.0);
                if (Math.Abs(s.SigmoidGain - v) < 1e-6) return;
                s.SigmoidGain = v;
                NotifyPreprocessPropertyChanged(nameof(SigmoidGain));
            }
        }

        public double SigmoidCutoff
        {
            get => GetActivePreprocessSettingsForUi()?.SigmoidCutoff ?? 0.5;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.05, 0.95);
                if (Math.Abs(s.SigmoidCutoff - v) < 1e-6) return;
                s.SigmoidCutoff = v;
                NotifyPreprocessPropertyChanged(nameof(SigmoidCutoff));
            }
        }

        // --- HSV Color Range Filter ---
        public bool UseColorRangeFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseColorRangeFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseColorRangeFilter == value) return;
                s.UseColorRangeFilter = value;
                NotifyPreprocessPropertyChanged(nameof(UseColorRangeFilter));
            }
        }

        public int ColorRangeHueMin
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeHueMin ?? 0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 179);
                if (s.ColorRangeHueMin == v) return;
                s.ColorRangeHueMin = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeHueMin));
            }
        }

        public int ColorRangeHueMax
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeHueMax ?? 179;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 179);
                if (s.ColorRangeHueMax == v) return;
                s.ColorRangeHueMax = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeHueMax));
            }
        }

        public int ColorRangeSatMin
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeSatMin ?? 40;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ColorRangeSatMin == v) return;
                s.ColorRangeSatMin = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeSatMin));
            }
        }

        public int ColorRangeSatMax
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeSatMax ?? 255;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ColorRangeSatMax == v) return;
                s.ColorRangeSatMax = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeSatMax));
            }
        }

        public int ColorRangeValMin
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeValMin ?? 40;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ColorRangeValMin == v) return;
                s.ColorRangeValMin = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeValMin));
            }
        }

        public int ColorRangeValMax
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeValMax ?? 255;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ColorRangeValMax == v) return;
                s.ColorRangeValMax = v;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeValMax));
            }
        }

        public bool ColorRangeInvert
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeInvert ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.ColorRangeInvert == value) return;
                s.ColorRangeInvert = value;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeInvert));
            }
        }

        public bool ColorRangeOutputBinary
        {
            get => GetActivePreprocessSettingsForUi()?.ColorRangeOutputBinary ?? true;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.ColorRangeOutputBinary == value) return;
                s.ColorRangeOutputBinary = value;
                NotifyPreprocessPropertyChanged(nameof(ColorRangeOutputBinary));
            }
        }

        // --- Denoising bổ sung ---
        public bool UseBoxBlur
        {
            get => GetActivePreprocessSettingsForUi()?.UseBoxBlur ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseBoxBlur == value) return;
                s.UseBoxBlur = value;
                NotifyPreprocessPropertyChanged(nameof(UseBoxBlur));
            }
        }

        public int BoxKernel
        {
            get => GetActivePreprocessSettingsForUi()?.BoxKernel ?? 3;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 3, 51);
                if (v % 2 == 0) v = v + 1 <= 51 ? v + 1 : v - 1;
                if (s.BoxKernel == v) return;
                s.BoxKernel = v;
                NotifyPreprocessPropertyChanged(nameof(BoxKernel));
            }
        }

        public bool UseGuidedFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseGuidedFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseGuidedFilter == value) return;
                s.UseGuidedFilter = value;
                NotifyPreprocessPropertyChanged(nameof(UseGuidedFilter));
            }
        }

        public int GuidedRadius
        {
            get => GetActivePreprocessSettingsForUi()?.GuidedRadius ?? 4;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 1, 30);
                if (s.GuidedRadius == v) return;
                s.GuidedRadius = v;
                NotifyPreprocessPropertyChanged(nameof(GuidedRadius));
            }
        }

        public double GuidedEps
        {
            get => GetActivePreprocessSettingsForUi()?.GuidedEps ?? 100.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 1.0, 10000.0);
                if (Math.Abs(s.GuidedEps - v) < 1e-6) return;
                s.GuidedEps = v;
                NotifyPreprocessPropertyChanged(nameof(GuidedEps));
            }
        }

        public bool UseNlMeansDenoise
        {
            get => GetActivePreprocessSettingsForUi()?.UseNlMeansDenoise ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseNlMeansDenoise == value) return;
                s.UseNlMeansDenoise = value;
                NotifyPreprocessPropertyChanged(nameof(UseNlMeansDenoise));
            }
        }

        public double NlMeansH
        {
            get => GetActivePreprocessSettingsForUi()?.NlMeansH ?? 7.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 1.0, 30.0);
                if (Math.Abs(s.NlMeansH - v) < 1e-6) return;
                s.NlMeansH = v;
                NotifyPreprocessPropertyChanged(nameof(NlMeansH));
            }
        }

        public int NlMeansTemplateWindow
        {
            get => GetActivePreprocessSettingsForUi()?.NlMeansTemplateWindow ?? 7;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 3, 11);
                if (v % 2 == 0) v = v + 1 <= 11 ? v + 1 : v - 1;
                if (s.NlMeansTemplateWindow == v) return;
                s.NlMeansTemplateWindow = v;
                NotifyPreprocessPropertyChanged(nameof(NlMeansTemplateWindow));
            }
        }

        public int NlMeansSearchWindow
        {
            get => GetActivePreprocessSettingsForUi()?.NlMeansSearchWindow ?? 21;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 7, 31);
                if (v % 2 == 0) v = v + 1 <= 31 ? v + 1 : v - 1;
                if (s.NlMeansSearchWindow == v) return;
                s.NlMeansSearchWindow = v;
                NotifyPreprocessPropertyChanged(nameof(NlMeansSearchWindow));
            }
        }

        // --- Sharpen / DoG / Gabor ---
        public bool UseSharpen
        {
            get => GetActivePreprocessSettingsForUi()?.UseSharpen ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseSharpen == value) return;
                s.UseSharpen = value;
                NotifyPreprocessPropertyChanged(nameof(UseSharpen));
            }
        }

        public PreprocessSharpenMethod SharpenMethod
        {
            get => GetActivePreprocessSettingsForUi()?.SharpenMethod ?? PreprocessSharpenMethod.UnsharpMask;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.SharpenMethod == value) return;
                s.SharpenMethod = value;
                NotifyPreprocessPropertyChanged(nameof(SharpenMethod));
                OnPropertyChanged(nameof(IsSharpenUnsharpMask));
            }
        }

        public double SharpenAmount
        {
            get => GetActivePreprocessSettingsForUi()?.SharpenAmount ?? 1.5;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.1, 5.0);
                if (Math.Abs(s.SharpenAmount - v) < 1e-6) return;
                s.SharpenAmount = v;
                NotifyPreprocessPropertyChanged(nameof(SharpenAmount));
            }
        }

        public int SharpenRadius
        {
            get => GetActivePreprocessSettingsForUi()?.SharpenRadius ?? 3;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 3, 31);
                if (v % 2 == 0) v = v + 1 <= 31 ? v + 1 : v - 1;
                if (s.SharpenRadius == v) return;
                s.SharpenRadius = v;
                NotifyPreprocessPropertyChanged(nameof(SharpenRadius));
            }
        }

        public int SharpenThreshold
        {
            get => GetActivePreprocessSettingsForUi()?.SharpenThreshold ?? 0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 100);
                if (s.SharpenThreshold == v) return;
                s.SharpenThreshold = v;
                NotifyPreprocessPropertyChanged(nameof(SharpenThreshold));
            }
        }

        public bool UseDoG
        {
            get => GetActivePreprocessSettingsForUi()?.UseDoG ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseDoG == value) return;
                s.UseDoG = value;
                NotifyPreprocessPropertyChanged(nameof(UseDoG));
            }
        }

        public double DoGSigma1
        {
            get => GetActivePreprocessSettingsForUi()?.DoGSigma1 ?? 1.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.3, 15.0);
                if (Math.Abs(s.DoGSigma1 - v) < 1e-6) return;
                s.DoGSigma1 = v;
                NotifyPreprocessPropertyChanged(nameof(DoGSigma1));
            }
        }

        public double DoGSigma2
        {
            get => GetActivePreprocessSettingsForUi()?.DoGSigma2 ?? 3.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.5, 30.0);
                if (Math.Abs(s.DoGSigma2 - v) < 1e-6) return;
                s.DoGSigma2 = v;
                NotifyPreprocessPropertyChanged(nameof(DoGSigma2));
            }
        }

        public bool DoGNormalize
        {
            get => GetActivePreprocessSettingsForUi()?.DoGNormalize ?? true;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.DoGNormalize == value) return;
                s.DoGNormalize = value;
                NotifyPreprocessPropertyChanged(nameof(DoGNormalize));
            }
        }

        public bool UseGaborFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseGaborFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseGaborFilter == value) return;
                s.UseGaborFilter = value;
                NotifyPreprocessPropertyChanged(nameof(UseGaborFilter));
            }
        }

        public int GaborKernelSize
        {
            get => GetActivePreprocessSettingsForUi()?.GaborKernelSize ?? 11;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 3, 51);
                if (v % 2 == 0) v = v + 1 <= 51 ? v + 1 : v - 1;
                if (s.GaborKernelSize == v) return;
                s.GaborKernelSize = v;
                NotifyPreprocessPropertyChanged(nameof(GaborKernelSize));
            }
        }

        public double GaborSigma
        {
            get => GetActivePreprocessSettingsForUi()?.GaborSigma ?? 3.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.5, 20.0);
                if (Math.Abs(s.GaborSigma - v) < 1e-6) return;
                s.GaborSigma = v;
                NotifyPreprocessPropertyChanged(nameof(GaborSigma));
            }
        }

        public double GaborThetaDeg
        {
            get => GetActivePreprocessSettingsForUi()?.GaborThetaDeg ?? 0.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.0, 180.0);
                if (Math.Abs(s.GaborThetaDeg - v) < 1e-6) return;
                s.GaborThetaDeg = v;
                NotifyPreprocessPropertyChanged(nameof(GaborThetaDeg));
            }
        }

        public double GaborLambda
        {
            get => GetActivePreprocessSettingsForUi()?.GaborLambda ?? 8.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 2.0, 50.0);
                if (Math.Abs(s.GaborLambda - v) < 1e-6) return;
                s.GaborLambda = v;
                NotifyPreprocessPropertyChanged(nameof(GaborLambda));
            }
        }

        public double GaborGamma
        {
            get => GetActivePreprocessSettingsForUi()?.GaborGamma ?? 0.5;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.1, 2.0);
                if (Math.Abs(s.GaborGamma - v) < 1e-6) return;
                s.GaborGamma = v;
                NotifyPreprocessPropertyChanged(nameof(GaborGamma));
            }
        }

        // --- Auto Canny & Threshold bổ sung & Post-Binary Cleanup ---
        public bool UseAutoCanny
        {
            get => GetActivePreprocessSettingsForUi()?.UseAutoCanny ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseAutoCanny == value) return;
                s.UseAutoCanny = value;
                NotifyPreprocessPropertyChanged(nameof(UseAutoCanny));
            }
        }

        public double AutoCannySigma
        {
            get => GetActivePreprocessSettingsForUi()?.AutoCannySigma ?? 0.33;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 0.05, 0.95);
                if (Math.Abs(s.AutoCannySigma - v) < 1e-6) return;
                s.AutoCannySigma = v;
                NotifyPreprocessPropertyChanged(nameof(AutoCannySigma));
            }
        }

        public double NiblackK
        {
            get => GetActivePreprocessSettingsForUi()?.NiblackK ?? -0.2;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, -1.0, 1.0);
                if (Math.Abs(s.NiblackK - v) < 1e-6) return;
                s.NiblackK = v;
                NotifyPreprocessPropertyChanged(nameof(NiblackK));
            }
        }

        public double BradleyT
        {
            get => GetActivePreprocessSettingsForUi()?.BradleyT ?? 15.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                double v = Math.Clamp(value, 1.0, 60.0);
                if (Math.Abs(s.BradleyT - v) < 1e-6) return;
                s.BradleyT = v;
                NotifyPreprocessPropertyChanged(nameof(BradleyT));
            }
        }

        public bool UseFillHoles
        {
            get => GetActivePreprocessSettingsForUi()?.UseFillHoles ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseFillHoles == value) return;
                s.UseFillHoles = value;
                NotifyPreprocessPropertyChanged(nameof(UseFillHoles));
            }
        }

        public bool UseAreaFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseAreaFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseAreaFilter == value) return;
                s.UseAreaFilter = value;
                NotifyPreprocessPropertyChanged(nameof(UseAreaFilter));
            }
        }

        public int AreaFilterMinPx
        {
            get => GetActivePreprocessSettingsForUi()?.AreaFilterMinPx ?? 20;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 100000);
                if (s.AreaFilterMinPx == v) return;
                s.AreaFilterMinPx = v;
                NotifyPreprocessPropertyChanged(nameof(AreaFilterMinPx));
            }
        }

        public int AreaFilterMaxPx
        {
            get => GetActivePreprocessSettingsForUi()?.AreaFilterMaxPx ?? 0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 500000);
                if (s.AreaFilterMaxPx == v) return;
                s.AreaFilterMaxPx = v;
                NotifyPreprocessPropertyChanged(nameof(AreaFilterMaxPx));
            }
        }

        private void NotifyPreprocessPropertyChanged(string propertyName)
        {
            SchedulePreprocessPreviewUpdate();
            OnPropertyChanged(propertyName);
            OnPropertyChanged(nameof(ActivePreprocessSummaryText));
        }

        public void ResetActivePreprocessSettings()
        {
            var s = GetActivePreprocessSettingsForUi();
            if (s is null) return;

            PreprocessAutoTuner.ApplySettings(s, new PreprocessSettings());
            RaiseAllPreprocessPropertiesChanged();
            SchedulePreprocessPreviewUpdate();
            RequestAutoSave();
        }

        public void RaiseAllPreprocessPropertiesChanged()
        {
            OnPropertyChanged(nameof(PreprocessRois));
            OnPropertyChanged(nameof(PreprocessMaskColor));
            OnPropertyChanged(nameof(UseGray));
            OnPropertyChanged(nameof(IlluminationCorrection));
            OnPropertyChanged(nameof(IlluminationKernel));
            OnPropertyChanged(nameof(ClaheClipLimit));
            OnPropertyChanged(nameof(ClaheTileGrid));
            OnPropertyChanged(nameof(UseGaussianBlur));
            OnPropertyChanged(nameof(BlurKernel));
            OnPropertyChanged(nameof(UseThreshold));
            OnPropertyChanged(nameof(ThresholdType));
            OnPropertyChanged(nameof(ThresholdValue));
            OnPropertyChanged(nameof(ThresholdLow));
            OnPropertyChanged(nameof(ThresholdHigh));
            OnPropertyChanged(nameof(InvertBinary));
            OnPropertyChanged(nameof(IsThresholdBinary));
            OnPropertyChanged(nameof(IsThresholdLocal));
            OnPropertyChanged(nameof(IsThresholdOtsu));
            OnPropertyChanged(nameof(IsThresholdTriangle));
            OnPropertyChanged(nameof(IsThresholdSauvola));
            OnPropertyChanged(nameof(MaskWidth));
            OnPropertyChanged(nameof(MaskHeight));
            OnPropertyChanged(nameof(LocalOffset));
            OnPropertyChanged(nameof(InvertLocal));
            OnPropertyChanged(nameof(SauvolaK));
            OnPropertyChanged(nameof(SauvolaR));
            OnPropertyChanged(nameof(UseCanny));
            OnPropertyChanged(nameof(Canny1));
            OnPropertyChanged(nameof(Canny2));
            OnPropertyChanged(nameof(UseMorphology));
            OnPropertyChanged(nameof(MorphShape));
            OnPropertyChanged(nameof(MorphType));
            OnPropertyChanged(nameof(MorphKernelSize));
            OnPropertyChanged(nameof(MorphIterations));
            OnPropertyChanged(nameof(UseMedianBlur));
            OnPropertyChanged(nameof(MedianKernel));
            OnPropertyChanged(nameof(UseBilateralFilter));
            OnPropertyChanged(nameof(BilateralDiameter));
            OnPropertyChanged(nameof(BilateralSigmaColor));
            OnPropertyChanged(nameof(BilateralSigmaSpace));
            OnPropertyChanged(nameof(GradientType));
            OnPropertyChanged(nameof(GradientKernel));
            OnPropertyChanged(nameof(GradientScale));
            OnPropertyChanged(nameof(IsGradientActive));
            OnPropertyChanged(nameof(ColorChannel));
            OnPropertyChanged(nameof(InvertColors));
            OnPropertyChanged(nameof(UseAutoContrast));
            OnPropertyChanged(nameof(UseGamma));
            OnPropertyChanged(nameof(GammaValue));
            OnPropertyChanged(nameof(UseAutoEdge));
            OnPropertyChanged(nameof(AutoEdgeMethod));
            OnPropertyChanged(nameof(AutoEdgeMinConfidence));
            OnPropertyChanged(nameof(AutoEdgeInvert));
            RaisePreprocessFilterPropertiesChanged();
        }

        private void RaisePreprocessFilterPropertiesChanged()
        {
            OnPropertyChanged(nameof(IsIlluminationClaheVisible));
            OnPropertyChanged(nameof(IsIlluminationKernelVisible));
            OnPropertyChanged(nameof(IsThresholdBinaryOrHysteresis));
            OnPropertyChanged(nameof(IsThresholdSingleValue));
            OnPropertyChanged(nameof(IsThresholdAdaptiveLocal));
            OnPropertyChanged(nameof(IsThresholdSauvolaOrWolf));
            OnPropertyChanged(nameof(IsThresholdNiblack));
            OnPropertyChanged(nameof(IsThresholdBradley));
            OnPropertyChanged(nameof(IsThresholdInvertVisible));
            OnPropertyChanged(nameof(IsSharpenUnsharpMask));
            OnPropertyChanged(nameof(ActivePreprocessSummaryText));

            OnPropertyChanged(nameof(UseBrightnessContrast));
            OnPropertyChanged(nameof(ContrastAlpha));
            OnPropertyChanged(nameof(BrightnessBeta));
            OnPropertyChanged(nameof(UseIntensityLevels));
            OnPropertyChanged(nameof(LevelsBlackPoint));
            OnPropertyChanged(nameof(LevelsWhitePoint));
            OnPropertyChanged(nameof(UseHistogramEqualization));
            OnPropertyChanged(nameof(UseContrastStretch));
            OnPropertyChanged(nameof(ContrastLowPercentile));
            OnPropertyChanged(nameof(ContrastHighPercentile));
            OnPropertyChanged(nameof(UseSigmoidContrast));
            OnPropertyChanged(nameof(SigmoidGain));
            OnPropertyChanged(nameof(SigmoidCutoff));

            OnPropertyChanged(nameof(UseColorRangeFilter));
            OnPropertyChanged(nameof(ColorRangeHueMin));
            OnPropertyChanged(nameof(ColorRangeHueMax));
            OnPropertyChanged(nameof(ColorRangeSatMin));
            OnPropertyChanged(nameof(ColorRangeSatMax));
            OnPropertyChanged(nameof(ColorRangeValMin));
            OnPropertyChanged(nameof(ColorRangeValMax));
            OnPropertyChanged(nameof(ColorRangeInvert));
            OnPropertyChanged(nameof(ColorRangeOutputBinary));

            OnPropertyChanged(nameof(UseBoxBlur));
            OnPropertyChanged(nameof(BoxKernel));
            OnPropertyChanged(nameof(UseGuidedFilter));
            OnPropertyChanged(nameof(GuidedRadius));
            OnPropertyChanged(nameof(GuidedEps));
            OnPropertyChanged(nameof(UseNlMeansDenoise));
            OnPropertyChanged(nameof(NlMeansH));
            OnPropertyChanged(nameof(NlMeansTemplateWindow));
            OnPropertyChanged(nameof(NlMeansSearchWindow));

            OnPropertyChanged(nameof(UseSharpen));
            OnPropertyChanged(nameof(SharpenMethod));
            OnPropertyChanged(nameof(SharpenAmount));
            OnPropertyChanged(nameof(SharpenRadius));
            OnPropertyChanged(nameof(SharpenThreshold));
            OnPropertyChanged(nameof(UseDoG));
            OnPropertyChanged(nameof(DoGSigma1));
            OnPropertyChanged(nameof(DoGSigma2));
            OnPropertyChanged(nameof(DoGNormalize));
            OnPropertyChanged(nameof(UseGaborFilter));
            OnPropertyChanged(nameof(GaborKernelSize));
            OnPropertyChanged(nameof(GaborSigma));
            OnPropertyChanged(nameof(GaborThetaDeg));
            OnPropertyChanged(nameof(GaborLambda));
            OnPropertyChanged(nameof(GaborGamma));

            OnPropertyChanged(nameof(UseAutoCanny));
            OnPropertyChanged(nameof(AutoCannySigma));
            OnPropertyChanged(nameof(NiblackK));
            OnPropertyChanged(nameof(BradleyT));
            OnPropertyChanged(nameof(UseFillHoles));
            OnPropertyChanged(nameof(UseAreaFilter));
            OnPropertyChanged(nameof(AreaFilterMinPx));
            OnPropertyChanged(nameof(AreaFilterMaxPx));
            RaisePreprocessFftAndHistogramPropertiesChanged();
        }
    }
}
