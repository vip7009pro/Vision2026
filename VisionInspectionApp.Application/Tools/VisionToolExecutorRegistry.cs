using System;
using System.Collections.Generic;
using System.Linq;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Tools;

/// <summary>
/// Registry trung tâm cho toàn bộ <see cref="IVisionToolExecutor"/> plugins trong pipeline kiểm tra.
/// Hỗ trợ mở rộng plugin động qua <see cref="Register"/> và tự động xử lý PopulateOriginFailed
/// cho toàn bộ tool đã đăng ký mà không cần khối 340 dòng thủ công trong InspectionService.Pipeline.cs.
/// </summary>
public sealed class VisionToolExecutorRegistry
{
    public static VisionToolExecutorRegistry Default { get; } = CreateDefault();

    private readonly List<IVisionToolExecutor> _executors = new();
    private readonly Dictionary<string, IVisionToolExecutor> _byType = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IVisionToolExecutor> All => _executors;

    public void Register(IVisionToolExecutor executor)
    {
        if (executor is null) throw new ArgumentNullException(nameof(executor));
        if (string.IsNullOrWhiteSpace(executor.ToolType))
            throw new ArgumentException("ToolType must not be empty.", nameof(executor));

        _executors.RemoveAll(e => string.Equals(e.ToolType, executor.ToolType, StringComparison.OrdinalIgnoreCase));
        _executors.Add(executor);
        _executors.Sort((a, b) =>
        {
            int cmp = a.Stage.CompareTo(b.Stage);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        _byType[executor.ToolType] = executor;
    }

    public bool TryGet(string? toolType, out IVisionToolExecutor executor)
    {
        if (!string.IsNullOrWhiteSpace(toolType) && _byType.TryGetValue(toolType, out var found))
        {
            executor = found;
            return true;
        }
        executor = null!;
        return false;
    }

    public void PopulateAllOriginFailed(VisionConfig config, InspectionResult result)
    {
        if (config is null || result is null) return;
        foreach (var exec in _executors)
        {
            exec.PopulateOriginFailed(config, result);
        }
    }

    private static VisionToolExecutorRegistry CreateDefault()
    {
        var r = new VisionToolExecutorRegistry();
        // Đăng ký toàn bộ executor mặc định theo đúng thứ tự Stage & Order
        Services.Pipeline.DefaultVisionToolExecutors.RegisterAll(r);
        return r;
    }
}
