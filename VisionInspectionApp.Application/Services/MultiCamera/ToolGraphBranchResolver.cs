using System;
using System.Collections.Generic;
using System.Linq;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;

namespace VisionInspectionApp.Application.Services.MultiCamera;

/// <summary>
/// Kết quả phân tách nhánh camera từ ToolGraph (Approach 1).
/// </summary>
public sealed class BranchResolutionResult
{
    public const string MasterBranchKey = "__MASTER__";

    /// <summary>Map NodeId -> tên ImageSource sở hữu (hoặc "__MASTER__").</summary>
    public Dictionary<string, string> NodeBranchById { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Map tên ImageSource -> danh sách NodeId thuộc nhánh theo thứ tự duyệt BFS.</summary>
    public Dictionary<string, List<string>> BranchNodesBySource { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Map (ToolType, RefName) -> tên ImageSource sở hữu (hoặc "__MASTER__").</summary>
    public Dictionary<string, string> ToolRefBranchByKey { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Map tên ImageSource -> tên Origin/BranchOrigin thuộc nhánh đó.</summary>
    public Dictionary<string, string> OriginNameByBranch { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Danh sách cảnh báo khi nối dây pixel tool từ nhánh camera này sang nhánh camera khác.</summary>
    public List<string> CrossCameraViolations { get; } = new();

    /// <summary>Danh sách NodeId thuộc vùng Master (nhận từ >= 2 nhánh camera hợp lệ).</summary>
    public List<string> MasterNodeIds { get; } = new();

    public static string MakeToolRefKey(string? toolType, string? refName)
    {
        var canonical = VisionToolRegistry.Default.TryGet(toolType, out var desc)
            ? desc.ToolType
            : (toolType ?? string.Empty);
        return $"{canonical}::{refName ?? string.Empty}";
    }

    public string? GetBranchForToolRef(string? toolType, string? refName)
    {
        if (string.IsNullOrWhiteSpace(refName)) return null;
        return ToolRefBranchByKey.TryGetValue(MakeToolRefKey(toolType, refName), out var branch)
            ? branch
            : null;
    }
}

/// <summary>
/// Bộ phân giải sở hữu nhánh Camera (DAG Branch Ownership) trên 1 Graph Canvas chung.
/// Hỗ trợ phát hiện lỗi nối dây chéo pixel giữa các camera (Cross-Camera Guard).
/// </summary>
public static class ToolGraphBranchResolver
{
    private static readonly HashSet<string> AllowedCrossBranchNodeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "MasterJudge",
        "Condition",
        "ResultView",
        "PlcWrite",
        "PlcBatchWrite",
        "ResultTransfer",
        "DBNode",
        "Database",
        "Text",
        "TextNode"
    };

    public static bool CanAcceptMultipleCameraBranches(string? nodeType)
        => !string.IsNullOrWhiteSpace(nodeType) && AllowedCrossBranchNodeTypes.Contains(nodeType.Trim());

    public static BranchResolutionResult Resolve(VisionConfig? config)
    {
        var result = new BranchResolutionResult();
        if (config == null) return result;

        var graph = config.ToolGraph;
        var nodes = graph?.Nodes ?? new List<ToolGraphNode>();
        var edges = graph?.Edges ?? new List<ToolGraphEdge>();

        var enabledSources = (config.ImageSources ?? new List<ImageSourceDefinition>())
            .Where(s => s != null && s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
            .ToList();

        // Fallback: chưa có ImageSource hoặc chỉ có 1 camera -> mọi node thuộc nhánh duy nhất.
        if (enabledSources.Count <= 1)
        {
            string defaultBranch = enabledSources.FirstOrDefault()?.Name ?? "Camera 1";
            result.BranchNodesBySource[defaultBranch] = new List<string>();
            foreach (var node in nodes)
            {
                if (node == null || string.IsNullOrWhiteSpace(node.Id)) continue;
                bool isMasterType = VisionToolRegistry.Default.IsSameToolType(node.Type, "MasterJudge");
                string assigned = isMasterType ? BranchResolutionResult.MasterBranchKey : defaultBranch;
                result.NodeBranchById[node.Id] = assigned;
                result.ToolRefBranchByKey[BranchResolutionResult.MakeToolRefKey(node.Type, node.RefName)] = assigned;
                if (isMasterType)
                {
                    result.MasterNodeIds.Add(node.Id);
                }
                else
                {
                    result.BranchNodesBySource[defaultBranch].Add(node.Id);
                }

                if (IsOriginNodeType(node.Type) && !string.IsNullOrWhiteSpace(node.RefName) && !result.OriginNameByBranch.ContainsKey(defaultBranch))
                {
                    result.OriginNameByBranch[defaultBranch] = node.RefName;
                }
            }
            return result;
        }

        // Xây map node và adjacency list
        var nodeById = nodes
            .Where(n => n != null && !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var outgoing = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in edges)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.FromNodeId) || string.IsNullOrWhiteSpace(e.ToNodeId))
                continue;
            if (!nodeById.ContainsKey(e.FromNodeId) || !nodeById.ContainsKey(e.ToNodeId))
                continue;

            if (!outgoing.TryGetValue(e.FromNodeId, out var list))
            {
                list = new List<string>();
                outgoing[e.FromNodeId] = list;
            }
            list.Add(e.ToNodeId);
        }

        // Tập các nguồn camera có thể chạm tới từng node
        var reachingSources = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in enabledSources)
        {
            result.BranchNodesBySource[src.Name] = new List<string>();
        }

        foreach (var src in enabledSources)
        {
            var rootNode = nodes.FirstOrDefault(n =>
                n != null &&
                VisionToolRegistry.Default.IsSameToolType(n.Type, "ImageSource") &&
                string.Equals(n.RefName, src.Name, StringComparison.OrdinalIgnoreCase));
            if (rootNode == null || string.IsNullOrWhiteSpace(rootNode.Id)) continue;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootNode.Id };
            var queue = new Queue<string>();
            queue.Enqueue(rootNode.Id);

            while (queue.Count > 0)
            {
                var currentId = queue.Dequeue();
                if (!reachingSources.TryGetValue(currentId, out var srcSet))
                {
                    srcSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    reachingSources[currentId] = srcSet;
                }
                srcSet.Add(src.Name);

                if (outgoing.TryGetValue(currentId, out var nextIds))
                {
                    foreach (var nextId in nextIds)
                    {
                        if (visited.Add(nextId))
                        {
                            queue.Enqueue(nextId);
                        }
                    }
                }
            }
        }

        // Gán nhánh sở hữu & phát hiện vi phạm chéo camera
        foreach (var node in nodeById.Values)
        {
            bool isMasterNodeType = VisionToolRegistry.Default.IsSameToolType(node.Type, "MasterJudge");
            reachingSources.TryGetValue(node.Id, out var sources);
            int sourceCount = sources?.Count ?? 0;

            if (isMasterNodeType || (sourceCount >= 2 && CanAcceptMultipleCameraBranches(node.Type)))
            {
                result.NodeBranchById[node.Id] = BranchResolutionResult.MasterBranchKey;
                result.ToolRefBranchByKey[BranchResolutionResult.MakeToolRefKey(node.Type, node.RefName)] = BranchResolutionResult.MasterBranchKey;
                result.MasterNodeIds.Add(node.Id);
                continue;
            }

            if (sourceCount == 1)
            {
                string owner = sources!.First();
                result.NodeBranchById[node.Id] = owner;
                result.ToolRefBranchByKey[BranchResolutionResult.MakeToolRefKey(node.Type, node.RefName)] = owner;
                result.BranchNodesBySource[owner].Add(node.Id);

                if (IsOriginNodeType(node.Type) && !string.IsNullOrWhiteSpace(node.RefName) && !result.OriginNameByBranch.ContainsKey(owner))
                {
                    result.OriginNameByBranch[owner] = node.RefName;
                }
                continue;
            }

            if (sourceCount >= 2)
            {
                var srcList = string.Join(", ", sources!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                result.CrossCameraViolations.Add(
                    $"Node '{node.RefName}' ({node.Type}) nhận dữ liệu ảnh chéo từ nhiều camera ({srcList}). Chỉ node MasterJudge / PLC / Logic mới được nhận nhiều nhánh camera.");
                // Giữ owner đầu tiên để hiển thị ổn định trên Canvas kèm cảnh báo
                string fallbackOwner = sources!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First();
                result.NodeBranchById[node.Id] = fallbackOwner;
                result.ToolRefBranchByKey[BranchResolutionResult.MakeToolRefKey(node.Type, node.RefName)] = fallbackOwner;
                result.BranchNodesBySource[fallbackOwner].Add(node.Id);
                continue;
            }

            // Node cô lập chưa nối dây từ ImageSource nào -> gán tạm nhánh Master
            result.NodeBranchById[node.Id] = BranchResolutionResult.MasterBranchKey;
            result.ToolRefBranchByKey[BranchResolutionResult.MakeToolRefKey(node.Type, node.RefName)] = BranchResolutionResult.MasterBranchKey;
            result.MasterNodeIds.Add(node.Id);
        }

        // Bổ sung phát hiện cạnh trực tiếp từ pixel-node thuộc nhánh A sang pixel-node thuộc nhánh B
        foreach (var e in edges)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.FromNodeId) || string.IsNullOrWhiteSpace(e.ToNodeId))
                continue;
            if (!nodeById.TryGetValue(e.FromNodeId, out var fromNode) || !nodeById.TryGetValue(e.ToNodeId, out var toNode))
                continue;
            if (CanAcceptMultipleCameraBranches(toNode.Type))
                continue;

            if (reachingSources.TryGetValue(fromNode.Id, out var fromSrcs) &&
                reachingSources.TryGetValue(toNode.Id, out var toSrcs))
            {
                if (fromSrcs.Count == 1 && toSrcs.Count == 1)
                {
                    string f = fromSrcs.First();
                    string t = toSrcs.First();
                    if (!string.Equals(f, t, StringComparison.OrdinalIgnoreCase))
                    {
                        result.CrossCameraViolations.Add(
                            $"Không được nối dây từ '{fromNode.RefName}' ({f}) sang '{toNode.RefName}' ({t}).");
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Kiểm tra nhanh trước khi cho phép tạo edge mới trên Canvas: cấm nối chéo pixel tool giữa 2 nhánh camera.
    /// </summary>
    public static bool ValidateNewEdge(
        VisionConfig? config,
        ToolGraphNode? fromNode,
        ToolGraphNode? toNode,
        out string? errorMessage)
    {
        errorMessage = null;
        if (config == null || fromNode == null || toNode == null || !config.IsMultiCameraJob)
            return true;

        if (CanAcceptMultipleCameraBranches(toNode.Type))
            return true;

        var resolved = Resolve(config);
        if (!resolved.NodeBranchById.TryGetValue(fromNode.Id, out var fromBranch) ||
            !resolved.NodeBranchById.TryGetValue(toNode.Id, out var toBranch))
        {
            return true;
        }

        if (string.Equals(fromBranch, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toBranch, BranchResolutionResult.MasterBranchKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(fromBranch, toBranch, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = $"Không thể nối trực tiếp '{fromNode.RefName}' ({fromBranch}) sang '{toNode.RefName}' ({toBranch}). Hãy nối cả 2 nhánh vào node MasterJudge.";
            return false;
        }

        return true;
    }

    private static bool IsOriginNodeType(string? nodeType)
        => VisionToolRegistry.Default.IsSameToolType(nodeType, "Origin") ||
           VisionToolRegistry.Default.IsSameToolType(nodeType, "BranchOrigin");
}
