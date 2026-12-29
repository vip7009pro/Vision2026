using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.AiAssistant;
using VisionInspectionApp.Models.Tools;

namespace VisionInspectionApp.UI.Services.AiAssistant;

public sealed partial class ToolEditorJobAutomationBridge
{
    private AiToolExecutionResult ExecuteNewJob(JsonElement args)
    {
        bool starter = GetBoolArg(args, "starterGraph") ?? true;
        var productCode = GetStringArg(args, "productCode");
        var stopPoint = GetIntArg(args, "stopPoint");
        var stepSize = GetIntArg(args, "stepSize");
        var stopEa = GetIntArg(args, "stopEa");

        _vm.CreateNewJobForAi(starter, productCode, stopPoint, stepSize, stopEa);
        return AiToolExecutionResult.Ok("new_job",
            $"Đã tạo Job mới '{_vm.ProductCode}' ({_vm.Nodes.Count} nodes).",
            BuildJobStateJson());
    }

    private AiToolExecutionResult ExecuteConfigureImageSource(JsonElement args)
    {
        if (_vm.Config == null)
            return AiToolExecutionResult.Fail("configure_image_source", "Chưa có Job đang mở. Hãy gọi new_job trước.");

        var sourceTypeStr = GetStringArg(args, "sourceType");
        if (string.IsNullOrWhiteSpace(sourceTypeStr) || !Enum.TryParse<ImageSourceType>(sourceTypeStr, true, out var sourceType))
            return AiToolExecutionResult.Fail("configure_image_source", $"sourceType không hợp lệ: '{sourceTypeStr}'.");

        var refName = GetStringArg(args, "refName");
        var srcDef = string.IsNullOrWhiteSpace(refName)
            ? _vm.Config.ImageSources.FirstOrDefault()
            : _vm.Config.ImageSources.FirstOrDefault(s => string.Equals(s.Name, refName, StringComparison.OrdinalIgnoreCase));

        if (srcDef == null)
        {
            var newNode = _vm.AddNodeForAi("ImageSource", refName, 80, 120);
            srcDef = _vm.Config.ImageSources.FirstOrDefault(s => string.Equals(s.Name, newNode.RefName, StringComparison.OrdinalIgnoreCase));
        }
        if (srcDef == null)
            return AiToolExecutionResult.Fail("configure_image_source", "Không thể tạo/tìm ImageSourceDefinition.");

        srcDef.SourceType = sourceType;
        var filePath = GetStringArg(args, "filePath");
        var folderPath = GetStringArg(args, "folderPath");
        var camIdx = GetIntArg(args, "cameraIndex");
        var rtsp = GetStringArg(args, "rtspUrl");

        if (filePath != null)
        {
            if (sourceType == ImageSourceType.Pdf) srcDef.PdfPath = filePath;
            else srcDef.FilePath = filePath;
        }
        if (folderPath != null) srcDef.FolderPath = folderPath;
        if (camIdx.HasValue) srcDef.CameraIndex = camIdx.Value;
        if (rtsp != null) srcDef.RtspUrl = rtsp;

        _vm.ReloadImageSourceCacheForAi(srcDef);
        _vm.NotifyAiMutationCompleted();

        return AiToolExecutionResult.Ok("configure_image_source",
            $"Đã cấu hình ImageSource '{srcDef.Name}' -> {srcDef.SourceType}.",
            JsonSerializer.Serialize(new
            {
                srcDef.Name,
                sourceType = srcDef.SourceType.ToString(),
                srcDef.FilePath,
                srcDef.FolderPath,
                srcDef.CameraIndex,
                srcDef.RtspUrl
            }, VisionConfigPatchHelper.SerializerOptions));
    }

    private AiToolExecutionResult ExecuteAddNode(JsonElement args)
    {
        var toolType = GetStringArg(args, "toolType");
        if (string.IsNullOrWhiteSpace(toolType))
            return AiToolExecutionResult.Fail("add_node", "Thiếu tham số 'toolType'.");

        if (!VisionToolRegistry.Default.TryGet(toolType, out var desc))
            return AiToolExecutionResult.Fail("add_node", $"toolType '{toolType}' không hợp lệ. Gọi list_available_tools để xem danh sách.");

        var refName = GetStringArg(args, "refName");
        var x = GetDoubleArg(args, "x");
        var y = GetDoubleArg(args, "y");

        var node = _vm.AddNodeForAi(desc.ToolType, refName, x, y);

        var applied = new List<string>();
        var warnings = new List<string>();
        if (args.TryGetProperty("configPatch", out var patchEl) && patchEl.ValueKind == JsonValueKind.Object)
        {
            var def = VisionConfigPatchHelper.FindDefinition(_vm.Config, node.Type, node.RefName);
            if (def != null)
            {
                VisionConfigPatchHelper.ApplyPatch(def, patchEl, out applied, out warnings);
            }
        }

        if (args.TryGetProperty("connectFrom", out var connArr) && connArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in connArr.EnumerateArray())
            {
                var fromName = GetStringArg(c, "fromNode");
                if (string.IsNullOrWhiteSpace(fromName)) continue;
                var fromNode = _vm.FindNodeForAi(fromName);
                if (fromNode == null)
                {
                    warnings.Add($"Không tìm thấy node nguồn '{fromName}' để nối dây.");
                    continue;
                }
                fromNode.EnsurePortsInitialized();
                node.EnsurePortsInitialized();
                var fp = GetStringArg(c, "fromPort") ?? fromNode.OutPorts.FirstOrDefault()?.Name ?? "Out";
                var tp = GetStringArg(c, "toPort") ?? node.InPorts.FirstOrDefault()?.Name ?? "In";
                _vm.CreateEdge(fromNode, node, fp, tp);
            }
        }

        _vm.NotifyAiMutationCompleted();

        return AiToolExecutionResult.Ok("add_node",
            $"Đã thêm node '{node.RefName}' ({node.Type}).",
            JsonSerializer.Serialize(new
            {
                id = node.Id,
                type = node.Type,
                refName = node.RefName,
                inPorts = node.InPorts.Select(p => p.Name),
                outPorts = node.OutPorts.Select(p => p.Name),
                appliedFields = applied,
                warnings
            }, VisionConfigPatchHelper.SerializerOptions));
    }

    private AiToolExecutionResult ExecuteUpdateNodeConfig(JsonElement args)
    {
        var refName = GetStringArg(args, "refName");
        if (string.IsNullOrWhiteSpace(refName))
            return AiToolExecutionResult.Fail("update_node_config", "Thiếu tham số 'refName'.");

        if (!args.TryGetProperty("patch", out var patchEl) || patchEl.ValueKind != JsonValueKind.Object)
            return AiToolExecutionResult.Fail("update_node_config", "Thiếu tham số object 'patch'.");

        var node = _vm.FindNodeForAi(refName);
        if (node == null)
            return AiToolExecutionResult.Fail("update_node_config", $"Không tìm thấy node '{refName}'.");

        var def = VisionConfigPatchHelper.FindDefinition(_vm.Config, node.Type, node.RefName);
        if (def == null)
            return AiToolExecutionResult.Fail("update_node_config", $"Node '{node.RefName}' ({node.Type}) không có definition cấu hình.");

        VisionConfigPatchHelper.ApplyPatch(def, patchEl, out var applied, out var warnings);
        _vm.NotifyAiMutationCompleted();

        return AiToolExecutionResult.Ok("update_node_config",
            $"Đã cập nhật {applied.Count} trường của '{node.RefName}'.",
            JsonSerializer.Serialize(new { refName = node.RefName, appliedFields = applied, warnings }, VisionConfigPatchHelper.SerializerOptions));
    }

    private AiToolExecutionResult ExecuteRemoveNode(JsonElement args)
    {
        var refName = GetStringArg(args, "refName");
        var node = _vm.FindNodeForAi(refName);
        if (node == null)
            return AiToolExecutionResult.Fail("remove_node", $"Không tìm thấy node '{refName}'.");

        bool ok = _vm.RemoveNodeForAi(node);
        return ok
            ? AiToolExecutionResult.Ok("remove_node", $"Đã xóa node '{refName}'.")
            : AiToolExecutionResult.Fail("remove_node", $"Không thể xóa node '{refName}'.");
    }

    private AiToolExecutionResult ExecuteConnectNodes(JsonElement args)
    {
        var fromName = GetStringArg(args, "fromNode");
        var toName = GetStringArg(args, "toNode");
        var fromNode = _vm.FindNodeForAi(fromName);
        var toNode = _vm.FindNodeForAi(toName);

        if (fromNode == null) return AiToolExecutionResult.Fail("connect_nodes", $"Không tìm thấy node nguồn '{fromName}'.");
        if (toNode == null) return AiToolExecutionResult.Fail("connect_nodes", $"Không tìm thấy node đích '{toName}'.");

        fromNode.EnsurePortsInitialized();
        toNode.EnsurePortsInitialized();

        var fromPort = GetStringArg(args, "fromPort") ?? fromNode.OutPorts.FirstOrDefault()?.Name ?? "Out";
        var toPort = GetStringArg(args, "toPort") ?? toNode.InPorts.FirstOrDefault()?.Name ?? "In";

        _vm.CreateEdge(fromNode, toNode, fromPort, toPort);
        _vm.NotifyAiMutationCompleted();

        return AiToolExecutionResult.Ok("connect_nodes",
            $"Đã nối {fromNode.RefName}.{fromPort} -> {toNode.RefName}.{toPort}.");
    }

    private AiToolExecutionResult ExecuteDisconnectNodes(JsonElement args)
    {
        var fromName = GetStringArg(args, "fromNode");
        var toName = GetStringArg(args, "toNode");
        if (string.IsNullOrWhiteSpace(fromName) || string.IsNullOrWhiteSpace(toName))
            return AiToolExecutionResult.Fail("disconnect_nodes", "Cần truyền cả fromNode và toNode.");

        bool ok = _vm.RemoveEdgeForAi(fromName, toName, GetStringArg(args, "fromPort"), GetStringArg(args, "toPort"));
        return ok
            ? AiToolExecutionResult.Ok("disconnect_nodes", $"Đã gỡ kết nối {fromName} -> {toName}.")
            : AiToolExecutionResult.Fail("disconnect_nodes", $"Không tìm thấy cạnh nối {fromName} -> {toName}.");
    }

    private AiToolExecutionResult ExecuteTeachTemplate(JsonElement args)
    {
        var refName = GetStringArg(args, "refName");
        if (string.IsNullOrWhiteSpace(refName))
            return AiToolExecutionResult.Fail("teach_template", "Thiếu tham số 'refName'.");

        Roi? roi = null;
        if (args.TryGetProperty("templateRoi", out var roiEl) && roiEl.ValueKind == JsonValueKind.Object)
        {
            roi = JsonSerializer.Deserialize<Roi>(roiEl.GetRawText(), VisionConfigPatchHelper.SerializerOptions);
        }

        var (ok, message, savedPath) = _vm.TeachTemplateForAi(refName, roi);
        return ok
            ? AiToolExecutionResult.Ok("teach_template", message, JsonSerializer.Serialize(new { refName, savedPath }, VisionConfigPatchHelper.SerializerOptions))
            : AiToolExecutionResult.Fail("teach_template", message);
    }

    private AiToolExecutionResult ExecuteAutoLayoutGraph(JsonElement args)
    {
        bool fitView = GetBoolArg(args, "fitView") ?? true;
        _vm.AutoLayoutAllNodesForAi(fitView);
        return AiToolExecutionResult.Ok("auto_layout_graph", $"Đã sắp xếp lại {_vm.Nodes.Count} nodes trên Canvas.");
    }

    private async Task<AiToolExecutionResult> ExecuteRunJobAsync(JsonElement args, CancellationToken ct)
    {
        bool includeDetails = GetBoolArg(args, "includeDetails") ?? true;
        var (res, err) = await _vm.RunFlowForAiAsync(ct).ConfigureAwait(true);

        if (res == null)
        {
            return AiToolExecutionResult.Fail("run_job", err ?? "Flow không trả về kết quả.", BuildLastRunJson(includeDetails));
        }

        return AiToolExecutionResult.Ok("run_job",
            $"Chạy thử hoàn tất: {(res.Pass ? "PASS" : "NG")} ({res.Timings.TotalMs} ms).",
            BuildLastRunJson(includeDetails));
    }

    private AiToolExecutionResult ExecuteSetJobSettings(JsonElement args)
    {
        _vm.SetJobGlobalSettingsForAi(
            GetStringArg(args, "productCode"),
            GetDoubleArg(args, "pixelsPerMm"),
            GetIntArg(args, "stopPoint"),
            GetIntArg(args, "stepSize"),
            GetIntArg(args, "stopEa"));

        var warnings = new List<string>();
        var applied = new List<string>();
        if (_vm.Config != null && args.TryGetProperty("globalPreprocess", out var gp) && gp.ValueKind == JsonValueKind.Object)
        {
            VisionConfigPatchHelper.ApplyPatch(_vm.Config.Preprocess, gp, out applied, out warnings);
            _vm.NotifyAiMutationCompleted();
        }

        return AiToolExecutionResult.Ok("set_job_settings",
            "Đã cập nhật thông số Job.",
            JsonSerializer.Serialize(new
            {
                productCode = _vm.ProductCode,
                pixelsPerMm = _vm.PixelsPerMm,
                stopPoint = _vm.JobStopPoint,
                stepSize = _vm.JobStepSize,
                stopEa = _vm.JobStopEa,
                appliedPreprocessFields = applied,
                warnings
            }, VisionConfigPatchHelper.SerializerOptions));
    }

    private AiToolExecutionResult ExecuteSaveJob(JsonElement args)
    {
        var (ok, message, path) = _vm.SaveJobForAi(GetStringArg(args, "filePath"));
        return ok
            ? AiToolExecutionResult.Ok("save_job", message, JsonSerializer.Serialize(new { filePath = path }, VisionConfigPatchHelper.SerializerOptions))
            : AiToolExecutionResult.Fail("save_job", message);
    }

    private AiToolExecutionResult ExecuteOpenJob(JsonElement args)
    {
        var filePath = GetStringArg(args, "filePath");
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return AiToolExecutionResult.Fail("open_job", $"Tệp Job không tồn tại: '{filePath}'.");

        _vm.LoadJobFromFile(filePath, autoRun: false);
        return AiToolExecutionResult.Ok("open_job", $"Đã mở Job '{filePath}'.", BuildJobStateJson());
    }

    private AiToolExecutionResult ExecuteSelectNode(JsonElement args)
    {
        var refName = GetStringArg(args, "refName");
        var node = _vm.FindNodeForAi(refName);
        if (node == null)
            return AiToolExecutionResult.Fail("select_node", $"Không tìm thấy node '{refName}'.");

        _vm.SelectedNode = node;
        return AiToolExecutionResult.Ok("select_node", $"Đã chọn node '{node.RefName}'.");
    }
}
