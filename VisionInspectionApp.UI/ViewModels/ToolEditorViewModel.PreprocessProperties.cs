using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Application.OQC;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.VisionEngine;

namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public bool UseGray
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.UseGray ?? true;
            }
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.UseGray == value)
                    return;
                s.UseGray = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public bool UseGaussianBlur
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.UseGaussianBlur ?? false;
            }
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.UseGaussianBlur == value)
                    return;
                s.UseGaussianBlur = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public int BlurKernel
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.BlurKernel ?? 3;
            }
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                var v = Math.Clamp(value, 1, 51);
                if (v % 2 == 0) v = v + 1 <= 51 ? v + 1 : v - 1;
                if (s.BlurKernel == v)
                    return;
                s.BlurKernel = v;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public bool UseThreshold
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.UseThreshold ?? false;
            }
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.UseThreshold == value)
                    return;
                s.UseThreshold = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public int ThresholdValue
        {
            get => GetActivePreprocessSettingsForUi()?.ThresholdValue ?? 128;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ThresholdValue == v) return;
                s.ThresholdValue = v;
                if (s.ThresholdHigh < v)
                {
                    s.ThresholdHigh = v;
                    OnPropertyChanged(nameof(ThresholdHigh));
                }
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThresholdLow));
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }
        public IEnumerable<PreprocessThresholdType> AvailableThresholdTypes => Enum.GetValues<PreprocessThresholdType>();
        public PreprocessThresholdType ThresholdType
        {
            get => GetActivePreprocessSettingsForUi()?.ThresholdType ?? PreprocessThresholdType.Binary;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.ThresholdType == value) return;
                s.ThresholdType = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsThresholdBinary));
                OnPropertyChanged(nameof(IsThresholdLocal));
                OnPropertyChanged(nameof(IsThresholdOtsu));
                OnPropertyChanged(nameof(IsThresholdTriangle));
                OnPropertyChanged(nameof(IsThresholdSauvola));
                OnPropertyChanged(nameof(IsThresholdBinaryOrHysteresis));
                OnPropertyChanged(nameof(IsThresholdSingleValue));
                OnPropertyChanged(nameof(IsThresholdAdaptiveLocal));
                OnPropertyChanged(nameof(IsThresholdSauvolaOrWolf));
                OnPropertyChanged(nameof(IsThresholdNiblack));
                OnPropertyChanged(nameof(IsThresholdBradley));
                OnPropertyChanged(nameof(IsThresholdInvertVisible));
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }
        public bool IsThresholdBinary => ThresholdType == PreprocessThresholdType.Binary;
        public bool IsThresholdLocal => ThresholdType == PreprocessThresholdType.Local;
        public bool IsThresholdOtsu => ThresholdType == PreprocessThresholdType.Otsu;
        public bool IsThresholdTriangle => ThresholdType == PreprocessThresholdType.Triangle;
        public bool IsThresholdSauvola => ThresholdType == PreprocessThresholdType.Sauvola;
        public int ThresholdLow
        {
            get => GetActivePreprocessSettingsForUi()?.ThresholdLow ?? 128;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ThresholdLow == v) return;
                s.ThresholdLow = v;
                if (s.ThresholdHigh < v)
                {
                    s.ThresholdHigh = v;
                    OnPropertyChanged(nameof(ThresholdHigh));
                }
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThresholdValue));
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }
        public int ThresholdHigh
        {
            get => GetActivePreprocessSettingsForUi()?.ThresholdHigh ?? 255;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                int v = Math.Clamp(value, 0, 255);
                if (s.ThresholdHigh == v) return;
                s.ThresholdHigh = v;
                if (s.ThresholdLow > v)
                {
                    s.ThresholdLow = v;
                    OnPropertyChanged(nameof(ThresholdLow));
                    OnPropertyChanged(nameof(ThresholdValue));
                }
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }
        public bool InvertBinary
        {
            get => GetActivePreprocessSettingsForUi()?.InvertBinary ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.InvertBinary == value) return;
                s.InvertBinary = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(BinaryThresholdHistogramSummaryText));
            }
        }
        public int MaskWidth
        {
            get => GetActivePreprocessSettingsForUi()?.MaskWidth ?? 11;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.MaskWidth == value) return;
                s.MaskWidth = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public int MaskHeight
        {
            get => GetActivePreprocessSettingsForUi()?.MaskHeight ?? 11;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.MaskHeight == value) return;
                s.MaskHeight = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double LocalOffset
        {
            get => GetActivePreprocessSettingsForUi()?.LocalOffset ?? 10.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.LocalOffset - value) < 1e-6) return;
                s.LocalOffset = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public bool InvertLocal
        {
            get => GetActivePreprocessSettingsForUi()?.InvertLocal ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.InvertLocal == value) return;
                s.InvertLocal = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public bool UseCanny
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.UseCanny ?? false;
            }
    
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.UseCanny == value)
                    return;
                s.UseCanny = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
    
        public int Canny1
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.Canny1 ?? 50;
            }
    
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.Canny1 == value)
                    return;
                s.Canny1 = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
    
        public int Canny2
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.Canny2 ?? 150;
            }
    
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.Canny2 == value)
                    return;
                s.Canny2 = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
    
        public bool UseMorphology
        {
            get
            {
                var s = GetActivePreprocessSettingsForUi();
                return s?.UseMorphology ?? false;
            }
    
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null)
                    return;
                if (s.UseMorphology == value)
                    return;
                s.UseMorphology = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        // --- Sauvola Threshold Parameters ---
        public double SauvolaK
        {
            get => GetActivePreprocessSettingsForUi()?.SauvolaK ?? 0.2;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.SauvolaK - value) < 1e-6) return;
                s.SauvolaK = Math.Clamp(value, 0.01, 1.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double SauvolaR
        {
            get => GetActivePreprocessSettingsForUi()?.SauvolaR ?? 128.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.SauvolaR - value) < 1e-6) return;
                s.SauvolaR = Math.Clamp(value, 1.0, 255.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        // --- Morphology Extended ---
        public IEnumerable<PreprocessMorphShape> AvailableMorphShapes => Enum.GetValues<PreprocessMorphShape>();
        public IEnumerable<PreprocessMorphType> AvailableMorphTypes => Enum.GetValues<PreprocessMorphType>();
        public PreprocessMorphShape MorphShape
        {
            get => GetActivePreprocessSettingsForUi()?.MorphShape ?? PreprocessMorphShape.Rect;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.MorphShape == value) return;
                s.MorphShape = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public PreprocessMorphType MorphType
        {
            get => GetActivePreprocessSettingsForUi()?.MorphType ?? PreprocessMorphType.Close;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.MorphType == value) return;
                s.MorphType = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public int MorphKernelSize
        {
            get => GetActivePreprocessSettingsForUi()?.MorphKernelSize ?? 3;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                var v = Math.Clamp(value, 1, 31);
                if (v % 2 == 0) v += 1;
                if (s.MorphKernelSize == v) return;
                s.MorphKernelSize = v;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public int MorphIterations
        {
            get => GetActivePreprocessSettingsForUi()?.MorphIterations ?? 1;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.MorphIterations == value) return;
                s.MorphIterations = Math.Clamp(value, 1, 10);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        // --- Noise Reduction (Denoising) ---
        public bool UseMedianBlur
        {
            get => GetActivePreprocessSettingsForUi()?.UseMedianBlur ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseMedianBlur == value) return;
                s.UseMedianBlur = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public int MedianKernel
        {
            get => GetActivePreprocessSettingsForUi()?.MedianKernel ?? 3;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                var v = Math.Clamp(value, 3, 31);
                if (v % 2 == 0) v = v + 1 <= 31 ? v + 1 : v - 1;
                if (s.MedianKernel == v) return;
                s.MedianKernel = v;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public bool UseBilateralFilter
        {
            get => GetActivePreprocessSettingsForUi()?.UseBilateralFilter ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseBilateralFilter == value) return;
                s.UseBilateralFilter = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public int BilateralDiameter
        {
            get => GetActivePreprocessSettingsForUi()?.BilateralDiameter ?? 5;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.BilateralDiameter == value) return;
                s.BilateralDiameter = Math.Clamp(value, 1, 15);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double BilateralSigmaColor
        {
            get => GetActivePreprocessSettingsForUi()?.BilateralSigmaColor ?? 50.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.BilateralSigmaColor - value) < 1e-6) return;
                s.BilateralSigmaColor = Math.Clamp(value, 1.0, 150.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double BilateralSigmaSpace
        {
            get => GetActivePreprocessSettingsForUi()?.BilateralSigmaSpace ?? 50.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.BilateralSigmaSpace - value) < 1e-6) return;
                s.BilateralSigmaSpace = Math.Clamp(value, 1.0, 150.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        // --- Edge / Gradient ---
        public IEnumerable<PreprocessGradientType> AvailableGradientTypes => Enum.GetValues<PreprocessGradientType>();
        public PreprocessGradientType GradientType
        {
            get => GetActivePreprocessSettingsForUi()?.GradientType ?? PreprocessGradientType.None;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.GradientType == value) return;
                s.GradientType = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsGradientActive));
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public bool IsGradientActive => GradientType != PreprocessGradientType.None;
        public int GradientKernel
        {
            get => GetActivePreprocessSettingsForUi()?.GradientKernel ?? 3;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                var v = Math.Clamp(value, 1, 7);
                if (v % 2 == 0) v += 1;
                if (s.GradientKernel == v) return;
                s.GradientKernel = v;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double GradientScale
        {
            get => GetActivePreprocessSettingsForUi()?.GradientScale ?? 1.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.GradientScale - value) < 1e-6) return;
                s.GradientScale = Math.Clamp(value, 0.1, 5.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        // --- Color Channel & Intensity / Contrast ---
        public IEnumerable<PreprocessColorChannel> AvailableColorChannels => Enum.GetValues<PreprocessColorChannel>();
        public PreprocessColorChannel ColorChannel
        {
            get => GetActivePreprocessSettingsForUi()?.ColorChannel ?? PreprocessColorChannel.All;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.ColorChannel == value) return;
                s.ColorChannel = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public bool InvertColors
        {
            get => GetActivePreprocessSettingsForUi()?.InvertColors ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.InvertColors == value) return;
                s.InvertColors = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public bool UseAutoContrast
        {
            get => GetActivePreprocessSettingsForUi()?.UseAutoContrast ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseAutoContrast == value) return;
                s.UseAutoContrast = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public bool UseGamma
        {
            get => GetActivePreprocessSettingsForUi()?.UseGamma ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseGamma == value) return;
                s.UseGamma = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public double GammaValue
        {
            get => GetActivePreprocessSettingsForUi()?.GammaValue ?? 1.0;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.GammaValue - value) < 1e-6) return;
                s.GammaValue = Math.Clamp(value, 0.1, 5.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        // --- Auto Edge Mode ---
        public IEnumerable<AutoEdgeMethod> AvailableAutoEdgeMethods => Enum.GetValues<AutoEdgeMethod>();
        public bool UseAutoEdge
        {
            get => GetActivePreprocessSettingsForUi()?.UseAutoEdge ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.UseAutoEdge == value) return;
                s.UseAutoEdge = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePreprocessSummaryText));
            }
        }
        public AutoEdgeMethod AutoEdgeMethod
        {
            get => GetActivePreprocessSettingsForUi()?.AutoEdgeMethod ?? AutoEdgeMethod.Ensemble;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.AutoEdgeMethod == value) return;
                s.AutoEdgeMethod = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public double AutoEdgeMinConfidence
        {
            get => GetActivePreprocessSettingsForUi()?.AutoEdgeMinConfidence ?? 0.6;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || Math.Abs(s.AutoEdgeMinConfidence - value) < 1e-6) return;
                s.AutoEdgeMinConfidence = Math.Clamp(value, 0.1, 1.0);
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public bool AutoEdgeInvert
        {
            get => GetActivePreprocessSettingsForUi()?.AutoEdgeInvert ?? false;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null || s.AutoEdgeInvert == value) return;
                s.AutoEdgeInvert = value;
                SchedulePreprocessPreviewUpdate();
                OnPropertyChanged();
            }
        }
        public IEnumerable<PreprocessMaskColor> AvailablePreprocessMaskColors => Enum.GetValues<PreprocessMaskColor>();
        public PreprocessMaskColor PreprocessMaskColor
        {
            get => GetActivePreprocessSettingsForUi()?.MaskColor ?? PreprocessMaskColor.Black;
            set
            {
                var s = GetActivePreprocessSettingsForUi();
                if (s is null) return;
                if (s.MaskColor == value) return;
                s.MaskColor = value;
                OnPropertyChanged();
                if (SelectedNode is not null && string.Equals(SelectedNode.Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                {
                    RefreshPreprocessMaskOverlayNow();
                    RequestAutoSave();
                    return;
                }
                SchedulePreprocessPreviewUpdate();
                RefreshPreviews();
                RequestAutoSave();
            }
        }

    }
}
