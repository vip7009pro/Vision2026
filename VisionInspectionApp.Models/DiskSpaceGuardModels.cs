using System;
using System.Collections.Generic;

namespace VisionInspectionApp.Models;

public enum DiskSpaceStatusLevel
{
    Ok = 0,
    Warning = 1,
    Critical = 2,
    Unavailable = 3
}

public sealed class DiskSpaceGuardSettings
{
    public bool IsEnabled { get; set; } = true;
    public double WarningFreePercent { get; set; } = 15.0;
    public double WarningFreeGb { get; set; } = 10.0;
    public double CriticalFreePercent { get; set; } = 5.0;
    public double CriticalFreeGb { get; set; } = 3.0;
    public int CheckIntervalSeconds { get; set; } = 15;

    public DiskSpaceGuardSettings CloneSanitized()
    {
        var copy = new DiskSpaceGuardSettings
        {
            IsEnabled = IsEnabled,
            WarningFreePercent = WarningFreePercent,
            WarningFreeGb = WarningFreeGb,
            CriticalFreePercent = CriticalFreePercent,
            CriticalFreeGb = CriticalFreeGb,
            CheckIntervalSeconds = CheckIntervalSeconds
        };
        copy.Sanitize();
        return copy;
    }

    public void Sanitize()
    {
        if (double.IsNaN(WarningFreePercent) || double.IsInfinity(WarningFreePercent))
            WarningFreePercent = 15.0;
        WarningFreePercent = Math.Clamp(WarningFreePercent, 1.0, 95.0);

        if (double.IsNaN(CriticalFreePercent) || double.IsInfinity(CriticalFreePercent))
            CriticalFreePercent = 5.0;
        CriticalFreePercent = Math.Clamp(CriticalFreePercent, 0.5, WarningFreePercent);

        if (double.IsNaN(WarningFreeGb) || double.IsInfinity(WarningFreeGb))
            WarningFreeGb = 10.0;
        WarningFreeGb = Math.Max(0.5, WarningFreeGb);

        if (double.IsNaN(CriticalFreeGb) || double.IsInfinity(CriticalFreeGb))
            CriticalFreeGb = 3.0;
        CriticalFreeGb = Math.Clamp(CriticalFreeGb, 0.1, WarningFreeGb);

        CheckIntervalSeconds = Math.Clamp(CheckIntervalSeconds, 3, 300);
    }
}

public sealed record DiskDriveStatus(
    string DriveRoot,
    string MonitoredPath,
    long AvailableFreeBytes,
    long TotalSizeBytes,
    double FreeGb,
    double TotalGb,
    double FreePercent,
    DiskSpaceStatusLevel Level,
    string SummaryText);

public sealed record DiskSpaceGuardSnapshot(
    DateTime CheckedAtLocal,
    DiskSpaceStatusLevel WorstLevel,
    DiskDriveStatus? PrimaryDrive,
    IReadOnlyList<DiskDriveStatus> Drives,
    string AlertMessage,
    string CompactBadgeText,
    string DetailedToolTip)
{
    public bool IsAlertActive =>
        WorstLevel == DiskSpaceStatusLevel.Warning ||
        WorstLevel == DiskSpaceStatusLevel.Critical;
}
