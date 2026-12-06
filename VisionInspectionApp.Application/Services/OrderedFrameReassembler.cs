using System;
using System.Collections.Generic;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Bộ ghép kết quả theo đúng thứ tự FIFO dựa trên SequenceId và Epoch.
/// Cho phép nhiều worker xử lý ảnh song song mà vẫn đảm bảo PLC Handshake,
/// thanh 20 con hàng gần nhất và log SPC/CPK nhận kết quả đúng thứ tự băng tải.
/// </summary>
public sealed class OrderedFrameReassembler<T> : IDisposable where T : class
{
    private readonly object _lock = new();
    private readonly Action<T> _onCommitOrdered;
    private readonly Action<T>? _onDiscard;
    private readonly SortedDictionary<long, (bool IsSkipped, T? Payload)> _readyBuffer = new();

    private long _epoch = 1;
    private long _allocatedSequence;
    private long _nextExpectedSequence = 1;
    private bool _isDraining;
    private bool _disposed;

    public OrderedFrameReassembler(Action<T> onCommitOrdered, Action<T>? onDiscard = null)
    {
        _onCommitOrdered = onCommitOrdered ?? throw new ArgumentNullException(nameof(onCommitOrdered));
        _onDiscard = onDiscard;
    }

    public long CurrentEpoch
    {
        get
        {
            lock (_lock)
            {
                return _epoch;
            }
        }
    }

    public int BufferedCount
    {
        get
        {
            lock (_lock)
            {
                return _readyBuffer.Count;
            }
        }
    }

    /// <summary>
    /// Cấp phát số thứ tự tăng dần trong epoch hiện tại ngay tại thời điểm nhận frame.
    /// </summary>
    public long AllocateSequence(out long epoch)
    {
        lock (_lock)
        {
            epoch = _epoch;
            return ++_allocatedSequence;
        }
    }

    /// <summary>
    /// Nộp kết quả đã xử lý xong. Nếu đúng lượt kế tiếp (hoặc mở khóa được chuỗi kế tiếp),
    /// sẽ commit tuần tự ra ngoài theo đúng SequenceId.
    /// </summary>
    public void Complete(long sequenceId, long epoch, T payload)
    {
        if (payload is null)
        {
            return;
        }

        if (sequenceId <= 0)
        {
            _onCommitOrdered(payload);
            return;
        }

        T? toDiscard = null;
        bool shouldDrain = false;

        lock (_lock)
        {
            if (_disposed || epoch != _epoch || sequenceId < _nextExpectedSequence)
            {
                toDiscard = payload;
            }
            else
            {
                if (_readyBuffer.TryGetValue(sequenceId, out var existing) && !existing.IsSkipped && existing.Payload is not null)
                {
                    toDiscard = existing.Payload;
                }

                _readyBuffer[sequenceId] = (false, payload);
                if (!_isDraining)
                {
                    _isDraining = true;
                    shouldDrain = true;
                }
            }
        }

        if (toDiscard is not null)
        {
            SafeDiscard(toDiscard);
        }

        if (shouldDrain)
        {
            DrainLoop();
        }
    }

    /// <summary>
    /// Đánh dấu bỏ qua một sequence đã bị drop khỏi hàng đợi hoặc bị hủy,
    /// giúp các sequence phía sau không bao giờ bị treo chờ.
    /// </summary>
    public void Skip(long sequenceId, long epoch)
    {
        if (sequenceId <= 0)
        {
            return;
        }

        T? toDiscard = null;
        bool shouldDrain = false;

        lock (_lock)
        {
            if (_disposed || epoch != _epoch || sequenceId < _nextExpectedSequence)
            {
                return;
            }

            if (_readyBuffer.TryGetValue(sequenceId, out var existing) && !existing.IsSkipped && existing.Payload is not null)
            {
                toDiscard = existing.Payload;
            }

            _readyBuffer[sequenceId] = (true, null);
            if (!_isDraining)
            {
                _isDraining = true;
                shouldDrain = true;
            }
        }

        if (toDiscard is not null)
        {
            SafeDiscard(toDiscard);
        }

        if (shouldDrain)
        {
            DrainLoop();
        }
    }

    /// <summary>
    /// Chuyển sang Epoch mới (ví dụ khi Reset Queue), loại bỏ và giải phóng toàn bộ item đang chờ của Epoch cũ.
    /// </summary>
    public void ResetEpoch()
    {
        List<T>? discarded = null;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _epoch++;
            _allocatedSequence = 0;
            _nextExpectedSequence = 1;

            if (_readyBuffer.Count > 0)
            {
                discarded = CollectBufferedPayloadsLocked();
                _readyBuffer.Clear();
            }
        }

        DiscardList(discarded);
    }

    public void Dispose()
    {
        List<T>? discarded = null;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_readyBuffer.Count > 0)
            {
                discarded = CollectBufferedPayloadsLocked();
                _readyBuffer.Clear();
            }
        }

        DiscardList(discarded);
    }

    private void DrainLoop()
    {
        while (true)
        {
            T? nextPayload = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    _isDraining = false;
                    return;
                }

                if (!_readyBuffer.TryGetValue(_nextExpectedSequence, out var entry))
                {
                    _isDraining = false;
                    return;
                }

                _readyBuffer.Remove(_nextExpectedSequence);
                _nextExpectedSequence++;

                if (!entry.IsSkipped)
                {
                    nextPayload = entry.Payload;
                }
            }

            if (nextPayload is not null)
            {
                try
                {
                    _onCommitOrdered(nextPayload);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[OrderedFrameReassembler] Commit error: {ex.Message}");
                }
            }
        }
    }

    private List<T> CollectBufferedPayloadsLocked()
    {
        var list = new List<T>(_readyBuffer.Count);
        foreach (var kvp in _readyBuffer)
        {
            if (!kvp.Value.IsSkipped && kvp.Value.Payload is not null)
            {
                list.Add(kvp.Value.Payload);
            }
        }
        return list;
    }

    private void DiscardList(List<T>? list)
    {
        if (list is null || list.Count == 0)
        {
            return;
        }

        foreach (var item in list)
        {
            SafeDiscard(item);
        }
    }

    private void SafeDiscard(T item)
    {
        try
        {
            _onDiscard?.Invoke(item);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OrderedFrameReassembler] Discard error: {ex.Message}");
        }
    }
}
