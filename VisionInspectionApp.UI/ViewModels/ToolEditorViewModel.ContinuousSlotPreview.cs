using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using VisionInspectionApp.Application;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class ToolEditorViewModel
{
    // ==================== CỘT KẾT QUẢ KIỂM TRA (CHẠY LIÊN TỤC) ====================

    [ObservableProperty]
    private GridLength _debugResultsRowHeight = new(1, GridUnitType.Star);

    [ObservableProperty]
    private GridLength _debugSlotPreviewRowHeight = new(0);

    public double DebugResultsMinHeight => IsRunningContinuous ? 0 : 120;
    public double DebugSlotPreviewMinHeight => IsRunningContinuous ? 120 : 0;

    private void UpdateDebugColumnRowLayout(bool isContinuous)
    {
        if (isContinuous)
        {
            // Khi Chạy liên tục: Ẩn dòng kết quả kiểm tra hiện tại, chỉ hiển thị preview của nấc được chọn
            DebugResultsRowHeight = new GridLength(0);
            DebugSlotPreviewRowHeight = new GridLength(1.0, GridUnitType.Star);
        }
        else
        {
            DebugResultsRowHeight = new GridLength(1.0, GridUnitType.Star);
            DebugSlotPreviewRowHeight = new GridLength(0);
        }

        OnPropertyChanged(nameof(DebugResultsMinHeight));
        OnPropertyChanged(nameof(DebugSlotPreviewMinHeight));
    }

    // ==================== KHỐI THÔNG TIN TÓM TẮT (1/10 TRÊN TOOLBAR PREVIEW NẤC) ====================

    private static readonly SolidColorBrush SummaryEmptyFg = CreateFrozenBrush(Color.FromRgb(107, 114, 128));
    private static readonly SolidColorBrush SummaryEmptyBorder = CreateFrozenBrush(Color.FromRgb(148, 163, 184));

    [ObservableProperty]
    private string _recentSlotSummaryStatusText = "--";

    [ObservableProperty]
    private string _recentSlotSummarySubText = "Chọn một nấc (1–20) để xem trạng thái";

    [ObservableProperty]
    private Brush _recentSlotSummaryForegroundBrush = SummaryEmptyFg;

    [ObservableProperty]
    private Brush _recentSlotSummaryBorderBrush = SummaryEmptyBorder;

    [ObservableProperty]
    private int _continuousOkCount;

    [ObservableProperty]
    private int _continuousNgCount;

    [ObservableProperty]
    private string _continuousNgRateText = "0.0%";

    [ObservableProperty]
    private string _latestContinuousTotalTimeMsText = "0.0";

    private int _continuousOkCountRaw;
    private int _continuousNgCountRaw;
    private double _latestContinuousTotalTimeMsRaw;
    private int _isSlotPreviewLoadInFlight;
    private int _slotPreviewDirtyPending;
    private long _lastContinuousSlotPreviewTick;
    private int _lastNotifiedProcessedImageCount = -1;

    /// <summary>
    /// Ghi nhận kết quả một con hàng vừa hoàn thành trong chế độ chạy liên tục (an toàn đa luồng).
    /// </summary>
    public void RecordContinuousPartCompleted(InspectionResult? result, bool updateStatsNow)
    {
        Interlocked.Increment(ref _processedImageCount);
        RecordPieceCompleted();

        if (result != null && result.Pass)
        {
            Interlocked.Increment(ref _continuousOkCountRaw);
        }
        else
        {
            Interlocked.Increment(ref _continuousNgCountRaw);
        }

        double totalMs = result?.Timings?.TotalMs ?? 0.0;
        Volatile.Write(ref _latestContinuousTotalTimeMsRaw, totalMs);

        if (updateStatsNow)
        {
            int processed = Volatile.Read(ref _processedImageCount);
            if (_lastNotifiedProcessedImageCount != processed)
            {
                _lastNotifiedProcessedImageCount = processed;
                OnPropertyChanged(nameof(ProcessedImageCount));
            }
            UpdateContinuousStats();
        }
    }

    private void SyncContinuousSummaryMetrics()
    {
        int processed = Volatile.Read(ref _processedImageCount);
        if (_lastNotifiedProcessedImageCount != processed)
        {
            _lastNotifiedProcessedImageCount = processed;
            OnPropertyChanged(nameof(ProcessedImageCount));
        }

        int ok = Volatile.Read(ref _continuousOkCountRaw);
        int ng = Volatile.Read(ref _continuousNgCountRaw);
        int total = ok + ng;
        double ngRatePercent = total > 0 ? (ng * 100.0 / total) : 0.0;
        double totalMs = Volatile.Read(ref _latestContinuousTotalTimeMsRaw);

        ContinuousOkCount = ok;
        ContinuousNgCount = ng;
        ContinuousNgRateText = $"{ngRatePercent:0.0}%";
        LatestContinuousTotalTimeMsText = $"{totalMs:0.0}";
    }

    private void ResetContinuousCounters()
    {
        Interlocked.Exchange(ref _processedImageCount, 0);
        _lastNotifiedProcessedImageCount = 0;
        OnPropertyChanged(nameof(ProcessedImageCount));
        Interlocked.Exchange(ref _continuousOkCountRaw, 0);
        Interlocked.Exchange(ref _continuousNgCountRaw, 0);
        Volatile.Write(ref _latestContinuousTotalTimeMsRaw, 0.0);
        ContinuousOkCount = 0;
        ContinuousNgCount = 0;
        ContinuousNgRateText = "0.0%";
        LatestContinuousTotalTimeMsText = "0.0";
    }

    // ==================== PREVIEW NẤC ĐƯỢC CHỌN & GHIM NẤC TRONG CHẠY LIÊN TỤC ====================

    [ObservableProperty]
    private ImageSource? _recentSlotPreviewImage;

    [ObservableProperty]
    private List<OverlayItem> _recentSlotOverlayItems = new();

    public System.Collections.ObjectModel.ObservableCollection<CameraPreviewTileViewModel> RecentSlotMultiCameraTiles { get; } = new();

    [ObservableProperty]
    private PreviewLayoutMode _recentSlotPreviewLayoutMode = PreviewLayoutMode.Single;

    [ObservableProperty]
    private string? _selectedRecentSlotCameraKey;

    public bool IsRecentSlotSinglePreviewLayout => !IsMultiCameraJob || RecentSlotPreviewLayoutMode == PreviewLayoutMode.Single;

    public int RecentSlotPreviewGridColumns => RecentSlotPreviewLayoutMode == PreviewLayoutMode.Single ? 1 : 2;

    partial void OnRecentSlotPreviewLayoutModeChanged(PreviewLayoutMode value)
    {
        OnPropertyChanged(nameof(IsRecentSlotSinglePreviewLayout));
        OnPropertyChanged(nameof(RecentSlotPreviewGridColumns));
    }

    [RelayCommand]
    private void SetRecentSlotPreviewLayout(string? mode)
    {
        if (!Enum.TryParse<PreviewLayoutMode>(mode, ignoreCase: true, out var parsed))
            return;

        RecentSlotPreviewLayoutMode = parsed;
        if (_displayedRecentSlotItem != null)
        {
            PopulateRecentSlotMultiCameraTiles(_displayedRecentSlotItem, IsRecentSlotOriginalQualityPreview);
        }
        RequestAutoFitRecentSlotPreview?.Invoke();
    }

    [RelayCommand]
    private void FocusRecentSlotCameraTile(CameraPreviewTileViewModel? tile)
    {
        if (tile == null) return;
        SelectedRecentSlotCameraKey = tile.CameraKey;
        RecentSlotPreviewLayoutMode = PreviewLayoutMode.Single;
        RecentSlotOverlayItems = tile.OverlayItems ?? new List<OverlayItem>();
        RecentSlotPreviewImage = tile.PreviewBitmap;
        RequestAutoFitRecentSlotPreview?.Invoke();
    }

    private List<CameraPreviewTileViewModel> BuildCameraTilesForSlot(RecentPartInspectionSlotItem item, bool useOriginalQuality)
    {
        var tiles = new List<CameraPreviewTileViewModel>();
        if (item.CameraSnapshots == null || item.CameraSnapshots.Count == 0)
        {
            return tiles;
        }

        var orderedKeys = new List<string>();
        if (_config?.ImageSources != null)
        {
            foreach (var s in _config.ImageSources)
            {
                if (s != null && !string.IsNullOrWhiteSpace(s.Name) && item.CameraSnapshots.ContainsKey(s.Name))
                {
                    orderedKeys.Add(s.Name);
                }
            }
        }
        foreach (var k in item.CameraSnapshots.Keys)
        {
            if (!orderedKeys.Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase)))
            {
                orderedKeys.Add(k);
            }
        }

        for (int i = 0; i < orderedKeys.Count; i++)
        {
            var camKey = orderedKeys[i];
            var camSnap = item.CameraSnapshots[camKey];
            if (camSnap == null) continue;

            var srcDef = _config?.ImageSources?.FirstOrDefault(s => string.Equals(s.Name, camKey, StringComparison.OrdinalIgnoreCase));
            int origW = camSnap.OriginalWidth;
            int origH = camSnap.OriginalHeight;

            BitmapSource? bmp = null;
            if (useOriginalQuality && camSnap.IsProxy && !string.IsNullOrWhiteSpace(camSnap.SourceImageFilePath) && File.Exists(camSnap.SourceImageFilePath))
            {
                try
                {
                    using var fileMat = Cv2.ImRead(camSnap.SourceImageFilePath);
                    if (fileMat != null && !fileMat.IsDisposed && !fileMat.Empty())
                    {
                        origW = fileMat.Width;
                        origH = fileMat.Height;
                        bmp = ConvertSnapshotMatToBitmapSource(fileMat, origW, origH, useOriginalQuality: true, srcDef);
                    }
                }
                catch { bmp = null; }
            }

            if (bmp == null && camSnap.SnapshotMat != null && !camSnap.SnapshotMat.IsDisposed && !camSnap.SnapshotMat.Empty())
            {
                bmp = ConvertSnapshotMatToBitmapSource(camSnap.SnapshotMat, origW, origH, useOriginalQuality, srcDef);
            }
            bmp ??= camSnap.PreviewImage;

            if (bmp != null && bmp.CanFreeze && !bmp.IsFrozen)
            {
                bmp.Freeze();
            }

            int ovW = origW > 0 ? origW : (bmp?.PixelWidth ?? 0);
            int ovH = origH > 0 ? origH : (bmp?.PixelHeight ?? 0);
            var overlays = item.Result != null
                ? RecentSlotOverlayBuilder.BuildForBranch(item.Result, _config, camKey, ovW, ovH)
                : new List<OverlayItem>();

            string slotId = !string.IsNullOrWhiteSpace(srcDef?.CameraSlotId) ? srcDef!.CameraSlotId : $"CAM{i + 1}";
            string accent = !string.IsNullOrWhiteSpace(srcDef?.BranchAccentColor) ? srcDef!.BranchAccentColor : MultiCameraPalette.GetAccentColor(i);

            tiles.Add(new CameraPreviewTileViewModel
            {
                CameraKey = camKey,
                CameraSlotId = slotId,
                AccentHex = accent,
                PreviewBitmap = bmp,
                OverlayItems = overlays,
                OriginalImageWidth = ovW,
                OriginalImageHeight = ovH,
                HasResult = item.Result != null,
                IsPass = camSnap.IsPass,
                IsProxy = camSnap.IsProxy,
                ProcessingMs = camSnap.ProcessingMs,
                StatusText = camSnap.IsPass ? $"OK ({camSnap.ProcessingMs:0}ms)" : $"NG ({camSnap.ProcessingMs:0}ms)"
            });
        }

        return tiles;
    }

    private List<CameraPreviewTileViewModel> PopulateRecentSlotMultiCameraTiles(RecentPartInspectionSlotItem item, bool useOriginalQuality)
    {
        var tiles = BuildCameraTilesForSlot(item, useOriginalQuality);
        RecentSlotMultiCameraTiles.Clear();
        foreach (var t in tiles)
        {
            RecentSlotMultiCameraTiles.Add(t);
        }
        return tiles;
    }

    private CameraPreviewTileViewModel? PickActiveCameraTile(IReadOnlyList<CameraPreviewTileViewModel> tiles, bool overallIsOk)
    {
        if (tiles == null || tiles.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(SelectedRecentSlotCameraKey))
        {
            var matched = tiles.FirstOrDefault(t => string.Equals(t.CameraKey, SelectedRecentSlotCameraKey, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }
        if (!overallIsOk)
        {
            var firstNg = tiles.FirstOrDefault(t => !t.IsPass);
            if (firstNg != null) return firstNg;
        }
        return tiles[0];
    }

    [ObservableProperty]
    private bool _autoFindNearestNgAfterSelectedSlot = true;

    [ObservableProperty]
    private bool _isRecentSlotOriginalQualityPreview;

    [ObservableProperty]
    private bool _enableRecentSlotCanvasRendering = true;

    [ObservableProperty]
    private bool _isPinnedRecentSlot;

    [ObservableProperty]
    private int _pinnedRecentSlotIndex = -1;

    [ObservableProperty]
    private string _recentSlotPreviewTitleText = "🖼️ Preview Nấc Thanh 20 Nấc";

    [ObservableProperty]
    private string _recentSlotPreviewBadgeText = string.Empty;

    [ObservableProperty]
    private bool _hasRecentSlotPreviewBadge;

    [ObservableProperty]
    private Brush _recentSlotPreviewBadgeBg = EmptySlotBrush;

    [ObservableProperty]
    private Brush _recentSlotPreviewBadgeBorder = EmptySlotBorder;

    [ObservableProperty]
    private Brush _recentSlotPreviewBadgeFg = Brushes.Gray;

    [ObservableProperty]
    private string _recentSlotEmptyHintText = "Chọn một nấc trên thanh 20 nấc (1–20) để xem preview.";

    public event Action? RequestAutoFitRecentSlotPreview;

    private bool _hasPinnedNgOutputDisplayed;
    private RecentPartInspectionSlotItem? _displayedRecentSlotItem;
    private RecentPartInspectionSlotItem? _pendingOrDisplayedRecentSlotItem;
    private int _displayedRecentSlotIndex = -1;
    private int _displayedRecentSlotSelectedIndex = -1;
    private bool _displayedRecentSlotIsPinnedNg;
    private string? _displayedRecentSlotSavedPath;
    private long _recentSlotPreviewLoadVersion;

    partial void OnAutoFindNearestNgAfterSelectedSlotChanged(bool value)
    {
        RefreshRecentSlotPreviewAfterAutoNgOptionChanged(value);
        StatusBarText = value
            ? "🔎 Đã bật: Tự động hiển thị NG tại nấc chọn hoặc nấc gần nhất sau nấc chọn (khi toàn bộ OK sẽ hiện nấc chọn)."
            : "🔎 Đã tắt tìm NG sau nấc chọn: Chỉ hiển thị đúng con hàng tại nấc được chọn.";
    }

    partial void OnIsRecentSlotOriginalQualityPreviewChanged(bool value)
    {
        ReloadDisplayedRecentSlotPreview(autoFit: false);
        StatusBarText = value
            ? "🖼️ Preview 20 nấc: Đã bật Ảnh gốc (100% độ phân giải, sắc nét khi zoom)."
            : "🖼️ Preview 20 nấc: Đã tắt Ảnh gốc (chế độ giảm tải mượt mà).";
    }

    partial void OnEnableRecentSlotCanvasRenderingChanged(bool value)
    {
        RefreshRecentSlotPreviewForRenderModeChange(autoFitOnRealRender: true);
        StatusBarText = value
            ? "🖼️ Preview 20 nấc: Đã bật Render canvas (hiển thị ảnh + overlay nấc bình thường)."
            : "🟢 Preview 20 nấc: Đã tắt Render canvas (hiển thị ảnh thay thế OK khi chạy; chỉ hiện ảnh thật khi PLC Dừng + Lỗi).";
    }

    public bool ShouldShowStaticOkOnRecentSlotPreview()
    {
        return !EnableRecentSlotCanvasRendering && !(IsPlcStopActive && IsPlcErrorActive);
    }

    private void ApplyRecentSlotStaticOkOverride(int selectedSlotIndex)
    {
        Interlocked.Increment(ref _recentSlotPreviewLoadVersion);
        lock (_recentPartsLock)
        {
            _hasPinnedNgOutputDisplayed = false;
        }
        _displayedRecentSlotItem = null;
        _pendingOrDisplayedRecentSlotItem = null;
        _displayedRecentSlotIndex = -1;
        _displayedRecentSlotSelectedIndex = selectedSlotIndex;
        _displayedRecentSlotIsPinnedNg = false;
        _displayedRecentSlotSavedPath = null;

        var okImg = GetOrCreateStaticOkImage();
        if (!ReferenceEquals(RecentSlotPreviewImage, okImg))
        {
            RecentSlotPreviewImage = okImg;
        }
        if (RecentSlotOverlayItems == null || RecentSlotOverlayItems.Count > 0)
        {
            RecentSlotOverlayItems = new List<OverlayItem>();
        }
        RecentSlotMultiCameraTiles.Clear();

        string slotPart = selectedSlotIndex >= 0 ? $"Nấc #{ToDisplaySlotNumber(selectedSlotIndex)} • " : string.Empty;
        RecentSlotPreviewTitleText = $"🟢 {slotPart}OK (Ảnh thay thế khi chạy)";
        HasRecentSlotPreviewBadge = true;
        RecentSlotPreviewBadgeText = "OK";
        RecentSlotPreviewBadgeBg = SlotOkBadgeBg;
        RecentSlotPreviewBadgeBorder = OkSlotBorder;
        RecentSlotPreviewBadgeFg = OkSlotBrush;
        RecentSlotEmptyHintText = string.Empty;
        ApplyRecentSlotSummaryDisplay("OK", $"{slotPart}Chế độ ảnh thay thế khi chạy", OkSlotBrush, OkSlotBorder);
    }

    internal void RefreshRecentSlotPreviewForRenderModeChange(bool autoFitOnRealRender = true)
    {
        DispatchSlotPreviewUiUpdate(() =>
        {
            if (ShouldShowStaticOkOnRecentSlotPreview())
            {
                ApplyRecentSlotStaticOkOverride(IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0 ? PinnedRecentSlotIndex : SelectedRecentSlotIndex);
            }
            else
            {
                SyncRecentSlotPreviewFromCurrentSelection(autoFit: autoFitOnRealRender);
            }
        });
    }

    private static readonly SolidColorBrush PinnedWaitBg = CreateFrozenBrush(Color.FromArgb(40, 217, 119, 6));
    private static readonly SolidColorBrush PinnedWaitBorder = CreateFrozenBrush(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush PinnedWaitFg = CreateFrozenBrush(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush SlotOkBadgeBg = CreateFrozenBrush(Color.FromArgb(36, 16, 185, 129));
    private static readonly SolidColorBrush SlotNgBadgeBg = CreateFrozenBrush(Color.FromArgb(42, 239, 68, 68));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [RelayCommand]
    public void TogglePinRecentSlot()
    {
        if (IsPinnedRecentSlot)
        {
            UnpinRecentSlot();
        }
        else
        {
            PinSelectedRecentSlot();
        }
    }

    private void ResolveTargetSlotForDisplay_Locked(
        int selectedIdx,
        out int resolvedSlotIndex,
        out RecentPartInspectionSlotItem? resolvedItem)
    {
        if (selectedIdx < 0 || selectedIdx >= 20)
        {
            resolvedSlotIndex = -1;
            resolvedItem = null;
            return;
        }

        var itemAtSelected = selectedIdx < _recentPartItems.Count
            ? _recentPartItems[selectedIdx]
            : null;

        if (itemAtSelected != null && !itemAtSelected.IsOk)
        {
            resolvedSlotIndex = selectedIdx;
            resolvedItem = itemAtSelected;
            return;
        }

        if (AutoFindNearestNgAfterSelectedSlot)
        {
            int limit = Math.Min(_recentPartItems.Count, 20);
            for (int i = selectedIdx + 1; i < limit; i++)
            {
                var candidate = _recentPartItems[i];
                if (!candidate.IsOk)
                {
                    resolvedSlotIndex = i;
                    resolvedItem = candidate;
                    return;
                }
            }
        }

        // Khi toàn bộ 20 nấc (hoặc các nấc từ nấc chọn trở về sau) đều OK -> quay về hiển thị nấc được chọn
        resolvedSlotIndex = selectedIdx;
        resolvedItem = itemAtSelected;
    }

    private void RefreshRecentSlotPreviewAfterAutoNgOptionChanged(bool autoFindEnabled)
    {
        int slotIndex = IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0
            ? PinnedRecentSlotIndex
            : SelectedRecentSlotIndex;

        if (slotIndex < 0 || slotIndex >= 20)
        {
            return;
        }

        RecentPartInspectionSlotItem? resolvedItem = null;
        int resolvedIdx = slotIndex;
        bool isPinnedNg = false;

        lock (_recentPartsLock)
        {
            ResolveTargetSlotForDisplay_Locked(slotIndex, out resolvedIdx, out resolvedItem);

            if (IsPinnedRecentSlot)
            {
                if (resolvedItem != null && !resolvedItem.IsOk)
                {
                    _hasPinnedNgOutputDisplayed = true;
                    isPinnedNg = true;
                }
                else if (!autoFindEnabled && _displayedRecentSlotIndex != slotIndex)
                {
                    // Tắt tùy chọn tìm NG sau nấc chọn và ảnh ghim hiện tại thuộc nấc phía sau -> quay về đúng nấc được chọn
                    _hasPinnedNgOutputDisplayed = false;
                }
                else if (_hasPinnedNgOutputDisplayed)
                {
                    return;
                }
            }
        }

        LoadRecentSlotPreviewItem(
            resolvedItem,
            selectedSlotIndex: slotIndex,
            resolvedSlotIndex: resolvedIdx,
            autoFit: false,
            isPinnedNg: isPinnedNg);
    }

    public void PinSelectedRecentSlot()
    {
        int selectedIdx = SelectedRecentSlotIndex;
        if (selectedIdx < 0 || selectedIdx >= 20)
        {
            IsPinnedRecentSlot = false;
            PinnedRecentSlotIndex = -1;
            lock (_recentPartsLock)
            {
                _hasPinnedNgOutputDisplayed = false;
            }
            RecentSlotEmptyHintText = "⚠️ Chưa có nấc nào được chọn. Hãy bấm chọn một nấc trên thanh 20 nấc (1–20) rồi bấm Ghim.";
            StatusBarText = "⚠️ Vui lòng chọn một nấc trên thanh 20 nấc trước khi bấm Ghim.";
            return;
        }

        IsPinnedRecentSlot = true;
        PinnedRecentSlotIndex = selectedIdx;

        RecentPartInspectionSlotItem? resolvedItem = null;
        int resolvedIdx = selectedIdx;
        bool hasNgToPin = false;
        lock (_recentPartsLock)
        {
            ResolveTargetSlotForDisplay_Locked(selectedIdx, out resolvedIdx, out resolvedItem);
            hasNgToPin = resolvedItem != null && !resolvedItem.IsOk;
            _hasPinnedNgOutputDisplayed = hasNgToPin;
        }

        int selectedDisplay = ToDisplaySlotNumber(selectedIdx);
        int resolvedDisplay = ToDisplaySlotNumber(resolvedIdx);

        if (hasNgToPin && resolvedItem != null)
        {
            // Dù đang Live View, nếu có ảnh NG tại nấc được chọn (hoặc nấc sau gần nhất khi bật checkbox) -> hiển thị trực tiếp ảnh + overlay lên preview
            LoadRecentSlotPreviewItem(resolvedItem, selectedIdx, resolvedIdx, autoFit: true, isPinnedNg: true);
            string slotDesc = resolvedIdx == selectedIdx ? $"#{selectedDisplay}" : $"#{resolvedDisplay} (NG sau #{selectedDisplay})";
            StatusBarText = $"📌 Đã ghim nấc #{selectedDisplay}: Đang hiển thị ảnh NG + Overlay tại nấc {slotDesc} lúc {resolvedItem.FormattedTimestamp} (giữ cố định khi Live View).";
        }
        else
        {
            // Chưa có ảnh NG tại nấc chọn / các nấc sau: hiển thị nấc được chọn và sẵn sàng bắt NG ngay khi xuất hiện
            LoadRecentSlotPreviewItem(resolvedItem, selectedIdx, resolvedIdx, autoFit: false, isPinnedNg: false);
            StatusBarText = $"📌 Đã ghim nấc #{selectedDisplay}: Sẵn sàng hiển thị ngay ảnh NG + Overlay khi có NG.";
        }

        UpdateRecentPartsVisuals();

        if (IsRunningContinuous && !EnableCanvasRendering && IsPlcStopActive && IsPlcErrorActive)
        {
            ApplyContinuousNoRenderPreview();
        }
    }

    public void UnpinRecentSlot()
    {
        lock (_recentPartsLock)
        {
            _hasPinnedNgOutputDisplayed = false;
        }
        IsPinnedRecentSlot = false;
        PinnedRecentSlotIndex = -1;

        SyncRecentSlotPreviewFromCurrentSelection(autoFit: false);
        UpdateRecentPartsVisuals();
        StatusBarText = "🔓 Đã bỏ ghim nấc trên thanh 20 nấc.";
    }

    private void ExitHistoricalViewPreservingSelection()
    {
        if (!IsViewingHistoricalRecentPart)
        {
            return;
        }

        IsViewingHistoricalRecentPart = false;
        HistoricalViewingStatusText = string.Empty;

        if (_hasSavedHistoricalOverlayVisibility)
        {
            ShowResultOverlay = _savedShowResultOverlay;
            ShowRoisInSelectedPreview = _savedShowRoisInSelectedPreview;
            _hasSavedHistoricalOverlayVisibility = false;
        }

        RequestAutoFitImagePreview?.Invoke();
        RefreshPreviewsNow();
    }

    private void HandleSelectRecentPartSlotContinuous(int slotIndex, RecentPartInspectionSlotItem? _)
    {
        // Trong khi Chạy liên tục: giữ nguyên Live View ở cột Preview chính,
        // chỉ cập nhật preview của nấc được chọn (hoặc nấc NG gần nhất sau nó) vào hàng dưới cột Kết quả kiểm tra.
        ExitHistoricalViewPreservingSelection();

        SelectedRecentSlotIndex = slotIndex;

        RecentPartInspectionSlotItem? resolvedItem = null;
        int resolvedIdx = slotIndex;
        bool isPinnedNg = false;

        lock (_recentPartsLock)
        {
            ResolveTargetSlotForDisplay_Locked(slotIndex, out resolvedIdx, out resolvedItem);

            if (IsPinnedRecentSlot)
            {
                PinnedRecentSlotIndex = slotIndex;
                isPinnedNg = resolvedItem != null && !resolvedItem.IsOk;
                _hasPinnedNgOutputDisplayed = isPinnedNg;
            }
        }

        LoadRecentSlotPreviewItem(
            resolvedItem,
            selectedSlotIndex: slotIndex,
            resolvedSlotIndex: resolvedIdx,
            autoFit: true,
            isPinnedNg: isPinnedNg);

        int slotDisplay = ToDisplaySlotNumber(slotIndex);
        int resolvedDisplay = ToDisplaySlotNumber(resolvedIdx);

        if (resolvedItem == null)
        {
            StatusBarText = IsPinnedRecentSlot
                ? $"📌 Đang ghim nấc #{slotDisplay}: Chưa có dữ liệu sản phẩm, đang chờ ảnh NG..."
                : $"⚪ Nấc #{slotDisplay} chưa có dữ liệu sản phẩm.";
        }
        else if (resolvedIdx != slotIndex)
        {
            StatusBarText = $"🔍 Đang hiển thị nấc NG gần nhất #{resolvedDisplay} (sau nấc #{slotDisplay}) lúc {resolvedItem.FormattedTimestamp} — Live View vẫn tiếp tục chạy.";
        }
        else
        {
            StatusBarText = $"🔍 Preview nấc #{slotDisplay} ({resolvedItem.StatusText}) lúc {resolvedItem.FormattedTimestamp} — Live View vẫn tiếp tục chạy.";
        }

        UpdateRecentPartsVisuals();

        if (IsRunningContinuous && !EnableCanvasRendering && IsPlcStopActive && IsPlcErrorActive)
        {
            ApplyContinuousNoRenderPreview();
        }
    }

    /// <summary>
    /// Quy đổi tham số Điểm dừng của Job (1..20) sang chỉ số nấc 0-based (0..19) trên thanh 20 nấc.
    /// Trả về -1 nếu Điểm dừng &lt;= 0.
    /// </summary>
    public int GetJobStopPointSlotIndex()
    {
        int stopPoint = JobStopPoint;
        if (stopPoint <= 0)
        {
            return -1;
        }

        return Math.Clamp(stopPoint, 1, 20) - 1;
    }

    /// <summary>
    /// Tự động chọn nấc trên thanh 20 nấc theo Điểm dừng của Job hiện tại trong chế độ Chạy liên tục.
    /// </summary>
    public void SelectJobStopPointSlotForContinuousPreview(bool autoFit = true)
    {
        CommitFocusedBinding();

        int targetIndex = GetJobStopPointSlotIndex();
        if (targetIndex < 0)
        {
            return;
        }

        lock (_recentPartsLock)
        {
            _hasPinnedNgOutputDisplayed = false;
        }
        IsPinnedRecentSlot = false;
        PinnedRecentSlotIndex = -1;

        SelectedRecentSlotIndex = targetIndex;
        SyncRecentSlotPreviewFromCurrentSelection(autoFit: autoFit);
        UpdateRecentPartsVisuals();

        if (IsRunningContinuous && !EnableCanvasRendering && IsPlcStopActive && IsPlcErrorActive)
        {
            ApplyContinuousNoRenderPreview();
        }
    }

    private void SyncRecentSlotPreviewFromCurrentSelection(bool autoFit)
    {
        int slotIndex = IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0
            ? PinnedRecentSlotIndex
            : SelectedRecentSlotIndex;

        if (slotIndex < 0 || slotIndex >= 20)
        {
            ClearRecentSlotPreviewDisplayOnly();
            return;
        }

        RecentPartInspectionSlotItem? resolvedItem = null;
        int resolvedIdx = slotIndex;
        bool isPinnedNg = false;
        lock (_recentPartsLock)
        {
            ResolveTargetSlotForDisplay_Locked(slotIndex, out resolvedIdx, out resolvedItem);

            if (IsPinnedRecentSlot && _hasPinnedNgOutputDisplayed && (resolvedItem == null || resolvedItem.IsOk))
            {
                return;
            }

            isPinnedNg = IsPinnedRecentSlot && resolvedItem != null && !resolvedItem.IsOk;
            if (isPinnedNg)
            {
                _hasPinnedNgOutputDisplayed = true;
            }
        }

        LoadRecentSlotPreviewItem(
            resolvedItem,
            selectedSlotIndex: slotIndex,
            resolvedSlotIndex: resolvedIdx,
            autoFit: autoFit,
            isPinnedNg: isPinnedNg);
    }

    private void HandleRecentPartHistoryUpdatedAfterPush()
    {
        if (IsRunningContinuous && !EnableCanvasRendering && IsPlcStopActive && IsPlcErrorActive)
        {
            DispatchSlotPreviewUiUpdate(() => ApplyContinuousNoRenderPreview());
        }

        if (ShouldShowStaticOkOnRecentSlotPreview())
        {
            int staticSlotIdx = IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0
                ? PinnedRecentSlotIndex
                : SelectedRecentSlotIndex;
            if (!ReferenceEquals(RecentSlotPreviewImage, GetOrCreateStaticOkImage())
                || _displayedRecentSlotSelectedIndex != staticSlotIdx)
            {
                DispatchSlotPreviewUiUpdate(() => ApplyRecentSlotStaticOkOverride(staticSlotIdx));
            }
            return;
        }

        bool isPinned = IsPinnedRecentSlot;
        int targetIndex = isPinned ? PinnedRecentSlotIndex : SelectedRecentSlotIndex;
        if (targetIndex < 0 || targetIndex >= 20)
        {
            return;
        }

        if (!isPinned && !IsRunningContinuous)
        {
            return;
        }

        RecentPartInspectionSlotItem? resolvedItem = null;
        int resolvedIdx = targetIndex;
        bool isPinnedNg = false;
        bool newlyPinnedNg = false;
        bool useOriginalQuality = IsRecentSlotOriginalQualityPreview;
        SlotSnapshotPayload payload = default;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        bool useThrottleAndSingleFlight = dispatcher != null && IsRunningContinuous;
        bool ownsInFlightSlot = false;

        try
        {
            lock (_recentPartsLock)
            {
                ResolveTargetSlotForDisplay_Locked(targetIndex, out resolvedIdx, out resolvedItem);

                if (isPinned)
                {
                    if (resolvedItem != null && !resolvedItem.IsOk)
                    {
                        if (!_hasPinnedNgOutputDisplayed)
                        {
                            newlyPinnedNg = true;
                        }
                        _hasPinnedNgOutputDisplayed = true;
                        isPinnedNg = true;
                    }
                    else if (_hasPinnedNgOutputDisplayed)
                    {
                        // Đang ghim ảnh NG tại nấc đã chọn: không cho phép ảnh OK mới đẩy vào ghi đè ảnh NG đang ghim.
                        return;
                    }
                }

                // Nếu sản phẩm cần hiển thị chính là item đang hiển thị (vd: con hàng NG vừa trượt thêm 1 nấc từ #1 -> #2),
                // giữ nguyên bitmap đang xem, chỉ cập nhật tiêu đề chỉ số nấc để đạt 0ms overhead.
                if (resolvedItem != null && ReferenceEquals(resolvedItem, _pendingOrDisplayedRecentSlotItem))
                {
                    var capturedItem = resolvedItem;
                    int capturedSelected = targetIndex;
                    int capturedResolved = resolvedIdx;
                    bool capturedIsPinnedNg = isPinnedNg;
                    DispatchSlotPreviewUiUpdate(() =>
                    {
                        if (ReferenceEquals(capturedItem, _displayedRecentSlotItem))
                        {
                            _displayedRecentSlotIndex = capturedResolved;
                            _displayedRecentSlotSelectedIndex = capturedSelected;
                            _displayedRecentSlotIsPinnedNg = capturedIsPinnedNg;
                            UpdateRecentSlotPreviewHeader(
                                capturedItem,
                                capturedSelected,
                                capturedResolved,
                                capturedIsPinnedNg);
                            SyncDisplayedRecentSlotDetails(capturedItem, capturedSelected, capturedResolved, IsPinnedRecentSlot);
                        }
                    });
                    return;
                }

                if (useThrottleAndSingleFlight)
                {
                    long nowTick = Environment.TickCount64;
                    bool throttled = !newlyPinnedNg && (nowTick - Volatile.Read(ref _lastContinuousSlotPreviewTick) < ContinuousUiThrottleIntervalMs);
                    if (throttled || Volatile.Read(ref _isSlotPreviewLoadInFlight) != 0 || Interlocked.CompareExchange(ref _isSlotPreviewLoadInFlight, 1, 0) != 0)
                    {
                        Interlocked.Exchange(ref _slotPreviewDirtyPending, 1);
                        return;
                    }

                    ownsInFlightSlot = true;
                    Volatile.Write(ref _lastContinuousSlotPreviewTick, nowTick);
                    Interlocked.Exchange(ref _slotPreviewDirtyPending, 0);
                }

                if (resolvedItem != null)
                {
                    payload = resolvedItem.ExtractSnapshotForPreview(useOriginalQuality);
                }
            }

            bool passedOwnership = ownsInFlightSlot;
            ownsInFlightSlot = false;
            LoadRecentSlotPreviewItemWithPayload(
                resolvedItem,
                payload,
                useOriginalQuality,
                selectedSlotIndex: targetIndex,
                resolvedSlotIndex: resolvedIdx,
                autoFit: false,
                isPinnedNg: isPinnedNg,
                ownsInFlightSlot: passedOwnership);
        }
        finally
        {
            if (ownsInFlightSlot)
            {
                Interlocked.Exchange(ref _isSlotPreviewLoadInFlight, 0);
            }
        }
    }

    private void FlushPendingContinuousSlotPreviewIfNeeded()
    {
        if (Volatile.Read(ref _slotPreviewDirtyPending) == 0 || Volatile.Read(ref _isSlotPreviewLoadInFlight) != 0)
        {
            return;
        }

        if (IsRunningContinuous)
        {
            long nowTick = Environment.TickCount64;
            if (nowTick - Volatile.Read(ref _lastContinuousSlotPreviewTick) < ContinuousUiThrottleIntervalMs)
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _slotPreviewDirtyPending, 0) != 1)
        {
            return;
        }

        if (IsRunningContinuous)
        {
            HandleRecentPartHistoryUpdatedAfterPush();
        }
        else if (SelectedRecentSlotIndex >= 0 || (IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0))
        {
            SyncRecentSlotPreviewFromCurrentSelection(autoFit: false);
        }
    }

    private void ClearRecentSlotPreviewDisplayOnly()
    {
        Interlocked.Increment(ref _recentSlotPreviewLoadVersion);
        _displayedRecentSlotItem = null;
        _pendingOrDisplayedRecentSlotItem = null;
        _displayedRecentSlotIndex = -1;
        _displayedRecentSlotSelectedIndex = -1;
        _displayedRecentSlotIsPinnedNg = false;
        _displayedRecentSlotSavedPath = null;
        RecentSlotPreviewImage = null;
        RecentSlotOverlayItems = new List<OverlayItem>();
        RecentSlotMultiCameraTiles.Clear();
        UpdateRecentSlotPreviewHeader(null, -1, -1, isPinnedNg: false);
        SyncDisplayedRecentSlotDetails(null, -1, -1, isPinned: false);
    }

    public void ClearRecentSlotPreviewState()
    {
        Interlocked.Increment(ref _recentSlotPreviewLoadVersion);
        lock (_recentPartsLock)
        {
            _hasPinnedNgOutputDisplayed = false;
        }
        IsPinnedRecentSlot = false;
        PinnedRecentSlotIndex = -1;
        _displayedRecentSlotItem = null;
        _pendingOrDisplayedRecentSlotItem = null;
        _displayedRecentSlotIndex = -1;
        _displayedRecentSlotSelectedIndex = -1;
        _displayedRecentSlotIsPinnedNg = false;
        _displayedRecentSlotSavedPath = null;
        RecentSlotPreviewImage = null;
        RecentSlotOverlayItems = new List<OverlayItem>();
        RecentSlotMultiCameraTiles.Clear();
        UpdateRecentSlotPreviewHeader(null, -1, -1, isPinnedNg: false);
        SyncDisplayedRecentSlotDetails(null, -1, -1, isPinned: false);
    }

    private void ReloadDisplayedRecentSlotPreview(bool autoFit)
    {
        var currentItem = _pendingOrDisplayedRecentSlotItem ?? _displayedRecentSlotItem;
        if (currentItem == null)
        {
            return;
        }

        int selectedIdx = _displayedRecentSlotSelectedIndex >= 0
            ? _displayedRecentSlotSelectedIndex
            : (IsPinnedRecentSlot && PinnedRecentSlotIndex >= 0 ? PinnedRecentSlotIndex : SelectedRecentSlotIndex);
        int resolvedIdx = _displayedRecentSlotIndex >= 0 ? _displayedRecentSlotIndex : selectedIdx;
        bool isPinnedNg = _displayedRecentSlotIsPinnedNg;

        LoadRecentSlotPreviewItem(currentItem, selectedIdx, resolvedIdx, autoFit, isPinnedNg);
    }

    private void LoadRecentSlotPreviewItem(
        RecentPartInspectionSlotItem? item,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        bool autoFit,
        bool isPinnedNg)
    {
        if (ShouldShowStaticOkOnRecentSlotPreview())
        {
            DispatchSlotPreviewUiUpdate(() =>
            {
                ApplyRecentSlotStaticOkOverride(selectedSlotIndex);
                if (autoFit)
                {
                    RequestAutoFitRecentSlotPreview?.Invoke();
                }
            });
            return;
        }

        bool useOriginalQuality = IsRecentSlotOriginalQualityPreview;
        SlotSnapshotPayload payload = default;
        if (item != null)
        {
            lock (_recentPartsLock)
            {
                payload = item.ExtractSnapshotForPreview(useOriginalQuality);
            }
        }

        LoadRecentSlotPreviewItemWithPayload(item, payload, useOriginalQuality, selectedSlotIndex, resolvedSlotIndex, autoFit, isPinnedNg);
    }

    private void LoadRecentSlotPreviewItemWithPayload(
        RecentPartInspectionSlotItem? item,
        SlotSnapshotPayload payload,
        bool useOriginalQuality,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        bool autoFit,
        bool isPinnedNg,
        bool ownsInFlightSlot = false)
    {
        if (ShouldShowStaticOkOnRecentSlotPreview())
        {
            try { payload.ClonedMat?.Dispose(); } catch { }
            if (ownsInFlightSlot)
            {
                Interlocked.Exchange(ref _isSlotPreviewLoadInFlight, 0);
            }
            DispatchSlotPreviewUiUpdate(() =>
            {
                ApplyRecentSlotStaticOkOverride(selectedSlotIndex);
                if (autoFit)
                {
                    RequestAutoFitRecentSlotPreview?.Invoke();
                }
            });
            return;
        }

        long version = Interlocked.Increment(ref _recentSlotPreviewLoadVersion);
        _pendingOrDisplayedRecentSlotItem = item;

        if (item == null)
        {
            try { payload.ClonedMat?.Dispose(); } catch { }
            if (ownsInFlightSlot)
            {
                Interlocked.Exchange(ref _isSlotPreviewLoadInFlight, 0);
            }
            DispatchSlotPreviewUiUpdate(() =>
            {
                if (version != Volatile.Read(ref _recentSlotPreviewLoadVersion)) return;
                _displayedRecentSlotItem = null;
                _displayedRecentSlotIndex = resolvedSlotIndex;
                _displayedRecentSlotSelectedIndex = selectedSlotIndex;
                _displayedRecentSlotIsPinnedNg = false;
                _displayedRecentSlotSavedPath = null;
                RecentSlotPreviewImage = null;
                RecentSlotOverlayItems = new List<OverlayItem>();
                RecentSlotMultiCameraTiles.Clear();
                UpdateRecentSlotPreviewHeader(null, selectedSlotIndex, resolvedSlotIndex, isPinnedNg: false);
                SyncDisplayedRecentSlotDetails(null, selectedSlotIndex, resolvedSlotIndex, IsPinnedRecentSlot);
                if (autoFit)
                {
                    RequestAutoFitRecentSlotPreview?.Invoke();
                }
            });
            return;
        }

        var origW = item.OriginalImageWidth;
        var origH = item.OriginalImageHeight;
        var itemResult = item.Result;
        var capturedSrcDef = SelectedImageSourceDef() ?? _config?.ImageSources?.FirstOrDefault();

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            try
            {
                // Headless unit test: thực thi đồng bộ để assert kết quả tức thì
                using var resolvedMat = ResolveSnapshotMatFromPayload(payload, origW, origH, useOriginalQuality);
                var bmp = resolvedMat != null && !resolvedMat.IsDisposed && !resolvedMat.Empty()
                    ? ConvertSnapshotMatToBitmapSource(resolvedMat, origW, origH, useOriginalQuality, capturedSrcDef)
                    : null;
                ApplyDecodedSlotPreview(version, item, selectedSlotIndex, resolvedSlotIndex, bmp, itemResult, origW, origH, isPinnedNg, autoFit);
            }
            finally
            {
                if (ownsInFlightSlot)
                {
                    Interlocked.Exchange(ref _isSlotPreviewLoadInFlight, 0);
                }
            }
            return;
        }

        // Trong ứng dụng WPF thực tế: giải mã ảnh trực tiếp từ RAM/JPEG/File nguồn trên luồng nền để không làm lag Live View
        _ = Task.Run(async () =>
        {
            try
            {
                if (version != Volatile.Read(ref _recentSlotPreviewLoadVersion))
                {
                    try { payload.ClonedMat?.Dispose(); } catch { }
                    return;
                }

                BitmapSource? ramBmp = null;
                using (var resolvedMat = ResolveSnapshotMatFromPayload(payload, origW, origH, useOriginalQuality))
                {
                    if (version != Volatile.Read(ref _recentSlotPreviewLoadVersion)) return;

                    if (resolvedMat != null && !resolvedMat.IsDisposed && !resolvedMat.Empty())
                    {
                        ramBmp = ConvertSnapshotMatToBitmapSource(resolvedMat, origW, origH, useOriginalQuality, capturedSrcDef);
                    }
                }

                if (version != Volatile.Read(ref _recentSlotPreviewLoadVersion)) return;

                await dispatcher.InvokeAsync(() =>
                {
                    ApplyDecodedSlotPreview(version, item, selectedSlotIndex, resolvedSlotIndex, ramBmp, itemResult, origW, origH, isPinnedNg, autoFit);
                }, DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                try { payload.ClonedMat?.Dispose(); } catch { }
                System.Diagnostics.Debug.WriteLine($"[LoadRecentSlotPreview] {ex.Message}");
            }
            finally
            {
                if (ownsInFlightSlot)
                {
                    Interlocked.Exchange(ref _isSlotPreviewLoadInFlight, 0);
                }
            }
        });
    }

    private static Mat? ResolveSnapshotMatFromPayload(
        SlotSnapshotPayload payload,
        int origW,
        int origH,
        bool useOriginalQuality)
    {
        Mat? fallbackMat = payload.ClonedMat;
        try
        {
            if (useOriginalQuality)
            {
                bool clonedIsFullRes = fallbackMat != null
                    && !fallbackMat.IsDisposed
                    && !fallbackMat.Empty()
                    && (origW <= 0 || (fallbackMat.Width == origW && fallbackMat.Height == origH));
                if (clonedIsFullRes)
                {
                    var result = fallbackMat;
                    fallbackMat = null;
                    return result;
                }

                if (!string.IsNullOrWhiteSpace(payload.SourceImageFilePath) && File.Exists(payload.SourceImageFilePath))
                {
                    try
                    {
                        var fileMat = Cv2.ImRead(payload.SourceImageFilePath);
                        if (fileMat != null && !fileMat.IsDisposed && !fileMat.Empty())
                        {
                            return fileMat;
                        }
                        fileMat?.Dispose();
                    }
                    catch { }
                }

                if (payload.EncodedOriginalBytes is { Length: > 0 })
                {
                    try
                    {
                        var decoded = Cv2.ImDecode(payload.EncodedOriginalBytes, ImreadModes.Unchanged);
                        if (decoded != null && !decoded.IsDisposed && !decoded.Empty())
                        {
                            return decoded;
                        }
                        decoded?.Dispose();
                    }
                    catch { }
                }

                if (fallbackMat != null && !fallbackMat.IsDisposed && !fallbackMat.Empty())
                {
                    var result = fallbackMat;
                    fallbackMat = null;
                    return result;
                }

                return null;
            }
            else
            {
                if (fallbackMat != null && !fallbackMat.IsDisposed && !fallbackMat.Empty())
                {
                    var result = fallbackMat;
                    fallbackMat = null;
                    return result;
                }

                if (payload.EncodedOriginalBytes is { Length: > 0 })
                {
                    try
                    {
                        var decoded = Cv2.ImDecode(payload.EncodedOriginalBytes, ImreadModes.Unchanged);
                        if (decoded != null && !decoded.IsDisposed && !decoded.Empty())
                        {
                            return decoded;
                        }
                        decoded?.Dispose();
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(payload.SourceImageFilePath) && File.Exists(payload.SourceImageFilePath))
                {
                    try
                    {
                        var fileMat = Cv2.ImRead(payload.SourceImageFilePath);
                        if (fileMat != null && !fileMat.IsDisposed && !fileMat.Empty())
                        {
                            return fileMat;
                        }
                        fileMat?.Dispose();
                    }
                    catch { }
                }

                return null;
            }
        }
        finally
        {
            try
            {
                if (fallbackMat != null && !fallbackMat.IsDisposed)
                {
                    fallbackMat.Dispose();
                }
            }
            catch { }
        }
    }

    private void DispatchSlotPreviewUiUpdate(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, action);
        }
    }

    private void ApplyDecodedSlotPreview(
        long version,
        RecentPartInspectionSlotItem item,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        BitmapSource? bmp,
        InspectionResult? result,
        int origW,
        int origH,
        bool isPinnedNg,
        bool autoFit)
    {
        if (version != Volatile.Read(ref _recentSlotPreviewLoadVersion))
        {
            return;
        }

        _displayedRecentSlotItem = item;
        _displayedRecentSlotIndex = resolvedSlotIndex;
        _displayedRecentSlotSelectedIndex = selectedSlotIndex;
        _displayedRecentSlotIsPinnedNg = isPinnedNg;
        _displayedRecentSlotSavedPath = item.SavedImagePath;

        if (item.CameraSnapshots is { Count: > 0 })
        {
            var tiles = PopulateRecentSlotMultiCameraTiles(item, IsRecentSlotOriginalQualityPreview);
            var activeTile = PickActiveCameraTile(tiles, item.IsOk);
            if (autoFit)
            {
                RequestAutoFitRecentSlotPreview?.Invoke();
            }
            if (activeTile != null)
            {
                SelectedRecentSlotCameraKey = activeTile.CameraKey;
                RecentSlotOverlayItems = activeTile.OverlayItems;
                RecentSlotPreviewImage = activeTile.PreviewBitmap;
            }
            else
            {
                RecentSlotOverlayItems = new List<OverlayItem>();
                RecentSlotPreviewImage = bmp;
            }
            UpdateRecentSlotPreviewHeader(item, selectedSlotIndex, resolvedSlotIndex, isPinnedNg);
            SyncDisplayedRecentSlotDetails(item, selectedSlotIndex, resolvedSlotIndex, IsPinnedRecentSlot);
            return;
        }

        RecentSlotMultiCameraTiles.Clear();
        List<OverlayItem> overlays;
        if (result != null)
        {
            int w = origW > 0 ? origW : (bmp?.PixelWidth ?? 0);
            int h = origH > 0 ? origH : (bmp?.PixelHeight ?? 0);
            overlays = BuildOverlaysForHistoricalResult(result, w, h);
        }
        else
        {
            overlays = new List<OverlayItem>();
        }

        if (autoFit)
        {
            RequestAutoFitRecentSlotPreview?.Invoke();
        }

        RecentSlotOverlayItems = overlays;
        RecentSlotPreviewImage = bmp;
        UpdateRecentSlotPreviewHeader(item, selectedSlotIndex, resolvedSlotIndex, isPinnedNg);
        SyncDisplayedRecentSlotDetails(item, selectedSlotIndex, resolvedSlotIndex, IsPinnedRecentSlot);
    }

    /// <summary>
    /// Quy đổi chỉ số nội bộ (0..19) sang số thứ tự hiển thị trên thanh 20 nấc (1..20).
    /// </summary>
    private static int ToDisplaySlotNumber(int slotIndex) => slotIndex + 1;

    private void ApplyRecentSlotSummaryDisplay(
        string statusText,
        string subText,
        Brush foregroundBrush,
        Brush borderBrush)
    {
        RecentSlotSummaryStatusText = statusText;
        RecentSlotSummarySubText = subText;
        RecentSlotSummaryForegroundBrush = foregroundBrush;
        RecentSlotSummaryBorderBrush = borderBrush;
    }

    private void UpdateRecentSlotPreviewHeader(
        RecentPartInspectionSlotItem? item,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        bool isPinnedNg)
    {
        if (selectedSlotIndex < 0)
        {
            RecentSlotPreviewTitleText = "🖼️ Preview Nấc Thanh 20 Nấc";
            HasRecentSlotPreviewBadge = false;
            RecentSlotPreviewBadgeText = string.Empty;
            RecentSlotEmptyHintText = "Chọn một nấc trên thanh 20 nấc (1–20) để xem preview.";
            ApplyRecentSlotSummaryDisplay(
                "--",
                "Chọn một nấc (1–20) để xem trạng thái",
                SummaryEmptyFg,
                SummaryEmptyBorder);
            return;
        }

        int selectedDisplay = ToDisplaySlotNumber(selectedSlotIndex);
        int resolvedDisplay = ToDisplaySlotNumber(resolvedSlotIndex);
        string pinPrefix = IsPinnedRecentSlot ? "📌 Đang ghim " : "🔍 ";
        if (item == null)
        {
            RecentSlotPreviewTitleText = $"{pinPrefix}Nấc #{selectedDisplay}";
            HasRecentSlotPreviewBadge = IsPinnedRecentSlot;
            RecentSlotPreviewBadgeText = IsPinnedRecentSlot ? "CHỜ NG" : string.Empty;
            RecentSlotPreviewBadgeBg = PinnedWaitBg;
            RecentSlotPreviewBadgeBorder = PinnedWaitBorder;
            RecentSlotPreviewBadgeFg = PinnedWaitFg;
            RecentSlotEmptyHintText = IsPinnedRecentSlot
                ? $"📌 Đang ghim nấc #{selectedDisplay} — Chưa có dữ liệu, tự động hiển thị ảnh + Overlay khi có NG."
                : $"⚪ Nấc #{selectedDisplay} chưa có dữ liệu sản phẩm.";
            ApplyRecentSlotSummaryDisplay(
                "--",
                IsPinnedRecentSlot ? $"📌 Đang ghim nấc #{selectedDisplay} • Chờ dữ liệu" : $"Nấc #{selectedDisplay} • Chưa có dữ liệu",
                IsPinnedRecentSlot ? PinnedWaitFg : SummaryEmptyFg,
                IsPinnedRecentSlot ? PinnedWaitBorder : SummaryEmptyBorder);
            return;
        }

        string sourceKind = item.HasAnyImageData
            ? (IsRecentSlotOriginalQualityPreview ? "Ảnh gốc + Overlay" : "Overlay trực tiếp")
            : "Không có ảnh";
        string slotLabel = resolvedSlotIndex != selectedSlotIndex
            ? (IsPinnedRecentSlot ? $"#{selectedDisplay} ➔ Nấc #{resolvedDisplay}" : $"Nấc #{resolvedDisplay} (NG sau #{selectedDisplay})")
            : $"Nấc #{selectedDisplay}";

        RecentSlotPreviewTitleText = $"{pinPrefix}{slotLabel} • {item.FormattedTimestamp} ({sourceKind})";
        HasRecentSlotPreviewBadge = true;

        string summaryPinPrefix = IsPinnedRecentSlot ? "📌 " : string.Empty;
        string summarySubText = $"{summaryPinPrefix}{slotLabel} • {item.FormattedTimestamp}";

        if (!item.IsOk)
        {
            RecentSlotPreviewBadgeText = isPinnedNg ? "NG • ĐANG GHIM" : "NG";
            RecentSlotPreviewBadgeBg = SlotNgBadgeBg;
            RecentSlotPreviewBadgeBorder = NgSlotBorder;
            RecentSlotPreviewBadgeFg = NgSlotBrush;
            ApplyRecentSlotSummaryDisplay("NG", summarySubText, NgSlotBrush, NgSlotBorder);
        }
        else
        {
            RecentSlotPreviewBadgeText = IsPinnedRecentSlot ? "OK • CHỜ NG" : "OK";
            RecentSlotPreviewBadgeBg = IsPinnedRecentSlot ? PinnedWaitBg : SlotOkBadgeBg;
            RecentSlotPreviewBadgeBorder = IsPinnedRecentSlot ? PinnedWaitBorder : OkSlotBorder;
            RecentSlotPreviewBadgeFg = IsPinnedRecentSlot ? PinnedWaitFg : OkSlotBrush;
            ApplyRecentSlotSummaryDisplay("OK", summarySubText, OkSlotBrush, OkSlotBorder);
        }

        RecentSlotEmptyHintText = $"⚠️ {slotLabel} ({item.StatusText}) lúc {item.FormattedTimestamp}: Không có dữ liệu ảnh.";
    }

    private BitmapSource? ConvertSnapshotMatToBitmapSource(
        Mat snapshot,
        int origW,
        int origH,
        bool useOriginalQuality,
        ImageSourceDefinition? srcDef = null)
    {
        if (snapshot == null || snapshot.IsDisposed || snapshot.Empty())
        {
            return null;
        }

        bool shouldUndistort = srcDef != null
            && srcDef.EnableUndistort
            && origW > 0
            && origH > 0
            && snapshot.Width == origW
            && snapshot.Height == origH;

        BitmapSource? bmp;
        if (shouldUndistort)
        {
            using var displayMat = PrepareDisplayImageForSharedContext(snapshot, srcDef);
            bmp = displayMat.ToBitmapSourceForDisplay(forceOriginalQuality: useOriginalQuality);
        }
        else
        {
            bmp = snapshot.ToBitmapSourceForDisplay(forceOriginalQuality: useOriginalQuality);
        }

        if (bmp != null && origW > 0 && origH > 0 && (bmp.PixelWidth != origW || bmp.PixelHeight != origH))
        {
            bmp.RegisterDisplaySourcePixelSize(origW, origH);
        }

        return bmp;
    }

    private List<OverlayItem> BuildOverlaysForHistoricalResult(InspectionResult result, int imageWidth, int imageHeight)
    {
        return RecentSlotOverlayBuilder.Build(result, _config, imageWidth, imageHeight);
    }
}
