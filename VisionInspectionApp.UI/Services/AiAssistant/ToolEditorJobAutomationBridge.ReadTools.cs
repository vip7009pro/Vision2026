using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VisionInspectionApp.Application;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.AiAssistant;
using VisionInspectionApp.Models.Tools;

namespace VisionInspectionApp.UI.Services.AiAssistant;

public sealed partial class ToolEditorJobAutomationBridge
{
    private AiToolExecutionResult ExecuteGetJobState()
    {
        var json = BuildJobStateJson();
        return AiToolExecutionResult.Ok("get_job_state",
            $"Job '{_vm.ProductCode}' ({_vm.Nodes.Count} nodes, {_vm.Edges.Count} edges).",
            json);
    }

    private AiToolExecutionResult ExecuteListAvailableTools(JsonElement args)
    {
        var category = GetStringArg(args, "category");
        var json = BuildAvailableToolsJson(category);
        return AiToolExecutionResult.Ok("list_available_tools",
            $"Đã trả về danh sách Vision Tool{(string.IsNullOrWhiteSpace(category) ? "" : $" nhóm {category}")}.",
            json);
    }

    private AiToolExecutionResult ExecuteGetToolSchema(JsonElement args)
    {
        var toolType = GetStringArg(args, "toolType");
        if (string.IsNullOrWhiteSpace(toolType))
            return AiToolExecutionResult.Fail("get_tool_schema", "Thiếu tham số 'toolType'.");

        var json = VisionConfigPatchHelper.BuildToolSchemaJson(toolType);
        return AiToolExecutionResult.Ok("get_tool_schema", $"Đã trả về schema của tool '{toolType}'.", json);
    }

    private AiToolExecutionResult ExecuteGetNodeConfig(JsonElement args)
    {
        var refName = GetStringArg(args, "refName") ?? GetStringArg(args, "nodeId");
        var node = _vm.FindNodeForAi(refName);
        if (node == null)
            return AiToolExecutionResult.Fail("get_node_config", $"Không tìm thấy node '{refName}'.");

        var def = VisionConfigPatchHelper.FindDefinition(_vm.Config, node.Type, node.RefName);
        var payload = new
        {
            node = new
            {
                node.Id,
                node.Type,
                node.RefName,
                node.X,
                node.Y,
                status = node.ExecutionStatus.ToString(),
                timingMs = node.ExecutionTimeMs,
                inPorts = node.InPorts.Select(p => p.Name).ToList(),
                outPorts = node.OutPorts.Select(p => p.Name).ToList()
            },
            incomingEdges = _vm.Edges
                .Where(e => string.Equals(e.ToNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                .Select(e => new { from = e.FromNode.RefName, e.FromPort, e.ToPort }).ToList(),
            outgoingEdges = _vm.Edges
                .Where(e => string.Equals(e.FromNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                .Select(e => new { to = e.ToNode.RefName, e.FromPort, e.ToPort }).ToList(),
            config = def
        };

        return AiToolExecutionResult.Ok("get_node_config",
            $"Cấu hình node '{node.RefName}' ({node.Type}).",
            JsonSerializer.Serialize(payload, VisionConfigPatchHelper.SerializerOptions));
    }

    private AiToolExecutionResult ExecuteGetSourceImage(JsonElement args)
    {
        var nodeName = GetStringArg(args, "nodeName");
        bool afterPreprocess = GetBoolArg(args, "afterPreprocess") ?? false;
        bool overlayGrid = GetBoolArg(args, "overlayGrid") ?? true;
        bool includeOverlays = GetBoolArg(args, "includeCurrentOverlays") ?? false;
        int maxDim = GetIntArg(args, "maxDimension") ?? 1024;

        using var mat = _vm.GetWorkingMatForAi(nodeName, afterPreprocess);
        if (mat == null || mat.Empty())
            return AiToolExecutionResult.Fail("get_source_image", "Chưa có ảnh nguồn. Hãy cấu hình ImageSource (File/Folder/Camera) trước.");

        var rois = includeOverlays ? _vm.CollectOverlayRoisForAi() : null;
        var base64 = ImageFeatureAnalyzer.EncodeImageWithGridBase64(mat, maxDim, overlayGrid, rois, out int sentW, out int sentH);

        var dataJson = JsonSerializer.Serialize(new
        {
            originalWidth = mat.Width,
            originalHeight = mat.Height,
            channels = mat.Channels(),
            sentWidth = sentW,
            sentHeight = sentH,
            afterPreprocess,
            overlayGrid,
            note = "Mọi tọa độ ROI phải tính theo kích thước ảnh GỐC (originalWidth x originalHeight)."
        }, VisionConfigPatchHelper.SerializerOptions);

        return new AiToolExecutionResult
        {
            Success = true,
            ToolName = "get_source_image",
            Summary = $"Đã trích xuất ảnh nguồn {mat.Width}x{mat.Height}px (gửi {sentW}x{sentH}px).",
            DataJson = dataJson,
            ImageBase64 = base64,
            ImageMimeType = "image/jpeg",
            ImageWidth = sentW,
            ImageHeight = sentH
        };
    }

    private AiToolExecutionResult ExecuteAnalyzeImageFeatures(JsonElement args)
    {
        var nodeName = GetStringArg(args, "nodeName");
        bool afterPreprocess = GetBoolArg(args, "afterPreprocess") ?? false;
        int maxBlobs = GetIntArg(args, "maxBlobs") ?? 20;

        Roi? roi = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("roi", out var roiEl) && roiEl.ValueKind == JsonValueKind.Object)
        {
            roi = JsonSerializer.Deserialize<Roi>(roiEl.GetRawText(), VisionConfigPatchHelper.SerializerOptions);
        }

        using var mat = _vm.GetWorkingMatForAi(nodeName, afterPreprocess);
        if (mat == null || mat.Empty())
            return AiToolExecutionResult.Fail("analyze_image_features", "Chưa có ảnh nguồn để phân tích.");

        var json = ImageFeatureAnalyzer.AnalyzeToJson(mat, roi, maxBlobs);
        return AiToolExecutionResult.Ok("analyze_image_features",
            $"Đã phân tích đặc trưng ảnh {mat.Width}x{mat.Height}px.",
            json);
    }

    private string BuildJobStateJson()
    {
        var cfg = _vm.Config;
        var state = new
        {
            jobFilePath = _vm.CurrentJobFilePath,
            productCode = _vm.ProductCode,
            pixelsPerMm = _vm.PixelsPerMm,
            stopPoint = _vm.JobStopPoint,
            stepSize = _vm.JobStepSize,
            stopEa = _vm.JobStopEa,
            isDirty = _vm.IsDirty,
            isMultiCamera = cfg?.IsMultiCameraJob ?? false,
            isRunningContinuous = _vm.IsRunningContinuous,
            selectedNode = _vm.SelectedNode?.RefName,
            imageSources = cfg?.ImageSources?.Select(s => new
            {
                s.Name,
                sourceType = s.SourceType.ToString(),
                s.FilePath,
                s.FolderPath,
                s.CameraIndex,
                s.RtspUrl
            }).ToList(),
            nodes = _vm.Nodes.Select(n => new
            {
                n.Id,
                n.Type,
                n.RefName,
                n.X,
                n.Y,
                status = n.ExecutionStatus.ToString(),
                timingMs = n.ExecutionTimeMs,
                inPorts = n.InPorts.Select(p => p.Name).ToList(),
                outPorts = n.OutPorts.Select(p => p.Name).ToList()
            }).ToList(),
            edges = _vm.Edges.Select(e => new
            {
                from = e.FromNode.RefName,
                fromPort = e.FromPort,
                to = e.ToNode.RefName,
                toPort = e.ToPort
            }).ToList(),
            lastRunError = _vm.LastRunErrorForAi,
            lastRunPass = _vm.LastRunResultForAi?.Pass,
            lastRunTotalMs = _vm.LastRunResultForAi?.Timings?.TotalMs
        };

        return JsonSerializer.Serialize(state, VisionConfigPatchHelper.SerializerOptions);
    }

    private static string BuildAvailableToolsJson(string? category)
    {
        var list = VisionToolRegistry.Default.All
            .Where(d => string.IsNullOrWhiteSpace(category) || string.Equals(d.Category, category, StringComparison.OrdinalIgnoreCase))
            .Select(d => new
            {
                toolType = d.ToolType,
                displayName = d.DisplayName,
                category = d.Category,
                aliases = d.Aliases
            })
            .ToList();

        return JsonSerializer.Serialize(list, VisionConfigPatchHelper.SerializerOptions);
    }

    private string BuildLastRunJson(bool includeDetails)
    {
        var r = _vm.LastRunResultForAi;
        if (r == null)
        {
            return JsonSerializer.Serialize(new
            {
                hasResult = false,
                error = _vm.LastRunErrorForAi ?? "Job chưa được chạy thử."
            }, VisionConfigPatchHelper.SerializerOptions);
        }

        if (!includeDetails)
        {
            return JsonSerializer.Serialize(new
            {
                hasResult = true,
                pass = r.Pass,
                totalMs = r.Timings.TotalMs,
                error = _vm.LastRunErrorForAi
            }, VisionConfigPatchHelper.SerializerOptions);
        }

        var summary = new
        {
            hasResult = true,
            pass = r.Pass,
            totalMs = r.Timings.TotalMs,
            error = _vm.LastRunErrorForAi,
            origin = r.Origin == null ? null : new { r.Origin.Name, r.Origin.Pass, r.Origin.Score, r.Origin.Position.X, r.Origin.Position.Y, r.Origin.AngleDeg },
            points = r.Points.Select(p => new { p.Name, p.Pass, p.Score, p.Position.X, p.Position.Y, p.AngleDeg }),
            blobs = r.BlobDetections.Select(b => new { b.Name, b.Pass, b.Count, specOk = b.Pass }),
            objectCountings = r.ObjectCountings.Select(o => new { o.Name, o.Pass, o.Count, o.EngineInfo }),
            ocrs = r.Ocrs.Select(o => new { o.Name, o.Pass, o.Text, o.Confidence }),
            codes = r.CodeDetections.Select(c => new { c.Name, c.Found, c.Pass, c.Text, c.ExpectedSpec }),
            lines = r.Lines.Select(l => new { l.Name, l.Found, l.LengthPx }),
            circles = r.CircleFinders.Select(c => new { c.Name, c.Found, c.RadiusPx, c.Center.X, c.Center.Y }),
            diameters = r.Diameters.Select(d => new { d.Name, d.Pass, d.Value, d.Nominal }),
            distances = r.Distances.Select(d => new { d.Name, d.Pass, d.Value, d.Nominal }),
            lineToLineDistances = r.LineToLineDistances.Select(d => new { d.Name, d.Pass, d.Value, d.Nominal }),
            pointToLineDistances = r.PointToLineDistances.Select(d => new { d.Name, d.Pass, d.Value, d.Nominal }),
            angles = r.Angles.Select(a => new { a.Name, a.Pass, a.ValueDeg }),
            surfaceCompares = r.SurfaceCompares.Select(s => new { s.Name, s.Pass, s.Count, s.MaxArea }),
            contourCompares = r.ContourCompares.Select(c => new { c.Name, c.Pass, c.Found, c.MatchScore, c.MaxDistancePx, c.AreaDiffPercent }),
            colorDiffs = r.ColorDiffs.Select(c => new { c.Name, c.Pass, c.DeltaE }),
            conditions = r.Conditions.Select(c => new { c.Name, c.Pass })
        };

        return JsonSerializer.Serialize(summary, VisionConfigPatchHelper.SerializerOptions);
    }
}
