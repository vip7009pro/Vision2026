using System;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using VisionInspectionApp.Application.PLC.Services;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class ToolEditorViewModel : ObservableObject
{
    private const string DefaultPlcSessionTimingToolTip =
        "⏱️ Thời gian thực tế theo trạng thái PLC trong phiên chạy liên tục hiện tại\n" +
        "• Pure Run Time : Tổng thời gian PLC đang chạy (RUN = 1)\n" +
        "• Idle          : Tổng thời gian PLC chờ (IDLE = 1)\n" +
        "• Stop Time     : Tổng thời gian PLC dừng có lỗi (STOP = 1 & ERROR = 1)\n" +
        "Khác với \"Time\" (tổng thời gian từ lúc bấm Chạy liên tục).";

    private PlcContinuousSessionTimer _plcSessionTimer = new();

    private string? _lastPlcTimingPureText;
    private string? _lastPlcTimingIdleText;
    private string? _lastPlcTimingStopText;
    private PlcSessionTimingState _lastPlcTimingActiveState = (PlcSessionTimingState)(-1);
    private bool _lastPlcTimingSessionActive;
    private int _lastPlcTimingProcessedCount = -1;

    private TimeSpan _logSessionPlcBaselinePure = TimeSpan.Zero;
    private TimeSpan _logSessionPlcBaselineIdle = TimeSpan.Zero;
    private TimeSpan _logSessionPlcBaselineStop = TimeSpan.Zero;

    [ObservableProperty]
    private string _plcPureRunTimeText = "00:00:00";

    [ObservableProperty]
    private string _plcIdleTimeText = "00:00:00";

    [ObservableProperty]
    private string _plcStopTimeText = "00:00:00";

    [ObservableProperty]
    private TimeSpan _plcPureRunElapsed = TimeSpan.Zero;

    [ObservableProperty]
    private TimeSpan _plcIdleElapsed = TimeSpan.Zero;

    [ObservableProperty]
    private TimeSpan _plcStopWithErrorElapsed = TimeSpan.Zero;

    [ObservableProperty]
    private Brush _plcPureRunDotBrush = BrushPlcDotOff;

    [ObservableProperty]
    private Brush _plcIdleTimeDotBrush = BrushPlcDotOff;

    [ObservableProperty]
    private Brush _plcStopTimeDotBrush = BrushPlcDotOff;

    [ObservableProperty]
    private string _plcSessionTimingToolTip = DefaultPlcSessionTimingToolTip;

    /// <summary>
    /// Cho phép kiểm thử tự động bơm đồng hồ giả lập tất định vào ViewModel.
    /// </summary>
    internal void SetPlcSessionTimerForTest(PlcContinuousSessionTimer timer)
    {
        _plcSessionTimer = timer ?? throw new ArgumentNullException(nameof(timer));
        RefreshPlcSessionTimingProperties(forceToolTipRefresh: true);
    }

    private PlcSessionTimingState ResolveCurrentPlcSessionTimingState()
    {
        return PlcContinuousSessionTimer.ResolveState(
            IsPlcRunActive,
            IsPlcIdleActive,
            IsPlcStopActive,
            IsPlcErrorActive);
    }

    private static TimeSpan ClampNonNegative(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    private void ResetLogSessionPlcTimingBaseline(bool useCurrentSnapshot)
    {
        if (useCurrentSnapshot && _plcSessionTimer.IsSessionActive)
        {
            var snap = _plcSessionTimer.GetSnapshot();
            _logSessionPlcBaselinePure = snap.PureRunTime;
            _logSessionPlcBaselineIdle = snap.IdleTime;
            _logSessionPlcBaselineStop = snap.StopWithErrorTime;
        }
        else
        {
            _logSessionPlcBaselinePure = TimeSpan.Zero;
            _logSessionPlcBaselineIdle = TimeSpan.Zero;
            _logSessionPlcBaselineStop = TimeSpan.Zero;
        }
    }

    private void PushPlcTimingSnapshotToInspectionLog(PlcSessionTimingSnapshot snap)
    {
        if (!snap.IsSessionActive || _inspectionLogService?.CurrentSession == null)
        {
            return;
        }

        var pure = ClampNonNegative(snap.PureRunTime - _logSessionPlcBaselinePure);
        var idle = ClampNonNegative(snap.IdleTime - _logSessionPlcBaselineIdle);
        var stop = ClampNonNegative(snap.StopWithErrorTime - _logSessionPlcBaselineStop);
        _inspectionLogService.UpdateCurrentSessionPlcTiming(pure, idle, stop);
    }

    /// <summary>
    /// Đẩy mốc thời gian PLC cuối cùng của phiên đang chạy vào InspectionLogService trước khi chốt phiên.
    /// </summary>
    internal void FlushFinalPlcTimingToInspectionLog()
    {
        var snap = _plcSessionTimer.GetSnapshot();
        PushPlcTimingSnapshotToInspectionLog(snap);
    }

    private void StartPlcSessionTiming()
    {
        ResetLogSessionPlcTimingBaseline(useCurrentSnapshot: false);
        _plcSessionTimer.StartSession(ResolveCurrentPlcSessionTimingState());
        RefreshPlcSessionTimingProperties(forceToolTipRefresh: true);
    }

    private void StopPlcSessionTiming()
    {
        FlushFinalPlcTimingToInspectionLog();
        _plcSessionTimer.StopSession(resetToZero: true);
        ResetLogSessionPlcTimingBaseline(useCurrentSnapshot: false);
        RefreshPlcSessionTimingProperties(forceToolTipRefresh: true);
    }

    private void SyncPlcSessionTimerStateFromFlags()
    {
        var resolvedState = ResolveCurrentPlcSessionTimingState();
        if (_continuousStopwatch.IsRunning && !_plcSessionTimer.IsSessionActive)
        {
            _plcSessionTimer.StartSession(resolvedState);
        }
        else if (_plcSessionTimer.IsSessionActive)
        {
            _plcSessionTimer.UpdateState(resolvedState);
        }

        RefreshPlcSessionTimingProperties(forceToolTipRefresh: false);
    }

    private void UpdatePlcSessionTimingStats()
    {
        if (_continuousStopwatch.IsRunning)
        {
            var resolvedState = ResolveCurrentPlcSessionTimingState();
            if (!_plcSessionTimer.IsSessionActive)
            {
                _plcSessionTimer.StartSession(resolvedState);
            }
            else
            {
                _plcSessionTimer.UpdateState(resolvedState);
            }
        }

        RefreshPlcSessionTimingProperties(forceToolTipRefresh: false);
    }

    private void RefreshPlcSessionTimingProperties(bool forceToolTipRefresh)
    {
        var snap = _plcSessionTimer.GetSnapshot();

        string pureText = PlcContinuousSessionTimer.FormatDuration(snap.PureRunTime);
        string idleText = PlcContinuousSessionTimer.FormatDuration(snap.IdleTime);
        string stopText = PlcContinuousSessionTimer.FormatDuration(snap.StopWithErrorTime);

        PlcPureRunElapsed = snap.PureRunTime;
        PlcIdleElapsed = snap.IdleTime;
        PlcStopWithErrorElapsed = snap.StopWithErrorTime;

        if (!string.Equals(PlcPureRunTimeText, pureText, StringComparison.Ordinal))
        {
            PlcPureRunTimeText = pureText;
        }
        if (!string.Equals(PlcIdleTimeText, idleText, StringComparison.Ordinal))
        {
            PlcIdleTimeText = idleText;
        }
        if (!string.Equals(PlcStopTimeText, stopText, StringComparison.Ordinal))
        {
            PlcStopTimeText = stopText;
        }

        bool isRunningPure = snap.IsSessionActive && snap.ActiveState == PlcSessionTimingState.PureRun;
        bool isRunningIdle = snap.IsSessionActive && snap.ActiveState == PlcSessionTimingState.Idle;
        bool isRunningStopError = snap.IsSessionActive && snap.ActiveState == PlcSessionTimingState.StopWithError;

        PlcPureRunDotBrush = isRunningPure ? BrushPlcRunSolidBg : BrushPlcDotOff;
        PlcIdleTimeDotBrush = isRunningIdle ? BrushPlcIdleSolidBg : BrushPlcDotOff;
        PlcStopTimeDotBrush = isRunningStopError ? BrushPlcStopSolidBg : BrushPlcDotOff;

        int processedCount = ProcessedImageCount;
        bool shouldRebuildToolTip =
            forceToolTipRefresh ||
            !string.Equals(_lastPlcTimingPureText, pureText, StringComparison.Ordinal) ||
            !string.Equals(_lastPlcTimingIdleText, idleText, StringComparison.Ordinal) ||
            !string.Equals(_lastPlcTimingStopText, stopText, StringComparison.Ordinal) ||
            _lastPlcTimingActiveState != snap.ActiveState ||
            _lastPlcTimingSessionActive != snap.IsSessionActive ||
            _lastPlcTimingProcessedCount != processedCount;

        if (!shouldRebuildToolTip)
        {
            return;
        }

        _lastPlcTimingPureText = pureText;
        _lastPlcTimingIdleText = idleText;
        _lastPlcTimingStopText = stopText;
        _lastPlcTimingActiveState = snap.ActiveState;
        _lastPlcTimingSessionActive = snap.IsSessionActive;
        _lastPlcTimingProcessedCount = processedCount;

        if (!snap.IsSessionActive)
        {
            PlcSessionTimingToolTip = DefaultPlcSessionTimingToolTip;
            return;
        }

        PushPlcTimingSnapshotToInspectionLog(snap);

        string activeStateDesc = snap.ActiveState switch
        {
            PlcSessionTimingState.PureRun => "🟢 Đang đếm Pure Run Time (PLC RUN = 1)",
            PlcSessionTimingState.Idle => "🟡 Đang đếm Idle (PLC IDLE = 1)",
            PlcSessionTimingState.StopWithError => "🔴 Đang đếm Stop Time (PLC STOP = 1 & ERROR = 1)",
            _ => "⏸️ Tạm dừng đếm (PLC chưa RUN/IDLE hoặc đang STOP không lỗi)"
        };

        string pureSpeedLine = string.Empty;
        double pureSec = snap.PureRunTime.TotalSeconds;
        if (pureSec > 0.05)
        {
            double purePcs = processedCount / pureSec;
            double pureEaHour = purePcs * 3600.0;
            double pureEaDay = pureEaHour * 24.0;
            pureSpeedLine = $"  ({purePcs:F1} pcs/s • {pureEaHour:N0} EA/h • {pureEaDay:N0} EA/day theo Pure Run)";
        }

        PlcSessionTimingToolTip =
            $"⏱️ THỜI GIAN PLC PHIÊN CHẠY LIÊN TỤC HIỆN TẠI\n" +
            $"• Trạng thái hiện tại: {activeStateDesc}\n" +
            $"• Pure Run Time : {pureText}{pureSpeedLine}\n" +
            $"• Idle          : {idleText}\n" +
            $"• Stop Time     : {stopText} (chỉ tính khi STOP = 1 & ERROR = 1)\n" +
            $"──────────────────────────────────────────────────\n" +
            $"Khác với \"Time\" (tổng thời gian kể từ lúc bấm Chạy liên tục).";
    }
}
