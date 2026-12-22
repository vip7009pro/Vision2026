using OpenCvSharp;
using System;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.UI.Services.Camera;

/// <summary>
/// Phiên kết nối độc lập cho 1 kênh camera vật lý hoặc giả lập trong cụm Multi-Camera.
/// </summary>
public sealed class CameraChannelSession : IDisposable
{
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private ICameraDriver? _driver;
    private bool _disposed;
    private long _framesReceived;
    private long _droppedFrames;
    private long _lastFrameTimestampTicks;

    public string CameraKey { get; }
    public string CameraSlotId { get; }
    public CameraDeviceInfo? DeviceInfo { get; private set; }
    public CameraParameters Parameters { get; private set; } = new();
    public ICameraDriver? Driver => _driver;

    public bool IsConnected => _driver?.IsOpened == true;
    public bool IsGrabbing => _driver?.IsGrabbing == true;
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long LastFrameTimestampTicks => Interlocked.Read(ref _lastFrameTimestampTicks);

    public event EventHandler<(string CameraKey, Mat Frame)>? FrameCaptured;
    public event EventHandler<(string CameraKey, string Error)>? ErrorOccurred;

    public CameraChannelSession(string cameraKey, string cameraSlotId)
    {
        CameraKey = string.IsNullOrWhiteSpace(cameraKey) ? cameraSlotId : cameraKey;
        CameraSlotId = string.IsNullOrWhiteSpace(cameraSlotId) ? CameraKey : cameraSlotId;
    }

    public async Task<bool> ConnectAsync(CameraDeviceInfo device, CameraParameters? parameters = null, CancellationToken ct = default)
    {
        if (_disposed) return false;
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisconnectLockedAsync().ConfigureAwait(false);

            var driver = CameraDriverFactory.CreateDriver(device.Vendor);
            driver.FrameCaptured += OnDriverFrameCaptured;
            driver.ErrorOccurred += OnDriverErrorOccurred;

            bool opened = await driver.OpenAsync(device).ConfigureAwait(false);
            if (!opened)
            {
                driver.FrameCaptured -= OnDriverFrameCaptured;
                driver.ErrorOccurred -= OnDriverErrorOccurred;
                driver.Dispose();
                return false;
            }

            _driver = driver;
            DeviceInfo = device;
            Parameters = parameters?.Clone() ?? new CameraParameters();
            await driver.ApplyParametersAsync(Parameters).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public void AttachExternalDriver(ICameraDriver driver, CameraDeviceInfo deviceInfo, CameraParameters? parameters = null)
    {
        if (_disposed) return;
        if (_driver != null)
        {
            _driver.FrameCaptured -= OnDriverFrameCaptured;
            _driver.ErrorOccurred -= OnDriverErrorOccurred;
        }
        _driver = driver;
        DeviceInfo = deviceInfo;
        Parameters = parameters?.Clone() ?? new CameraParameters();
        _driver.FrameCaptured += OnDriverFrameCaptured;
        _driver.ErrorOccurred += OnDriverErrorOccurred;
    }

    public async Task<bool> PrepareAndStartGrabbingAsync(MultiCameraSyncMode syncMode, string hardwareTriggerLine = "Line0", CancellationToken ct = default)
    {
        if (_disposed) return false;
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_driver == null || !_driver.IsOpened) return false;

            if (syncMode == MultiCameraSyncMode.HardwareLineParallel)
            {
                Parameters.TriggerMode = CameraTriggerMode.On;
                Parameters.TriggerSource = Enum.TryParse<CameraTriggerSource>(hardwareTriggerLine, ignoreCase: true, out var parsedLine)
                    ? parsedLine
                    : CameraTriggerSource.Line0;
                await _driver.ApplyParametersAsync(Parameters).ConfigureAwait(false);
            }
            else if (syncMode == MultiCameraSyncMode.SoftwareBroadcast)
            {
                Parameters.TriggerMode = CameraTriggerMode.On;
                Parameters.TriggerSource = CameraTriggerSource.Software;
                await _driver.ApplyParametersAsync(Parameters).ConfigureAwait(false);
            }

            return _driver.IsGrabbing || await _driver.StartGrabbingAsync().ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task StopGrabbingAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_driver != null && _driver.IsGrabbing)
            {
                await _driver.StopGrabbingAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<bool> ExecuteSoftwareTriggerAsync(CancellationToken ct = default)
    {
        if (_disposed || _driver == null || !_driver.IsOpened) return false;
        ct.ThrowIfCancellationRequested();
        return await _driver.ExecuteSoftwareTriggerAsync().ConfigureAwait(false);
    }

    public async Task<Mat?> GrabFrameAsync(int timeoutMs = 1000, CancellationToken ct = default)
    {
        if (_disposed || _driver == null || !_driver.IsOpened) return null;
        ct.ThrowIfCancellationRequested();
        var frame = await _driver.GrabFrameAsync(timeoutMs).ConfigureAwait(false);
        if (frame != null && !frame.Empty())
        {
            Interlocked.Increment(ref _framesReceived);
            Interlocked.Exchange(ref _lastFrameTimestampTicks, DateTime.UtcNow.Ticks);
        }
        return frame;
    }

    public void RecordDroppedFrame() => Interlocked.Increment(ref _droppedFrames);

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _framesReceived, 0);
        Interlocked.Exchange(ref _droppedFrames, 0);
    }

    public async Task DisconnectAsync()
    {
        if (_disposed) return;
        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task DisconnectLockedAsync()
    {
        if (_driver == null) return;
        var old = _driver;
        _driver = null;
        old.FrameCaptured -= OnDriverFrameCaptured;
        old.ErrorOccurred -= OnDriverErrorOccurred;
        try
        {
            if (old.IsGrabbing) await old.StopGrabbingAsync().ConfigureAwait(false);
            if (old.IsOpened) await old.CloseAsync().ConfigureAwait(false);
        }
        catch { }
        try { old.Dispose(); } catch { }
    }

    private void OnDriverFrameCaptured(object? sender, Mat frame)
    {
        if (_disposed || frame == null || frame.Empty()) return;
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Exchange(ref _lastFrameTimestampTicks, DateTime.UtcNow.Ticks);
        FrameCaptured?.Invoke(this, (CameraKey, frame));
    }

    private void OnDriverErrorOccurred(object? sender, string error)
    {
        ErrorOccurred?.Invoke(this, (CameraKey, error));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_driver != null)
        {
            var old = _driver;
            _driver = null;
            old.FrameCaptured -= OnDriverFrameCaptured;
            old.ErrorOccurred -= OnDriverErrorOccurred;
            try { old.Dispose(); } catch { }
        }
        try { _opLock.Dispose(); } catch { }
    }
}
