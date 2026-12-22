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
    public enum NodeExecutionStatus
    {
        None = 0, // Chưa có kết quả (Xám)
        Ok = 1,   // Kết quả OK (Xanh lá)
        Ng = 2    // Kết quả NG (Đỏ)
    }

    public sealed partial class ToolGraphNodeViewModel : ObservableObject
    {
        public const double DefaultNodeWidth = 180.0;
        public const double CardBorderVerticalOverhead = 4.0; // BorderThickness="2" trên + dưới
        public const double HeaderRowHeight = 28.0;
        public const double MetaRowHeight = 22.0;
        public const double PortsTopPadding = 4.0;
        public const double PortsBottomPadding = 4.0;
        public const double PortItemHeight = 22.0;
        public const double StatusBarHeight = 14.0;
        public const double PortAnchorOverhang = 0.0;
        public const double PortAreaTopOffset = 2.0 + HeaderRowHeight + MetaRowHeight + PortsTopPadding;

        [ObservableProperty]
        private int? _executionTimeMs;

        partial void OnExecutionTimeMsChanged(int? value)
        {
            OnPropertyChanged(nameof(HasExecutionTime));
            OnPropertyChanged(nameof(ExecutionTimeText));
        }

        public bool HasExecutionTime => ExecutionTimeMs.HasValue;
        public string ExecutionTimeText => ExecutionTimeMs.HasValue ? $"{ExecutionTimeMs.Value} ms" : string.Empty;

        [ObservableProperty]
        private NodeExecutionStatus _executionStatus = NodeExecutionStatus.None;

        partial void OnExecutionStatusChanged(NodeExecutionStatus value)
        {
            OnPropertyChanged(nameof(ExecutionStatusText));
        }

        public string ExecutionStatusText => ExecutionStatus switch
        {
            NodeExecutionStatus.Ok => "OK",
            NodeExecutionStatus.Ng => "NG",
            _ => string.Empty
        };

        [ObservableProperty]
        private string _id = string.Empty;
        [ObservableProperty]
        private string _type = string.Empty;
        partial void OnTypeChanged(string value)
        {
            RebuildPorts();
            OnPropertyChanged(nameof(NodeHeight));
        }
    
        [ObservableProperty]
        private string _refName = string.Empty;
        [ObservableProperty]
        private double _x;
        [ObservableProperty]
        private double _y;
        [ObservableProperty]
        private int _inputCount = 1;
        [ObservableProperty]
        private bool _isSelected;
        partial void OnInputCountChanged(int value)
        {
            RebuildPorts();
            OnPropertyChanged(nameof(NodeHeight));
        }

        [ObservableProperty]
        private string _branchId = string.Empty;

        [ObservableProperty]
        private string _branchBadgeText = string.Empty;

        [ObservableProperty]
        private string _branchAccentHex = "#3B82F6";

        [ObservableProperty]
        private bool _showBranchBadge;

        [ObservableProperty]
        private bool _isVisibleInBranchFilter = true;

        [ObservableProperty]
        private bool _hasCrossCameraWarning;

        [ObservableProperty]
        private string _crossCameraWarningText = string.Empty;
    
        public ObservableCollection<NodePortViewModel> InPorts { get; } = new();
        public ObservableCollection<NodePortViewModel> OutPorts { get; } = new();
    
        public double NodeHeight
        {
            get
            {
                var portCount = Math.Max(1, Math.Max(InPorts.Count, OutPorts.Count));
                return CardBorderVerticalOverhead
                    + HeaderRowHeight
                    + MetaRowHeight
                    + PortsTopPadding
                    + portCount * PortItemHeight
                    + PortsBottomPadding
                    + StatusBarHeight;
            }
        }
    
        public int GetInPortIndex(string portName)
        {
            for (var i = 0; i < InPorts.Count; i++)
            {
                if (string.Equals(InPorts[i].Name, portName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
    
            return 0;
        }
    
        public int GetOutPortIndex(string portName)
        {
            for (var i = 0; i < OutPorts.Count; i++)
            {
                if (string.Equals(OutPorts[i].Name, portName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
    
            return 0;
        }
    
        public double GetInPortCenterY(string portName)
        {
            EnsurePortsInitialized();
            var idx = GetInPortIndex(portName);
            return PortAreaTopOffset + idx * PortItemHeight + PortItemHeight / 2.0;
        }
    
        public double GetOutPortCenterY(string portName)
        {
            EnsurePortsInitialized();
            var idx = GetOutPortIndex(portName);
            return PortAreaTopOffset + idx * PortItemHeight + PortItemHeight / 2.0;
        }
    
        public void EnsurePortsInitialized()
        {
            if (InPorts.Count == 0 && OutPorts.Count == 0)
            {
                RebuildPorts();
            }
        }
    
        private void RebuildPorts()
        {
            InPorts.Clear();
            OutPorts.Clear();
            // Output port based on node type
            string outName = $"Out";
            if (string.Equals(Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
                outName = "Distance";
            else if (string.Equals(Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
                outName = "Distance";
            else if (string.Equals(Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase))
                outName = "EdgePair";
            else if (string.Equals(Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase))
                outName = "LinePair";
            else if (string.Equals(Type, "Distance", StringComparison.OrdinalIgnoreCase))
                outName = "Distance";
            else if (string.Equals(Type, "Condition", StringComparison.OrdinalIgnoreCase))
                outName = "Result";
            else if (string.Equals(Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
                outName = "Image";
            else if (string.Equals(Type, "ImageSource", StringComparison.OrdinalIgnoreCase))
                outName = "Image";
            else if (string.Equals(Type, "Crop", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
                outName = "Image";
            else if (string.Equals(Type, "ResultView", StringComparison.OrdinalIgnoreCase))
                outName = "Image";
            else if (string.Equals(Type, "ImageOutput", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "OutputImage", StringComparison.OrdinalIgnoreCase))
                outName = "Image";
            else if (string.Equals(Type, "BlobDetection", StringComparison.OrdinalIgnoreCase))
                outName = "Blobs";
            else if (string.Equals(Type, "CodeDetection", StringComparison.OrdinalIgnoreCase))
                outName = "Code";
            else if (string.Equals(Type, "OCR", StringComparison.OrdinalIgnoreCase))
                outName = "Text";
            else if (string.Equals(Type, "PlcRead", StringComparison.OrdinalIgnoreCase))
                outName = "Value";
            else if (string.Equals(Type, "PlcWrite", StringComparison.OrdinalIgnoreCase))
                outName = "Status";
            else if (string.Equals(Type, "PlcWait", StringComparison.OrdinalIgnoreCase))
                outName = "Result";
            else if (string.Equals(Type, "PlcTrigger", StringComparison.OrdinalIgnoreCase))
                outName = "Trigger";
            else if (string.Equals(Type, "PlcBatchRead", StringComparison.OrdinalIgnoreCase))
                outName = "Values";
            else if (string.Equals(Type, "PlcBatchWrite", StringComparison.OrdinalIgnoreCase))
                outName = "Status";
            else if (string.Equals(Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
                outName = "Count";
            else
                outName = $"Out{Type}";
            OutPorts.Add(new NodePortViewModel(this, outName, isInput: false));
            if (string.Equals(Type, "ImageSource", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Type, "PlcRead", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Type, "PlcTrigger", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Type, "PlcBatchRead", StringComparison.OrdinalIgnoreCase))
            {
                // Source nodes without mandatory image input ports
            }
            else if (string.Equals(Type, "Preprocess", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Image", isInput: true));
            }
            else if (string.Equals(Type, "PlcWrite", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Value", isInput: true));
            }
            else if (string.Equals(Type, "PlcWait", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "In", isInput: true));
            }
            else if (string.Equals(Type, "PlcBatchWrite", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Values", isInput: true));
            }
            else if (string.Equals(Type, "ResultView", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Result", isInput: true));
            }
            else if (string.Equals(Type, "Origin", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "Point", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "Line", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "Caliper", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "LinePairDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "EdgePairDetect", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "CircleFinder", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "BlobDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "CodeDetection", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "OCR", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "ObjectCounting", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "ObjectCouting", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Image", isInput: true));
            }

            else if (string.Equals(Type, "Diameter", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "C1", isInput: true));
            }
            else if (string.Equals(Type, "Distance", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "P1", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "P2", isInput: true));
            }
            else if (string.Equals(Type, "LineLineDistance", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "SegmentLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "L1", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "L2", isInput: true));
            }
            else if (string.Equals(Type, "Angle", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "L1", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "L2", isInput: true));
            }
            else if (string.Equals(Type, "EdgePair", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "E1", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "E2", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "Preprocess", isInput: true));
            }
            else if (string.Equals(Type, "PointLineDistance", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "P1", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "L1", isInput: true));
            }
            else if (string.Equals(Type, "Condition", StringComparison.OrdinalIgnoreCase))
            {
                var n = Math.Clamp(InputCount, 1, 16);
                for (var i = 1; i <= n; i++)
                {
                    InPorts.Add(new NodePortViewModel(this, $"Input{i}", isInput: true));
                }
            }
            else if (string.Equals(Type, "MasterJudge", StringComparison.OrdinalIgnoreCase))
            {
                var n = Math.Clamp(InputCount < 2 ? 2 : InputCount, 2, 8);
                for (var i = 1; i <= n; i++)
                {
                    InPorts.Add(new NodePortViewModel(this, $"Cam{i}", isInput: true));
                }
            }
            else if (string.Equals(Type, "Crop", StringComparison.OrdinalIgnoreCase) || string.Equals(Type, "ColorDiff", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "Image", isInput: true));
            }
            else if (string.Equals(Type, "ImgArithmetic", StringComparison.OrdinalIgnoreCase))
            {
                InPorts.Add(new NodePortViewModel(this, "InA", isInput: true));
                InPorts.Add(new NodePortViewModel(this, "InB", isInput: true));
            }
            else
            {
                InPorts.Add(new NodePortViewModel(this, "Image", isInput: true));
            }
        }
    }
}
