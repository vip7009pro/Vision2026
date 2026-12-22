using System;
using System.Collections.Generic;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Đánh giá trạng thái kết quả (OK / NG / Chưa có kết quả) cho từng Graph Node trên Canvas
/// từ <see cref="InspectionResult"/> gần nhất.
/// </summary>
public static class GraphNodeStatusEvaluator
{
    public static NodeExecutionStatus Evaluate(ToolGraphNodeViewModel? node, InspectionResult? result)
    {
        if (node is null || result is null || string.IsNullOrWhiteSpace(node.Type))
        {
            return NodeExecutionStatus.None;
        }

        var type = node.Type.Trim();
        var refName = node.RefName?.Trim();

        if (string.Equals(type, "ResultView", StringComparison.OrdinalIgnoreCase))
        {
            return result.Pass ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng;
        }

        if (string.Equals(type, "Origin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "BranchOrigin", StringComparison.OrdinalIgnoreCase))
        {
            var oriRes = result.GetOriginResult(refName);
            return oriRes is not null
                ? (oriRes.Pass ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng)
                : NodeExecutionStatus.None;
        }

        if (string.Equals(type, "MasterJudge", StringComparison.OrdinalIgnoreCase))
        {
            return result.MasterJudge is not null
                ? (result.MasterJudge.IsPass ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng)
                : NodeExecutionStatus.None;
        }

        if (string.Equals(type, "Defect", StringComparison.OrdinalIgnoreCase))
        {
            return result.Defects is not null
                ? ((result.Defects.Defects?.Count ?? 0) == 0 ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng)
                : NodeExecutionStatus.None;
        }

        if (string.Equals(type, "Text", StringComparison.OrdinalIgnoreCase))
        {
            return NodeExecutionStatus.None;
        }

        if (string.IsNullOrWhiteSpace(refName))
        {
            return NodeExecutionStatus.None;
        }

        if (string.Equals(type, "ImageSource", StringComparison.OrdinalIgnoreCase))
        {
            var ran = result.Timings.SourceNodeNames.Contains(refName) || result.Timings.NodeTimings.ContainsKey(refName);
            return ran ? NodeExecutionStatus.Ok : NodeExecutionStatus.None;
        }

        if (string.Equals(type, "Preprocess", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "ResultTransfer", StringComparison.OrdinalIgnoreCase))
        {
            return result.Timings.NodeTimings.ContainsKey(refName)
                ? NodeExecutionStatus.Ok
                : NodeExecutionStatus.None;
        }

        return type.ToUpperInvariant() switch
        {
            "POINT" => EvaluateByName(result.Points, refName, r => r.Name, r => r.Pass),
            "LINE" => EvaluateByName(result.Lines, refName, r => r.Name, r => r.Found),
            "CALIPER" => EvaluateByName(result.Calipers, refName, r => r.Name, r => r.Found),
            "CIRCLEFINDER" => EvaluateByName(result.CircleFinders, refName, r => r.Name, r => r.Found),
            "DISTANCE" => EvaluateByName(result.Distances, refName, r => r.Name, r => r.Pass),
            "LINELINEDISTANCE" => EvaluateByName(result.LineToLineDistances, refName, r => r.Name, r => r.Pass),
            "POINTLINEDISTANCE" => EvaluateByName(result.PointToLineDistances, refName, r => r.Name, r => r.Pass),
            "SEGMENTLINEDISTANCE" => EvaluateByName(result.SegmentLineDistances, refName, r => r.Name, r => r.Pass),
            "ANGLE" => EvaluateByName(result.Angles, refName, r => r.Name, r => r.Pass),
            "DIAMETER" => EvaluateByName(result.Diameters, refName, r => r.Name, r => r.Pass),
            "EDGEPAIR" => EvaluateByName(result.EdgePairs, refName, r => r.Name, r => r.Pass),
            "EDGEPAIRDETECT" => EvaluateByName(result.EdgePairDetections, refName, r => r.Name, r => r.Pass),
            "LINEPAIRDETECTION" => EvaluateByName(result.LinePairDetections, refName, r => r.Name, r => r.Pass),
            "BLOBDETECTION" => EvaluateByName(result.BlobDetections, refName, r => r.Name, r => r.Pass),
            "SURFACECOMPARE" => EvaluateByName(result.SurfaceCompares, refName, r => r.Name, r => r.Pass),
            "CONTOURCOMPARE" => EvaluateByName(result.ContourCompares, refName, r => r.Name, r => r.Pass),
            "OBJECTCOUNTING" or "OBJECTCOUTING" => EvaluateByName(result.ObjectCountings, refName, r => r.Name, r => r.Pass),
            "CODEDETECTION" => EvaluateByName(result.CodeDetections, refName, r => r.Name, r => r.Pass),
            "OCR" => EvaluateByName(result.Ocrs, refName, r => r.Name, r => r.Pass),
            "COLORDIFF" => EvaluateByName(result.ColorDiffs, refName, r => r.Name, r => r.Pass),
            "CONDITION" => EvaluateByName(result.Conditions, refName, r => r.Name, r => r.Pass),

            "CROP" => EvaluateByName(result.Crops, refName, r => r.Name, r => r.Success),
            "IMGARITHMETIC" => EvaluateByName(result.ImgArithmetics, refName, r => r.Name, r => r.Success),
            "CREATEPOINT" => EvaluateByName(result.CreatePoints, refName, r => r.Name, r => r.Success),
            "CREATELINE" => EvaluateByName(result.CreateLines, refName, r => r.Name, r => r.Success),
            "CREATERECT" => EvaluateByName(result.CreateRects, refName, r => r.Name, r => r.Success),
            "CREATECIRCLE" => EvaluateByName(result.CreateCircles, refName, r => r.Name, r => r.Success),

            "IMAGEOUTPUT" or "OUTPUTIMAGE" => EvaluateByName(
                result.ImageOutputs,
                refName,
                r => r.Name,
                r => r.Saved && string.IsNullOrEmpty(r.Error)),
            "DBNODE" => EvaluateDbResult(result.DbResults, refName),
            "PLCREAD" => EvaluateByName(result.PlcReads, refName, r => r.Name, r => r.Found),
            "PLCWRITE" => EvaluateByName(result.PlcWrites, refName, r => r.Name, r => r.Success),
            "PLCWAIT" => EvaluateByName(result.PlcWaits, refName, r => r.Name, r => r.Success),
            "PLCTRIGGER" => EvaluateByName(result.PlcTriggers, refName, r => r.Name, r => r.Triggered),
            "PLCBATCHREAD" => EvaluateByName(result.PlcBatchReads, refName, r => r.Name, r => r.TagValues is { Count: > 0 }),
            "PLCBATCHWRITE" => EvaluateByName(result.PlcBatchWrites, refName, r => r.Name, r => r.Success),

            _ => NodeExecutionStatus.None
        };
    }

    private static NodeExecutionStatus EvaluateByName<T>(
        IReadOnlyList<T>? items,
        string refName,
        Func<T, string?> getName,
        Func<T, bool> isOk)
    {
        if (items is null || items.Count == 0)
        {
            return NodeExecutionStatus.None;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is not null && string.Equals(getName(item), refName, StringComparison.OrdinalIgnoreCase))
            {
                return isOk(item) ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng;
            }
        }

        return NodeExecutionStatus.None;
    }

    private static NodeExecutionStatus EvaluateDbResult(IReadOnlyList<DbResult>? items, string refName)
    {
        if (items is null || items.Count == 0)
        {
            return NodeExecutionStatus.None;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is not null && string.Equals(item.NodeName, refName, StringComparison.OrdinalIgnoreCase))
            {
                if (!item.Executed)
                {
                    return NodeExecutionStatus.None;
                }
                return item.Success ? NodeExecutionStatus.Ok : NodeExecutionStatus.Ng;
            }
        }

        return NodeExecutionStatus.None;
    }
}
