using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class ToolEditorViewModel
{
    public RecentSlotDetailViewModel RecentSlotDetails { get; } = new();

    [ObservableProperty]
    private bool _hasDisplayedRecentSlotResult;

    public event Action? RequestShowRecentSlotDetailsWindow;

    private RecentPartInspectionSlotItem? _lastSyncedDetailItem;
    private int _lastSyncedDetailSelectedIdx = -1;
    private int _lastSyncedDetailResolvedIdx = -1;
    private bool _lastSyncedDetailPinned;

    [RelayCommand]
    public void ShowRecentSlotDetails()
    {
        SyncDisplayedRecentSlotDetails(
            _displayedRecentSlotItem,
            _displayedRecentSlotSelectedIndex,
            _displayedRecentSlotIndex,
            IsPinnedRecentSlot,
            forceRefresh: true);

        if (_displayedRecentSlotItem?.Result == null)
        {
            StatusBarText = "⚠️ Chưa có dữ liệu kết quả chi tiết ở nấc đang chọn. Hãy chọn một nấc (1–20) đã có sản phẩm.";
            return;
        }

        RequestShowRecentSlotDetailsWindow?.Invoke();
    }

    public RecentPartInspectionSlotItem? GetRecentPartSlotItem(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= 20) return null;
        lock (_recentPartsLock)
        {
            return slotIndex < _recentPartItems.Count ? _recentPartItems[slotIndex] : null;
        }
    }

    private void SyncDisplayedRecentSlotDetails(
        RecentPartInspectionSlotItem? item,
        int selectedSlotIndex,
        int resolvedSlotIndex,
        bool isPinned,
        bool forceRefresh = false)
    {
        bool hasResult = item?.Result != null;
        HasDisplayedRecentSlotResult = hasResult;

        if (!forceRefresh
            && ReferenceEquals(item, _lastSyncedDetailItem)
            && selectedSlotIndex == _lastSyncedDetailSelectedIdx
            && resolvedSlotIndex == _lastSyncedDetailResolvedIdx
            && isPinned == _lastSyncedDetailPinned)
        {
            return;
        }

        _lastSyncedDetailItem = item;
        _lastSyncedDetailSelectedIdx = selectedSlotIndex;
        _lastSyncedDetailResolvedIdx = resolvedSlotIndex;
        _lastSyncedDetailPinned = isPinned;

        RecentSlotDetails.UpdateFromSlot(
            item,
            selectedSlotIndex,
            resolvedSlotIndex,
            isPinned,
            _config,
            Blob_DistanceUnitText);
    }
}
