using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using VisionInspectionApp.Application.Services.MultiCamera;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;

namespace VisionInspectionApp.Application;

public partial class InspectionService
{
    /// <summary>
    /// Chạy pipeline kiểm tra đa camera song song trên 1 gói frame đồng bộ (2×25MP+).
    /// - Mỗi nhánh camera dùng ảnh, hiệu chuẩn (PixelsPerMm/ChessboardCalibration) và Origin riêng.
    /// - Lỗi Origin của nhánh CAM1 được cô lập hoàn toàn, KHÔNG chặn nhánh CAM2.
    /// - Tổng hợp kết quả cuối cùng qua MasterJudge (AllPass / AnyPass / CustomExpression) + mã PLC Int16.
    /// </summary>
    public InspectionResult Inspect(
        IReadOnlyDictionary<string, Mat> framesBySourceName,
        VisionConfig config,
        DB.Services.IDbManagerService? dbManagerOverride = null,
        InspectionExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));
        if (framesBySourceName is null) throw new ArgumentNullException(nameof(framesBySourceName));

        _licenseService?.AssertCanExecuteInspection();

        var enabledSources = (config.ImageSources ?? new List<ImageSourceDefinition>())
            .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
            .ToList();

        // Fallback single-camera path nếu job chỉ có 0 hoặc 1 camera
        if (enabledSources.Count <= 1)
        {
            var singleSource = enabledSources.FirstOrDefault();
            Mat? singleFrame = null;
            if (singleSource != null)
            {
                TryFindFrame(framesBySourceName, singleSource, out singleFrame);
            }
            singleFrame ??= framesBySourceName.Values.FirstOrDefault(m => m != null && !m.IsDisposed && !m.Empty());
            if (singleFrame == null)
            {
                var missingRes = new InspectionResult { Pass = false };
                if (singleSource != null)
                {
                    missingRes.BranchResults[singleSource.Name] = new CameraBranchResult
                    {
                        CameraSourceName = singleSource.Name,
                        CameraSlotId = singleSource.CameraSlotId,
                        IsPass = false,
                        IsSyncTimeout = true,
                        FailureReason = "Missing frame"
                    };
                }
                missingRes.MasterJudge = EvaluateMasterJudge(config, missingRes.BranchResults);
                return missingRes;
            }

            var singleRes = Inspect(singleFrame, config, dbManagerOverride, options);
            if (singleSource != null)
            {
                singleRes.BranchResults[singleSource.Name] = BuildBranchResult(singleSource, singleRes, singleRes.Timings.TotalMs);
                singleRes.BranchDetailResults[singleSource.Name] = singleRes;
                singleRes.MasterJudge = EvaluateMasterJudge(config, singleRes.BranchResults);
                singleRes.Pass = singleRes.MasterJudge.IsPass;
            }
            return singleRes;
        }

        var swTotal = Stopwatch.StartNew();
        var branchResolution = ToolGraphBranchResolver.Resolve(config);
        var masterResult = new InspectionResult();

        double totalMegapixels = 0.0;
        foreach (var src in enabledSources)
        {
            if (TryFindFrame(framesBySourceName, src, out var f) && f != null && !f.IsDisposed && !f.Empty())
            {
                totalMegapixels += (f.Width * (double)f.Height) / 1_000_000.0;
            }
        }

        int maxWorkers = PerformanceSettings.Default.ResolveEffectiveWorkerCountForMultiCamera(
            Environment.ProcessorCount,
            enabledSources.Count,
            totalMegapixels);
        int branchParallelism = Math.Clamp(Math.Min(enabledSources.Count, maxWorkers), 1, enabledSources.Count);
        int perBranchHeavyTools = Math.Max(1, Math.Clamp(
            PerformanceSettings.Default.ResolveEffectiveMaxConcurrentHeavyTools(
                Environment.ProcessorCount,
                activeWorkers: branchParallelism,
                config.MaxConcurrentHeavyTools),
            1,
            Math.Max(1, Environment.ProcessorCount / branchParallelism)));

        var branchOptions = new InspectionExecutionOptions
        {
            CaptureDebugImages = options?.CaptureDebugImages ?? true,
            DeferPostFlowSideEffects = true,
            EnableTracking = false,
            EnableStaticTemplateCache = options?.EnableStaticTemplateCache ?? true,
            MaxConcurrentHeavyToolsOverride = options?.MaxConcurrentHeavyToolsOverride ?? perBranchHeavyTools,
            SessionContext = options?.SessionContext,
            SessionContextProvider = options?.SessionContextProvider
        };

        var perBranchOutcomes = new ConcurrentBag<(ImageSourceDefinition Source, CameraBranchResult Summary, InspectionResult? Detail)>();

        Parallel.ForEach(
            enabledSources,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = branchParallelism,
                CancellationToken = cancellationToken
            },
            source =>
            {
                var swBranch = Stopwatch.StartNew();
                if (!TryFindFrame(framesBySourceName, source, out var frame) || frame == null || frame.IsDisposed || frame.Empty())
                {
                    swBranch.Stop();
                    perBranchOutcomes.Add((source, new CameraBranchResult
                    {
                        CameraSourceName = source.Name,
                        CameraSlotId = source.CameraSlotId,
                        IsPass = false,
                        IsSyncTimeout = true,
                        FailureReason = $"Sync Timeout / Missing Frame ({source.Name})",
                        ProcessingTimeMs = swBranch.Elapsed.TotalMilliseconds
                    }, null));
                    return;
                }

                try
                {
                    var branchConfig = BuildBranchScopedConfig(config, source, branchResolution, enabledSources);
                    var perBranchOptions = new InspectionExecutionOptions
                    {
                        CaptureDebugImages = branchOptions.CaptureDebugImages,
                        DeferPostFlowSideEffects = branchOptions.DeferPostFlowSideEffects,
                        EnableTracking = branchOptions.EnableTracking,
                        EnableStaticTemplateCache = branchOptions.EnableStaticTemplateCache,
                        MaxConcurrentHeavyToolsOverride = branchOptions.MaxConcurrentHeavyToolsOverride,
                        SessionContext = branchOptions.SessionContext,
                        SessionContextProvider = branchOptions.SessionContextProvider,
                        CameraBranchFolderName = source.Name
                    };
                    var branchRes = Inspect(frame, branchConfig, dbManagerOverride, perBranchOptions);
                    swBranch.Stop();
                    var summary = BuildBranchResult(source, branchRes, swBranch.Elapsed.TotalMilliseconds);
                    perBranchOutcomes.Add((source, summary, branchRes));
                }
                catch (Exception ex)
                {
                    swBranch.Stop();
                    perBranchOutcomes.Add((source, new CameraBranchResult
                    {
                        CameraSourceName = source.Name,
                        CameraSlotId = source.CameraSlotId,
                        IsPass = false,
                        IsSyncTimeout = false,
                        FailureReason = ex.Message,
                        ProcessingTimeMs = swBranch.Elapsed.TotalMilliseconds
                    }, null));
                }
            });

        // Gộp kết quả tất cả các nhánh về masterResult theo thứ tự camera ổn định
        foreach (var src in enabledSources)
        {
            var outcome = perBranchOutcomes.FirstOrDefault(o =>
                string.Equals(o.Source.Name, src.Name, StringComparison.OrdinalIgnoreCase));
            if (outcome.Source == null) continue;

            masterResult.BranchResults[src.Name] = outcome.Summary;
            if (outcome.Detail != null)
            {
                masterResult.BranchDetailResults[src.Name] = outcome.Detail;
                MergeBranchInspectionResult(masterResult, outcome.Detail);
            }
        }

        // Đánh giá MasterJudge sau khi toàn bộ nhánh hoàn tất
        masterResult.MasterJudge = EvaluateMasterJudge(config, masterResult.BranchResults);
        masterResult.Pass = masterResult.MasterJudge.IsPass;

        swTotal.Stop();
        masterResult.Timings.TotalMs = (int)swTotal.ElapsedMilliseconds;

        // Post-inspection side effects (nếu được phép)
        if (!(options?.DeferPostFlowSideEffects ?? false))
        {
            ExecutePostInspectionSideEffects(config, masterResult, dbManagerOverride);
        }

        return masterResult;
    }

    private static bool TryFindFrame(
        IReadOnlyDictionary<string, Mat> framesBySourceName,
        ImageSourceDefinition source,
        out Mat? frame)
    {
        if (framesBySourceName.TryGetValue(source.Name, out var byName) && byName != null)
        {
            frame = byName;
            return true;
        }
        if (!string.IsNullOrWhiteSpace(source.CameraSlotId) &&
            framesBySourceName.TryGetValue(source.CameraSlotId, out var bySlot) && bySlot != null)
        {
            frame = bySlot;
            return true;
        }
        foreach (var kv in framesBySourceName)
        {
            if (string.Equals(kv.Key, source.Name, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(source.CameraSlotId) && string.Equals(kv.Key, source.CameraSlotId, StringComparison.OrdinalIgnoreCase)))
            {
                frame = kv.Value;
                return true;
            }
        }
        frame = null;
        return false;
    }

    private static VisionConfig BuildBranchScopedConfig(
        VisionConfig globalConfig,
        ImageSourceDefinition branchSource,
        BranchResolutionResult branchResolution,
        List<ImageSourceDefinition> enabledSources)
    {
        bool isFirstBranch = string.Equals(enabledSources[0].Name, branchSource.Name, StringComparison.OrdinalIgnoreCase);

        var branchConfig = new VisionConfig
        {
            ProductCode = $"{globalConfig.ProductCode}__{branchSource.CameraSlotId}",
            ProductName = globalConfig.ProductName,
            PixelsPerMm = branchSource.PixelsPerMm > 0.0001 ? branchSource.PixelsPerMm : globalConfig.PixelsPerMm,
            PixelsPerMmX = branchSource.PixelsPerMmX > 0.0001 ? branchSource.PixelsPerMmX : globalConfig.PixelsPerMmX,
            PixelsPerMmY = branchSource.PixelsPerMmY > 0.0001 ? branchSource.PixelsPerMmY : globalConfig.PixelsPerMmY,
            ChessboardCalibration = branchSource.ChessboardCalibration ?? globalConfig.ChessboardCalibration,
            MaxConcurrentHeavyTools = globalConfig.MaxConcurrentHeavyTools,
            Preprocess = globalConfig.Preprocess,
            DefectConfig = isFirstBranch ? globalConfig.DefectConfig : new DefectInspectionConfig(),
            Plcs = globalConfig.Plcs,
            PlcTags = globalConfig.PlcTags,
            Databases = globalConfig.Databases,
            ImageSources = new List<ImageSourceDefinition> { branchSource }
        };

        // Chọn Origin riêng của nhánh (ưu tiên config.Origins theo BranchResolutionResult)
        PointDefinition? branchOrigin = null;
        if (branchResolution.OriginNameByBranch.TryGetValue(branchSource.Name, out var originRefName) &&
            !string.IsNullOrWhiteSpace(originRefName))
        {
            branchOrigin = globalConfig.Origins?.FirstOrDefault(o =>
                o != null && string.Equals(o.Name, originRefName, StringComparison.OrdinalIgnoreCase));
            if (branchOrigin == null && globalConfig.Origin != null &&
                string.Equals(globalConfig.Origin.Name, originRefName, StringComparison.OrdinalIgnoreCase))
            {
                branchOrigin = globalConfig.Origin;
            }
        }
        if (branchOrigin == null && isFirstBranch && globalConfig.Origin != null)
        {
            branchOrigin = globalConfig.Origin;
        }
        branchConfig.Origin = branchOrigin ?? new PointDefinition();

        // Chỉ giữ các graph node thuộc nhánh này (để IsToolActiveInGraph chính xác)
        if (branchResolution.BranchNodesBySource.TryGetValue(branchSource.Name, out var branchNodeIds))
        {
            var nodeIdSet = new HashSet<string>(branchNodeIds, StringComparer.OrdinalIgnoreCase);
            branchConfig.ToolGraph = new ToolGraph
            {
                Nodes = globalConfig.ToolGraph.Nodes.Where(n => n != null && nodeIdSet.Contains(n.Id)).ToList(),
                Edges = globalConfig.ToolGraph.Edges.Where(e => e != null && nodeIdSet.Contains(e.FromNodeId) && nodeIdSet.Contains(e.ToNodeId)).ToList()
            };
        }

        // Lọc các tool thuộc nhánh camera này qua VisionToolRegistry
        foreach (var desc in VisionToolRegistry.Default.All)
        {
            if (string.Equals(desc.ToolType, "ImageSource", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(desc.ToolType, "Origin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(desc.ToolType, "BranchOrigin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(desc.ToolType, "MasterJudge", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(desc.ToolType, "ResultView", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var srcList = desc.GetCollection(globalConfig);
            var dstList = desc.GetCollection(branchConfig);
            if (srcList == null || dstList == null || srcList.Count == 0) continue;

            foreach (var item in srcList)
            {
                if (item == null) continue;
                var refName = desc.GetDefinitionName(item);
                var assignedBranch = branchResolution.GetBranchForToolRef(desc.ToolType, refName);
                if (string.Equals(assignedBranch, branchSource.Name, StringComparison.OrdinalIgnoreCase))
                {
                    dstList.Add(item);
                }
            }
        }

        return branchConfig;
    }

    private static CameraBranchResult BuildBranchResult(ImageSourceDefinition source, InspectionResult detail, double elapsedMs)
    {
        int passed = 0;
        int failed = 0;
        string? failReason = null;

        if (detail.Origin != null)
        {
            if (detail.Origin.Pass) passed++;
            else { failed++; failReason ??= $"Origin '{detail.Origin.Name}' NG"; }
        }
        foreach (var p in detail.Points) { if (p.Pass) passed++; else { failed++; failReason ??= $"Point '{p.Name}' NG"; } }
        foreach (var b in detail.BlobDetections) { if (b.Pass) passed++; else { failed++; failReason ??= $"Blob '{b.Name}' NG"; } }
        foreach (var sc in detail.SurfaceCompares) { if (sc.Pass) passed++; else { failed++; failReason ??= $"SurfaceCompare '{sc.Name}' NG"; } }
        foreach (var cc in detail.ContourCompares) { if (cc.Pass) passed++; else { failed++; failReason ??= $"ContourCompare '{cc.Name}' NG"; } }
        foreach (var oc in detail.ObjectCountings) { if (oc.Pass) passed++; else { failed++; failReason ??= $"ObjectCounting '{oc.Name}' NG"; } }
        foreach (var cd in detail.CodeDetections) { if (cd.Pass) passed++; else { failed++; failReason ??= $"Code '{cd.Name}' NG"; } }
        foreach (var ocr in detail.Ocrs) { if (ocr.Pass) passed++; else { failed++; failReason ??= $"OCR '{ocr.Name}' NG"; } }
        foreach (var d in detail.Distances) { if (d.Pass) passed++; else { failed++; failReason ??= $"Distance '{d.Name}' NG"; } }
        foreach (var cond in detail.Conditions) { if (cond.Pass) passed++; else { failed++; failReason ??= $"Condition '{cond.Name}' NG"; } }

        return new CameraBranchResult
        {
            CameraSourceName = source.Name,
            CameraSlotId = source.CameraSlotId,
            IsPass = detail.Pass,
            IsSyncTimeout = false,
            FailureReason = detail.Pass ? null : (failReason ?? "Branch NG"),
            ProcessingTimeMs = elapsedMs,
            PassedToolsCount = passed,
            FailedToolsCount = failed
        };
    }

    private static void MergeBranchInspectionResult(InspectionResult target, InspectionResult branch)
    {
        if (target.Origin == null && branch.Origin != null)
        {
            target.Origin = branch.Origin;
        }
        if (branch.Origin != null && !string.IsNullOrWhiteSpace(branch.Origin.Name))
        {
            target.OriginsByName[branch.Origin.Name] = branch.Origin;
        }
        foreach (var kv in branch.OriginsByName)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
            {
                target.OriginsByName[kv.Key] = kv.Value;
            }
        }
        target.Points.AddRange(branch.Points);
        target.Lines.AddRange(branch.Lines);
        target.Distances.AddRange(branch.Distances);
        target.LineToLineDistances.AddRange(branch.LineToLineDistances);
        target.PointToLineDistances.AddRange(branch.PointToLineDistances);
        target.SegmentLineDistances.AddRange(branch.SegmentLineDistances);
        target.Angles.AddRange(branch.Angles);
        target.Conditions.AddRange(branch.Conditions);
        target.BlobDetections.AddRange(branch.BlobDetections);
        target.SurfaceCompares.AddRange(branch.SurfaceCompares);
        target.Crops.AddRange(branch.Crops);
        target.ColorDiffs.AddRange(branch.ColorDiffs);
        target.ImgArithmetics.AddRange(branch.ImgArithmetics);
        target.CreatePoints.AddRange(branch.CreatePoints);
        target.CreateLines.AddRange(branch.CreateLines);
        target.CreateRects.AddRange(branch.CreateRects);
        target.CreateCircles.AddRange(branch.CreateCircles);
        target.ContourCompares.AddRange(branch.ContourCompares);
        target.ObjectCountings.AddRange(branch.ObjectCountings);
        target.LinePairDetections.AddRange(branch.LinePairDetections);
        target.EdgePairs.AddRange(branch.EdgePairs);
        target.EdgePairDetections.AddRange(branch.EdgePairDetections);
        target.CircleFinders.AddRange(branch.CircleFinders);
        target.Diameters.AddRange(branch.Diameters);
        target.Calipers.AddRange(branch.Calipers);
        target.CodeDetections.AddRange(branch.CodeDetections);
        target.Ocrs.AddRange(branch.Ocrs);
        target.ImageOutputs.AddRange(branch.ImageOutputs);
        target.DbResults.AddRange(branch.DbResults);
        target.PlcReads.AddRange(branch.PlcReads);
        target.PlcWrites.AddRange(branch.PlcWrites);
        target.PlcWaits.AddRange(branch.PlcWaits);
        target.PlcTriggers.AddRange(branch.PlcTriggers);
        target.PlcBatchReads.AddRange(branch.PlcBatchReads);
        target.PlcBatchWrites.AddRange(branch.PlcBatchWrites);
        target.Defects ??= branch.Defects;

        foreach (var kv in branch.Timings.NodeTimings)
        {
            target.Timings.NodeTimings[kv.Key] = kv.Value;
        }
    }

    public static MasterJudgeResult EvaluateMasterJudge(
        VisionConfig config,
        IReadOnlyDictionary<string, CameraBranchResult> branchResults)
    {
        var def = config?.MasterJudges?.FirstOrDefault(m => m != null && m.IsEnabled) ?? new MasterJudgeDefinition();
        var passMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var slotToSourceName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in branchResults)
        {
            passMap[kv.Key] = kv.Value.IsPass;
            if (!string.IsNullOrWhiteSpace(kv.Value.CameraSlotId))
            {
                slotToSourceName[kv.Value.CameraSlotId] = kv.Key;
            }
        }

        // Lọc các nhánh bắt buộc
        var activeKeys = (def.RequiredBranches != null && def.RequiredBranches.Count > 0)
            ? def.RequiredBranches
                .Select(req => passMap.ContainsKey(req) ? req : (slotToSourceName.TryGetValue(req, out var mapped) ? mapped : req))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : passMap.Keys.ToList();

        bool isPass;
        if (activeKeys.Count == 0)
        {
            isPass = false;
        }
        else if (def.Mode == MasterJudgeMode.AnyPass)
        {
            isPass = activeKeys.Any(k => passMap.TryGetValue(k, out bool p) && p);
        }
        else if (def.Mode == MasterJudgeMode.CustomExpression && !string.IsNullOrWhiteSpace(def.CustomExpression))
        {
            var tokenValues = new Dictionary<string, bool>(passMap, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in branchResults)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value.CameraSlotId))
                {
                    tokenValues[kv.Value.CameraSlotId] = kv.Value.IsPass;
                }
            }
            isPass = EvaluateBooleanExpression(def.CustomExpression, tokenValues);
        }
        else
        {
            isPass = activeKeys.All(k => passMap.TryGetValue(k, out bool p) && p);
        }

        // Xác định mã số PLC Int16 (ưu tiên BranchNgPlcCodes khi đúng 1 nhánh lỗi)
        short plcCode = isPass ? def.PassPlcCode : def.NgPlcCode;
        if (!isPass && def.BranchNgPlcCodes != null && def.BranchNgPlcCodes.Count > 0)
        {
            var failedBranches = activeKeys.Where(k => !passMap.TryGetValue(k, out bool p) || !p).ToList();
            if (failedBranches.Count == 1)
            {
                string failedKey = failedBranches[0];
                if (def.BranchNgPlcCodes.TryGetValue(failedKey, out short byName))
                {
                    plcCode = byName;
                }
                else if (branchResults.TryGetValue(failedKey, out var br) &&
                         !string.IsNullOrWhiteSpace(br.CameraSlotId) &&
                         def.BranchNgPlcCodes.TryGetValue(br.CameraSlotId, out short bySlot))
                {
                    plcCode = bySlot;
                }
            }
        }

        string summary = string.Join(" | ", branchResults.Values.Select(b =>
            $"{(string.IsNullOrWhiteSpace(b.CameraSlotId) ? b.CameraSourceName : b.CameraSlotId)}:{(b.IsPass ? "OK" : (b.IsSyncTimeout ? "TIMEOUT" : "NG"))}"));

        return new MasterJudgeResult
        {
            Name = string.IsNullOrWhiteSpace(def.Name) ? "MasterJudge1" : def.Name,
            IsPass = isPass,
            Mode = def.Mode,
            PlcNumericCode = plcCode,
            Summary = summary,
            BranchPassMap = passMap
        };
    }

    /// <summary>
    /// Parser biểu thức logic an toàn (hỗ trợ &&, ||, !, dấu ngoặc, AND, OR, NOT) cho MasterJudge.
    /// </summary>
    public static bool EvaluateBooleanExpression(string expression, IReadOnlyDictionary<string, bool> variables)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;

        // Chuẩn hóa AND/OR/NOT thành && / || / !
        var normalized = expression
            .Replace(" AND ", " && ", StringComparison.OrdinalIgnoreCase)
            .Replace(" OR ", " || ", StringComparison.OrdinalIgnoreCase)
            .Replace("NOT ", "!", StringComparison.OrdinalIgnoreCase);

        var tokens = TokenizeBoolExpr(normalized);
        int pos = 0;

        bool ParseOr()
        {
            bool left = ParseAnd();
            while (pos < tokens.Count && tokens[pos] == "||")
            {
                pos++;
                bool right = ParseAnd();
                left = left || right;
            }
            return left;
        }

        bool ParseAnd()
        {
            bool left = ParseUnary();
            while (pos < tokens.Count && tokens[pos] == "&&")
            {
                pos++;
                bool right = ParseUnary();
                left = left && right;
            }
            return left;
        }

        bool ParseUnary()
        {
            if (pos < tokens.Count && tokens[pos] == "!")
            {
                pos++;
                return !ParseUnary();
            }
            if (pos < tokens.Count && tokens[pos] == "(")
            {
                pos++;
                bool inner = ParseOr();
                if (pos < tokens.Count && tokens[pos] == ")") pos++;
                return inner;
            }
            if (pos >= tokens.Count) return false;
            string ident = tokens[pos++].Trim();
            if (bool.TryParse(ident, out bool lit)) return lit;
            if (variables.TryGetValue(ident, out bool val)) return val;
            return false;
        }

        try
        {
            return ParseOr();
        }
        catch
        {
            return false;
        }
    }

    private static List<string> TokenizeBoolExpr(string expr)
    {
        var list = new List<string>();
        int i = 0;
        while (i < expr.Length)
        {
            char c = expr[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '(' || c == ')' || c == '!') { list.Add(c.ToString()); i++; continue; }
            if (c == '&' && i + 1 < expr.Length && expr[i + 1] == '&') { list.Add("&&"); i += 2; continue; }
            if (c == '|' && i + 1 < expr.Length && expr[i + 1] == '|') { list.Add("||"); i += 2; continue; }

            int start = i;
            while (i < expr.Length && expr[i] != '(' && expr[i] != ')' && expr[i] != '!' && expr[i] != '&' && expr[i] != '|')
            {
                i++;
            }
            var word = expr[start..i].Trim();
            if (!string.IsNullOrEmpty(word)) list.Add(word);
        }
        return list;
    }
}
