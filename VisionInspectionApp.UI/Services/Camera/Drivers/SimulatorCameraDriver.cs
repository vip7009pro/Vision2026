using OpenCvSharp;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.UI.Services.Camera.Drivers;

public sealed class SimulatorCameraDriver : CameraDriverBase
{
    private readonly Random _rand = new();

    private Mat? _cachedBaseMat;
    private string _cachedImagePath = string.Empty;
    private readonly object _imageLock = new();

    public SimulatorCameraDriver()
    {
        _deviceInfo = new CameraDeviceInfo
        {
            Vendor = CameraVendor.Simulator,
            InterfaceType = CameraInterfaceType.Virtual,
            Index = CameraService.SimulatorCameraIndex,
            ModelName = "📷 Camera Giả Lập Công Nghiệp (Simulator)"
        };
    }

    public override Task<bool> OpenAsync(CameraDeviceInfo device)
    {
        _deviceInfo = device;
        _isOpened = true;
        return Task.FromResult(true);
    }

    public override Task CloseAsync()
    {
        _isGrabbing = false;
        _isOpened = false;

        lock (_imageLock)
        {
            _cachedBaseMat?.Dispose();
            _cachedBaseMat = null;
            _cachedImagePath = string.Empty;
        }

        return Task.CompletedTask;
    }

    public override async Task<bool> StartGrabbingAsync()
    {
        if (!_isOpened) return false;
        if (_isGrabbing) return true;

        _isGrabbing = true;
        _cts = new CancellationTokenSource();

        _grabThread = new Thread(() => SimLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "SimulatorCameraGrabThread"
        };
        _grabThread.Start();

        await Task.Delay(50);
        return true;
    }

    public override async Task StopGrabbingAsync()
    {
        if (!_isGrabbing) return;

        _isGrabbing = false;
        _cts?.Cancel();

        if (_grabThread != null)
        {
            _grabThread.Join(500);
            _grabThread = null;
        }

        await Task.CompletedTask;
    }

    public override Task ApplyParametersAsync(CameraParameters parameters)
    {
        CameraParameters appliedCopy;
        lock (_lock)
        {
            var p = parameters.Clone();
            if (string.IsNullOrWhiteSpace(p.CustomImagePath))
            {
                if (!string.IsNullOrWhiteSpace(_parameters?.CustomImagePath))
                {
                    p.CustomImagePath = _parameters.CustomImagePath;
                }
                else
                {
                    p.CustomImagePath = TryGetPersistedSimulatorImagePath();
                }
            }
            _parameters = p;
            appliedCopy = p;
        }

        int sensorW = 0;
        int sensorH = 0;
        lock (_imageLock)
        {
            _cachedBaseMat?.Dispose();
            _cachedBaseMat = null;
            _cachedImagePath = string.Empty;

            var baseMat = GetOrLoadBaseMat(appliedCopy.CustomImagePath?.Trim() ?? "");
            if (baseMat != null && !baseMat.IsDisposed && !baseMat.Empty())
            {
                sensorW = baseMat.Width;
                sensorH = baseMat.Height;
            }
        }

        var report = new CameraParameterApplyReport
        {
            RoiRequested = appliedCopy.EnableHardwareRoi,
            RoiApplied = true,
            GainApplied = true,
            AppliedGainDb = appliedCopy.GainDb,
            GammaApplied = true,
            AppliedGamma = appliedCopy.Gamma
        };

        if (sensorW > 0 && sensorH > 0)
        {
            if (appliedCopy.EnableHardwareRoi && appliedCopy.RoiWidth > 0 && appliedCopy.RoiHeight > 0)
            {
                int minW = Math.Min(32, sensorW);
                int minH = Math.Min(32, sensorH);
                int w = Math.Clamp(appliedCopy.RoiWidth, minW, sensorW);
                int h = Math.Clamp(appliedCopy.RoiHeight, minH, sensorH);
                int ox = Math.Clamp(appliedCopy.RoiOffsetX, 0, Math.Max(0, sensorW - w));
                int oy = Math.Clamp(appliedCopy.RoiOffsetY, 0, Math.Max(0, sensorH - h));
                report.AppliedRoiWidth = w;
                report.AppliedRoiHeight = h;
                report.AppliedRoiOffsetX = ox;
                report.AppliedRoiOffsetY = oy;
            }
            else
            {
                report.AppliedRoiWidth = sensorW;
                report.AppliedRoiHeight = sensorH;
                report.AppliedRoiOffsetX = 0;
                report.AppliedRoiOffsetY = 0;
            }
        }

        lock (_lock)
        {
            _lastApplyReport = report;
        }

        return Task.CompletedTask;
    }

    public override bool TryGetHardwareCapabilities(out CameraHardwareCapabilities capabilities)
    {
        if (TryGetSensorMaxSize(out int w, out int h))
        {
            capabilities = new CameraHardwareCapabilities
            {
                SensorMaxWidth = w,
                SensorMaxHeight = h,
                RoiWidthMin = Math.Min(32, w),
                RoiWidthInc = 4,
                RoiHeightMin = Math.Min(32, h),
                RoiHeightInc = 2,
                RoiOffsetXInc = 4,
                RoiOffsetYInc = 2,
                HasExposureRange = true,
                ExposureMinUs = 100.0f,
                ExposureMaxUs = 100000.0f,
                HasGainRange = true,
                GainMinDb = 0.0f,
                GainMaxDb = 24.0f,
                HasGammaRange = true,
                GammaMin = 0.1f,
                GammaMax = 4.0f,
                IsGammaSupported = true
            };
            return true;
        }

        capabilities = new CameraHardwareCapabilities();
        return false;
    }

    public override bool TryGetSensorMaxSize(out int width, out int height)
    {
        lock (_imageLock)
        {
            string customPath = _parameters?.CustomImagePath?.Trim() ?? "";
            var baseMat = GetOrLoadBaseMat(customPath);
            if (baseMat != null && !baseMat.IsDisposed && !baseMat.Empty() && baseMat.Width > 0 && baseMat.Height > 0)
            {
                width = baseMat.Width;
                height = baseMat.Height;
                return true;
            }
        }

        width = 0;
        height = 0;
        return false;
    }

    private static Mat ApplyHardwareRoiIfEnabled(Mat src, CameraParameters? p)
    {
        if (src == null || src.IsDisposed || src.Empty() || p == null || !p.EnableHardwareRoi || p.RoiWidth <= 0 || p.RoiHeight <= 0)
        {
            return src!;
        }

        int minW = Math.Min(32, src.Width);
        int minH = Math.Min(32, src.Height);
        int w = Math.Clamp(p.RoiWidth, minW, src.Width);
        int h = Math.Clamp(p.RoiHeight, minH, src.Height);
        int ox = Math.Clamp(p.RoiOffsetX, 0, Math.Max(0, src.Width - w));
        int oy = Math.Clamp(p.RoiOffsetY, 0, Math.Max(0, src.Height - h));

        if (ox == 0 && oy == 0 && w == src.Width && h == src.Height)
        {
            return src;
        }

        using var roiView = new Mat(src, new OpenCvSharp.Rect(ox, oy, w, h));
        return roiView.Clone();
    }

    public override Task<Mat?> GrabFrameAsync(int timeoutMs = 1000)
    {
        lock (_imageLock)
        {
            string customPath = _parameters?.CustomImagePath?.Trim() ?? "";
            bool enableRandom = _parameters?.EnableRandomTransform ?? false;

            var baseMat = GetOrLoadBaseMat(customPath);
            if (baseMat == null || baseMat.IsDisposed || baseMat.Empty())
            {
                return Task.FromResult<Mat?>(null);
            }

            Mat rawSim = enableRandom ? ApplyRandomTransform(baseMat) : baseMat.Clone();
            if (string.IsNullOrEmpty(_cachedImagePath))
            {
                Cv2.Rectangle(rawSim, new OpenCvSharp.Rect(15, 440, 250, 30), new Scalar(40, 40, 40), -1);
                Cv2.PutText(rawSim, $"TIME: {DateTime.Now:HH:mm:ss.fff}", new OpenCvSharp.Point(20, 460), HersheyFonts.HersheySimplex, 0.5, new Scalar(200, 200, 200), 1);
            }

            var cropped = ApplyHardwareRoiIfEnabled(rawSim, _parameters);
            if (!ReferenceEquals(cropped, rawSim))
            {
                rawSim.Dispose();
                rawSim = cropped;
            }

            var processed = ApplySoftwarePostProcessing(rawSim, _parameters);
            if (!ReferenceEquals(processed, rawSim))
            {
                rawSim.Dispose();
            }

            return Task.FromResult<Mat?>(processed);
        }
    }

    public override Task<bool> ExecuteSoftwareTriggerAsync()
    {
        lock (_imageLock)
        {
            string customPath = _parameters?.CustomImagePath?.Trim() ?? "";
            bool enableRandom = _parameters?.EnableRandomTransform ?? false;

            var baseMat = GetOrLoadBaseMat(customPath);
            if (baseMat != null && !baseMat.IsDisposed && !baseMat.Empty())
            {
                Mat rawSim = enableRandom ? ApplyRandomTransform(baseMat) : baseMat.Clone();
                try
                {
                    if (string.IsNullOrEmpty(_cachedImagePath))
                    {
                        Cv2.Rectangle(rawSim, new OpenCvSharp.Rect(15, 440, 250, 30), new Scalar(40, 40, 40), -1);
                        Cv2.PutText(rawSim, $"TIME: {DateTime.Now:HH:mm:ss.fff}", new OpenCvSharp.Point(20, 460), HersheyFonts.HersheySimplex, 0.5, new Scalar(200, 200, 200), 1);
                    }
                    var cropped = ApplyHardwareRoiIfEnabled(rawSim, _parameters);
                    if (!ReferenceEquals(cropped, rawSim))
                    {
                        rawSim.Dispose();
                        rawSim = cropped;
                    }
                    var processed = ApplySoftwarePostProcessing(rawSim, _parameters);
                    try
                    {
                        RaiseFrameCaptured(processed);
                    }
                    finally
                    {
                        if (!ReferenceEquals(processed, rawSim))
                        {
                            processed.Dispose();
                        }
                    }
                }
                finally
                {
                    rawSim.Dispose();
                }
            }
        }
        return Task.FromResult(true);
    }

    private void SimLoop(CancellationToken token)
    {
        var sw = new Stopwatch();

        while (!token.IsCancellationRequested && _isGrabbing)
        {
            // Khi đang ở chế độ Trigger On (Software Trigger hoặc Line Trigger),
            // Simulator tạm dừng phát frame tự do (FreeRun) để tránh bắn frame liên tục vào hàng đợi
            if (_parameters?.TriggerMode == CameraTriggerMode.On)
            {
                try
                {
                    Thread.Sleep(30);
                }
                catch
                {
                    break;
                }
                continue;
            }

            sw.Restart();

            try
            {
                Mat? frameToEmit = null;

                lock (_imageLock)
                {
                    string customPath = _parameters?.CustomImagePath?.Trim() ?? "";
                    bool enableRandom = _parameters?.EnableRandomTransform ?? false;

                    var baseMat = GetOrLoadBaseMat(customPath);
                    if (baseMat != null && !baseMat.IsDisposed && !baseMat.Empty())
                    {
                        if (enableRandom)
                        {
                            frameToEmit = ApplyRandomTransform(baseMat);
                        }
                        else
                        {
                            // Trực tiếp clone ma trận đã cache trong bộ nhớ (Zero Disk I/O)
                            frameToEmit = baseMat.Clone();
                        }

                        if (string.IsNullOrEmpty(_cachedImagePath) && frameToEmit != null)
                        {
                            Cv2.Rectangle(frameToEmit, new OpenCvSharp.Rect(15, 440, 250, 30), new Scalar(40, 40, 40), -1);
                            Cv2.PutText(frameToEmit, $"TIME: {DateTime.Now:HH:mm:ss.fff}", new OpenCvSharp.Point(20, 460), HersheyFonts.HersheySimplex, 0.5, new Scalar(200, 200, 200), 1);
                        }

                        if (frameToEmit != null)
                        {
                            var cropped = ApplyHardwareRoiIfEnabled(frameToEmit, _parameters);
                            if (!ReferenceEquals(cropped, frameToEmit))
                            {
                                frameToEmit.Dispose();
                                frameToEmit = cropped;
                            }
                        }
                    }
                }

                if (frameToEmit != null && !frameToEmit.Empty())
                {
                    using (frameToEmit)
                    {
                        RaiseFrameCaptured(frameToEmit);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SimulatorCameraDriver] Loop error: {ex.Message}");
            }

            sw.Stop();
            int elapsedMs = (int)sw.ElapsedMilliseconds;
            int sleepTime = Math.Max(1, 33 - elapsedMs); // Target 30 FPS (~33ms per frame)

            try
            {
                Thread.Sleep(sleepTime);
            }
            catch
            {
                break;
            }
        }
    }

    private Mat GetOrLoadBaseMat(string customPath)
    {
        string targetPath = customPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = _parameters?.CustomImagePath?.Trim() ?? "";
        }
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = TryGetPersistedSimulatorImagePath();
        }

        // Kiểm tra xem ảnh đã được nạp và còn hợp lệ không
        if (!string.IsNullOrEmpty(targetPath) && string.Equals(targetPath, _cachedImagePath, StringComparison.OrdinalIgnoreCase) && _cachedBaseMat != null && !_cachedBaseMat.IsDisposed && !_cachedBaseMat.Empty())
        {
            return _cachedBaseMat;
        }

        // Nếu đường dẫn thay đổi hoặc ảnh chưa được cache: nạp lại từ đĩa đúng 1 lần
        if (!string.IsNullOrEmpty(targetPath) && File.Exists(targetPath))
        {
            try
            {
                var loaded = Cv2.ImRead(targetPath, ImreadModes.Color);
                if (loaded != null && !loaded.Empty() && loaded.Width > 0 && loaded.Height > 0)
                {
                    _cachedBaseMat?.Dispose();
                    _cachedBaseMat = loaded;
                    _cachedImagePath = targetPath;
                    return _cachedBaseMat;
                }
                loaded?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SimulatorCameraDriver] ImRead error: {ex.Message}");
            }
        }

        // Nếu không có targetPath hoặc file lỗi: Dùng ảnh mặc định Industrial Grid 640x480
        if (_cachedBaseMat != null && !_cachedBaseMat.IsDisposed && !_cachedBaseMat.Empty() && string.IsNullOrEmpty(_cachedImagePath))
        {
            return _cachedBaseMat;
        }

        _cachedBaseMat?.Dispose();
        _cachedBaseMat = CreateDefaultIndustrialGridMat();
        _cachedImagePath = string.Empty;
        return _cachedBaseMat;
    }

    private static string TryGetPersistedSimulatorImagePath()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vision2026", "camera_adjust_settings.json");
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("SimulatorCustomImagePath", out var prop))
                {
                    var str = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(str) && File.Exists(str))
                    {
                        return str;
                    }
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private Mat CreateDefaultIndustrialGridMat()
    {
        var mat = new Mat(480, 640, MatType.CV_8UC3, new Scalar(40, 40, 40));

        // Nền lưới Industrial Grid
        for (int x = 0; x < 640; x += 40)
        {
            Cv2.Line(mat, new OpenCvSharp.Point(x, 0), new OpenCvSharp.Point(x, 480), new Scalar(60, 60, 60), 1);
        }
        for (int y = 0; y < 480; y += 40)
        {
            Cv2.Line(mat, new OpenCvSharp.Point(0, y), new OpenCvSharp.Point(640, y), new Scalar(60, 60, 60), 1);
        }

        int cx = 320;
        int cy = 240;

        Cv2.Circle(mat, new OpenCvSharp.Point(cx, cy), 40, new Scalar(0, 255, 255), 2);
        Cv2.Circle(mat, new OpenCvSharp.Point(cx, cy), 15, new Scalar(0, 165, 255), -1);
        Cv2.DrawMarker(mat, new OpenCvSharp.Point(cx, cy), new Scalar(0, 0, 255), MarkerTypes.Cross, 30, 2);

        Cv2.PutText(mat, "INDUSTRIAL CAMERA SIMULATOR", new OpenCvSharp.Point(20, 35), HersheyFonts.HersheySimplex, 0.7, new Scalar(0, 255, 0), 2);
        Cv2.PutText(mat, $"TIME: {DateTime.Now:HH:mm:ss.fff}", new OpenCvSharp.Point(20, 460), HersheyFonts.HersheySimplex, 0.5, new Scalar(200, 200, 200), 1);

        return mat;
    }

    private Mat ApplyRandomTransform(Mat srcMat)
    {
        if (srcMat == null || srcMat.IsDisposed || srcMat.Empty()) return srcMat?.Clone() ?? new Mat();

        // Góc xoay ngẫu nhiên từ -12.0° đến +12.0°
        double angle = (_rand.NextDouble() * 24.0) - 12.0;

        // Độ xê dịch ngẫu nhiên từ -20.0px đến +20.0px
        double shiftX = (_rand.NextDouble() * 40.0) - 20.0;
        double shiftY = (_rand.NextDouble() * 40.0) - 20.0;

        Point2f center = new Point2f(srcMat.Width / 2.0f, srcMat.Height / 2.0f);
        using var rotMat = Cv2.GetRotationMatrix2D(center, angle, 1.0);

        rotMat.Set<double>(0, 2, rotMat.At<double>(0, 2) + shiftX);
        rotMat.Set<double>(1, 2, rotMat.At<double>(1, 2) + shiftY);

        Mat dstMat = new Mat();
        Cv2.WarpAffine(srcMat, dstMat, rotMat, srcMat.Size(), InterpolationFlags.Linear, BorderTypes.Reflect101);
        return dstMat;
    }
}
