using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VisionInspectionApp.Models.Tools;

/// <summary>
/// Registry trung tâm (Single Source of Truth) cho toàn bộ Vision Tool trong VisionInspectionApp.
/// Mọi thao tác CRUD definition (GetCollection, Remove, Rename, Clone, PruneOrphans, Snapshot/Restore,
/// IsToolActiveInGraph) đều ủy quyền về đây để tránh lỗi quên nhánh switch khi thêm tool mới.
/// </summary>
public sealed class VisionToolRegistry
{
    public static VisionToolRegistry Default { get; } = CreateDefaultRegistry();

    private readonly List<IVisionToolDescriptor> _descriptors = new();
    private readonly Dictionary<string, IVisionToolDescriptor> _lookup = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IVisionToolDescriptor> All => _descriptors;

    public void Register(IVisionToolDescriptor descriptor)
    {
        if (descriptor is null) throw new ArgumentNullException(nameof(descriptor));
        if (string.IsNullOrWhiteSpace(descriptor.ToolType))
            throw new ArgumentException("ToolType must not be empty.", nameof(descriptor));

        if (!_descriptors.Any(d => string.Equals(d.ToolType, descriptor.ToolType, StringComparison.OrdinalIgnoreCase)))
        {
            _descriptors.Add(descriptor);
        }

        _lookup[descriptor.ToolType] = descriptor;
        foreach (var alias in descriptor.Aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _lookup[alias] = descriptor;
            }
        }
    }

    public bool TryGet(string? toolType, out IVisionToolDescriptor descriptor)
    {
        if (!string.IsNullOrWhiteSpace(toolType) && _lookup.TryGetValue(toolType, out var found))
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }

    public bool IsSameToolType(string? candidateType, string canonicalOrAlias)
    {
        if (string.IsNullOrWhiteSpace(candidateType) || string.IsNullOrWhiteSpace(canonicalOrAlias))
            return false;

        if (TryGet(candidateType, out var d1) && TryGet(canonicalOrAlias, out var d2))
            return string.Equals(d1.ToolType, d2.ToolType, StringComparison.OrdinalIgnoreCase);

        return string.Equals(candidateType, canonicalOrAlias, StringComparison.OrdinalIgnoreCase);
    }

    public IList? GetCollection(VisionConfig? config, string? toolType)
    {
        if (config is null || !TryGet(toolType, out var desc)) return null;
        return desc.GetCollection(config);
    }

    public bool RemoveDefinition(VisionConfig? config, string? toolType, string? refName)
    {
        if (config is null || string.IsNullOrWhiteSpace(refName) || !TryGet(toolType, out var desc))
            return false;
        return desc.RemoveDefinition(config, refName);
    }

    public bool RenameDefinition(VisionConfig? config, string? toolType, string? oldName, string? newName)
    {
        if (config is null || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || !TryGet(toolType, out var desc))
            return false;
        return desc.RenameDefinition(config, oldName, newName);
    }

    public bool CloneDefinition(VisionConfig? config, string? toolType, string? oldName, string? newName, JsonSerializerOptions options)
    {
        if (config is null || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) || !TryGet(toolType, out var desc))
            return false;
        return desc.CloneDefinition(config, oldName, newName, options);
    }

    public int PruneAllOrphans(VisionConfig? config, HashSet<string> validRefNames)
    {
        if (config is null || validRefNames is null) return 0;

        int totalRemoved = 0;
        foreach (var desc in _descriptors)
        {
            totalRemoved += desc.PruneOrphans(config, validRefNames);
        }
        return totalRemoved;
    }

    public object? CaptureSnapshot(VisionConfig? config, string? toolType, string? refName)
    {
        if (config is null || string.IsNullOrWhiteSpace(refName) || !TryGet(toolType, out var desc))
            return null;
        return desc.CaptureSnapshot(config, refName);
    }

    public bool RestoreSnapshot(VisionConfig? config, string? toolType, object? snapshot, string? refName)
    {
        if (config is null || snapshot is null || string.IsNullOrWhiteSpace(refName) || !TryGet(toolType, out var desc))
            return false;
        return desc.RestoreSnapshot(config, snapshot, refName);
    }

    public string? GetDefinitionName(string? toolType, object? definition)
    {
        if (definition is null) return null;
        if (TryGet(toolType, out var desc))
        {
            var name = desc.GetDefinitionName(definition);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        var prop = definition.GetType().GetProperty("Name") ?? definition.GetType().GetProperty("RefName");
        return prop?.GetValue(definition) as string;
    }

    /// <summary>
    /// Kiểm tra definition có thực sự tồn tại trong ToolGraph.Nodes hay không.
    /// Khi ToolGraph.Nodes rỗng (config headless / unit test cũ), trả true để tương thích ngược.
    /// </summary>
    public bool IsToolActiveInGraph(VisionConfig? config, string toolType, string? refName)
    {
        if (config is null || string.IsNullOrWhiteSpace(refName)) return false;
        var nodes = config.ToolGraph?.Nodes;
        if (nodes is null || nodes.Count == 0) return true;

        return nodes.Any(n =>
            IsSameToolType(n.Type, toolType) &&
            string.Equals(n.RefName, refName, StringComparison.OrdinalIgnoreCase));
    }

    private static VisionToolRegistry CreateDefaultRegistry()
    {
        var r = new VisionToolRegistry();

        // Source & Output & Stateless
        r.Register(new ListBackedVisionToolDescriptor<ImageSourceDefinition>("ImageSource", "Image Source", "Source",
            c => c.ImageSources, (c, l) => c.ImageSources = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ImageOutputDefinition>("ImageOutput", "Image Output", "Output",
            c => c.ImageOutputs, (c, l) => c.ImageOutputs = l, x => x.Name, (x, v) => x.Name = v, "OutputImage"));
        r.Register(new ListBackedVisionToolDescriptor<PreprocessNodeDefinition>("Preprocess", "Preprocess", "Preprocess",
            c => c.PreprocessNodes, (c, l) => c.PreprocessNodes = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new SingletonVisionToolDescriptor<PointDefinition>("Origin", "Origin", "Alignment",
            c => c.Origin, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PointDefinition>("BranchOrigin", "Branch Origin", "Alignment",
            c => c.Origins, (c, l) => c.Origins = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<MasterJudgeDefinition>("MasterJudge", "Master Judge", "Logic",
            c => c.MasterJudges, (c, l) => c.MasterJudges = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new StatelessVisionToolDescriptor("ResultView", "Result View", "Output"));

        // Feature Extraction & Image Ops
        r.Register(new ListBackedVisionToolDescriptor<PointDefinition>("Point", "Point", "Geometry",
            c => c.Points, (c, l) => c.Points = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<LineToolDefinition>("Line", "Line", "Geometry",
            c => c.Lines, (c, l) => c.Lines = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CaliperDefinition>("Caliper", "Caliper", "Geometry",
            c => c.Calipers, (c, l) => c.Calipers = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CropDefinition>("Crop", "Crop", "Preprocess",
            c => c.Crops, (c, l) => c.Crops = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ColorDiffDefinition>("ColorDiff", "Color Diff", "Inspection",
            c => c.ColorDiffs, (c, l) => c.ColorDiffs = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ImgArithmeticDefinition>("ImgArithmetic", "Image Arithmetic", "Preprocess",
            c => c.ImgArithmetics, (c, l) => c.ImgArithmetics = l, x => x.Name, (x, v) => x.Name = v));

        // Geometry Creation
        r.Register(new ListBackedVisionToolDescriptor<CreatePointDefinition>("CreatePoint", "Create Point", "Geometry",
            c => c.CreatePoints, (c, l) => c.CreatePoints = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CreateLineDefinition>("CreateLine", "Create Line", "Geometry",
            c => c.CreateLines, (c, l) => c.CreateLines = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CreateRectDefinition>("CreateRect", "Create Rect", "Geometry",
            c => c.CreateRects, (c, l) => c.CreateRects = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CreateCircleDefinition>("CreateCircle", "Create Circle", "Geometry",
            c => c.CreateCircles, (c, l) => c.CreateCircles = l, x => x.Name, (x, v) => x.Name = v));

        // Measurements
        r.Register(new ListBackedVisionToolDescriptor<LineDistance>("Distance", "Distance", "Measurement",
            c => c.Distances, (c, l) => c.Distances = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<LineToLineDistance>("LineLineDistance", "Line-Line Distance", "Measurement",
            c => c.LineToLineDistances, (c, l) => c.LineToLineDistances = l, x => x.Name, (x, v) => x.Name = v, "LineToLineDistance"));
        r.Register(new ListBackedVisionToolDescriptor<PointToLineDistance>("PointLineDistance", "Point-Line Distance", "Measurement",
            c => c.PointToLineDistances, (c, l) => c.PointToLineDistances = l, x => x.Name, (x, v) => x.Name = v, "PointToLineDistance"));
        r.Register(new ListBackedVisionToolDescriptor<SegmentLineDistance>("SegmentLineDistance", "Segment-Line Distance", "Measurement",
            c => c.SegmentLineDistances, (c, l) => c.SegmentLineDistances = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<AngleDefinition>("Angle", "Angle", "Measurement",
            c => c.Angles, (c, l) => c.Angles = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<EdgePairDefinition>("EdgePair", "Edge Pair", "Measurement",
            c => c.EdgePairs, (c, l) => c.EdgePairs = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<DiameterDefinition>("Diameter", "Diameter", "Measurement",
            c => c.Diameters, (c, l) => c.Diameters = l, x => x.Name, (x, v) => x.Name = v));

        // Inspection & Feature Detection
        r.Register(new ListBackedVisionToolDescriptor<BlobDetectionDefinition>("BlobDetection", "Blob Detection", "Inspection",
            c => c.BlobDetections, (c, l) => c.BlobDetections = l, x => x.Name, (x, v) => x.Name = v, "Blob"));
        r.Register(new ListBackedVisionToolDescriptor<SurfaceCompareDefinition>("SurfaceCompare", "Surface Compare", "Inspection",
            c => c.SurfaceCompares, (c, l) => c.SurfaceCompares = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ContourCompareDefinition>("ContourCompare", "Contour Compare", "Inspection",
            c => c.ContourCompares, (c, l) => c.ContourCompares = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ObjectCountingDefinition>("ObjectCounting", "Object Counting", "Inspection",
            c => c.ObjectCountings, (c, l) => c.ObjectCountings = l, x => x.Name, (x, v) => x.Name = v, "ObjectCouting"));
        r.Register(new ListBackedVisionToolDescriptor<LinePairDetectionDefinition>("LinePairDetection", "Line Pair Detection", "Inspection",
            c => c.LinePairDetections, (c, l) => c.LinePairDetections = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<EdgePairDetectDefinition>("EdgePairDetect", "Edge Pair Detect", "Inspection",
            c => c.EdgePairDetections, (c, l) => c.EdgePairDetections = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<CircleFinderDefinition>("CircleFinder", "Circle Finder", "Geometry",
            c => c.CircleFinders, (c, l) => c.CircleFinders = l, x => x.Name, (x, v) => x.Name = v));

        // Identification, Logic & Overlay Text
        r.Register(new ListBackedVisionToolDescriptor<CodeDetectionDefinition>("CodeDetection", "Code Detection", "Identification",
            c => c.CodeDetections, (c, l) => c.CodeDetections = l, x => x.Name, (x, v) => x.Name = v, "Code"));
        r.Register(new ListBackedVisionToolDescriptor<OcrDefinition>("OCR", "OCR", "Identification",
            c => c.Ocrs, (c, l) => c.Ocrs = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ConditionDefinition>("Condition", "Condition", "Logic",
            c => c.Conditions, (c, l) => c.Conditions = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<TextNodeDefinition>("Text", "Text Overlay", "Output",
            c => c.TextNodes, (c, l) => c.TextNodes = l, x => x.Name, (x, v) => x.Name = v, "TextNode"));

        // PLC & Database
        r.Register(new ListBackedVisionToolDescriptor<PlcReadDefinition>("PlcRead", "PLC Read", "PLC",
            c => c.PlcReads, (c, l) => c.PlcReads = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PlcWriteDefinition>("PlcWrite", "PLC Write", "PLC",
            c => c.PlcWrites, (c, l) => c.PlcWrites = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PlcWaitDefinition>("PlcWait", "PLC Wait", "PLC",
            c => c.PlcWaits, (c, l) => c.PlcWaits = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PlcTriggerDefinition>("PlcTrigger", "PLC Trigger", "PLC",
            c => c.PlcTriggers, (c, l) => c.PlcTriggers = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PlcBatchReadDefinition>("PlcBatchRead", "PLC Batch Read", "PLC",
            c => c.PlcBatchReads, (c, l) => c.PlcBatchReads = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<PlcBatchWriteDefinition>("PlcBatchWrite", "PLC Batch Write", "PLC",
            c => c.PlcBatchWrites, (c, l) => c.PlcBatchWrites = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<ResultTransferDefinition>("ResultTransfer", "Result Transfer", "PLC",
            c => c.ResultTransfers, (c, l) => c.ResultTransfers = l, x => x.Name, (x, v) => x.Name = v));
        r.Register(new ListBackedVisionToolDescriptor<DbNodeDefinition>("DBNode", "Database Node", "Database",
            c => c.DbNodes, (c, l) => c.DbNodes = l, x => x.RefName, (x, v) => x.RefName = v, "Database"));

        return r;
    }
}
