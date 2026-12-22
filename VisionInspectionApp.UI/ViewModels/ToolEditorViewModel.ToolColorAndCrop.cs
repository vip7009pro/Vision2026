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
        public CropDefinition? SelectedCrop => _config?.Crops?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode?.RefName, StringComparison.OrdinalIgnoreCase));
        
        public int Crop_X
        {
            get => SelectedCrop?.CropRoi?.X ?? 0;
            set { if (SelectedCrop?.CropRoi != null && SelectedCrop.CropRoi.X != value) { SelectedCrop.CropRoi.X = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public int Crop_Y
        {
            get => SelectedCrop?.CropRoi?.Y ?? 0;
            set { if (SelectedCrop?.CropRoi != null && SelectedCrop.CropRoi.Y != value) { SelectedCrop.CropRoi.Y = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public int Crop_Width
        {
            get => SelectedCrop?.CropRoi?.Width ?? 100;
            set { if (SelectedCrop?.CropRoi != null && SelectedCrop.CropRoi.Width != value) { SelectedCrop.CropRoi.Width = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public int Crop_Height
        {
            get => SelectedCrop?.CropRoi?.Height ?? 100;
            set { if (SelectedCrop?.CropRoi != null && SelectedCrop.CropRoi.Height != value) { SelectedCrop.CropRoi.Height = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        // ColorDiff Properties
        public ColorDiffDefinition? SelectedColorDiff => _config?.ColorDiffs?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode?.RefName, StringComparison.OrdinalIgnoreCase));
        public bool ColorDiff_UseRefColor
        {
            get => SelectedColorDiff?.UseRefColor ?? true;
            set { if (SelectedColorDiff != null && SelectedColorDiff.UseRefColor != value) { SelectedColorDiff.UseRefColor = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ColorDiff_RefL
        {
            get => SelectedColorDiff?.RefL ?? 0.0;
            set { if (SelectedColorDiff != null && Math.Abs(SelectedColorDiff.RefL - value) > 0.01) { SelectedColorDiff.RefL = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ColorDiff_RefA
        {
            get => SelectedColorDiff?.RefA ?? 0.0;
            set { if (SelectedColorDiff != null && Math.Abs(SelectedColorDiff.RefA - value) > 0.01) { SelectedColorDiff.RefA = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ColorDiff_RefB
        {
            get => SelectedColorDiff?.RefB ?? 0.0;
            set { if (SelectedColorDiff != null && Math.Abs(SelectedColorDiff.RefB - value) > 0.01) { SelectedColorDiff.RefB = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ColorDiff_MaxDeltaE
        {
            get => SelectedColorDiff?.MaxDeltaE ?? 5.0;
            set { if (SelectedColorDiff != null && Math.Abs(SelectedColorDiff.MaxDeltaE - value) > 0.01) { SelectedColorDiff.MaxDeltaE = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        // ImgArithmetic Properties
        public ImgArithmeticDefinition? SelectedImgArithmetic => _config?.ImgArithmetics?.FirstOrDefault(x => string.Equals(x.Name, SelectedNode?.RefName, StringComparison.OrdinalIgnoreCase));
        public ImgArithmeticOp ImgArithmetic_Op
        {
            get => SelectedImgArithmetic?.Op ?? ImgArithmeticOp.ADD;
            set { if (SelectedImgArithmetic != null && SelectedImgArithmetic.Op != value) { SelectedImgArithmetic.Op = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ImgArithmetic_WeightA
        {
            get => SelectedImgArithmetic?.WeightA ?? 0.5;
            set { if (SelectedImgArithmetic != null && Math.Abs(SelectedImgArithmetic.WeightA - value) > 0.01) { SelectedImgArithmetic.WeightA = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ImgArithmetic_WeightB
        {
            get => SelectedImgArithmetic?.WeightB ?? 0.5;
            set { if (SelectedImgArithmetic != null && Math.Abs(SelectedImgArithmetic.WeightB - value) > 0.01) { SelectedImgArithmetic.WeightB = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public double ImgArithmetic_Offset
        {
            get => SelectedImgArithmetic?.Offset ?? 0.0;
            set { if (SelectedImgArithmetic != null && Math.Abs(SelectedImgArithmetic.Offset - value) > 0.01) { SelectedImgArithmetic.Offset = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public ObservableCollection<ImgArithmeticOp> AvailableImgArithmeticOps { get; } = new()
        {
            ImgArithmeticOp.ADD,
            ImgArithmeticOp.SUB,
            ImgArithmeticOp.MIN,
            ImgArithmeticOp.MAX,
            ImgArithmeticOp.BIT_AND,
            ImgArithmeticOp.BIT_OR,
            ImgArithmeticOp.BIT_XOR,
            ImgArithmeticOp.BIT_NOT
        };
        public string ImgArithmetic_ImageSourceRefA
        {
            get => SelectedImgArithmetic?.ImageSourceRefA ?? string.Empty;
            set { if (SelectedImgArithmetic != null && SelectedImgArithmetic.ImageSourceRefA != value) { SelectedImgArithmetic.ImageSourceRefA = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public string ImgArithmetic_ImageSourceRefB
        {
            get => SelectedImgArithmetic?.ImageSourceRefB ?? string.Empty;
            set { if (SelectedImgArithmetic != null && SelectedImgArithmetic.ImageSourceRefB != value) { SelectedImgArithmetic.ImageSourceRefB = value; OnPropertyChanged(); IsDirty = true; RefreshPreviews(); } }
        }
        public ICommand ColorDiff_TeachRefColorCommand { get; }
        private void ColorDiff_TeachRefColor()
        {
            if (_config is null || SelectedColorDiff is null)
            {
                System.Windows.MessageBox.Show("Vui lòng chọn 1 Node ColorDiff trước khi lấy màu mẫu.", "Thông báo", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
            using var rawSnap = GetWorkingImageSnapshotForNode(SelectedNode);
            using var snap = rawSnap ?? new OpenCvSharp.Mat();
            if (snap.Empty())
            {
                System.Windows.MessageBox.Show("Chưa có ảnh đầu vào để lấy mẫu màu. Vui lòng bấm Run Once hoặc nạp ảnh.", "Thông báo", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
            using var inputMat = ResolveToolImageForPreview(snap, SelectedNode!);
            if (inputMat.Empty())
            {
                System.Windows.MessageBox.Show("Không thể lấy ảnh đầu vào cho Node ColorDiff.", "Lỗi", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                return;
            }
            var roi = SelectedColorDiff.InspectRoi;
            if (roi == null || roi.Width <= 0 || roi.Height <= 0)
            {
                roi = new Roi { X = 50, Y = 50, Width = 150, Height = 150 };
                SelectedColorDiff.InspectRoi = roi;
            }
            // Transform ROI according to current Origin match pose on the active image (symmetric with Inspection pipeline)
            var branchOrigin = ResolveOriginDef(SelectedNode != null ? ResolveOwningImageSourceForNode(SelectedNode)?.Name : null) ?? _config.Origin; var originTeach = new OpenCvSharp.Point2d(branchOrigin.WorldPosition.X, branchOrigin.WorldPosition.Y);
            if (originTeach.X == 0 && originTeach.Y == 0 && branchOrigin.TemplateRoi.Width > 0)
            {
                originTeach = new OpenCvSharp.Point2d(branchOrigin.TemplateRoi.X + branchOrigin.TemplateRoi.Width / 2.0, branchOrigin.TemplateRoi.Y + branchOrigin.TemplateRoi.Height / 2.0);
            }
            else if (originTeach.X == 0 && originTeach.Y == 0 && branchOrigin.SearchRoi.Width > 0)
            {
                originTeach = new OpenCvSharp.Point2d(branchOrigin.SearchRoi.X + branchOrigin.SearchRoi.Width / 2.0, branchOrigin.SearchRoi.Y + branchOrigin.SearchRoi.Height / 2.0);
            }
            OpenCvSharp.Point2d originFound = originTeach;
            double angleDeg = 0.0;
            if (_lastRun?.Origin != null && _lastRun.Origin.Pass && (_lastRun.Origin.Position.X != 0 || _lastRun.Origin.Position.Y != 0))
            {
                originFound = new OpenCvSharp.Point2d(_lastRun.Origin.Position.X, _lastRun.Origin.Position.Y);
                angleDeg = _lastRun.Origin.AngleDeg;
            }
            var centerTeach = new OpenCvSharp.Point2d(roi.X + roi.Width / 2.0, roi.Y + roi.Height / 2.0);
            var centerFound = TransformPose(centerTeach, originTeach, originFound, angleDeg);
            var sampleRoi = new Roi
            {
                X = (int)Math.Round(centerFound.X - roi.Width / 2.0),
                Y = (int)Math.Round(centerFound.Y - roi.Height / 2.0),
                Width = roi.Width,
                Height = roi.Height,
                Angle = Math.Round(roi.Angle + angleDeg, 1)
            };
            var (l, a, b) = ColorDiffProcessor.GetMeanLab(inputMat, sampleRoi);
            SelectedColorDiff.RefL = Math.Round(l, 2);
            SelectedColorDiff.RefA = Math.Round(a, 2);
            SelectedColorDiff.RefB = Math.Round(b, 2);
            SelectedColorDiff.UseRefColor = true;
            OnPropertyChanged(nameof(ColorDiff_RefL));
            OnPropertyChanged(nameof(ColorDiff_RefA));
            OnPropertyChanged(nameof(ColorDiff_RefB));
            OnPropertyChanged(nameof(ColorDiff_UseRefColor));
            IsDirty = true;
            RefreshPreviews();
            System.Windows.MessageBox.Show($"Đã lấy màu mẫu thành công từ vùng ROI!\r\n\r\nCIELab Ref Values:\r\nL = {l:F2}\r\na = {a:F2}\r\nb = {b:F2}", "Lấy Mẫu Màu Thành Công", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }

    }
}
