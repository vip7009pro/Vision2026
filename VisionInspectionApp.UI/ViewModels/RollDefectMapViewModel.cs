using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Application.Services;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.ViewModels;

public sealed record DefectTypeSummaryRow(string DefectType, int Count, string PercentageText);

public partial class RollDefectMapViewModel : ObservableObject, IDisposable
{
    private const int MaxDisplayedDefectRows = 1000;
    private const int MaxDefectTypeSummaryRows = 8;

    private readonly RollDefectManager _defectManager;
    private readonly PlcMotionSyncService _motionSyncService;
    private readonly ShiftRegisterTracker _shiftRegisterTracker;
    private readonly Func<string>? _jobNameProvider;
    private readonly DispatcherTimer _refreshTimer;
    private long _lastPartRevision = -1;
    private long _lastDefectRevision = -1;
    private bool _disposed;

    [ObservableProperty]
    private RollSession? _session;

    [ObservableProperty]
    private string _jobName = "DefaultJob";

    [ObservableProperty]
    private double _currentWebPositionMm;

    [ObservableProperty]
    private long _totalPartsInspected;

    [ObservableProperty]
    private long _currentPartIndex;

    [ObservableProperty]
    private long _okPartsCount;

    [ObservableProperty]
    private long _ngPartsCount;

    [ObservableProperty]
    private long _dataRevision;

    [ObservableProperty]
    private IReadOnlyList<RollDefectItem> _defectsSnapshot = Array.Empty<RollDefectItem>();

    [ObservableProperty]
    private RollDefectItem? _selectedDefect;

    [ObservableProperty]
    private int _totalDefectsCount;

    [ObservableProperty]
    private int _rejectCount;

    [ObservableProperty]
    private int _warningCount;

    [ObservableProperty]
    private double _yieldRate = 100.0;

    [ObservableProperty]
    private int _pendingRejectCount;

    [ObservableProperty]
    private long _totalRejectsTriggered;

    [ObservableProperty]
    private string _defectListHeaderText = "📋 Danh Sách Khuyết Tật Theo STT Con Hàng (0 vết lỗi)";

    [ObservableProperty]
    private string _statusMessage = "Sẵn sàng giám sát bản đồ cuộn theo số thứ tự con hàng (#1 ➔ #N).";

    public ObservableCollection<RollDefectItem> DefectItems { get; } = new();
    public ObservableCollection<DefectTypeSummaryRow> DefectTypeSummaries { get; } = new();

    public bool HasSelectedDefect => SelectedDefect != null;

    public string SelectedDefectPartTitle => SelectedDefect != null
        ? $"Con hàng {SelectedDefect.PartIndexDisplay}"
        : string.Empty;

    public string SelectedDefectTypeText => SelectedDefect?.DefectType ?? string.Empty;

    public string SelectedDefectSeverityText => SelectedDefect?.Severity.ToString() ?? string.Empty;

    public string SelectedDefectDetailText => SelectedDefect == null
        ? string.Empty
        : (string.IsNullOrWhiteSpace(SelectedDefect.DetailMessage)
            ? "Không có mô tả chi tiết bổ sung."
            : SelectedDefect.DetailMessage);

    public string SelectedDefectPositionText
    {
        get
        {
            var d = SelectedDefect;
            if (d == null) return string.Empty;
            var parts = new List<string> { $"Vị trí trên ảnh: {d.HorizontalPosDisplay}" };
            if (d.BoundingBox.Width > 0 && d.BoundingBox.Height > 0)
            {
                parts.Add($"BBox: ({d.BoundingBox.X}, {d.BoundingBox.Y})");
                parts.Add($"Kích thước: {d.BoundingBox.Width}×{d.BoundingBox.Height} px");
            }
            if (d.Area_Mm2 > 0)
            {
                parts.Add($"Diện tích: {d.Area_Mm2:F2} mm²");
            }
            return string.Join("  •  ", parts);
        }
    }

    public string SelectedDefectTimestampText => SelectedDefect != null
        ? SelectedDefect.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff (dd/MM/yyyy)")
        : string.Empty;

    public bool HasMultipleDefectsOnSelectedPart
    {
        get
        {
            var d = SelectedDefect;
            if (d == null) return false;
            long targetPart = ResolvePartIndex(d);
            int count = 0;
            for (int i = 0; i < DefectsSnapshot.Count; i++)
            {
                if (ResolvePartIndex(DefectsSnapshot[i]) == targetPart)
                {
                    count++;
                    if (count > 1) return true;
                }
            }
            return false;
        }
    }

    public string SelectedDefectSamePartText
    {
        get
        {
            var d = SelectedDefect;
            if (d == null) return string.Empty;
            long targetPart = ResolvePartIndex(d);
            var samePart = DefectsSnapshot.Where(x => ResolvePartIndex(x) == targetPart).ToList();
            if (samePart.Count <= 1) return string.Empty;
            string types = string.Join(" • ", samePart.Select(x => x.DefectType).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
            return $"Con hàng #{targetPart:N0} có tổng cộng {samePart.Count} vết lỗi: {types}";
        }
    }

    private static long ResolvePartIndex(RollDefectItem d) =>
        d.PartIndex > 0 ? d.PartIndex : Math.Max(1L, d.FrameIndex);

    partial void OnSelectedDefectChanged(RollDefectItem? value)
    {
        NotifySelectedDefectDetailsChanged();
        if (value != null)
        {
            StatusMessage = $"🔍 Đang xem chi tiết lỗi tại {value.PartIndexDisplay} — {value.DefectType}";
        }
    }

    private void NotifySelectedDefectDetailsChanged()
    {
        OnPropertyChanged(nameof(HasSelectedDefect));
        OnPropertyChanged(nameof(SelectedDefectPartTitle));
        OnPropertyChanged(nameof(SelectedDefectTypeText));
        OnPropertyChanged(nameof(SelectedDefectSeverityText));
        OnPropertyChanged(nameof(SelectedDefectDetailText));
        OnPropertyChanged(nameof(SelectedDefectPositionText));
        OnPropertyChanged(nameof(SelectedDefectTimestampText));
        OnPropertyChanged(nameof(HasMultipleDefectsOnSelectedPart));
        OnPropertyChanged(nameof(SelectedDefectSamePartText));
    }

    [RelayCommand]
    private void ClearSelectedDefect()
    {
        SelectedDefect = null;
    }

    [RelayCommand]
    private void SelectPreviousDefect()
    {
        if (DefectsSnapshot.Count == 0) return;
        if (SelectedDefect == null)
        {
            SelectedDefect = DefectsSnapshot[DefectsSnapshot.Count - 1];
            return;
        }

        int idx = -1;
        for (int i = 0; i < DefectsSnapshot.Count; i++)
        {
            if (ReferenceEquals(DefectsSnapshot[i], SelectedDefect))
            {
                idx = i;
                break;
            }
        }
        if (idx > 0) SelectedDefect = DefectsSnapshot[idx - 1];
        else if (idx < 0) SelectedDefect = DefectsSnapshot[DefectsSnapshot.Count - 1];
    }

    [RelayCommand]
    private void SelectNextDefect()
    {
        if (DefectsSnapshot.Count == 0) return;
        if (SelectedDefect == null)
        {
            SelectedDefect = DefectsSnapshot[0];
            return;
        }

        int idx = -1;
        for (int i = 0; i < DefectsSnapshot.Count; i++)
        {
            if (ReferenceEquals(DefectsSnapshot[i], SelectedDefect))
            {
                idx = i;
                break;
            }
        }
        if (idx >= 0 && idx + 1 < DefectsSnapshot.Count) SelectedDefect = DefectsSnapshot[idx + 1];
        else if (idx < 0) SelectedDefect = DefectsSnapshot[0];
    }

    public RollDefectMapViewModel(
        RollDefectManager defectManager,
        PlcMotionSyncService motionSyncService,
        ShiftRegisterTracker shiftRegisterTracker,
        Func<string>? jobNameProvider = null)
    {
        _defectManager = defectManager ?? throw new ArgumentNullException(nameof(defectManager));
        _motionSyncService = motionSyncService ?? throw new ArgumentNullException(nameof(motionSyncService));
        _shiftRegisterTracker = shiftRegisterTracker ?? throw new ArgumentNullException(nameof(shiftRegisterTracker));
        _jobNameProvider = jobNameProvider;

        Session = _defectManager.CurrentSession;
        UpdateMetrics();

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _refreshTimer.Tick += (_, _) => UpdateMetrics();
        _refreshTimer.Start();
    }

    public void RefreshNow() => UpdateMetrics();

    private void UpdateMetrics()
    {
        if (_disposed) return;

        CurrentWebPositionMm = _motionSyncService.CurrentWebPositionMm;
        PendingRejectCount = _shiftRegisterTracker.PendingCount;
        TotalRejectsTriggered = _shiftRegisterTracker.TotalRejectsTriggered;

        long partRev = _defectManager.PartRevision;
        if (partRev == _lastPartRevision && ReferenceEquals(Session, _defectManager.CurrentSession))
        {
            return;
        }

        var snap = _defectManager.GetSnapshot();
        _lastPartRevision = snap.PartRevision;

        Session = _defectManager.CurrentSession;
        JobName = string.IsNullOrWhiteSpace(snap.JobName) ? "DefaultJob" : snap.JobName;
        TotalPartsInspected = snap.TotalPartsInspected;
        CurrentPartIndex = snap.TotalPartsInspected;
        OkPartsCount = snap.OkPartsCount;
        NgPartsCount = snap.NgPartsCount;
        TotalDefectsCount = snap.TotalDefectsCount;
        RejectCount = snap.RejectCount;
        WarningCount = snap.WarningCount;
        YieldRate = snap.QualityYieldPercentage;
        DataRevision = snap.PartRevision;

        if (snap.DefectRevision != _lastDefectRevision)
        {
            _lastDefectRevision = snap.DefectRevision;
            DefectsSnapshot = snap.Defects;
            RebuildDefectLists(snap.Defects);
        }
    }

    private void RebuildDefectLists(IReadOnlyList<RollDefectItem> defects)
    {
        DefectItems.Clear();
        DefectTypeSummaries.Clear();

        if (defects.Count == 0)
        {
            SelectedDefect = null;
            DefectListHeaderText = "📋 Danh Sách Khuyết Tật Theo STT Con Hàng (0 vết lỗi)";
            return;
        }

        // Hiển thị mới nhất lên trên, giới hạn 1.000 dòng để giữ DataGrid mượt
        int start = Math.Max(0, defects.Count - MaxDisplayedDefectRows);
        for (int i = defects.Count - 1; i >= start; i--)
        {
            DefectItems.Add(defects[i]);
        }

        if (SelectedDefect != null && !defects.Contains(SelectedDefect))
        {
            SelectedDefect = null;
        }
        else if (SelectedDefect != null)
        {
            NotifySelectedDefectDetailsChanged();
        }

        DefectListHeaderText = defects.Count > MaxDisplayedDefectRows
            ? $"📋 Danh Sách Khuyết Tật Theo STT Con Hàng (hiển thị {MaxDisplayedDefectRows:N0}/{defects.Count:N0} lỗi mới nhất)"
            : $"📋 Danh Sách Khuyết Tật Theo STT Con Hàng ({defects.Count:N0} vết lỗi)";

        var groups = defects
            .GroupBy(d => string.IsNullOrWhiteSpace(d.DefectType) ? "Defect" : d.DefectType, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Type, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDefectTypeSummaryRows);

        foreach (var g in groups)
        {
            double pct = g.Count * 100.0 / defects.Count;
            DefectTypeSummaries.Add(new DefectTypeSummaryRow(g.Type, g.Count, $"{pct:F0}%"));
        }
    }

    [RelayCommand]
    private void ExportJson()
    {
        var sessionClone = _defectManager.CreateSessionClone();
        if (sessionClone.TotalPartsInspected == 0 && sessionClone.Defects.Count == 0)
        {
            MessageBox.Show("Phiên cuộn hiện tại chưa có dữ liệu con hàng hoặc vết lỗi để xuất!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Xuất Dữ Liệu Cuộn Sang JSON",
            Filter = "JSON Files (*.json)|*.json|All Files (*.*)|*.*",
            FileName = $"Roll_{sessionClone.RollId}_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                RollReportExporter.ExportToJson(sessionClone, dlg.FileName);
                StatusMessage = $"Đã xuất dữ liệu JSON thành công: {Path.GetFileName(dlg.FileName)}";
                MessageBox.Show($"Đã xuất dữ liệu JSON thành công!\nĐường dẫn: {dlg.FileName}", "Xuất Báo Cáo Cuộn", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Lỗi khi xuất JSON: {ex.Message}", "Lỗi Xuất File", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var sessionClone = _defectManager.CreateSessionClone();
        if (sessionClone.Defects.Count == 0)
        {
            MessageBox.Show("Phiên cuộn hiện tại chưa có dữ liệu vết lỗi để xuất danh sách CSV!", "Thông Báo", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Xuất Danh Sách Lỗi Theo Con Hàng Sang CSV",
            Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*",
            FileName = $"DefectList_{sessionClone.RollId}_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                RollReportExporter.ExportToCsv(sessionClone, dlg.FileName);
                StatusMessage = $"Đã xuất danh sách lỗi CSV thành công: {Path.GetFileName(dlg.FileName)}";
                MessageBox.Show($"Đã xuất danh sách lỗi CSV thành công!\nĐường dẫn: {dlg.FileName}", "Xuất Báo Cáo Cuộn", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Lỗi khi xuất CSV: {ex.Message}", "Lỗi Xuất File", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    [RelayCommand]
    private void ExportHtml()
    {
        var sessionClone = _defectManager.CreateSessionClone();

        var dlg = new SaveFileDialog
        {
            Title = "Xuất Chứng Chỉ Chất Lượng Cuộn Sang HTML",
            Filter = "HTML Files (*.html)|*.html|All Files (*.*)|*.*",
            FileName = $"RollCertificate_{sessionClone.RollId}_{DateTime.Now:yyyyMMdd_HHmmss}.html"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                RollReportExporter.ExportToHtmlCertificate(sessionClone, dlg.FileName);
                StatusMessage = $"Đã xuất chứng chỉ HTML thành công: {Path.GetFileName(dlg.FileName)}";

                var res = MessageBox.Show($"Đã xuất chứng chỉ HTML thành công!\nBạn có muốn mở ngay trên trình duyệt web không?", "Xuất Chứng Chỉ Chất Lượng", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (res == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = dlg.FileName,
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Lỗi khi xuất HTML: {ex.Message}", "Lỗi Xuất File", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    [RelayCommand]
    private void ResetSession()
    {
        var res = MessageBox.Show(
            "Bạn có chắc chắn muốn bắt đầu một Phiên Cuộn Mới không?\nDữ liệu bản đồ cuộn hiện tại sẽ được xóa và số thứ tự con hàng sẽ reset về #0.",
            "Khởi Tạo Phiên Cuộn Mới",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            string? jobName = _jobNameProvider?.Invoke();
            _defectManager.StartNewSession(
                $"ROLL_{DateTime.Now:yyyyMMdd_HHmmss}",
                _defectManager.CurrentSession.RollWidthMm,
                0.0,
                jobName);
            _shiftRegisterTracker.Reset();
            SelectedDefect = null;
            _lastPartRevision = -1;
            _lastDefectRevision = -1;
            UpdateMetrics();
            StatusMessage = "Đã khởi tạo Phiên Cuộn Mới — số thứ tự con hàng đã reset về #0.";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshTimer.Stop();
    }
}
