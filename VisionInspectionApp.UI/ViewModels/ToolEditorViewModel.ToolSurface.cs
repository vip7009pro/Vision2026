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
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.VisionEngine;
namespace VisionInspectionApp.UI.ViewModels
{
    public sealed partial class ToolEditorViewModel : ObservableObject
    {
        public IEnumerable<SurfaceCompareAlgorithm> AvailableSurfaceCompareAlgorithms => Enum.GetValues<SurfaceCompareAlgorithm>();

        public ICommand SurfaceCompare_SetSearchRoiCommand { get; }
        public ICommand SurfaceCompare_SetTemplateRoiCommand { get; }
        public ICommand SurfaceCompare_SetTemplateCommand { get; }
    
        private void SurfaceCompare_SetSearchRoi()
        {
            if (SelectedNode is null || !string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                return;
            ActiveRoiLabel = $"{SelectedNode.RefName} SC";
        }
    
        private void SurfaceCompare_SetTemplateRoi()
        {
            if (SelectedNode is null || !string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                return;
            ActiveRoiLabel = $"{SelectedNode.RefName} SCT";
        }

        private void SurfaceCompare_SetTemplate()
        {
            if (SelectedNode is null || !string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                return;
            var def = SelectedSurfaceCompareDef();
            if (def is null)
                return;

            if (def.TemplateRoi.Width <= 0 || def.TemplateRoi.Height <= 0)
            {
                if (def.InspectRoi.Width > 0 && def.InspectRoi.Height > 0)
                {
                    def.TemplateRoi = def.InspectRoi;
                }
                else
                {
                    StatusBarText = $"Vui lòng thiết lập Template ROI cho {def.Name} trước khi chốt ghi template.";
                    return;
                }
            }

            TrySaveSurfaceCompareTemplateImage(def.Name, def.TemplateRoi);
            RefreshPreviews();
            RaiseToolPropertyPanelsChanged();
            RequestAutoSave();
            StatusBarText = $"Đã chốt ghi template cho {def.Name} thành công ({def.TemplateRoi.Width}x{def.TemplateRoi.Height} px)";
        }
    
        private SurfaceCompareDefinition? SelectedSurfaceCompareDef()
        {
            if (_config is null || SelectedNode is null)
                return null;
            if (!string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                return null;
            return _config.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
        }
    
        public int SurfaceCompare_DiffThreshold
        {
            get => SelectedSurfaceCompareDef()?.DiffThreshold ?? 25;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Clamp(value, 0, 255);
                if (def.DiffThreshold == v)
                    return;
                def.DiffThreshold = v;
                OnPropertyChanged(nameof(SurfaceCompare_DiffThreshold));
                RefreshPreviews();
                RequestAutoSave();
            }
        }
    
        public int SurfaceCompare_MorphKernel
        {
            get => SelectedSurfaceCompareDef()?.MorphKernel ?? 3;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Clamp(value, 1, 99);
                if (v % 2 == 0)
                    v += 1;
                if (def.MorphKernel == v)
                    return;
                def.MorphKernel = v;
                OnPropertyChanged(nameof(SurfaceCompare_MorphKernel));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int SurfaceCompare_EdgeTolerancePx
        {
            get => SelectedSurfaceCompareDef()?.EdgeTolerancePx ?? 0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Max(0, value);
                if (def.EdgeTolerancePx == v)
                    return;
                def.EdgeTolerancePx = v;
                OnPropertyChanged(nameof(SurfaceCompare_EdgeTolerancePx));
                RefreshPreviews();
                RequestAutoSave();
            }
        }
    
        public int SurfaceCompare_MinBlobArea
        {
            get => SelectedSurfaceCompareDef()?.MinBlobArea ?? 0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Max(0, value);
                if (def.MinBlobArea == v)
                    return;
                def.MinBlobArea = v;
                if (def.MaxBlobArea < def.MinBlobArea)
                    def.MaxBlobArea = def.MinBlobArea;
                OnPropertyChanged(nameof(SurfaceCompare_MinBlobArea));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewText));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }
    
        public int SurfaceCompare_MaxBlobArea
        {
            get => SelectedSurfaceCompareDef()?.MaxBlobArea ?? 0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Max(0, value);
                if (v < def.MinBlobArea)
                    v = def.MinBlobArea;
                if (def.MaxBlobArea == v)
                    return;
                def.MaxBlobArea = v;
                OnPropertyChanged(nameof(SurfaceCompare_MaxBlobArea));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewWidth));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewHeight));
                OnPropertyChanged(nameof(SurfaceCompare_MinAreaPreviewText));
                OnPropertyChanged(nameof(SurfaceCompare_MaxAreaPreviewText));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double SurfaceCompare_MinAreaPreviewWidth => CalculateAreaPreviewSide(SurfaceCompare_MinBlobArea);
        public double SurfaceCompare_MinAreaPreviewHeight => CalculateAreaPreviewSide(SurfaceCompare_MinBlobArea);
        public double SurfaceCompare_MaxAreaPreviewWidth => CalculateAreaPreviewSide(SurfaceCompare_MaxBlobArea);
        public double SurfaceCompare_MaxAreaPreviewHeight => CalculateAreaPreviewSide(SurfaceCompare_MaxBlobArea);
        public string SurfaceCompare_MinAreaPreviewText => GetAreaPreviewText("MinA", SurfaceCompare_MinBlobArea);
        public string SurfaceCompare_MaxAreaPreviewText => GetAreaPreviewText("MaxA", SurfaceCompare_MaxBlobArea);

        public static double CalculateAreaPreviewSide(int area) => Math.Clamp(Math.Sqrt(Math.Max(0, area)) * 0.65, 3, 48);

        private static string GetAreaPreviewText(string label, int area)
        {
            var diameter = 2 * Math.Sqrt(Math.Max(0, area) / Math.PI);
            return $"{label} {area:N0} px² ≈ Ø{diameter:0.#} px";
        }
    
        public int SurfaceCompare_MinCount
        {
            get => SelectedSurfaceCompareDef()?.MinCount ?? 0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Max(0, value);
                if (def.MinCount == v)
                    return;
                def.MinCount = v;
                OnPropertyChanged(nameof(SurfaceCompare_MinCount));
                RefreshPreviews();
                RequestAutoSave();
            }
        }
    
        public int SurfaceCompare_MaxCount
        {
            get => SelectedSurfaceCompareDef()?.MaxCount ?? 0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null)
                    return;
                var v = Math.Max(0, value);
                if (def.MaxCount == v)
                    return;
                def.MaxCount = v;
                OnPropertyChanged(nameof(SurfaceCompare_MaxCount));
                RefreshPreviews();
                RequestAutoSave();
            }
        }
    
        public int? SurfaceCompare_LastRunCount
        {
            get
            {
                if (_lastRun is null || SelectedNode is null)
                    return null;
                if (!string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                    return null;
                var r = _lastRun.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                return r is null ? null : r.Count;
            }
        }
    
        public SurfaceCompareAlgorithm SurfaceCompare_Algorithm
        {
            get => SelectedSurfaceCompareDef()?.Algorithm ?? SurfaceCompareAlgorithm.AbsDiff;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                if (def.Algorithm == value) return;
                def.Algorithm = value;
                OnPropertyChanged(nameof(SurfaceCompare_Algorithm));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int SurfaceCompare_SsimWindowSize
        {
            get => SelectedSurfaceCompareDef()?.SsimWindowSize ?? 7;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                var v = Math.Clamp(value, 3, 21);
                if (v % 2 == 0) v += 1;
                if (def.SsimWindowSize == v) return;
                def.SsimWindowSize = v;
                OnPropertyChanged(nameof(SurfaceCompare_SsimWindowSize));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double SurfaceCompare_SsimThreshold
        {
            get => SelectedSurfaceCompareDef()?.SsimThreshold ?? 0.85;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.05, 0.99);
                if (Math.Abs(def.SsimThreshold - v) < 1e-4) return;
                def.SsimThreshold = v;
                OnPropertyChanged(nameof(SurfaceCompare_SsimThreshold));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double SurfaceCompare_GradientWeight
        {
            get => SelectedSurfaceCompareDef()?.GradientWeight ?? 0.5;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                var v = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(def.GradientWeight - v) < 1e-4) return;
                def.GradientWeight = v;
                OnPropertyChanged(nameof(SurfaceCompare_GradientWeight));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool SurfaceCompare_AutoAlign
        {
            get => SelectedSurfaceCompareDef()?.AutoAlign ?? false;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                if (def.AutoAlign == value) return;
                def.AutoAlign = value;
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlign));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public int SurfaceCompare_AutoAlignMaxShiftPx
        {
            get => SelectedSurfaceCompareDef()?.AutoAlignMaxShiftPx ?? 5;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                var v = Math.Clamp(value, 1, 30);
                if (def.AutoAlignMaxShiftPx == v) return;
                def.AutoAlignMaxShiftPx = v;
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlignMaxShiftPx));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double SurfaceCompare_AutoAlignMaxAngleDeg
        {
            get => SelectedSurfaceCompareDef()?.AutoAlignMaxAngleDeg ?? 0.0;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                var v = Math.Round(Math.Clamp(value, 0.0, 15.0), 2);
                if (Math.Abs(def.AutoAlignMaxAngleDeg - v) < 1e-4) return;
                def.AutoAlignMaxAngleDeg = v;
                OnPropertyChanged(nameof(SurfaceCompare_AutoAlignMaxAngleDeg));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool SurfaceCompare_SubPixelAlign
        {
            get => SelectedSurfaceCompareDef()?.SubPixelAlign ?? false;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                if (def.SubPixelAlign == value) return;
                def.SubPixelAlign = value;
                OnPropertyChanged(nameof(SurfaceCompare_SubPixelAlign));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public bool SurfaceCompare_NormalizeLighting
        {
            get => SelectedSurfaceCompareDef()?.NormalizeLighting ?? false;
            set
            {
                var def = SelectedSurfaceCompareDef();
                if (def is null) return;
                if (def.NormalizeLighting == value) return;
                def.NormalizeLighting = value;
                OnPropertyChanged(nameof(SurfaceCompare_NormalizeLighting));
                RefreshPreviews();
                RequestAutoSave();
            }
        }

        public double? SurfaceCompare_LastRunMaxArea
        {
            get
            {
                if (_lastRun is null || SelectedNode is null)
                    return null;
                if (!string.Equals(SelectedNode.Type, "SurfaceCompare", StringComparison.OrdinalIgnoreCase))
                    return null;
                var r = _lastRun.SurfaceCompares.FirstOrDefault(x => string.Equals(x.Name, SelectedNode.RefName, StringComparison.OrdinalIgnoreCase));
                return r is null ? null : r.MaxArea;
            }
        }
    }
}
