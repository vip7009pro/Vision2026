using System;
using System.Diagnostics;

namespace VisionInspectionApp.Application.PLC.Services;

/// <summary>
/// Trạng thái phân loại thời gian của PLC trong một phiên chạy liên tục.
/// </summary>
public enum PlcSessionTimingState
{
    None = 0,
    PureRun = 1,
    Idle = 2,
    StopWithError = 3
}

/// <summary>
/// Ảnh chụp tức thời các bộ đếm thời gian theo trạng thái PLC của phiên chạy liên tục.
/// </summary>
public readonly record struct PlcSessionTimingSnapshot(
    bool IsSessionActive,
    PlcSessionTimingState ActiveState,
    TimeSpan PureRunTime,
    TimeSpan IdleTime,
    TimeSpan StopWithErrorTime);

/// <summary>
/// Bộ đếm thời gian độ phân giải cao theo trạng thái PLC (Pure Run Time / Idle / Stop Time có lỗi)
/// trong một phiên chạy liên tục, hỗ trợ giả lập đồng hồ cho kiểm thử tự động.
/// </summary>
public sealed class PlcContinuousSessionTimer
{
    private readonly object _sync = new();
    private readonly Func<long> _timestampProvider;
    private readonly long _timestampFrequency;

    private bool _isSessionActive;
    private PlcSessionTimingState _currentState = PlcSessionTimingState.None;
    private long _lastTransitionTimestamp;

    private long _pureRunTicks;
    private long _idleTicks;
    private long _stopWithErrorTicks;

    public PlcContinuousSessionTimer(Func<long>? timestampProvider = null, long? timestampFrequency = null)
    {
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        long freq = timestampFrequency ?? Stopwatch.Frequency;
        if (freq <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency), "Tần số đồng hồ phải lớn hơn 0.");
        }
        _timestampFrequency = freq;
    }

    public bool IsSessionActive
    {
        get
        {
            lock (_sync)
            {
                return _isSessionActive;
            }
        }
    }

    /// <summary>
    /// Quy đổi 4 bit trạng thái PLC theo thứ tự ưu tiên loại trừ lẫn nhau:
    /// StopWithError &gt; PureRun &gt; Idle &gt; None.
    /// </summary>
    public static PlcSessionTimingState ResolveState(
        bool isPlcRunActive,
        bool isPlcIdleActive,
        bool isPlcStopActive,
        bool isPlcErrorActive)
    {
        if (isPlcStopActive && isPlcErrorActive) return PlcSessionTimingState.StopWithError;
        if (isPlcRunActive) return PlcSessionTimingState.PureRun;
        if (isPlcIdleActive) return PlcSessionTimingState.Idle;
        return PlcSessionTimingState.None;
    }

    /// <summary>
    /// Định dạng thời lượng thành HH:MM:SS (hỗ trợ tổng giờ &gt;= 24h cho máy chạy 24/7).
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        long totalHours = (long)duration.TotalHours;
        return $"{totalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    public void StartSession(bool isRun, bool isIdle, bool isStop, bool isError)
        => StartSession(ResolveState(isRun, isIdle, isStop, isError));

    public void StartSession(PlcSessionTimingState initialState)
    {
        lock (_sync)
        {
            _pureRunTicks = 0;
            _idleTicks = 0;
            _stopWithErrorTicks = 0;
            _isSessionActive = true;
            _currentState = initialState;
            _lastTransitionTimestamp = _timestampProvider();
        }
    }

    public void UpdateState(bool isRun, bool isIdle, bool isStop, bool isError)
        => UpdateState(ResolveState(isRun, isIdle, isStop, isError));

    public void UpdateState(PlcSessionTimingState newState)
    {
        lock (_sync)
        {
            if (!_isSessionActive)
            {
                _currentState = PlcSessionTimingState.None;
                return;
            }

            if (newState == _currentState)
            {
                return;
            }

            long now = _timestampProvider();
            AccumulateDeltaToBucket(_currentState, Math.Max(0, now - _lastTransitionTimestamp));
            _currentState = newState;
            _lastTransitionTimestamp = now;
        }
    }

    public void StopSession(bool resetToZero = true)
    {
        lock (_sync)
        {
            if (_isSessionActive)
            {
                long now = _timestampProvider();
                AccumulateDeltaToBucket(_currentState, Math.Max(0, now - _lastTransitionTimestamp));
                _isSessionActive = false;
                _currentState = PlcSessionTimingState.None;
            }

            if (resetToZero)
            {
                _pureRunTicks = 0;
                _idleTicks = 0;
                _stopWithErrorTicks = 0;
                _lastTransitionTimestamp = 0;
            }
        }
    }

    public PlcSessionTimingSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            long pureTicks = _pureRunTicks;
            long idleTicks = _idleTicks;
            long stopTicks = _stopWithErrorTicks;

            if (_isSessionActive && _currentState != PlcSessionTimingState.None)
            {
                long delta = Math.Max(0, _timestampProvider() - _lastTransitionTimestamp);
                switch (_currentState)
                {
                    case PlcSessionTimingState.PureRun:
                        pureTicks += delta;
                        break;
                    case PlcSessionTimingState.Idle:
                        idleTicks += delta;
                        break;
                    case PlcSessionTimingState.StopWithError:
                        stopTicks += delta;
                        break;
                }
            }

            return new PlcSessionTimingSnapshot(
                _isSessionActive,
                _currentState,
                StopwatchTicksToTimeSpan(pureTicks),
                StopwatchTicksToTimeSpan(idleTicks),
                StopwatchTicksToTimeSpan(stopTicks));
        }
    }

    private void AccumulateDeltaToBucket(PlcSessionTimingState state, long deltaTicks)
    {
        if (deltaTicks <= 0) return;

        switch (state)
        {
            case PlcSessionTimingState.PureRun:
                _pureRunTicks += deltaTicks;
                break;
            case PlcSessionTimingState.Idle:
                _idleTicks += deltaTicks;
                break;
            case PlcSessionTimingState.StopWithError:
                _stopWithErrorTicks += deltaTicks;
                break;
        }
    }

    private TimeSpan StopwatchTicksToTimeSpan(long swTicks)
    {
        if (swTicks <= 0) return TimeSpan.Zero;
        if (_timestampFrequency == TimeSpan.TicksPerSecond)
        {
            return TimeSpan.FromTicks(swTicks);
        }

        double timeSpanTicks = (double)swTicks * TimeSpan.TicksPerSecond / _timestampFrequency;
        return TimeSpan.FromTicks((long)Math.Round(timeSpanTicks));
    }
}
