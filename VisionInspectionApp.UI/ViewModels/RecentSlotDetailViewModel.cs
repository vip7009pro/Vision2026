using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels;

/// <summary>
/// ViewModel cho cửa sổ xem bảng kết quả kiểm tra chi tiết của một con hàng trên thanh 20 nấc.
/// Tự động cập nhật theo nấc đang hiển thị (hoặc nấc ghim) mà không làm gián đoạn Live View.
/// </summary>
public sealed partial class RecentSlotDetailViewModel : ObservableObject
{
    private static readonly Brush OkFgBrush = CreateFrozenBrush(Color.FromRgb(16, 185, 129));
    private static readonly Brush OkBgBrush = CreateFrozenBrush(Color.FromArgb(32, 16, 185, 129));
    private static readonly Brush NgFgBrush = CreateFrozenBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush NgBgBrush = CreateFrozenBrush(Color.FromArgb(36, 239, 68, 68));
    private static readonly Brush EmptyFgBrush = CreateFrozenBrush(Color.FromRgb(107, 114, 128));
    private static readonly Brush EmptyBgBrush = CreateFrozenBrush(Color.FromArgb(24, 107, 114, 128));

    private static Brush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly List<ToolEditorViewModel.SpecResultRow> _allSpecRows = new();

    [ObservableProperty]
    private string _windowTitle = "📋 Kết Quả Kiểm Tra Chi Tiết Nấc 20 Nấc";

    [ObservableProperty]
    private string _slotDisplayHeader = "Chưa chọn nấc";

    [ObservableProperty]
    private string _timestampText = "--:--:--.---";

    [ObservableProperty]
    private string _statusText = "--";

    [ObservableProperty]
    private bool _isOk;

    [ObservableProperty]
    private bool _isNg;

    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private Brush _statusForegroundBrush = EmptyFgBrush;

    [ObservableProperty]
    private Brush _statusBorderBrush = EmptyFgBrush;

    [ObservableProperty]
    private Brush _statusBadgeBgBrush = EmptyBgBrush;

    [ObservableProperty]
    private string _totalTimeMsText = "0.0";

    [ObservableProperty]
    private string _originScoreText = string.Empty;

    [ObservableProperty]
    private string _ngReasonsText = string.Empty;

    [ObservableProperty]
    private string _savedImagePath = string.Empty;

    [ObservableProperty]
    private bool _hasSavedImagePath;

    [ObservableProperty]
    private string _emptyStateMessage = "Hãy chọn một nấc có dữ liệu trên thanh 20 nấc (1–20) để xem bảng kết quả chi tiết.";

    [ObservableProperty]
    private int _totalToolCount;

    [ObservableProperty]
    private int _passToolCount;

    [ObservableProperty]
    private int _ngToolCount;

    [ObservableProperty]
    private string _filteredCountSummaryText = "0 mục";

    [ObservableProperty]
    private bool _showOnlyNg;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _specValueHeader = "Value (px)";

    [ObservableProperty]
    private bool _hasOutOfTotalTimingChip;

    public ObservableCollection<ToolEditorViewModel.SpecResultRow> FilteredSpecResults { get; } = new();
    public ObservableCollection<ConditionResult> Conditions { get; } = new();
    public ObservableCollection<ToolEditorViewModel.CodeDetectionRow> CodeDetectionResults { get; } = new();
    public ObservableCollection<ToolEditorViewModel.OcrResultRow> OcrResults { get; } = new();
    public ObservableCollection<ToolEditorViewModel.ToolTimingRow> ToolTimings { get; } = new();
    public ObservableCollection<ToolEditorViewModel.TimingChipRow> TimingBreakdown { get; } = new();

    public bool HasConditions => Conditions.Count > 0;
    public bool HasCodeDetections => CodeDetectionResults.Count > 0;
    public bool HasOcrs => OcrResults.Count > 0;
    public bool HasToolTimings => ToolTimings.Count > 0;
    public bool HasTimingBreakdown => TimingBreakdown.Count > 0;
    public bool HasOriginScoreText => !string.IsNullOrWhiteSpace(OriginScoreText);

    partial void OnShowOnlyNgChanged(bool value) => ApplySpecFilter();
    partial void OnSearchTextChanged(string value) => ApplySpecFilter();
    partial void OnOriginScoreTextChanged(string value) => OnPropertyChanged(nameof(HasOriginScoreText));

    public void UpdateFromSlot(
        ToolEditorViewModel.RecentPartInspectionSlotItem? item,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        bool isPinned,
        VisionConfig? config,
        string blobDistanceUnit = "px")
    {
        if (item == null)
        {
            Clear(selectedSlotIndex, isPinned);
            return;
        }

        int selectedDisplay = selectedSlotIndex >= 0 ? selectedSlotIndex + 1 : 0;
        int resolvedDisplay = resolvedSlotIndex >= 0 ? resolvedSlotIndex + 1 : selectedDisplay;
        string pinPrefix = isPinned ? "📌 Đang ghim " : string.Empty;
        string slotLabel = selectedSlotIndex >= 0 && resolvedSlotIndex >= 0 && resolvedSlotIndex != selectedSlotIndex
            ? $"Nấc #{resolvedDisplay} (NG sau #{selectedDisplay})"
            : (selectedDisplay > 0 ? $"Nấc #{selectedDisplay}" : "Con hàng");

        SlotDisplayHeader = $"{pinPrefix}{slotLabel}";
        TimestampText = item.FormattedTimestamp;
        WindowTitle = $"📋 Kết Quả Chi Tiết — {SlotDisplayHeader} • {TimestampText}";

        SavedImagePath = item.SavedImagePath ?? string.Empty;
        HasSavedImagePath = !string.IsNullOrWhiteSpace(SavedImagePath) && File.Exists(SavedImagePath);

        var res = item.Result;
        if (res == null)
        {
            HasResult = false;
            IsOk = item.IsOk;
            IsNg = !item.IsOk;
            StatusText = item.StatusText;
            StatusForegroundBrush = item.IsOk ? OkFgBrush : NgFgBrush;
            StatusBorderBrush = item.IsOk ? OkFgBrush : NgFgBrush;
            StatusBadgeBgBrush = item.IsOk ? OkBgBrush : NgBgBrush;
            TotalTimeMsText = "0.0";
            OriginScoreText = string.Empty;
            NgReasonsText = item.NgReason ?? string.Empty;
            EmptyStateMessage = $"⚠️ {SlotDisplayHeader} lúc {TimestampText} chưa có đối tượng InspectionResult chi tiết.";
            ClearTables();
            return;
        }

        HasResult = true;
        IsOk = res.Pass;
        IsNg = !res.Pass;
        StatusText = res.Pass ? "OK" : "NG";
        StatusForegroundBrush = res.Pass ? OkFgBrush : NgFgBrush;
        StatusBorderBrush = res.Pass ? OkFgBrush : NgFgBrush;
        StatusBadgeBgBrush = res.Pass ? OkBgBrush : NgBgBrush;
        TotalTimeMsText = $"{res.Timings.TotalMs:0.0}";
        OriginScoreText = InspectionResultSummaryBuilder.BuildOriginScoreText(res);
        NgReasonsText = res.Pass ? string.Empty : InspectionResultSummaryBuilder.BuildNgReasonsText(res);
        SpecValueHeader = InspectionResultSummaryBuilder.IsConfigCalibrated(config) ? "Value (mm)" : "Value (px)";

        _allSpecRows.Clear();
        _allSpecRows.AddRange(InspectionResultSummaryBuilder.BuildSpecResultRows(
            res,
            config,
            blobDistanceUnit,
            includeAllTools: true));

        TotalToolCount = _allSpecRows.Count;
        PassToolCount = _allSpecRows.Count(r => r.Pass);
        NgToolCount = _allSpecRows.Count(r => !r.Pass);

        ApplySpecFilter();

        Conditions.Clear();
        if (res.Conditions != null)
        {
            foreach (var c in res.Conditions)
            {
                Conditions.Add(c);
            }
        }
        OnPropertyChanged(nameof(HasConditions));

        CodeDetectionResults.Clear();
        foreach (var row in InspectionResultSummaryBuilder.BuildCodeDetectionRows(res))
        {
            CodeDetectionResults.Add(row);
        }
        OnPropertyChanged(nameof(HasCodeDetections));

        OcrResults.Clear();
        foreach (var row in InspectionResultSummaryBuilder.BuildOcrRows(res))
        {
            OcrResults.Add(row);
        }
        OnPropertyChanged(nameof(HasOcrs));

        ToolTimings.Clear();
        foreach (var row in InspectionResultSummaryBuilder.BuildToolTimingRows(res))
        {
            ToolTimings.Add(row);
        }
        OnPropertyChanged(nameof(HasToolTimings));

        TimingBreakdown.Clear();
        var chips = InspectionResultSummaryBuilder.BuildTimingBreakdownChips(res, config, out var hasOutOfTotal);
        foreach (var chip in chips)
        {
            TimingBreakdown.Add(chip);
        }
        HasOutOfTotalTimingChip = hasOutOfTotal;
        OnPropertyChanged(nameof(HasTimingBreakdown));
    }

    public void Clear(int selectedSlotIndex = -1, bool isPinned = false)
    {
        HasResult = false;
        IsOk = false;
        IsNg = false;
        StatusText = "--";
        StatusForegroundBrush = EmptyFgBrush;
        StatusBorderBrush = EmptyFgBrush;
        StatusBadgeBgBrush = EmptyBgBrush;
        TotalTimeMsText = "0.0";
        OriginScoreText = string.Empty;
        NgReasonsText = string.Empty;
        SavedImagePath = string.Empty;
        HasSavedImagePath = false;

        if (selectedSlotIndex >= 0)
        {
            int selectedDisplay = selectedSlotIndex + 1;
            SlotDisplayHeader = isPinned ? $"📌 Đang ghim Nấc #{selectedDisplay}" : $"Nấc #{selectedDisplay}";
            TimestampText = "--:--:--.---";
            WindowTitle = $"📋 Kết Quả Chi Tiết — {SlotDisplayHeader}";
            EmptyStateMessage = $"⚪ Nấc #{selectedDisplay} chưa có dữ liệu sản phẩm.";
        }
        else
        {
            SlotDisplayHeader = "Chưa chọn nấc";
            TimestampText = "--:--:--.---";
            WindowTitle = "📋 Kết Quả Kiểm Tra Chi Tiết Nấc 20 Nấc";
            EmptyStateMessage = "Hãy chọn một nấc có dữ liệu trên thanh 20 nấc (1–20) để xem bảng kết quả chi tiết.";
        }

        ClearTables();
    }

    private void ClearTables()
    {
        _allSpecRows.Clear();
        FilteredSpecResults.Clear();
        Conditions.Clear();
        CodeDetectionResults.Clear();
        OcrResults.Clear();
        ToolTimings.Clear();
        TimingBreakdown.Clear();
        HasOutOfTotalTimingChip = false;
        TotalToolCount = 0;
        PassToolCount = 0;
        NgToolCount = 0;
        FilteredCountSummaryText = "0 mục";
        OnPropertyChanged(nameof(HasConditions));
        OnPropertyChanged(nameof(HasCodeDetections));
        OnPropertyChanged(nameof(HasOcrs));
        OnPropertyChanged(nameof(HasToolTimings));
        OnPropertyChanged(nameof(HasTimingBreakdown));
    }

    private void ApplySpecFilter()
    {
        FilteredSpecResults.Clear();
        IEnumerable<ToolEditorViewModel.SpecResultRow> query = _allSpecRows;

        if (ShowOnlyNg)
        {
            query = query.Where(r => !r.Pass);
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            query = query.Where(r =>
                r.Tool.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.RefA.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.RefB.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var row in query)
        {
            FilteredSpecResults.Add(row);
        }

        FilteredCountSummaryText = $"{FilteredSpecResults.Count}/{_allSpecRows.Count} mục";
    }
}
