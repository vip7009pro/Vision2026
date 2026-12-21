using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

public interface IDriveSpaceProbe
{
    bool TryGetDriveInfo(string driveRoot, out long availableFreeBytes, out long totalSizeBytes);
}

public sealed class SystemDriveSpaceProbe : IDriveSpaceProbe
{
    public bool TryGetDriveInfo(string driveRoot, out long availableFreeBytes, out long totalSizeBytes)
    {
        availableFreeBytes = 0;
        totalSizeBytes = 0;
        try
        {
            if (string.IsNullOrWhiteSpace(driveRoot))
                return false;

            var driveInfo = new DriveInfo(driveRoot);
            if (!driveInfo.IsReady)
                return false;

            availableFreeBytes = driveInfo.AvailableFreeSpace;
            totalSizeBytes = driveInfo.TotalSize;
            return totalSizeBytes > 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Giám sát dung lượng trống của các ổ đĩa chứa thư mục lưu ảnh.
/// Chỉ phát cảnh báo lên UI — không tự xóa ảnh và không chặn lưu ảnh.
/// </summary>
public sealed class DiskSpaceGuardService
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
    private readonly IDriveSpaceProbe _probe;

    public DiskSpaceGuardSnapshot? LatestSnapshot { get; private set; }
    public event EventHandler<DiskSpaceGuardSnapshot>? StatusEvaluated;

    public DiskSpaceGuardService(IDriveSpaceProbe? probe = null)
    {
        _probe = probe ?? new SystemDriveSpaceProbe();
    }

    public DiskSpaceGuardSnapshot EvaluatePaths(IEnumerable<string>? folderPaths, DiskSpaceGuardSettings? settings = null)
    {
        var effectiveSettings = (settings ?? new DiskSpaceGuardSettings()).CloneSanitized();
        var monitoredTargets = ResolveMonitoredDrives(folderPaths);

        var statuses = new List<DiskDriveStatus>(monitoredTargets.Count);
        foreach (var (driveRoot, monitoredPath) in monitoredTargets)
        {
            if (_probe.TryGetDriveInfo(driveRoot, out long freeBytes, out long totalBytes) && totalBytes > 0)
            {
                double freeGb = Math.Max(0.0, freeBytes / BytesPerGb);
                double totalGb = Math.Max(0.0, totalBytes / BytesPerGb);
                double freePercent = Math.Clamp(freeBytes * 100.0 / totalBytes, 0.0, 100.0);

                var level = DiskSpaceStatusLevel.Ok;
                if (effectiveSettings.IsEnabled)
                {
                    if (freePercent <= effectiveSettings.CriticalFreePercent || freeGb <= effectiveSettings.CriticalFreeGb)
                        level = DiskSpaceStatusLevel.Critical;
                    else if (freePercent <= effectiveSettings.WarningFreePercent || freeGb <= effectiveSettings.WarningFreeGb)
                        level = DiskSpaceStatusLevel.Warning;
                }

                string label = FormatDriveLabel(driveRoot);
                string summary = $"{label} trống {freeGb:F1} / {totalGb:F1} GB ({freePercent:F1}%)";
                statuses.Add(new DiskDriveStatus(driveRoot, monitoredPath, freeBytes, totalBytes, freeGb, totalGb, freePercent, level, summary));
            }
            else
            {
                string label = FormatDriveLabel(driveRoot);
                statuses.Add(new DiskDriveStatus(driveRoot, monitoredPath, 0, 0, 0, 0, 0, DiskSpaceStatusLevel.Unavailable, $"{label} không sẵn sàng"));
            }
        }

        var primaryDrive = statuses
            .OrderByDescending(s => GetSeverityRank(s.Level))
            .ThenBy(s => s.Level == DiskSpaceStatusLevel.Unavailable ? double.MaxValue : s.FreeGb)
            .FirstOrDefault();

        var worstLevel = primaryDrive?.Level ?? DiskSpaceStatusLevel.Unavailable;
        var alertMessage = BuildAlertMessage(primaryDrive, worstLevel);
        var compactBadge = BuildCompactBadgeText(primaryDrive, worstLevel);
        var tooltip = BuildDetailedToolTip(statuses, effectiveSettings);

        var snapshot = new DiskSpaceGuardSnapshot(
            DateTime.Now,
            worstLevel,
            primaryDrive,
            statuses,
            alertMessage,
            compactBadge,
            tooltip);

        LatestSnapshot = snapshot;
        StatusEvaluated?.Invoke(this, snapshot);
        return snapshot;
    }

    private static List<(string DriveRoot, string MonitoredPath)> ResolveMonitoredDrives(IEnumerable<string>? folderPaths)
    {
        var result = new List<(string DriveRoot, string MonitoredPath)>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (folderPaths is not null)
        {
            foreach (var raw in folderPaths)
            {
                if (TryExtractLocalDriveRoot(raw, out var driveRoot, out var normalizedPath) &&
                    seenRoots.Add(driveRoot))
                {
                    result.Add((driveRoot, normalizedPath));
                }
            }
        }

        if (result.Count == 0)
        {
            var fallback = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (TryExtractLocalDriveRoot(fallback, out var fallbackRoot, out var fallbackPath) &&
                seenRoots.Add(fallbackRoot))
            {
                result.Add((fallbackRoot, fallbackPath));
            }
        }

        return result;
    }

    private static bool TryExtractLocalDriveRoot(string? rawPath, out string driveRoot, out string normalizedPath)
    {
        driveRoot = string.Empty;
        normalizedPath = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        try
        {
            var trimmed = rawPath.Trim();
            // Bỏ qua đường dẫn mạng UNC (\\server\share) vì DriveInfo không hỗ trợ đáng tin cậy
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;

            // Nếu chuỗi chứa placeholder (VD: {ProductName}), cắt đến đoạn trước dấu '{' để lấy thư mục gốc hợp lệ
            int braceIdx = trimmed.IndexOf('{');
            if (braceIdx >= 0)
            {
                trimmed = trimmed[..braceIdx].TrimEnd('\\', '/');
            }

            if (string.IsNullOrWhiteSpace(trimmed))
                return false;

            var root = Path.GetPathRoot(trimmed);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            // Chỉ chấp nhận drive root local dạng "C:\" (tránh đường dẫn tương đối "\" không có drive letter)
            if (root.Length < 2 || root[1] != ':')
                return false;

            driveRoot = root.Length == 2 ? root + @"\" : root;
            normalizedPath = trimmed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int GetSeverityRank(DiskSpaceStatusLevel level) => level switch
    {
        DiskSpaceStatusLevel.Critical => 3,
        DiskSpaceStatusLevel.Warning => 2,
        DiskSpaceStatusLevel.Ok => 1,
        _ => 0
    };

    private static string FormatDriveLabel(string driveRoot) =>
        string.IsNullOrWhiteSpace(driveRoot) ? "--" : driveRoot.TrimEnd('\\', '/');

    private static string BuildCompactBadgeText(DiskDriveStatus? primary, DiskSpaceStatusLevel worstLevel)
    {
        if (primary is null || primary.Level == DiskSpaceStatusLevel.Unavailable)
            return "Disk: --";

        var label = FormatDriveLabel(primary.DriveRoot);
        return worstLevel switch
        {
            DiskSpaceStatusLevel.Critical => $"{label} {primary.FreeGb:F1} GB (!)",
            DiskSpaceStatusLevel.Warning => $"{label} {primary.FreeGb:F1} GB (!)",
            _ => $"{label} {primary.FreeGb:F1} GB"
        };
    }

    private static string BuildAlertMessage(DiskDriveStatus? primary, DiskSpaceStatusLevel worstLevel)
    {
        if (primary is null)
            return string.Empty;

        string driveLabel = FormatDriveLabel(primary.DriveRoot);
        return worstLevel switch
        {
            DiskSpaceStatusLevel.Critical =>
                $"🚨 Ổ đĩa {driveLabel} SẮP ĐẦY NGHIÊM TRỌNG: chỉ còn {primary.FreeGb:F1} GB / {primary.TotalGb:F1} GB ({primary.FreePercent:F1}%). Vui lòng dọn dung lượng ngay để tránh gián đoạn lưu ảnh NG!",
            DiskSpaceStatusLevel.Warning =>
                $"⚠️ Ổ đĩa {driveLabel} sắp hết dung lượng: còn {primary.FreeGb:F1} GB / {primary.TotalGb:F1} GB ({primary.FreePercent:F1}%). Vui lòng kiểm tra và giải phóng dung lượng ổ đĩa.",
            _ => string.Empty
        };
    }

    private static string BuildDetailedToolTip(IReadOnlyList<DiskDriveStatus> statuses, DiskSpaceGuardSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("💿 Giám sát dung lượng ổ đĩa lưu ảnh (chỉ cảnh báo UI, không tự xóa)");
        if (statuses.Count == 0)
        {
            sb.Append("Không có ổ đĩa cục bộ nào được theo dõi.");
            return sb.ToString();
        }

        foreach (var d in statuses)
        {
            string icon = d.Level switch
            {
                DiskSpaceStatusLevel.Critical => "🚨",
                DiskSpaceStatusLevel.Warning => "⚠️",
                DiskSpaceStatusLevel.Ok => "✅",
                _ => "❓"
            };
            sb.AppendLine($"{icon} {d.SummaryText} — {d.MonitoredPath}");
        }

        sb.Append(settings.IsEnabled
            ? $"Ngưỡng: Cảnh báo <= {settings.WarningFreePercent:0.#}% hoặc {settings.WarningFreeGb:0.#} GB | Nguy hiểm <= {settings.CriticalFreePercent:0.#}% hoặc {settings.CriticalFreeGb:0.#} GB (nhấn để mở thư mục)"
            : "Trạng thái: Đang tắt cảnh báo Disk Space Guard");
        return sb.ToString();
    }
}
