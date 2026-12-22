using System;
using System.Collections.Generic;
using System.Linq;
using VisionInspectionApp.UI.ViewModels;
using VisionInspectionApp.UI.Views.ToolPanels;

namespace VisionInspectionApp.UI.Tools;

/// <summary>
/// Registry trung tâm ánh xạ từng Vision Tool sang UserControl Property Panel tương ứng.
/// </summary>
public sealed class ToolPropertyPanelRegistry
{
    public static ToolPropertyPanelRegistry Default { get; } = CreateDefault();

    private readonly List<IToolPropertyPanel> _panels = new();
    private readonly Dictionary<string, IToolPropertyPanel> _byType = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IToolPropertyPanel> All => _panels;

    public IReadOnlyList<Type> DistinctPanelViewTypes =>
        _panels.Select(p => p.PanelViewType).Distinct().ToList();

    public void Register(IToolPropertyPanel descriptor)
    {
        if (descriptor is null) throw new ArgumentNullException(nameof(descriptor));
        _panels.RemoveAll(p => string.Equals(p.ToolType, descriptor.ToolType, StringComparison.OrdinalIgnoreCase));
        _panels.Add(descriptor);
        _byType[descriptor.ToolType] = descriptor;
    }

    public bool TryGet(string? toolType, out IToolPropertyPanel panel)
    {
        if (!string.IsNullOrWhiteSpace(toolType) && _byType.TryGetValue(toolType, out var found))
        {
            panel = found;
            return true;
        }
        panel = null!;
        return false;
    }

    private static ToolPropertyPanelRegistry CreateDefault()
    {
        var r = new ToolPropertyPanelRegistry();

        r.Register(new ToolPropertyPanelDescriptor("Origin", "Origin", nameof(ToolEditorViewModel.IsOriginNode), typeof(OriginAndPointPanel), vm => vm.IsOriginNode));
        r.Register(new ToolPropertyPanelDescriptor("Point", "Point", nameof(ToolEditorViewModel.IsPointNode), typeof(OriginAndPointPanel), vm => vm.IsPointNode));

        r.Register(new ToolPropertyPanelDescriptor("Line", "Line", nameof(ToolEditorViewModel.IsLineNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsLineNode));
        r.Register(new ToolPropertyPanelDescriptor("Caliper", "Caliper", nameof(ToolEditorViewModel.IsCaliperNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsCaliperNode));
        r.Register(new ToolPropertyPanelDescriptor("Distance", "Distance", nameof(ToolEditorViewModel.IsDistanceNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsDistanceNode));
        r.Register(new ToolPropertyPanelDescriptor("LineLineDistance", "Line-Line Distance", nameof(ToolEditorViewModel.IsLineLineDistanceNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsLineLineDistanceNode));
        r.Register(new ToolPropertyPanelDescriptor("PointLineDistance", "Point-Line Distance", nameof(ToolEditorViewModel.IsPointLineDistanceNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsPointLineDistanceNode));
        r.Register(new ToolPropertyPanelDescriptor("SegmentLineDistance", "Segment-Line Distance", nameof(ToolEditorViewModel.IsSegmentLineDistanceNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsSegmentLineDistanceNode));
        r.Register(new ToolPropertyPanelDescriptor("Angle", "Angle", nameof(ToolEditorViewModel.IsAngleNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsAngleNode));
        r.Register(new ToolPropertyPanelDescriptor("EdgePair", "Edge Pair", nameof(ToolEditorViewModel.IsEdgePairNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsEdgePairNode));
        r.Register(new ToolPropertyPanelDescriptor("Condition", "Condition", nameof(ToolEditorViewModel.IsConditionNode), typeof(LineCaliperMeasurementPanel), vm => vm.IsConditionNode));

        r.Register(new ToolPropertyPanelDescriptor("ImageSource", "Image Source", nameof(ToolEditorViewModel.IsImageSourceNode), typeof(ImageSourceAndOutputPanel), vm => vm.IsImageSourceNode));
        r.Register(new ToolPropertyPanelDescriptor("ImageOutput", "Image Output", nameof(ToolEditorViewModel.IsImageOutputNode), typeof(ImageSourceAndOutputPanel), vm => vm.IsImageOutputNode));
        r.Register(new ToolPropertyPanelDescriptor("Text", "Text Overlay", nameof(ToolEditorViewModel.IsTextNode), typeof(ImageSourceAndOutputPanel), vm => vm.IsTextNode));

        r.Register(new ToolPropertyPanelDescriptor("BlobDetection", "Blob Detection", nameof(ToolEditorViewModel.IsBlobDetectionNode), typeof(BlobAndObjectCountingPanel), vm => vm.IsBlobDetectionNode));
        r.Register(new ToolPropertyPanelDescriptor("ObjectCounting", "Object Counting", nameof(ToolEditorViewModel.IsObjectCountingNode), typeof(BlobAndObjectCountingPanel), vm => vm.IsObjectCountingNode));

        r.Register(new ToolPropertyPanelDescriptor("SurfaceCompare", "Surface Compare", nameof(ToolEditorViewModel.IsSurfaceCompareNode), typeof(SurfaceAndContourComparePanel), vm => vm.IsSurfaceCompareNode));
        r.Register(new ToolPropertyPanelDescriptor("ContourCompare", "Contour Compare", nameof(ToolEditorViewModel.IsContourCompareNode), typeof(SurfaceAndContourComparePanel), vm => vm.IsContourCompareNode));

        r.Register(new ToolPropertyPanelDescriptor("LinePairDetection", "Line Pair Detection", nameof(ToolEditorViewModel.IsLinePairDetectionNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsLinePairDetectionNode));
        r.Register(new ToolPropertyPanelDescriptor("CircleFinder", "Circle Finder", nameof(ToolEditorViewModel.IsCircleFinderNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsCircleFinderNode));
        r.Register(new ToolPropertyPanelDescriptor("Diameter", "Diameter", nameof(ToolEditorViewModel.IsDiameterNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsDiameterNode));
        r.Register(new ToolPropertyPanelDescriptor("EdgePairDetect", "Edge Pair Detect", nameof(ToolEditorViewModel.IsEdgePairDetectNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsEdgePairDetectNode));
        r.Register(new ToolPropertyPanelDescriptor("CodeDetection", "Code Detection", nameof(ToolEditorViewModel.IsCodeDetectionNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsCodeDetectionNode));
        r.Register(new ToolPropertyPanelDescriptor("OCR", "OCR", nameof(ToolEditorViewModel.IsOcrNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsOcrNode));
        r.Register(new ToolPropertyPanelDescriptor("ResultView", "Result View", nameof(ToolEditorViewModel.IsResultViewNode), typeof(CircleEdgePairCodeOcrPanel), vm => vm.IsResultViewNode));

        r.Register(new ToolPropertyPanelDescriptor("PlcRead", "PLC Read", nameof(ToolEditorViewModel.IsPlcReadNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcReadNode));
        r.Register(new ToolPropertyPanelDescriptor("PlcWrite", "PLC Write", nameof(ToolEditorViewModel.IsPlcWriteNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcWriteNode));
        r.Register(new ToolPropertyPanelDescriptor("PlcWait", "PLC Wait", nameof(ToolEditorViewModel.IsPlcWaitNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcWaitNode));
        r.Register(new ToolPropertyPanelDescriptor("PlcTrigger", "PLC Trigger", nameof(ToolEditorViewModel.IsPlcTriggerNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcTriggerNode));
        r.Register(new ToolPropertyPanelDescriptor("PlcBatchRead", "PLC Batch Read", nameof(ToolEditorViewModel.IsPlcBatchReadNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcBatchReadNode));
        r.Register(new ToolPropertyPanelDescriptor("PlcBatchWrite", "PLC Batch Write", nameof(ToolEditorViewModel.IsPlcBatchWriteNode), typeof(PlcAndDbToolPanel), vm => vm.IsPlcBatchWriteNode));
        r.Register(new ToolPropertyPanelDescriptor("ResultTransfer", "Result Transfer", nameof(ToolEditorViewModel.IsResultTransferNode), typeof(PlcAndDbToolPanel), vm => vm.IsResultTransferNode));
        r.Register(new ToolPropertyPanelDescriptor("DBNode", "Database Node", nameof(ToolEditorViewModel.IsDbNode), typeof(PlcAndDbToolPanel), vm => vm.IsDbNode));

        r.Register(new ToolPropertyPanelDescriptor("Preprocess", "Preprocess", nameof(ToolEditorViewModel.IsPreprocessNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsPreprocessNode));
        r.Register(new ToolPropertyPanelDescriptor("Crop", "Crop", nameof(ToolEditorViewModel.IsCropNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsCropNode));
        r.Register(new ToolPropertyPanelDescriptor("ColorDiff", "Color Diff", nameof(ToolEditorViewModel.IsColorDiffNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsColorDiffNode));
        r.Register(new ToolPropertyPanelDescriptor("ImgArithmetic", "Image Arithmetic", nameof(ToolEditorViewModel.IsImgArithmeticNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsImgArithmeticNode));
        r.Register(new ToolPropertyPanelDescriptor("CreatePoint", "Create Point", nameof(ToolEditorViewModel.IsCreatePointNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsCreatePointNode));
        r.Register(new ToolPropertyPanelDescriptor("CreateLine", "Create Line", nameof(ToolEditorViewModel.IsCreateLineNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsCreateLineNode));
        r.Register(new ToolPropertyPanelDescriptor("CreateRect", "Create Rect", nameof(ToolEditorViewModel.IsCreateRectNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsCreateRectNode));
        r.Register(new ToolPropertyPanelDescriptor("CreateCircle", "Create Circle", nameof(ToolEditorViewModel.IsCreateCircleNode), typeof(GeometryCreationAndImageOpsPanel), vm => vm.IsCreateCircleNode));
        r.Register(new ToolPropertyPanelDescriptor("MasterJudge", "Master Judge", nameof(ToolEditorViewModel.IsMasterJudgeNode), typeof(MasterJudgePanel), vm => vm.IsMasterJudgeNode));

        return r;
    }
}
