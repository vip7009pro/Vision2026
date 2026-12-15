using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.Services.Camera.Drivers;

namespace VisionInspectionApp.UI.Services;

/// <summary>
/// Service trung tâm quản lý kết nối camera công nghiệp đa hãng (Hikrobot, Basler, Cognex, USB, RTSP, Simulator).
/// Sử dụng hệ thống kiến trúc trừu tượng ICameraDriver mở rộng linh hoạt.
/// </summary>
public sealed class CameraService : IDisposable
{
    public const int SimulatorCameraIndex = -2;
    public const string SimulatorRtspUrl = "simulator://";

    private ICameraDriver? _activeDriver;
    private CameraDeviceInfo? _activeDeviceInfo;
    private CameraParameters _currentParameters = new();
    private CameraParameters _systemParameters = new();
    private readonly HashSet<string> _activeLiveConsumers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _liveConsumersLock = new();

    public bool HasActiveLiveConsumers
    {
        get
        {
            lock (_liveConsumersLock)
            {
                return _activeLiveConsumers.Count > 0;
            }
        }
    }

    private bool _isRunning;
    private bool _isDisposed;
    private bool _isContinuousCaptureActive;
    private readonly SemaphoreSlim _cameraLock = new(1, 1);

    public bool IsContinuousCaptureActive => Volatile.Read(ref _isContinuousCaptureActive);
    private int _currentCameraIndex = 0;
    private string? _lastSelectedRtspUrl;
    private readonly object _lastFrameGate = new();
    private Mat? _lastFrame;

    private readonly string _settingsPath = VisionInspectionApp.Models.AppStoragePaths.CameraAdjustSettingsFilePath;

    // Camera settings properties
    private double _brightness = 0.0;
    private double _contrast = 1.0;
    private bool _isGrayscale = false;
    private int _savedCameraIndex = 0;
    private string _savedRtspUrl = "";
    private bool _savedIsRtsp = false;
    private int _desiredWidth = 1920;
    private int _desiredHeight = 1080;
    private int _desiredFps = 120;
    private string _simulatorCustomImagePath = "";
    private bool _simulatorEnableRandomTransform = false;

    // Saved Device Details for persistent reconnect on app startup
    private string _savedDeviceVendor = "";
    private string _savedDeviceModelName = "";
    private string _savedDeviceSerialNumber = "";
    private string _savedDeviceIpAddress = "";
    private string _savedDeviceMacAddress = "";
    private string _savedDeviceInterfaceType = "";

    public event EventHandler<Mat>? FrameCaptured;
    public event EventHandler<string>? ErrorOccurred;

    public ICameraDriver? ActiveDriver => _activeDriver;
    public CameraDeviceInfo? ActiveDeviceInfo => _activeDeviceInfo;
    public CameraParameters CurrentParameters => _currentParameters;
    public CameraParameters SystemParameters => _systemParameters;

    public bool TryGetSensorMaxSize(out int width, out int height)
    {
        if (_activeDriver is CameraDriverBase driverBase && driverBase.TryGetSensorMaxSize(out width, out height))
        {
            return width > 0 && height > 0;
        }
        width = 0;
        height = 0;
        return false;
    }

    public bool TryGetHardwareCapabilities(out CameraHardwareCapabilities capabilities)
    {
        if (_activeDriver is CameraDriverBase driverBase && driverBase.TryGetHardwareCapabilities(out capabilities))
        {
            return true;
        }
        capabilities = new CameraHardwareCapabilities();
        return false;
    }

    public CameraParameterApplyReport? LastApplyReport => (_activeDriver as CameraDriverBase)?.GetLastApplyReport();

    internal void AttachTestDriver(ICameraDriver driver, CameraDeviceInfo deviceInfo, CameraParameters? initialParameters = null)
    {
        _activeDriver = driver;
        _activeDeviceInfo = deviceInfo;
        _isRunning = driver.IsOpened;
        if (initialParameters != null)
        {
            _currentParameters = initialParameters.Clone();
        }
    }

    public string SimulatorCustomImagePath
    {
        get => _simulatorCustomImagePath;
        set
        {
            _simulatorCustomImagePath = value;
            _currentParameters.CustomImagePath = value;
            SaveSettings();
            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                _ = _activeDriver.ApplyParametersAsync(_currentParameters);
            }
        }
    }

    public bool SimulatorEnableRandomTransform
    {
        get => _simulatorEnableRandomTransform;
        set
        {
            _simulatorEnableRandomTransform = value;
            _currentParameters.EnableRandomTransform = value;
            SaveSettings();
            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                _ = _activeDriver.ApplyParametersAsync(_currentParameters);
            }
        }
    }

    public double Brightness
    {
        get => _brightness;
        set
        {
            _brightness = value;
            _currentParameters.Brightness = value;
            SaveSettings();
            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                _ = _activeDriver.ApplyParametersAsync(_currentParameters);
            }
        }
    }

    public double Contrast
    {
        get => _contrast;
        set
        {
            _contrast = value;
            _currentParameters.Contrast = value;
            SaveSettings();
            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                _ = _activeDriver.ApplyParametersAsync(_currentParameters);
            }
        }
    }

    public bool IsGrayscale
    {
        get => _isGrayscale;
        set
        {
            _isGrayscale = value;
            _currentParameters.IsGrayscale = value;
            SaveSettings();
            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                _ = _activeDriver.ApplyParametersAsync(_currentParameters);
            }
        }
    }

    public int SavedCameraIndex
    {
        get => _savedCameraIndex;
        set { _savedCameraIndex = value; SaveSettings(); }
    }

    public string SavedRtspUrl
    {
        get => _savedRtspUrl;
        set { _savedRtspUrl = value; SaveSettings(); }
    }

    public bool SavedIsRtsp
    {
        get => _savedIsRtsp;
        set { _savedIsRtsp = value; SaveSettings(); }
    }

    public int DesiredWidth
    {
        get => _desiredWidth;
        set { _desiredWidth = value; _currentParameters.Width = value; SaveSettings(); }
    }

    public int DesiredHeight
    {
        get => _desiredHeight;
        set { _desiredHeight = value; _currentParameters.Height = value; SaveSettings(); }
    }

    public int DesiredFps
    {
        get => _desiredFps;
        set { _desiredFps = value; _currentParameters.TargetFps = value; SaveSettings(); }
    }

    public CameraService()
    {
        LoadSettings();
        _currentParameters.Brightness = _brightness;
        _currentParameters.Contrast = _contrast;
        _currentParameters.IsGrayscale = _isGrayscale;
        _currentParameters.Width = _desiredWidth;
        _currentParameters.Height = _desiredHeight;
        _currentParameters.TargetFps = _desiredFps;
    }

    public async Task StartSavedCameraAsync()
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed || (_isRunning && _activeDriver != null && _activeDriver.IsOpened))
            {
                return;
            }

            // 1. Quét danh sách các camera đang cắm vào máy tính
            var allDevices = CameraDriverFactory.ScanAllDevices();

            CameraDeviceInfo? targetDevice = null;

            // 2. Tìm camera đã dùng gần nhất theo SerialNumber hoặc IP hoặc Vendor
            if (!string.IsNullOrWhiteSpace(_savedDeviceSerialNumber))
            {
                targetDevice = allDevices.FirstOrDefault(d => string.Equals(d.SerialNumber, _savedDeviceSerialNumber, StringComparison.OrdinalIgnoreCase));
            }

            if (targetDevice == null && !string.IsNullOrWhiteSpace(_savedDeviceIpAddress))
            {
                targetDevice = allDevices.FirstOrDefault(d => string.Equals(d.IpAddress, _savedDeviceIpAddress, StringComparison.OrdinalIgnoreCase));
            }

            if (targetDevice == null && Enum.TryParse<CameraVendor>(_savedDeviceVendor, out var savedVendor))
            {
                targetDevice = allDevices.FirstOrDefault(d => d.Vendor == savedVendor && (string.IsNullOrEmpty(_savedDeviceModelName) || string.Equals(d.ModelName, _savedDeviceModelName, StringComparison.OrdinalIgnoreCase)))
                            ?? allDevices.FirstOrDefault(d => d.Vendor == savedVendor);
            }

            if (targetDevice == null && _savedIsRtsp && !string.IsNullOrWhiteSpace(_savedRtspUrl))
            {
                targetDevice = new CameraDeviceInfo
                {
                    Vendor = CameraVendor.Rtsp,
                    InterfaceType = CameraInterfaceType.RTSP,
                    Index = -1,
                    ModelName = "Custom RTSP Camera",
                    RtspUrl = _savedRtspUrl
                };
            }

            if (targetDevice == null && _savedCameraIndex >= 0)
            {
                targetDevice = allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.WebcamDirectShow && d.Index == _savedCameraIndex);
            }

            // 3. Nếu không tìm thấy camera cũ, ưu tiên camera công nghiệp thực tế (Hikrobot/Basler/Cognex/USB) hoặc fallback Simulator
            if (targetDevice == null)
            {
                targetDevice = allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Hikrobot)
                            ?? allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Basler)
                            ?? allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Cognex)
                            ?? allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.WebcamDirectShow)
                            ?? allDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Simulator)
                            ?? new CameraDeviceInfo
                            {
                                Vendor = CameraVendor.Simulator,
                                InterfaceType = CameraInterfaceType.Virtual,
                                Index = SimulatorCameraIndex,
                                ModelName = "🎮 Camera Giả Lập Công Nghiệp"
                            };
            }

            // 4. Mở camera ở trạng thái Standby (TriggerMode = Off, không tự ép consumer "OQCScanner").
            //    Các màn hình cần Live View (OQC Scanner, Camera Settings, Calibration...) sẽ tự đăng ký qua RequestLiveStreamAsync.
            _currentParameters.TriggerMode = CameraTriggerMode.Off;
            _currentParameters.IsLiveViewEnabled = HasActiveLiveConsumers;
            bool ok = await StartDriverCameraInternalAsync(targetDevice, _currentParameters);
            if (ok && _activeDriver != null && HasActiveLiveConsumers && !_activeDriver.IsGrabbing)
            {
                await _activeDriver.StartGrabbingAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CameraService] StartSavedCameraAsync exception: {ex.Message}");
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    public static bool IsSimulator(int cameraIndex, string? rtspUrl)
    {
        return cameraIndex == SimulatorCameraIndex || 
               string.Equals(rtspUrl, SimulatorRtspUrl, StringComparison.OrdinalIgnoreCase) || 
               string.Equals(rtspUrl, "SIMULATOR", StringComparison.OrdinalIgnoreCase);
    }

    public static void ConfigureCaptureFormat(VideoCapture cap, int requestedWidth = 1920, int requestedHeight = 1080, int requestedFps = 120)
    {
        // Nhằm triệt tiêu 100% ngoại lệ AccessViolationException từ C++ native OpenCV (cả DSHOW lẫn MSMF backend),
        // ứng dụng không gọi cap.Set(FrameWidth/FrameHeight/Fps) vì các webcam USB/Virtual camera trên Windows
        // sẽ bị crash trong C++ native pin filter khi thay đổi thuộc tính luồng.
        // Camera sẽ tự động hoạt động mượt mà ở độ phân giải gốc của thiết bị.
    }

    public static VideoCapture? TryOpenVideoCapture(int cameraIndex, string? rtspUrl, int requestedWidth = 1920, int requestedHeight = 1080, int requestedFps = 120)
    {
        // Luồng RTSP / IP Camera
        if (!string.IsNullOrWhiteSpace(rtspUrl) && !IsSimulator(cameraIndex, rtspUrl))
        {
            try
            {
                var cap = new VideoCapture(rtspUrl, VideoCaptureAPIs.FFMPEG);
                if (cap.IsOpened())
                {
                    using var testMat = new Mat();
                    for (int i = 0; i < 5; i++)
                    {
                        if (cap.Read(testMat) && !testMat.Empty() && testMat.Width > 0 && testMat.Height > 0)
                        {
                            return cap;
                        }
                        Thread.Sleep(50);
                    }
                }
                cap.Dispose();
            }
            catch { }

            try
            {
                var cap = new VideoCapture(rtspUrl);
                if (cap.IsOpened())
                {
                    using var testMat = new Mat();
                    for (int i = 0; i < 5; i++)
                    {
                        if (cap.Read(testMat) && !testMat.Empty() && testMat.Width > 0 && testMat.Height > 0)
                        {
                            return cap;
                        }
                        Thread.Sleep(50);
                    }
                }
                cap.Dispose();
            }
            catch { }

            return null;
        }

        if (cameraIndex < 0) return null;

        // Kiểm tra xem thiết bị webcam USB thực tế có tồn tại trên máy hay không trước khi gọi OpenCV native C++
        try
        {
            var dsCameras = DirectShowDeviceEnumerator.GetDevices();
            if (dsCameras.Count == 0 || cameraIndex >= dsCameras.Count)
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        // Backend 1: DSHOW (DirectShow - Chuẩn ổn định nhất trên Windows)
        try
        {
            var cap = new VideoCapture(cameraIndex, VideoCaptureAPIs.DSHOW);
            if (cap.IsOpened())
            {
                ConfigureCaptureFormat(cap, requestedWidth, requestedHeight, requestedFps);
                using var testMat = new Mat();
                for (int i = 0; i < 15; i++)
                {
                    if (cap.Read(testMat) && !testMat.Empty() && testMat.Width > 0 && testMat.Height > 0)
                    {
                        return cap;
                    }
                    Thread.Sleep(30);
                }
            }
            cap.Dispose();
        }
        catch { }

        Thread.Sleep(100);

        // Backend 2: MSMF (Media Foundation)
        try
        {
            var cap = new VideoCapture(cameraIndex, VideoCaptureAPIs.MSMF);
            if (cap.IsOpened())
            {
                ConfigureCaptureFormat(cap, requestedWidth, requestedHeight, requestedFps);
                using var testMat = new Mat();
                for (int i = 0; i < 15; i++)
                {
                    if (cap.Read(testMat) && !testMat.Empty() && testMat.Width > 0 && testMat.Height > 0)
                    {
                        return cap;
                    }
                    Thread.Sleep(30);
                }
            }
            cap.Dispose();
        }
        catch { }

        Thread.Sleep(100);

        // Backend 3: ANY
        try
        {
            var cap = new VideoCapture(cameraIndex, VideoCaptureAPIs.ANY);
            if (cap.IsOpened())
            {
                ConfigureCaptureFormat(cap, requestedWidth, requestedHeight, requestedFps);
                using var testMat = new Mat();
                for (int i = 0; i < 15; i++)
                {
                    if (cap.Read(testMat) && !testMat.Empty() && testMat.Width > 0 && testMat.Height > 0)
                    {
                        return cap;
                    }
                    Thread.Sleep(30);
                }
            }
            cap.Dispose();
        }
        catch { }

        return null;
    }

    public bool IsLiveViewEnabled
    {
        get => _currentParameters.IsLiveViewEnabled;
        set
        {
            _currentParameters.IsLiveViewEnabled = value;
            SaveSettings();
        }
    }

    public async Task<bool> RequestLiveStreamAsync(string consumerId, bool enable)
    {
        if (_isDisposed) return false;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            bool wasRemoved = false;
            bool shouldGrab;
            lock (_liveConsumersLock)
            {
                if (enable)
                {
                    _activeLiveConsumers.Add(consumerId);
                }
                else
                {
                    wasRemoved = _activeLiveConsumers.Remove(consumerId);
                }
                shouldGrab = _activeLiveConsumers.Count > 0;
            }

            _currentParameters.IsLiveViewEnabled = shouldGrab;

            if (Volatile.Read(ref _isContinuousCaptureActive))
            {
                return true;
            }

            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                if (shouldGrab)
                {
                    if (_currentParameters.TriggerMode != CameraTriggerMode.Off)
                    {
                        var p = _currentParameters.Clone();
                        p.TriggerMode = CameraTriggerMode.Off;
                        p.IsLiveViewEnabled = true;
                        _currentParameters.TriggerMode = CameraTriggerMode.Off;
                        await _activeDriver.ApplyParametersAsync(p);
                    }

                    if (!_activeDriver.IsGrabbing)
                    {
                        bool ok = await _activeDriver.StartGrabbingAsync();
                        _isRunning = _activeDriver.IsOpened;
                        return ok;
                    }
                    _isRunning = _activeDriver.IsOpened;
                    return true;
                }
                else if (wasRemoved && !shouldGrab && _activeDriver.IsGrabbing && _currentParameters.TriggerMode == CameraTriggerMode.Off)
                {
                    await _activeDriver.StopGrabbingAsync();
                    return true;
                }
            }
            return true;
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    /// <summary>
    /// Dừng luồng chạy liên tục: dừng grabbing trước khi chuyển TriggerMode = Off để camera công nghiệp
    /// (Hikrobot / Basler / Cognex) không bắn frame Free-Run ngầm gây chiếm CPU khi không có màn hình Live View nào mở.
    /// </summary>
    public async Task StopContinuousCaptureAsync()
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed || _activeDriver == null || !_activeDriver.IsOpened)
            {
                Volatile.Write(ref _isContinuousCaptureActive, false);
                return;
            }

            Volatile.Write(ref _isContinuousCaptureActive, false);
            bool hasActiveLiveConsumers = HasActiveLiveConsumers;

            // 1. Dừng grabbing TRƯỚC khi trả TriggerMode = Off nếu không có Live consumer đang hiển thị
            if (!hasActiveLiveConsumers && _activeDriver.IsGrabbing)
            {
                await _activeDriver.StopGrabbingAsync();
            }

            // 2. Trả TriggerMode về Off để Snapshot / Chạy 1 lần / Live View sau đó hoạt động chuẩn
            if (_currentParameters.TriggerMode != CameraTriggerMode.Off)
            {
                var p = _currentParameters.Clone();
                p.TriggerMode = CameraTriggerMode.Off;
                p.IsLiveViewEnabled = hasActiveLiveConsumers;
                _currentParameters = p.Clone();
                await _activeDriver.ApplyParametersAsync(_currentParameters);
            }
            else
            {
                _currentParameters.IsLiveViewEnabled = hasActiveLiveConsumers;
            }

            // 3. Đồng bộ lại trạng thái grabbing đúng với số consumer Live đang mở
            if (hasActiveLiveConsumers)
            {
                if (!_activeDriver.IsGrabbing)
                {
                    await _activeDriver.StartGrabbingAsync();
                }
            }
            else if (_activeDriver.IsGrabbing)
            {
                await _activeDriver.StopGrabbingAsync();
            }

            _isRunning = _activeDriver.IsOpened;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CameraService] StopContinuousCaptureAsync error: {ex.Message}");
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    public async Task<bool> SetLiveViewEnabledAsync(bool enabled)
    {
        _currentParameters.IsLiveViewEnabled = enabled;
        _systemParameters.IsLiveViewEnabled = enabled;
        SaveSettings();
        return await RequestLiveStreamAsync("CameraSettings", enabled);
    }

    /// <summary>
    /// Khởi động camera công nghiệp bằng Driver đa hãng (Hikrobot, Basler, Cognex, USB, RTSP, Simulator)
    /// Tự động fallback sang Camera Giả Lập nếu thiết bị thực tế chưa cắm hoặc chưa sẵn sàng.
    /// </summary>
    public async Task<bool> StartDriverCameraAsync(CameraDeviceInfo device, CameraParameters? parameters = null)
    {
        if (_isDisposed) return false;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (_isDisposed) return false;
            return await StartDriverCameraInternalAsync(device, parameters);
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    private async Task<bool> StartDriverCameraInternalAsync(CameraDeviceInfo device, CameraParameters? parameters = null)
    {
        await StopCameraInternalAsync();

        try
        {
            _activeDeviceInfo = device;
            if (parameters != null)
            {
                _currentParameters = parameters.Clone();
            }

            _activeDriver = CameraDriverFactory.CreateDriver(device.Vendor);
            _activeDriver.FrameCaptured += OnDriverFrameCaptured;
            _activeDriver.ErrorOccurred += OnDriverError;

            bool opened = await _activeDriver.OpenAsync(device);
            if (!opened)
            {
                if (device.Vendor != CameraVendor.Simulator)
                {
                    // Fallback tự động sang Camera Giả Lập khi camera phần cứng chưa cắm
                    _activeDriver.FrameCaptured -= OnDriverFrameCaptured;
                    _activeDriver.ErrorOccurred -= OnDriverError;
                    _activeDriver.Dispose();

                    var simDev = new CameraDeviceInfo
                    {
                        Vendor = CameraVendor.Simulator,
                        InterfaceType = CameraInterfaceType.Virtual,
                        Index = SimulatorCameraIndex,
                        ModelName = "🎮 Camera Giả Lập (Simulator Fallback)"
                    };
                    _activeDeviceInfo = simDev;
                    _activeDriver = CameraDriverFactory.CreateDriver(CameraVendor.Simulator);
                    _activeDriver.FrameCaptured += OnDriverFrameCaptured;
                    _activeDriver.ErrorOccurred += OnDriverError;

                    await _activeDriver.OpenAsync(simDev);
                    await _activeDriver.ApplyParametersAsync(_currentParameters);
                    
                    if (_currentParameters.IsLiveViewEnabled)
                    {
                        bool simGrabbing = await _activeDriver.StartGrabbingAsync();
                        _isRunning = simGrabbing;
                        return simGrabbing;
                    }
                    else
                    {
                        _isRunning = true;
                        return true;
                    }
                }

                _isRunning = false;
                return false;
            }

            await _activeDriver.ApplyParametersAsync(_currentParameters);

            // Lưu lại thiết bị đã kết nối thành công để tự động kết nối lại khi app khởi động
            if (device.Vendor != CameraVendor.Simulator)
            {
                _savedDeviceVendor = device.Vendor.ToString();
                _savedDeviceModelName = device.ModelName ?? "";
                _savedDeviceSerialNumber = device.SerialNumber ?? "";
                _savedDeviceIpAddress = device.IpAddress ?? "";
                _savedDeviceMacAddress = device.MacAddress ?? "";
                _savedDeviceInterfaceType = device.InterfaceType.ToString();
                _savedCameraIndex = device.Index;
                _savedRtspUrl = device.RtspUrl ?? "";
                _savedIsRtsp = device.Vendor == CameraVendor.Rtsp;
                SaveSettings();
            }

            bool shouldGrab = HasActiveLiveConsumers || _currentParameters.IsLiveViewEnabled;
            if (shouldGrab)
            {
                bool grabbing = await _activeDriver.StartGrabbingAsync();
                _isRunning = grabbing;
                return grabbing;
            }
            else
            {
                _isRunning = true;
                return true;
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(this, $"Lỗi khởi động Driver camera: {ex.Message}");
            _isRunning = false;
            return false;
        }
    }

    public async Task StartCameraCaptureAsync(int cameraIndex = 0, string? rtspUrl = null, int fps = 30)
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed) return;
            await StartCameraCaptureInternalAsync(cameraIndex, rtspUrl, fps);
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    private async Task StartCameraCaptureInternalAsync(int cameraIndex = 0, string? rtspUrl = null, int fps = 30)
    {
        CameraDeviceInfo dev;

        if (IsSimulator(cameraIndex, rtspUrl))
        {
            dev = new CameraDeviceInfo
            {
                Vendor = CameraVendor.Simulator,
                InterfaceType = CameraInterfaceType.Virtual,
                Index = SimulatorCameraIndex,
                ModelName = "📷 Camera Giả Lập Công Nghiệp"
            };
        }
        else if (!string.IsNullOrEmpty(rtspUrl))
        {
            dev = new CameraDeviceInfo
            {
                Vendor = CameraVendor.Rtsp,
                InterfaceType = CameraInterfaceType.RTSP,
                Index = -1,
                ModelName = "Custom RTSP Camera",
                RtspUrl = rtspUrl
            };
        }
        else
        {
            dev = new CameraDeviceInfo
            {
                Vendor = CameraVendor.WebcamDirectShow,
                InterfaceType = CameraInterfaceType.DirectShow,
                Index = cameraIndex,
                ModelName = $"USB Camera Port {cameraIndex}"
            };
        }

        _currentCameraIndex = cameraIndex;
        _lastSelectedRtspUrl = rtspUrl;
        SavedCameraIndex = cameraIndex;
        SavedRtspUrl = rtspUrl ?? "";
        SavedIsRtsp = !string.IsNullOrEmpty(rtspUrl);

        await StartDriverCameraInternalAsync(dev, _currentParameters);
    }

    public async Task StopCameraAsync()
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            await StopCameraInternalAsync();
            return;
        }

        try
        {
            await StopCameraInternalAsync();
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    private async Task StopCameraInternalAsync()
    {
        _isRunning = false;
        Volatile.Write(ref _isContinuousCaptureActive, false);
        lock (_liveConsumersLock)
        {
            _activeLiveConsumers.Clear();
        }

        if (_activeDriver != null)
        {
            _activeDriver.FrameCaptured -= OnDriverFrameCaptured;
            _activeDriver.ErrorOccurred -= OnDriverError;
            await _activeDriver.StopGrabbingAsync();
            await _activeDriver.CloseAsync();
            _activeDriver.Dispose();
            _activeDriver = null;
        }

        await Task.CompletedTask;
    }

    public async Task<bool> ExecuteSoftwareTriggerAsync()
    {
        if (_activeDriver != null && _activeDriver.IsOpened)
        {
            return await _activeDriver.ExecuteSoftwareTriggerAsync();
        }
        return false;
    }

    public async Task<bool> EnsureActiveDriverGrabbingAsync()
    {
        if (_isDisposed) return false;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (_isDisposed || _activeDriver == null || !_activeDriver.IsOpened)
            {
                return false;
            }

            if (!_activeDriver.IsGrabbing)
            {
                bool started = await _activeDriver.StartGrabbingAsync();
                _isRunning = _activeDriver.IsOpened;
                return started;
            }

            _isRunning = _activeDriver.IsOpened;
            return true;
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    /// <summary>
    /// Chuẩn bị camera cho luồng chạy liên tục (Line0 / Software / PlcTrigger):
    /// khóa quyền ưu tiên TriggerMode = On để không bị các consumer Live View rò rỉ hoặc đến muộn ghi đè về Free-Run,
    /// đồng thời dừng grabbing cũ (nếu đang Free-Run) trước khi áp dụng cấu hình Trigger.
    /// </summary>
    public async Task PrepareContinuousTriggerCaptureAsync(CameraParameters parameters)
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed) return;

            Volatile.Write(ref _isContinuousCaptureActive, true);

            if (_activeDriver != null && _activeDriver.IsOpened && _activeDriver.IsGrabbing)
            {
                await _activeDriver.StopGrabbingAsync();
            }

            _currentParameters = parameters.Clone();
            _currentParameters.IsLiveViewEnabled = false;
            if (string.IsNullOrWhiteSpace(_currentParameters.CustomImagePath) && !string.IsNullOrWhiteSpace(_simulatorCustomImagePath))
            {
                _currentParameters.CustomImagePath = _simulatorCustomImagePath;
            }
            if (!_currentParameters.EnableRandomTransform && _simulatorEnableRandomTransform)
            {
                _currentParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
            }

            _brightness = _currentParameters.Brightness;
            _contrast = _currentParameters.Contrast;
            _isGrayscale = _currentParameters.IsGrayscale;
            _desiredWidth = _currentParameters.Width;
            _desiredHeight = _currentParameters.Height;
            _desiredFps = _currentParameters.TargetFps;

            lock (_lastFrameGate)
            {
                _lastFrame?.Dispose();
                _lastFrame = null;
            }

            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                await _activeDriver.ApplyParametersAsync(_currentParameters);
                _isRunning = _activeDriver.IsOpened;
            }
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    public async Task ApplyParametersAsync(CameraParameters parameters)
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed) return;

            _currentParameters = parameters.Clone();
            if (string.IsNullOrWhiteSpace(_currentParameters.CustomImagePath) && !string.IsNullOrWhiteSpace(_simulatorCustomImagePath))
            {
                _currentParameters.CustomImagePath = _simulatorCustomImagePath;
            }
            if (!_currentParameters.EnableRandomTransform && _simulatorEnableRandomTransform)
            {
                _currentParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
            }

            // Nếu đang có bên đăng ký xem Live Stream (ví dụ OQC Scanner hoặc Camera Settings) và KHÔNG đang trong phiên chạy liên tục,
            // duy trì TriggerMode là Off và IsLiveViewEnabled là true để luồng Live Stream không bị gián đoạn.
            bool hasActiveLiveConsumers = HasActiveLiveConsumers;
            bool suppressLiveOverride = Volatile.Read(ref _isContinuousCaptureActive);
            if (hasActiveLiveConsumers && !suppressLiveOverride)
            {
                _currentParameters.TriggerMode = CameraTriggerMode.Off;
                _currentParameters.IsLiveViewEnabled = true;
            }

            _brightness = parameters.Brightness;
            _contrast = parameters.Contrast;
            _isGrayscale = parameters.IsGrayscale;
            _desiredWidth = parameters.Width;
            _desiredHeight = parameters.Height;
            _desiredFps = parameters.TargetFps;

            lock (_lastFrameGate)
            {
                _lastFrame?.Dispose();
                _lastFrame = null;
            }

            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                await _activeDriver.ApplyParametersAsync(_currentParameters);

                // Nếu đang có consumer xem live mà driver chưa grabbing, lập tức kích hoạt lại grabbing (trừ khi đang chạy liên tục)
                if (hasActiveLiveConsumers && !suppressLiveOverride && !_activeDriver.IsGrabbing)
                {
                    await _activeDriver.StartGrabbingAsync();
                }
                _isRunning = _activeDriver.IsOpened;
            }
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    public async Task SaveSystemParametersAsync(CameraParameters parameters)
    {
        if (_isDisposed) return;

        try
        {
            await _cameraLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isDisposed) return;

            _systemParameters = parameters.Clone();
            _currentParameters = parameters.Clone();
            if (string.IsNullOrWhiteSpace(_currentParameters.CustomImagePath) && !string.IsNullOrWhiteSpace(_simulatorCustomImagePath))
            {
                _currentParameters.CustomImagePath = _simulatorCustomImagePath;
                _systemParameters.CustomImagePath = _simulatorCustomImagePath;
            }
            if (!_currentParameters.EnableRandomTransform && _simulatorEnableRandomTransform)
            {
                _currentParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
                _systemParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
            }

            bool hasActiveLiveConsumers = HasActiveLiveConsumers;
            bool suppressLiveOverride = Volatile.Read(ref _isContinuousCaptureActive);
            if (hasActiveLiveConsumers && !suppressLiveOverride)
            {
                _currentParameters.TriggerMode = CameraTriggerMode.Off;
                _currentParameters.IsLiveViewEnabled = true;
                _systemParameters.TriggerMode = CameraTriggerMode.Off;
                _systemParameters.IsLiveViewEnabled = true;
            }

            _brightness = parameters.Brightness;
            _contrast = parameters.Contrast;
            _isGrayscale = parameters.IsGrayscale;
            _desiredWidth = parameters.Width;
            _desiredHeight = parameters.Height;
            _desiredFps = parameters.TargetFps;
            SaveSettings();

            if (_activeDriver != null && _activeDriver.IsOpened)
            {
                await _activeDriver.ApplyParametersAsync(_currentParameters);

                if (hasActiveLiveConsumers && !suppressLiveOverride && !_activeDriver.IsGrabbing)
                {
                    await _activeDriver.StartGrabbingAsync();
                }
                _isRunning = _activeDriver.IsOpened;
            }
        }
        finally
        {
            try { _cameraLock.Release(); } catch { }
        }
    }

    public async Task RestoreSystemParametersAsync()
    {
        await ApplyParametersAsync(_systemParameters);
    }

    public async Task<CameraParameters?> ReadParametersFromCameraAsync()
    {
        if (_activeDriver == null || !_activeDriver.IsOpened) return null;
        try
        {
            var p = await _activeDriver.ReadParametersAsync();
            if (p != null)
            {
                _currentParameters = p.Clone();
                _brightness = p.Brightness;
                _contrast = p.Contrast;
                _isGrayscale = p.IsGrayscale;
                _desiredWidth = p.Width;
                _desiredHeight = p.Height;
                _desiredFps = p.TargetFps;
                return p;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CameraService] ReadParametersFromCameraAsync error: {ex.Message}");
        }
        return null;
    }

    private long _lastFrameUpdateTicks;

    private void OnDriverFrameCaptured(object? sender, Mat frame)
    {
        if (frame == null || frame.IsDisposed || frame.Empty()) return;

        // Tối ưu hóa bộ nhớ: Ở tốc độ cao 40+ FPS, chỉ cập nhật _lastFrame định kỳ tối đa 5Hz (200ms)
        // để tránh sao chép 78.6MB liên tục 41 lần mỗi giây trên CPU (tiết kiệm hơn 800ms CPU/giây).
        long nowTicks = Environment.TickCount64;
        if (nowTicks - _lastFrameUpdateTicks >= 200)
        {
            _lastFrameUpdateTicks = nowTicks;
            lock (_lastFrameGate)
            {
                if (_lastFrame == null || _lastFrame.IsDisposed || _lastFrame.Width != frame.Width || _lastFrame.Height != frame.Height || _lastFrame.Type() != frame.Type())
                {
                    _lastFrame?.Dispose();
                    _lastFrame = new Mat(frame.Height, frame.Width, frame.Type());
                }
                frame.CopyTo(_lastFrame);
            }
        }

        FrameCaptured?.Invoke(this, frame);
    }

    private void OnDriverError(object? sender, string message)
    {
        ErrorOccurred?.Invoke(this, message);
    }

    public static int[] GetAvailableCameras()
    {
        var availableCameras = new List<int>();

        for (int i = 0; i < 10; i++)
        {
            try
            {
                using var camera = TryOpenVideoCapture(i, null);
                if (camera != null && camera.IsOpened())
                {
                    availableCameras.Add(i);
                }
            }
            catch { }
        }

        return availableCameras.ToArray();
    }

    public async Task<Mat?> CaptureSnapshotAsync()
    {
        if (_isRunning && _activeDriver != null && _activeDriver.IsOpened)
        {
            if (_activeDriver.IsGrabbing)
            {
                var freshMat = await _activeDriver.GrabFrameAsync(1500);
                if (freshMat != null && !freshMat.IsDisposed && !freshMat.Empty())
                {
                    lock (_lastFrameGate)
                    {
                        var old = _lastFrame;
                        _lastFrame = freshMat.Clone();
                        old?.Dispose();
                    }
                    return freshMat;
                }
                return TryGetLatestFrameClone();
            }
            else
            {
                var freshMat = await _activeDriver.GrabFrameAsync(3000);
                if (freshMat != null && !freshMat.IsDisposed && !freshMat.Empty())
                {
                    lock (_lastFrameGate)
                    {
                        var old = _lastFrame;
                        _lastFrame = freshMat.Clone();
                        old?.Dispose();
                    }
                    return freshMat;
                }
                return TryGetLatestFrameClone();
            }
        }

        return await CaptureSnapshotFromCameraAsync(_currentCameraIndex, _lastSelectedRtspUrl);
    }

    public async Task<Mat?> CaptureSnapshotAsync(int cameraIndex, string? rtspUrl)
    {
        if (_isRunning && _activeDriver != null && _activeDriver.IsOpened)
        {
            bool match = false;
            if (IsSimulator(cameraIndex, rtspUrl) && _activeDeviceInfo?.Vendor == CameraVendor.Simulator) match = true;
            else if (!string.IsNullOrEmpty(rtspUrl) && _activeDeviceInfo?.Vendor == CameraVendor.Rtsp && string.Equals(_activeDeviceInfo.RtspUrl, rtspUrl, StringComparison.OrdinalIgnoreCase)) match = true;
            else if (_activeDeviceInfo?.Vendor == CameraVendor.Hikrobot || _activeDeviceInfo?.Vendor == CameraVendor.Basler || _activeDeviceInfo?.Vendor == CameraVendor.Cognex || _activeDeviceInfo?.Vendor == CameraVendor.AndroidCamera) match = true;
            else if (_activeDeviceInfo?.Index == cameraIndex) match = true;

            if (match)
            {
                if (_activeDriver.IsGrabbing)
                {
                    var freshMat = await _activeDriver.GrabFrameAsync(1500);
                    if (freshMat != null && !freshMat.IsDisposed && !freshMat.Empty())
                    {
                        lock (_lastFrameGate)
                        {
                            var old = _lastFrame;
                            _lastFrame = freshMat.Clone();
                            old?.Dispose();
                        }
                        return freshMat;
                    }
                    return TryGetLatestFrameClone();
                }
                else
                {
                    var freshMat = await _activeDriver.GrabFrameAsync(3000);
                    if (freshMat != null && !freshMat.IsDisposed && !freshMat.Empty())
                    {
                        lock (_lastFrameGate)
                        {
                            var old = _lastFrame;
                            _lastFrame = freshMat.Clone();
                            old?.Dispose();
                        }
                        return freshMat;
                    }
                    return TryGetLatestFrameClone();
                }
            }
        }

        return await CaptureSnapshotFromCameraAsync(cameraIndex, rtspUrl);
    }

    private async Task<Mat?> CaptureSnapshotFromCameraAsync(int cameraIndex, string? rtspUrl)
    {
        CameraDeviceInfo dev;
        if (IsSimulator(cameraIndex, rtspUrl))
        {
            dev = new CameraDeviceInfo { Vendor = CameraVendor.Simulator, InterfaceType = CameraInterfaceType.Virtual, Index = SimulatorCameraIndex, ModelName = "Simulator" };
        }
        else if (!string.IsNullOrEmpty(rtspUrl))
        {
            dev = new CameraDeviceInfo { Vendor = CameraVendor.Rtsp, InterfaceType = CameraInterfaceType.RTSP, Index = -1, RtspUrl = rtspUrl };
        }
        else
        {
            var all = CameraDriverFactory.ScanAllDevices();
            dev = all.FirstOrDefault(d => d.Index == cameraIndex) ??
                  (cameraIndex == -3 || cameraIndex == -4
                      ? new CameraDeviceInfo { Vendor = CameraVendor.AndroidCamera, InterfaceType = CameraInterfaceType.Android, Index = cameraIndex, ModelName = "Samsung Galaxy S24 Ultra" }
                      : new CameraDeviceInfo { Vendor = CameraVendor.WebcamDirectShow, InterfaceType = CameraInterfaceType.DirectShow, Index = cameraIndex });
        }

        using var driver = CameraDriverFactory.CreateDriver(dev.Vendor);
        if (await driver.OpenAsync(dev))
        {
            var p = _currentParameters.Clone();
            if (dev.Vendor == CameraVendor.Simulator)
            {
                if (string.IsNullOrWhiteSpace(p.CustomImagePath) && !string.IsNullOrWhiteSpace(_simulatorCustomImagePath))
                {
                    p.CustomImagePath = _simulatorCustomImagePath;
                }
                if (!p.EnableRandomTransform && _simulatorEnableRandomTransform)
                {
                    p.EnableRandomTransform = _simulatorEnableRandomTransform;
                }
            }

            await driver.ApplyParametersAsync(p);
            var mat = await driver.GrabFrameAsync(2000);
            Mat? result = null;
            if (mat != null && !mat.IsDisposed && !mat.Empty())
            {
                result = mat.Clone();
                mat.Dispose();
            }
            await driver.CloseAsync();
            return result;
        }

        return null;
    }

    public Mat? TryGetLatestFrameClone()
    {
        lock (_lastFrameGate)
        {
            if (_lastFrame != null && !_lastFrame.IsDisposed && !_lastFrame.Empty())
            {
                return _lastFrame.Clone();
            }
            return null;
        }
    }

    public bool IsRunning => _isRunning;
    public int CurrentCameraIndex => _currentCameraIndex;
    public string? CurrentRtspUrl => _lastSelectedRtspUrl;

    private void LoadSettings()
    {
        try
        {
            string? loadPath = null;
            if (System.IO.File.Exists(_settingsPath))
            {
                loadPath = _settingsPath;
            }
            else
            {
                // Fallback 1: BaseDirectory
                string basePath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "camera_adjust_settings.json");
                if (System.IO.File.Exists(basePath))
                {
                    loadPath = basePath;
                }
                else
                {
                    // Fallback 2: Thư mục hạt giống
                    string seedPath = System.IO.Path.Combine(VisionInspectionApp.Models.AppStoragePaths.AppSeedConfigDirectory, "camera_adjust_settings.json");
                    if (System.IO.File.Exists(seedPath))
                    {
                        loadPath = seedPath;
                    }
                }
            }

            if (loadPath != null)
            {
                var json = System.IO.File.ReadAllText(loadPath);
                var settings = System.Text.Json.JsonSerializer.Deserialize<CameraAdjustSettings>(json);
                if (settings != null)
                {
                    _brightness = settings.Brightness;
                    _contrast = settings.Contrast;
                    _isGrayscale = settings.IsGrayscale;
                    _savedCameraIndex = settings.SavedCameraIndex;
                    _savedRtspUrl = settings.SavedRtspUrl;
                    _savedIsRtsp = settings.SavedIsRtsp;
                    _desiredWidth = settings.DesiredWidth > 0 ? settings.DesiredWidth : 1920;
                    _desiredHeight = settings.DesiredHeight > 0 ? settings.DesiredHeight : 1080;
                    _desiredFps = settings.DesiredFps > 0 ? settings.DesiredFps : 120;
                    _simulatorCustomImagePath = settings.SimulatorCustomImagePath ?? "";
                    _simulatorEnableRandomTransform = settings.SimulatorEnableRandomTransform;
                    _savedDeviceVendor = settings.SavedDeviceVendor ?? "";
                    _savedDeviceModelName = settings.SavedDeviceModelName ?? "";
                    _savedDeviceSerialNumber = settings.SavedDeviceSerialNumber ?? "";
                    _savedDeviceIpAddress = settings.SavedDeviceIpAddress ?? "";
                    _savedDeviceMacAddress = settings.SavedDeviceMacAddress ?? "";
                    _savedDeviceInterfaceType = settings.SavedDeviceInterfaceType ?? "";

                    if (settings.SavedParameters != null)
                    {
                        _systemParameters = settings.SavedParameters.Clone();
                        _currentParameters = _systemParameters.Clone();
                    }

                    _currentParameters.CustomImagePath = _simulatorCustomImagePath;
                    _currentParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
                    _currentParameters.Brightness = _brightness;
                    _currentParameters.Contrast = _contrast;
                    _currentParameters.IsGrayscale = _isGrayscale;

                    _systemParameters.CustomImagePath = _simulatorCustomImagePath;
                    _systemParameters.EnableRandomTransform = _simulatorEnableRandomTransform;
                    _systemParameters.Brightness = _brightness;
                    _systemParameters.Contrast = _contrast;
                    _systemParameters.IsGrayscale = _isGrayscale;

                    // Nếu nạp từ hạt giống hoặc BaseDirectory, lưu ngay vào đường dẫn chuẩn
                    if (loadPath != _settingsPath)
                    {
                        SaveSettings();
                    }
                    return;
                }
            }
        }
        catch { }

        _brightness = 0.0;
        _contrast = 1.0;
        _isGrayscale = false;
        _savedCameraIndex = 0;
        _savedRtspUrl = "";
        _savedIsRtsp = false;
        _desiredWidth = 1920;
        _desiredHeight = 1080;
        _desiredFps = 120;
        _simulatorCustomImagePath = "";
        _simulatorEnableRandomTransform = false;
        _savedDeviceVendor = "";
        _savedDeviceModelName = "";
        _savedDeviceSerialNumber = "";
        _savedDeviceIpAddress = "";
        _savedDeviceMacAddress = "";
        _savedDeviceInterfaceType = "";
        _currentParameters = new CameraParameters();
        _systemParameters = new CameraParameters();
    }

    private void SaveSettings()
    {
        try
        {
            var settings = new CameraAdjustSettings
            {
                Brightness = _brightness,
                Contrast = _contrast,
                IsGrayscale = _isGrayscale,
                SavedCameraIndex = _savedCameraIndex,
                SavedRtspUrl = _savedRtspUrl ?? "",
                SavedIsRtsp = _savedIsRtsp,
                DesiredWidth = _desiredWidth,
                DesiredHeight = _desiredHeight,
                DesiredFps = _desiredFps,
                SimulatorCustomImagePath = _simulatorCustomImagePath ?? "",
                SimulatorEnableRandomTransform = _simulatorEnableRandomTransform,
                SavedDeviceVendor = _savedDeviceVendor,
                SavedDeviceModelName = _savedDeviceModelName,
                SavedDeviceSerialNumber = _savedDeviceSerialNumber,
                SavedDeviceIpAddress = _savedDeviceIpAddress,
                SavedDeviceMacAddress = _savedDeviceMacAddress,
                SavedDeviceInterfaceType = _savedDeviceInterfaceType,
                SavedParameters = _systemParameters.Clone()
            };
            var json = System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            
            // 1. Lưu vào đường dẫn chuẩn %AppData%\Vision2026
            System.IO.File.WriteAllText(_settingsPath, json);

            // 2. Đồng bộ bản sao sang thư mục ứng dụng (configs\system) để phục vụ deploy/release
            VisionInspectionApp.Models.AppStoragePaths.SyncConfigToAppBackup("camera_adjust_settings.json", json);

            // 3. Lưu thêm bản sao vào BaseDirectory nếu có thể
            try
            {
                string baseFilePath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "camera_adjust_settings.json");
                System.IO.File.WriteAllText(baseFilePath, json);
            }
            catch { }
        }
        catch { }
    }

    private class CameraAdjustSettings
    {
        public double Brightness { get; set; }
        public double Contrast { get; set; }
        public bool IsGrayscale { get; set; }
        public int SavedCameraIndex { get; set; }
        public string SavedRtspUrl { get; set; } = "";
        public bool SavedIsRtsp { get; set; }
        public int DesiredWidth { get; set; } = 1920;
        public int DesiredHeight { get; set; } = 1080;
        public int DesiredFps { get; set; } = 120;
        public string SimulatorCustomImagePath { get; set; } = "";
        public bool SimulatorEnableRandomTransform { get; set; }
        public string SavedDeviceVendor { get; set; } = "";
        public string SavedDeviceModelName { get; set; } = "";
        public string SavedDeviceSerialNumber { get; set; } = "";
        public string SavedDeviceIpAddress { get; set; } = "";
        public string SavedDeviceMacAddress { get; set; } = "";
        public string SavedDeviceInterfaceType { get; set; } = "";
        public CameraParameters? SavedParameters { get; set; }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        try
        {
            if (_cameraLock.Wait(2000))
            {
                try
                {
                    StopCameraInternalAsync().GetAwaiter().GetResult();
                    lock (_lastFrameGate)
                    {
                        _lastFrame?.Dispose();
                        _lastFrame = null;
                    }
                }
                finally
                {
                    try { _cameraLock.Release(); } catch { }
                }
            }
            else
            {
                StopCameraInternalAsync().GetAwaiter().GetResult();
            }
        }
        catch (ObjectDisposedException)
        {
            // Semaphore already disposed
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CameraService] Dispose error: {ex.Message}");
        }
        finally
        {
            try
            {
                _cameraLock.Dispose();
            }
            catch { }
        }
    }
}
