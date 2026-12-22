using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VisionInspectionApp.Application.Services.MultiCamera;

/// <summary>
/// Gói frame đồng bộ từ N camera cho cùng 1 sản phẩm.
/// Thực thi Zero-Copy ownership transfer: gọi Dispose() đúng 1 lần để giải phóng toàn bộ Mat 25MP.
/// </summary>
public sealed class MultiCameraFrameBundle : IDisposable
{
    private int _disposed;

    public long SequenceId { get; }
    public long Epoch { get; }
    public DateTime TimestampUtc { get; }
    public bool IsSyncTimeout { get; }
    public IReadOnlyList<string> MissingCameraKeys { get; }
    public IReadOnlyDictionary<string, Mat> FramesByCamera { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public MultiCameraFrameBundle(
        long sequenceId,
        long epoch,
        DateTime timestampUtc,
        bool isSyncTimeout,
        IReadOnlyList<string> missingCameraKeys,
        IReadOnlyDictionary<string, Mat> framesByCamera)
    {
        SequenceId = sequenceId;
        Epoch = epoch;
        TimestampUtc = timestampUtc;
        IsSyncTimeout = isSyncTimeout;
        MissingCameraKeys = missingCameraKeys;
        FramesByCamera = framesByCamera;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var mat in FramesByCamera.Values)
        {
            try
            {
                if (mat != null && !mat.IsDisposed)
                {
                    mat.Dispose();
                }
            }
            catch { }
        }
    }
}

/// <summary>
/// Bộ đồng bộ khung hình đa camera cho trigger phần cứng chung (Line0 parallel) hoặc software broadcast.
/// - Zero-Copy: chuyển thẳng quyền sở hữu Mat từ camera sang MultiCameraFrameBundle.
/// - Watchdog SyncTimeoutMs: phát gói NG (IsSyncTimeout = true) nếu thiếu camera quá hạn để giữ đồng bộ 1-1 PLC.
/// - Reset(epoch): lập tức giải phóng toàn bộ Mat đang chờ để chống rò rỉ bộ nhớ 2×25MP.
/// </summary>
public sealed class MultiCameraFrameSynchronizer : IDisposable
{
    private readonly object _lock = new();
    private readonly List<string> _expectedCameraKeys;
    private readonly HashSet<string> _expectedSet;
    private readonly int _syncTimeoutMs;
    private readonly bool _emitNgOnSyncTimeout;
    private readonly int _maxInFlightBundles;
    private readonly Action<MultiCameraFrameBundle> _onBundleReady;
    private readonly Timer _watchdogTimer;

    private Dictionary<string, Mat> _pendingFrames = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _pendingStartedUtc = DateTime.MinValue;
    private long _nextSequenceId = 1;
    private long _currentEpoch;
    private int _inFlightCount;
    private long _timeoutCount;
    private long _droppedBackpressureCount;
    private bool _disposed;

    public long CurrentEpoch => Interlocked.Read(ref _currentEpoch);
    public long TimeoutCount => Interlocked.Read(ref _timeoutCount);
    public long DroppedBackpressureCount => Interlocked.Read(ref _droppedBackpressureCount);
    public int PendingFrameCount
    {
        get
        {
            lock (_lock) return _pendingFrames.Count;
        }
    }

    public MultiCameraFrameSynchronizer(
        IReadOnlyList<string> expectedCameraKeys,
        int syncTimeoutMs,
        bool emitNgOnSyncTimeout,
        int maxInFlightBundles,
        Action<MultiCameraFrameBundle> onBundleReady)
    {
        if (expectedCameraKeys == null || expectedCameraKeys.Count == 0)
            throw new ArgumentException("expectedCameraKeys must contain at least one camera key.", nameof(expectedCameraKeys));

        _expectedCameraKeys = expectedCameraKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _expectedSet = new HashSet<string>(_expectedCameraKeys, StringComparer.OrdinalIgnoreCase);
        _syncTimeoutMs = Math.Max(20, syncTimeoutMs);
        _emitNgOnSyncTimeout = emitNgOnSyncTimeout;
        _maxInFlightBundles = Math.Max(1, maxInFlightBundles);
        _onBundleReady = onBundleReady ?? throw new ArgumentNullException(nameof(onBundleReady));

        int timerPeriodMs = Math.Clamp(_syncTimeoutMs / 4, 15, 50);
        _watchdogTimer = new Timer(OnWatchdogTick, null, timerPeriodMs, timerPeriodMs);
    }

    /// <summary>
    /// Nhận quyền sở hữu Mat từ camera và ghép gói đồng bộ.
    /// Caller KHÔNG được Dispose frame sau khi gọi hàm này (ownership chuyển sang Synchronizer/Bundle).
    /// </summary>
    public bool SubmitFrame(string cameraKey, Mat frame, DateTime? timestampUtc = null)
    {
        if (frame == null) return false;
        if (string.IsNullOrWhiteSpace(cameraKey) || !_expectedSet.Contains(cameraKey))
        {
            SafeDispose(frame);
            return false;
        }

        MultiCameraFrameBundle? bundleToEmit = null;
        MultiCameraFrameBundle? extraCompleteBundle = null;
        bool accepted = false;

        lock (_lock)
        {
            if (_disposed)
            {
                SafeDispose(frame);
                return false;
            }

            // Backpressure guard (bảo vệ RAM 2×25MP)
            if (Volatile.Read(ref _inFlightCount) >= _maxInFlightBundles && _pendingFrames.Count == 0)
            {
                Interlocked.Increment(ref _droppedBackpressureCount);
                SafeDispose(frame);
                return false;
            }

            // Nếu slot hiện tại đã có ảnh của camera này -> camera kia bị miss trigger -> flush slot cũ dạng SyncTimeout
            if (_pendingFrames.ContainsKey(cameraKey))
            {
                bundleToEmit = FlushPendingLocked(isTimeout: true);
            }

            if (_pendingFrames.Count == 0)
            {
                _pendingStartedUtc = timestampUtc ?? DateTime.UtcNow;
            }

            _pendingFrames[cameraKey] = frame;
            accepted = true;

            if (_pendingFrames.Count >= _expectedCameraKeys.Count)
            {
                var complete = FlushPendingLocked(isTimeout: false);
                if (bundleToEmit == null)
                {
                    bundleToEmit = complete;
                }
                else
                {
                    extraCompleteBundle = complete;
                }
            }
        }

        if (bundleToEmit != null)
        {
            DispatchBundle(bundleToEmit);
        }
        if (extraCompleteBundle != null)
        {
            DispatchBundle(extraCompleteBundle);
        }

        return accepted;
    }

    public void NotifyBundleCompleted()
    {
        int next = Interlocked.Decrement(ref _inFlightCount);
        if (next < 0) Interlocked.Exchange(ref _inFlightCount, 0);
    }

    /// <summary>
    /// Reset hàng đợi đang ghép khi Stop / Reset Queue / PLC Reset:
    /// tăng Epoch và Dispose toàn bộ Mat pending để không bao giờ leak bộ nhớ 25MP.
    /// </summary>
    public void Reset(long? explicitNewEpoch = null)
    {
        List<Mat> toDispose;
        lock (_lock)
        {
            long nextEpoch = explicitNewEpoch.HasValue ? explicitNewEpoch.Value : (_currentEpoch + 1);
            Interlocked.Exchange(ref _currentEpoch, nextEpoch);
            toDispose = _pendingFrames.Values.ToList();
            _pendingFrames.Clear();
            _pendingStartedUtc = DateTime.MinValue;
            Interlocked.Exchange(ref _inFlightCount, 0);
        }

        foreach (var mat in toDispose)
        {
            SafeDispose(mat);
        }
    }

    private void OnWatchdogTick(object? state)
    {
        MultiCameraFrameBundle? timedOut = null;
        lock (_lock)
        {
            if (_disposed || _pendingFrames.Count == 0) return;
            var elapsedMs = (DateTime.UtcNow - _pendingStartedUtc).TotalMilliseconds;
            if (elapsedMs >= _syncTimeoutMs)
            {
                timedOut = FlushPendingLocked(isTimeout: true);
            }
        }

        if (timedOut != null)
        {
            DispatchBundle(timedOut);
        }
    }

    private MultiCameraFrameBundle? FlushPendingLocked(bool isTimeout)
    {
        if (_pendingFrames.Count == 0) return null;

        var frames = _pendingFrames;
        var startedUtc = _pendingStartedUtc;
        _pendingFrames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
        _pendingStartedUtc = DateTime.MinValue;

        var missing = _expectedCameraKeys
            .Where(k => !frames.ContainsKey(k))
            .ToList();

        if (isTimeout)
        {
            Interlocked.Increment(ref _timeoutCount);
            if (!_emitNgOnSyncTimeout)
            {
                foreach (var mat in frames.Values) SafeDispose(mat);
                return null;
            }
        }

        long seq = _nextSequenceId++;
        long epoch = _currentEpoch;
        Interlocked.Increment(ref _inFlightCount);
        return new MultiCameraFrameBundle(seq, epoch, startedUtc, isTimeout, missing, frames);
    }

    private void DispatchBundle(MultiCameraFrameBundle bundle)
    {
        try
        {
            _onBundleReady(bundle);
        }
        catch
        {
            NotifyBundleCompleted();
            bundle.Dispose();
        }
    }

    private static void SafeDispose(Mat? mat)
    {
        try
        {
            if (mat != null && !mat.IsDisposed) mat.Dispose();
        }
        catch { }
    }

    public void Dispose()
    {
        List<Mat> toDispose;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _pendingFrames.Values.ToList();
            _pendingFrames.Clear();
        }

        try { _watchdogTimer.Dispose(); } catch { }
        foreach (var mat in toDispose)
        {
            SafeDispose(mat);
        }
    }
}
