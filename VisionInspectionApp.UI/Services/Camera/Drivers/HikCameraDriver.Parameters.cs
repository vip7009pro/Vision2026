using MvCamCtrl.NET;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VisionInspectionApp.UI.Services.Camera.Drivers;

public sealed partial class HikCameraDriver
{
    public override bool TryGetHardwareCapabilities(out CameraHardwareCapabilities capabilities)
    {
        if (_isOpened && _camera != null && IsMvSdkAvailable() && !_hasCapabilities)
        {
            RefreshHardwareCapabilitiesInternal();
        }

        lock (_lock)
        {
            capabilities = _cachedCapabilities.Clone();
            return _hasCapabilities || (_sensorMaxWidth > 0 && _sensorMaxHeight > 0);
        }
    }

    private void RefreshHardwareCapabilitiesInternal()
    {
        if (_camera == null || !IsMvSdkAvailable())
        {
            return;
        }

        try
        {
            var caps = new CameraHardwareCapabilities();

            var stWMax = new MyCamera.MVCC_INTVALUE_EX();
            var stHMax = new MyCamera.MVCC_INTVALUE_EX();
            if (_camera.MV_CC_GetIntValueEx_NET("WidthMax", ref stWMax) == MyCamera.MV_OK && stWMax.nCurValue > 0)
            {
                _sensorMaxWidth = (int)stWMax.nCurValue;
                caps.SensorMaxWidth = _sensorMaxWidth;
            }
            else if (_sensorMaxWidth > 0)
            {
                caps.SensorMaxWidth = _sensorMaxWidth;
            }

            if (_camera.MV_CC_GetIntValueEx_NET("HeightMax", ref stHMax) == MyCamera.MV_OK && stHMax.nCurValue > 0)
            {
                _sensorMaxHeight = (int)stHMax.nCurValue;
                caps.SensorMaxHeight = _sensorMaxHeight;
            }
            else if (_sensorMaxHeight > 0)
            {
                caps.SensorMaxHeight = _sensorMaxHeight;
            }

            var stW = new MyCamera.MVCC_INTVALUE_EX();
            if (_camera.MV_CC_GetIntValueEx_NET("Width", ref stW) == MyCamera.MV_OK)
            {
                if (stW.nMin > 0) caps.RoiWidthMin = (int)stW.nMin;
                if (stW.nInc > 0) caps.RoiWidthInc = (int)stW.nInc;
            }

            var stH = new MyCamera.MVCC_INTVALUE_EX();
            if (_camera.MV_CC_GetIntValueEx_NET("Height", ref stH) == MyCamera.MV_OK)
            {
                if (stH.nMin > 0) caps.RoiHeightMin = (int)stH.nMin;
                if (stH.nInc > 0) caps.RoiHeightInc = (int)stH.nInc;
            }

            var stOx = new MyCamera.MVCC_INTVALUE_EX();
            if (_camera.MV_CC_GetIntValueEx_NET("OffsetX", ref stOx) == MyCamera.MV_OK && stOx.nInc > 0)
            {
                caps.RoiOffsetXInc = (int)stOx.nInc;
            }

            var stOy = new MyCamera.MVCC_INTVALUE_EX();
            if (_camera.MV_CC_GetIntValueEx_NET("OffsetY", ref stOy) == MyCamera.MV_OK && stOy.nInc > 0)
            {
                caps.RoiOffsetYInc = (int)stOy.nInc;
            }

            var stExp = new MyCamera.MVCC_FLOATVALUE();
            if (_camera.MV_CC_GetFloatValue_NET("ExposureTime", ref stExp) == MyCamera.MV_OK && stExp.fMax > stExp.fMin)
            {
                caps.HasExposureRange = true;
                caps.ExposureMinUs = stExp.fMin;
                caps.ExposureMaxUs = stExp.fMax;
            }

            GetCurrentCameraPixelFormatInfo(null, out _, out string curPixName, out bool isBayer);
            caps.ActivePixelFormat = curPixName;

            var preampSteps = ReadPreampGainStepsInternal();
            bool gainWritable = IsNodeWritable("Gain");

            var stGain = new MyCamera.MVCC_FLOATVALUE();
            bool hasGainFloat = _camera.MV_CC_GetFloatValue_NET("Gain", ref stGain) == MyCamera.MV_OK;

            if (preampSteps.Count > 0 && !gainWritable)
            {
                caps.UsesPreampGain = true;
                caps.PreampGainSteps = preampSteps;
                caps.HasGainRange = true;
                caps.GainMinDb = preampSteps[0].GainDb;
                caps.GainMaxDb = preampSteps[^1].GainDb;

                if (hasGainFloat)
                {
                    if (stGain.fCurValue < caps.GainMinDb && Math.Abs(caps.GainMinDb - stGain.fCurValue) <= 0.25f)
                    {
                        caps.GainMinDb = stGain.fCurValue;
                    }
                    if (stGain.fCurValue > caps.GainMaxDb && Math.Abs(stGain.fCurValue - caps.GainMaxDb) <= 0.25f)
                    {
                        caps.GainMaxDb = stGain.fCurValue;
                    }
                }
            }
            else if (hasGainFloat && stGain.fMax >= stGain.fMin)
            {
                caps.HasGainRange = true;
                caps.GainMinDb = stGain.fMin;
                caps.GainMaxDb = stGain.fMax;
                if (preampSteps.Count > 0)
                {
                    caps.PreampGainSteps = preampSteps;
                }
            }
            else if (preampSteps.Count > 0)
            {
                caps.UsesPreampGain = true;
                caps.PreampGainSteps = preampSteps;
                caps.HasGainRange = true;
                caps.GainMinDb = preampSteps[0].GainDb;
                caps.GainMaxDb = preampSteps[^1].GainDb;
            }

            var stGamma = new MyCamera.MVCC_FLOATVALUE();
            if (_camera.MV_CC_GetFloatValue_NET("Gamma", ref stGamma) == MyCamera.MV_OK && stGamma.fMax > stGamma.fMin)
            {
                caps.HasGammaRange = true;
                caps.GammaMin = stGamma.fMin;
                caps.GammaMax = stGamma.fMax;
                caps.IsGammaSupported = true;
                caps.IsSoftwareGammaFallback = false;
                caps.IsGammaLockedByBayerPixelFormat = false;
            }
            else if (isBayer)
            {
                caps.HasGammaRange = true;
                caps.GammaMin = 0.1f;
                caps.GammaMax = 4.0f;
                caps.IsGammaSupported = true;
                caps.IsSoftwareGammaFallback = true;
                caps.IsGammaLockedByBayerPixelFormat = true;
            }
            else if (!_hardwareGammaApplied)
            {
                caps.HasGammaRange = true;
                caps.GammaMin = 0.1f;
                caps.GammaMax = 4.0f;
                caps.IsGammaSupported = true;
                caps.IsSoftwareGammaFallback = true;
                caps.IsGammaLockedByBayerPixelFormat = false;
            }

            lock (_lock)
            {
                _cachedCapabilities = caps;
                _hasCapabilities = caps.SensorMaxWidth > 0 && caps.SensorMaxHeight > 0;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HikCameraDriver] RefreshHardwareCapabilitiesInternal warning: {ex.Message}");
        }
    }

    public override async Task ApplyParametersAsync(CameraParameters parameters)
    {
        await base.ApplyParametersAsync(parameters);
        if (!_isOpened || _camera == null || !IsMvSdkAvailable()) return;

        await _driverGate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                var report = new CameraParameterApplyReport
                {
                    RoiRequested = parameters.EnableHardwareRoi
                };

                try
                {
                    lock (_latestContinuousFrameLock)
                    {
                        _latestContinuousFrame?.Dispose();
                        _latestContinuousFrame = null;
                        _discardFramesCount = parameters.TriggerMode == CameraTriggerMode.Off ? 2 : 0;
                    }

                    try { _camera.MV_CC_ClearImageBuffer_NET(); } catch { }
                    try { _camera.MV_CC_SetBayerCvtQuality_NET(0); } catch { }

                    ApplyExposureToCamera(parameters);
                    ApplyGainToCamera(parameters, report);
                    ApplyWhiteBalanceToCamera(parameters);
                    bool needTriggerWhileStopped = ApplyTriggerModeToCamera(parameters);
                    bool needReverseWhileStopped = ApplyReverseXYToCamera(parameters);
                    ApplyGigEPacketParameters(parameters);
                    ApplyGrabLockedParameters(parameters, needReverseWhileStopped, needTriggerWhileStopped, report);
                    // Áp Gamma SAU ApplyGrabLockedParameters để PixelFormat mới (RGB8/BGR8/Mono8 vs Bayer) có hiệu lực trước khi bật Gamma ISP
                    ApplyGammaToCamera(parameters, report);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[HikCameraDriver] Lỗi ApplyParameters: {ex.Message}");
                }
                finally
                {
                    lock (_lock)
                    {
                        _lastApplyReport = report;
                    }
                    if (report.HasWarnings)
                    {
                        Debug.WriteLine($"[HikCameraDriver] ApplyParameters report: {report.BuildWarningSummary()}");
                    }
                }
            });
        }
        finally
        {
            _driverGate.Release();
        }
    }

    private void ApplyExposureToCamera(CameraParameters parameters)
    {
        if (_camera == null) return;

        if (parameters.AutoExposure)
        {
            if (_camera.MV_CC_SetEnumValueByString_NET("ExposureAuto", "Continuous") != MyCamera.MV_OK)
            {
                _camera.MV_CC_SetEnumValue_NET("ExposureAuto", 2);
            }
            return;
        }

        if (_camera.MV_CC_SetEnumValueByString_NET("ExposureAuto", "Off") != MyCamera.MV_OK)
        {
            _camera.MV_CC_SetEnumValue_NET("ExposureAuto", 0);
        }

        float targetExposure = parameters.ExposureTimeUs;
        var stExp = new MyCamera.MVCC_FLOATVALUE();
        if (_camera.MV_CC_GetFloatValue_NET("ExposureTime", ref stExp) == MyCamera.MV_OK && stExp.fMax > stExp.fMin)
        {
            targetExposure = CameraHardwareCapabilities.ClampFloatToRange(parameters.ExposureTimeUs, stExp.fMin, stExp.fMax);
            lock (_lock)
            {
                _cachedCapabilities.HasExposureRange = true;
                _cachedCapabilities.ExposureMinUs = stExp.fMin;
                _cachedCapabilities.ExposureMaxUs = stExp.fMax;
            }
        }

        int retExp = _camera.MV_CC_SetFloatValue_NET("ExposureTime", targetExposure);
        if (retExp != MyCamera.MV_OK)
        {
            Debug.WriteLine($"[HikCameraDriver] ExposureTime={targetExposure} failed: 0x{retExp:X8}");
        }
    }

    private bool IsNodeWritable(string nodeName)
    {
        if (_camera == null) return false;
        try
        {
            var accessMode = MyCamera.MV_XML_AccessMode.AM_Undefined;
            int ret = _camera.MV_XML_GetNodeAccessMode_NET(nodeName, ref accessMode);
            if (ret == MyCamera.MV_OK)
            {
                return accessMode == MyCamera.MV_XML_AccessMode.AM_RW ||
                       accessMode == MyCamera.MV_XML_AccessMode.AM_WO;
            }
        }
        catch { }

        return true;
    }

    private bool IsNodeUnavailable(string nodeName)
    {
        if (_camera == null) return false;
        try
        {
            var accessMode = MyCamera.MV_XML_AccessMode.AM_Undefined;
            int ret = _camera.MV_XML_GetNodeAccessMode_NET(nodeName, ref accessMode);
            if (ret == MyCamera.MV_OK)
            {
                return accessMode == MyCamera.MV_XML_AccessMode.AM_NA ||
                       accessMode == MyCamera.MV_XML_AccessMode.AM_NI;
            }
        }
        catch { }

        return false;
    }

    private List<CameraPreampGainStep> ReadPreampGainStepsInternal()
    {
        var steps = new List<CameraPreampGainStep>();
        if (_camera == null) return steps;

        try
        {
            var stPreamp = new MyCamera.MVCC_ENUMVALUE();
            if (_camera.MV_CC_GetEnumValue_NET("PreampGain", ref stPreamp) != MyCamera.MV_OK ||
                stPreamp.nSupportedNum == 0 ||
                stPreamp.nSupportValue == null)
            {
                return steps;
            }

            uint count = Math.Min(stPreamp.nSupportedNum, (uint)stPreamp.nSupportValue.Length);
            var seenValues = new HashSet<uint>();
            for (uint i = 0; i < count; i++)
            {
                uint val = stPreamp.nSupportValue[i];
                if (!seenValues.Add(val)) continue;

                string symbolic = string.Empty;
                try
                {
                    var entry = new MyCamera.MVCC_ENUMENTRY
                    {
                        nValue = val,
                        chSymbolic = new byte[64],
                        nReserved = new uint[4]
                    };
                    if (_camera.MV_CC_GetEnumEntrySymbolic_NET("PreampGain", ref entry) == MyCamera.MV_OK && entry.chSymbolic != null)
                    {
                        symbolic = Encoding.ASCII.GetString(entry.chSymbolic).TrimEnd('\0', ' ');
                    }
                }
                catch { }

                var step = CameraHardwareCapabilities.BuildPreampGainStep(val, symbolic);
                if (step != null)
                {
                    steps.Add(step);
                }
            }

            steps.Sort((a, b) => a.Multiplier.CompareTo(b.Multiplier));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HikCameraDriver] ReadPreampGainStepsInternal warning: {ex.Message}");
        }

        return steps;
    }

    private void GetCurrentCameraPixelFormatInfo(CameraParameters? fallbackParams, out uint pixelCode, out string pixelName, out bool isBayer)
    {
        pixelCode = 0;
        pixelName = fallbackParams?.PixelFormat ?? string.Empty;
        isBayer = CameraHardwareCapabilities.IsBayerPixelFormatName(pixelName);

        if (_camera == null) return;

        try
        {
            var stPix = new MyCamera.MVCC_ENUMVALUE();
            if (_camera.MV_CC_GetEnumValue_NET("PixelFormat", ref stPix) == MyCamera.MV_OK)
            {
                pixelCode = stPix.nCurValue;
                pixelName = MapUintToPixelFormat(pixelCode);
                isBayer = CameraHardwareCapabilities.IsBayerPixelFormatCode(pixelCode);
            }
        }
        catch { }
    }

    private void ApplyGainToCamera(CameraParameters parameters, CameraParameterApplyReport report)
    {
        if (_camera == null) return;

        if (parameters.AutoGain)
        {
            int retAuto = _camera.MV_CC_SetEnumValueByString_NET("GainAuto", "Continuous");
            if (retAuto != MyCamera.MV_OK)
            {
                retAuto = _camera.MV_CC_SetEnumValue_NET("GainAuto", 2);
            }

            report.GainApplied = retAuto == MyCamera.MV_OK;
            if (!report.GainApplied)
            {
                report.GainMessage = ReadPreampGainStepsInternal().Count > 0
                    ? $"Camera không hỗ trợ Auto Gain (tắt Auto để chỉnh nấc PreampGain, 0x{retAuto:X8})"
                    : $"Không bật được GainAuto (0x{retAuto:X8})";
            }
            return;
        }

        if (_camera.MV_CC_SetEnumValueByString_NET("GainAuto", "Off") != MyCamera.MV_OK)
        {
            _camera.MV_CC_SetEnumValue_NET("GainAuto", 0);
        }

        try
        {
            var stGainSel = new MyCamera.MVCC_ENUMVALUE();
            if (_camera.MV_CC_GetEnumValue_NET("GainSelector", ref stGainSel) == MyCamera.MV_OK)
            {
                if (_camera.MV_CC_SetEnumValueByString_NET("GainSelector", "All") != MyCamera.MV_OK)
                {
                    _camera.MV_CC_SetEnumValueByString_NET("GainSelector", "AnalogAll");
                }
            }
        }
        catch { }

        // Một số dòng cảm biến (vd: MV-CH250-90T* GMAX0505) khóa node float Gain (AM_RO) và dùng Enumeration PreampGain
        bool gainWritable = IsNodeWritable("Gain");
        if (!gainWritable && TryApplyPreampGainFallback(parameters.GainDb, report, out _))
        {
            return;
        }

        var stGain = new MyCamera.MVCC_FLOATVALUE();
        int retGet = _camera.MV_CC_GetFloatValue_NET("Gain", ref stGain);
        if (retGet == MyCamera.MV_OK)
        {
            float minDb = stGain.fMin;
            float maxDb = stGain.fMax >= stGain.fMin ? stGain.fMax : stGain.fMin;
            lock (_lock)
            {
                _cachedCapabilities.HasGainRange = true;
                _cachedCapabilities.GainMinDb = minDb;
                _cachedCapabilities.GainMaxDb = maxDb;
            }

            float targetGain = CameraHardwareCapabilities.ClampFloatToRange(parameters.GainDb, minDb, maxDb);
            int retSet = _camera.MV_CC_SetFloatValue_NET("Gain", targetGain);
            if (retSet == MyCamera.MV_OK)
            {
                var stGainAfter = new MyCamera.MVCC_FLOATVALUE();
                float actualGain = _camera.MV_CC_GetFloatValue_NET("Gain", ref stGainAfter) == MyCamera.MV_OK
                    ? stGainAfter.fCurValue
                    : targetGain;

                report.GainApplied = true;
                report.GainUsedPreampFallback = false;
                report.AppliedGainDb = actualGain;
                lock (_lock)
                {
                    _cachedCapabilities.UsesPreampGain = false;
                    _parameters.GainDb = actualGain;
                }

                if (Math.Abs(targetGain - parameters.GainDb) > 0.05f)
                {
                    report.GainMessage = $"Gain giới hạn theo dải camera [{minDb:F2}..{maxDb:F2}] dB (đã áp {actualGain:F2} dB)";
                }
                return;
            }

            if (TryApplyPreampGainFallback(parameters.GainDb, report, out int preampErr))
            {
                return;
            }

            if (TryApplyGainIntFallback(parameters.GainDb, out float intGainActual, out int fallbackRet))
            {
                report.GainApplied = true;
                report.AppliedGainDb = intGainActual;
                return;
            }

            report.GainApplied = false;
            report.GainMessage = $"Camera từ chối Gain={targetGain:F2} dB (0x{retSet:X8}, preamp 0x{preampErr:X8}, fallback 0x{fallbackRet:X8})";
            return;
        }

        if (TryApplyPreampGainFallback(parameters.GainDb, report, out int preampErrGet))
        {
            return;
        }

        if (TryApplyGainIntFallback(parameters.GainDb, out float rawActual, out int rawRet))
        {
            report.GainApplied = true;
            report.AppliedGainDb = rawActual;
            return;
        }

        report.GainApplied = false;
        report.GainMessage = $"Không đọc/ghi được Gain trên camera (0x{retGet:X8}, preamp 0x{preampErrGet:X8}, fallback 0x{rawRet:X8})";
    }

    private bool TryApplyPreampGainFallback(float requestedGainDb, CameraParameterApplyReport report, out int lastError)
    {
        lastError = MyCamera.MV_OK;
        if (_camera == null) return false;

        var steps = ReadPreampGainStepsInternal();
        if (steps.Count == 0)
        {
            return false;
        }

        var step = CameraHardwareCapabilities.FindClosestPreampGainStep(steps, requestedGainDb);
        if (step == null)
        {
            return false;
        }

        int ret = _camera.MV_CC_SetEnumValue_NET("PreampGain", step.EnumValue);
        if (ret != MyCamera.MV_OK && !string.IsNullOrWhiteSpace(step.SymbolicName))
        {
            ret = _camera.MV_CC_SetEnumValueByString_NET("PreampGain", step.SymbolicName);
        }

        if (ret != MyCamera.MV_OK)
        {
            lastError = ret;
            return false;
        }

        var stGainAfter = new MyCamera.MVCC_FLOATVALUE();
        float actualGain = _camera.MV_CC_GetFloatValue_NET("Gain", ref stGainAfter) == MyCamera.MV_OK
            ? stGainAfter.fCurValue
            : step.GainDb;

        float minDb = Math.Min(steps[0].GainDb, actualGain);
        float maxDb = Math.Max(steps[^1].GainDb, actualGain);

        lock (_lock)
        {
            _cachedCapabilities.UsesPreampGain = true;
            _cachedCapabilities.PreampGainSteps = steps;
            _cachedCapabilities.HasGainRange = true;
            _cachedCapabilities.GainMinDb = minDb;
            _cachedCapabilities.GainMaxDb = maxDb;
            _parameters.GainDb = actualGain;
        }

        report.GainApplied = true;
        report.GainUsedPreampFallback = true;
        report.AppliedGainDb = actualGain;
        report.AppliedPreampGainLabel = step.DisplayLabel;
        report.GainMessage = null;
        return true;
    }

    private bool TryApplyGainIntFallback(float requestedGain, out float appliedValue, out int lastError)
    {
        appliedValue = requestedGain;
        lastError = MyCamera.MV_OK;
        if (_camera == null) return false;

        foreach (string nodeName in new[] { "GainRaw", "Gain" })
        {
            var stInt = new MyCamera.MVCC_INTVALUE_EX();
            int retGet = _camera.MV_CC_GetIntValueEx_NET(nodeName, ref stInt);
            if (retGet != MyCamera.MV_OK)
            {
                lastError = retGet;
                continue;
            }

            long aligned = CameraHardwareCapabilities.AlignIntToGenICamStep(
                (long)Math.Round(requestedGain),
                stInt.nMin,
                stInt.nMax,
                stInt.nInc);

            int retSet = _camera.MV_CC_SetIntValueEx_NET(nodeName, aligned);
            if (retSet == MyCamera.MV_OK)
            {
                appliedValue = aligned;
                return true;
            }
            lastError = retSet;
        }

        return false;
    }

    private void ApplyWhiteBalanceToCamera(CameraParameters parameters)
    {
        if (_camera == null) return;

        try
        {
            if (parameters.AutoWhiteBalanceOnce)
            {
                _camera.MV_CC_SetEnumValueByString_NET("BalanceWhiteAuto", "Once");
            }
            else if (parameters.AutoWhiteBalance)
            {
                _camera.MV_CC_SetEnumValueByString_NET("BalanceWhiteAuto", "Continuous");
            }
            else
            {
                _camera.MV_CC_SetEnumValueByString_NET("BalanceWhiteAuto", "Off");
                if (parameters.RedGain > 0)
                {
                    _camera.MV_CC_SetEnumValueByString_NET("BalanceRatioSelector", "Red");
                    int redInt = (int)Math.Round(parameters.RedGain * 1024);
                    if (_camera.MV_CC_SetIntValueEx_NET("BalanceRatio", redInt) != MyCamera.MV_OK)
                    {
                        _camera.MV_CC_SetFloatValue_NET("BalanceRatio", parameters.RedGain);
                    }
                }
                if (parameters.BlueGain > 0)
                {
                    _camera.MV_CC_SetEnumValueByString_NET("BalanceRatioSelector", "Blue");
                    int blueInt = (int)Math.Round(parameters.BlueGain * 1024);
                    if (_camera.MV_CC_SetIntValueEx_NET("BalanceRatio", blueInt) != MyCamera.MV_OK)
                    {
                        _camera.MV_CC_SetFloatValue_NET("BalanceRatio", parameters.BlueGain);
                    }
                }
            }
        }
        catch { }
    }

    private void ApplyGammaToCamera(CameraParameters parameters, CameraParameterApplyReport report)
    {
        if (_camera == null) return;

        GetCurrentCameraPixelFormatInfo(parameters, out _, out string curPixName, out bool isBayer);

        bool gammaUnavailable = IsNodeUnavailable("Gamma") && IsNodeUnavailable("GammaEnable");
        if (!gammaUnavailable)
        {
            try
            {
                bool lutEnabled = false;
                if (_camera.MV_CC_GetBoolValue_NET("LUTEnable", ref lutEnabled) == MyCamera.MV_OK && lutEnabled)
                {
                    _camera.MV_CC_SetBoolValue_NET("LUTEnable", false);
                }
            }
            catch { }

            // Thứ tự 1: Bật GammaEnable -> chọn GammaSelector = "User"
            _camera.MV_CC_SetBoolValue_NET("GammaEnable", true);
            int retSel = _camera.MV_CC_SetEnumValueByString_NET("GammaSelector", "User");

            if (TryWriteGammaFloat(parameters.Gamma, out float actualGamma, out float minG, out float maxG, out _))
            {
                FinalizeGammaSuccess(parameters.Gamma, actualGamma, minG, maxG, curPixName, report);
                return;
            }

            // Thứ tự 2: Một số firmware yêu cầu GammaSelector = "User" TRƯỚC khi GammaEnable = true
            retSel = _camera.MV_CC_SetEnumValueByString_NET("GammaSelector", "User");
            _camera.MV_CC_SetBoolValue_NET("GammaEnable", true);

            if (TryWriteGammaFloat(parameters.Gamma, out actualGamma, out minG, out maxG, out _))
            {
                FinalizeGammaSuccess(parameters.Gamma, actualGamma, minG, maxG, curPixName, report);
                return;
            }

            // Thứ tự 3: Nếu chuỗi "User" không khớp tên enum trên firmware, thử từng giá trị hỗ trợ của GammaSelector
            if (retSel != MyCamera.MV_OK)
            {
                var stSel = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("GammaSelector", ref stSel) == MyCamera.MV_OK && stSel.nSupportedNum > 0 && stSel.nSupportValue != null)
                {
                    uint count = Math.Min(stSel.nSupportedNum, (uint)stSel.nSupportValue.Length);
                    for (uint i = 0; i < count; i++)
                    {
                        uint val = stSel.nSupportValue[i];
                        if (val == stSel.nCurValue) continue;

                        if (_camera.MV_CC_SetEnumValue_NET("GammaSelector", val) == MyCamera.MV_OK)
                        {
                            _camera.MV_CC_SetBoolValue_NET("GammaEnable", true);
                            if (TryWriteGammaFloat(parameters.Gamma, out actualGamma, out minG, out maxG, out _))
                            {
                                FinalizeGammaSuccess(parameters.Gamma, actualGamma, minG, maxG, curPixName, report);
                                return;
                            }
                        }
                    }
                }
            }
        }

        // Fallback Hybrid (Phương án B): Khi Bayer khóa Gamma ISP trên camera hoặc firmware không hỗ trợ Gamma phần cứng,
        // tự động chuyển sang Software Gamma LUT 256 mức trong ApplySoftwarePostProcessing để giữ tốc độ Bayer.
        float clampedSoftwareGamma = CameraHardwareCapabilities.ClampFloatToRange(parameters.Gamma, 0.1f, 4.0f);
        lock (_lock)
        {
            _hardwareGammaApplied = false;
            _parameters.Gamma = clampedSoftwareGamma;
            _cachedCapabilities.HasGammaRange = true;
            _cachedCapabilities.GammaMin = 0.1f;
            _cachedCapabilities.GammaMax = 4.0f;
            _cachedCapabilities.IsGammaSupported = true;
            _cachedCapabilities.IsSoftwareGammaFallback = true;
            _cachedCapabilities.IsGammaLockedByBayerPixelFormat = isBayer;
            _cachedCapabilities.ActivePixelFormat = curPixName;
        }

        report.GammaApplied = true;
        report.GammaUsedSoftwareFallback = true;
        report.AppliedGamma = clampedSoftwareGamma;
        report.GammaMessage = null;
    }

    private bool TryWriteGammaFloat(float requestedGamma, out float actualGamma, out float minG, out float maxG, out int lastErr)
    {
        actualGamma = requestedGamma;
        minG = 0.1f;
        maxG = 4.0f;
        lastErr = MyCamera.MV_OK;

        if (_camera == null) return false;

        var stGamma = new MyCamera.MVCC_FLOATVALUE();
        int retGet = _camera.MV_CC_GetFloatValue_NET("Gamma", ref stGamma);
        if (retGet != MyCamera.MV_OK)
        {
            lastErr = retGet;
            return false;
        }

        minG = stGamma.fMin;
        maxG = stGamma.fMax > stGamma.fMin ? stGamma.fMax : stGamma.fMin;
        float targetGamma = CameraHardwareCapabilities.ClampFloatToRange(requestedGamma, minG, maxG);

        int retSet = _camera.MV_CC_SetFloatValue_NET("Gamma", targetGamma);
        if (retSet != MyCamera.MV_OK)
        {
            lastErr = retSet;
            return false;
        }

        var stAfter = new MyCamera.MVCC_FLOATVALUE();
        actualGamma = _camera.MV_CC_GetFloatValue_NET("Gamma", ref stAfter) == MyCamera.MV_OK
            ? stAfter.fCurValue
            : targetGamma;

        return true;
    }

    private void FinalizeGammaSuccess(float requestedGamma, float actualGamma, float minG, float maxG, string activePixelFormat, CameraParameterApplyReport report)
    {
        lock (_lock)
        {
            _hardwareGammaApplied = true;
            _cachedCapabilities.HasGammaRange = maxG > minG;
            _cachedCapabilities.GammaMin = minG;
            _cachedCapabilities.GammaMax = maxG;
            _cachedCapabilities.IsGammaSupported = true;
            _cachedCapabilities.IsSoftwareGammaFallback = false;
            _cachedCapabilities.IsGammaLockedByBayerPixelFormat = false;
            _cachedCapabilities.ActivePixelFormat = activePixelFormat;
            _parameters.Gamma = actualGamma;
        }

        report.GammaApplied = true;
        report.GammaUsedSoftwareFallback = false;
        report.AppliedGamma = actualGamma;
        float clampedTarget = CameraHardwareCapabilities.ClampFloatToRange(requestedGamma, minG, maxG);
        if (Math.Abs(clampedTarget - requestedGamma) > 0.02f)
        {
            report.GammaMessage = $"Gamma giới hạn theo dải camera [{minG:F2}..{maxG:F2}] (đã áp {actualGamma:F2})";
        }
    }

    private bool ApplyTriggerModeToCamera(CameraParameters parameters)
    {
        if (_camera == null) return false;

        bool needRetryWhenStopped = false;

        if (parameters.TriggerMode == CameraTriggerMode.On)
        {
            try
            {
                _camera.MV_CC_SetEnumValueByString_NET("TriggerSelector", "FrameStart");
            }
            catch { }

            int retMode = _camera.MV_CC_SetEnumValueByString_NET("TriggerMode", "On");
            if (retMode != MyCamera.MV_OK)
            {
                retMode = _camera.MV_CC_SetEnumValue_NET("TriggerMode", 1u);
            }

            string srcStr = parameters.TriggerSource switch
            {
                CameraTriggerSource.Line0 => "Line0",
                CameraTriggerSource.Line1 => "Line1",
                CameraTriggerSource.Line2 => "Line2",
                _ => "Software"
            };
            uint srcVal = parameters.TriggerSource switch
            {
                CameraTriggerSource.Line0 => 0u,
                CameraTriggerSource.Line1 => 1u,
                CameraTriggerSource.Line2 => 2u,
                _ => 7u
            };

            int retSrc = _camera.MV_CC_SetEnumValueByString_NET("TriggerSource", srcStr);
            if (retSrc != MyCamera.MV_OK)
            {
                retSrc = _camera.MV_CC_SetEnumValue_NET("TriggerSource", srcVal);
            }

            try { _camera.MV_CC_SetGrabStrategy_NET(MyCamera.MV_GRAB_STRATEGY.MV_GrabStrategy_OneByOne); } catch { }

            var stTrig = new MyCamera.MVCC_ENUMVALUE();
            bool readOk = _camera.MV_CC_GetEnumValue_NET("TriggerMode", ref stTrig) == MyCamera.MV_OK;
            if (retMode != MyCamera.MV_OK || retSrc != MyCamera.MV_OK || (readOk && stTrig.nCurValue == 0))
            {
                needRetryWhenStopped = true;
                Debug.WriteLine($"[HikCameraDriver] TriggerMode=On ({srcStr}) cần retry khi dừng grabbing (retMode=0x{retMode:X8}, retSrc=0x{retSrc:X8}, curTrig={stTrig.nCurValue})");
            }

            // Dọn sạch các frame Free-Run còn tồn trong ring buffer SDK sau khi đã khóa TriggerMode = On
            try { _camera.MV_CC_ClearImageBuffer_NET(); } catch { }
        }
        else
        {
            int retMode = _camera.MV_CC_SetEnumValueByString_NET("TriggerMode", "Off");
            if (retMode != MyCamera.MV_OK)
            {
                retMode = _camera.MV_CC_SetEnumValue_NET("TriggerMode", 0u);
            }
            try { _camera.MV_CC_SetGrabStrategy_NET(MyCamera.MV_GRAB_STRATEGY.MV_GrabStrategy_LatestImagesOnly); } catch { }

            if (retMode != MyCamera.MV_OK)
            {
                needRetryWhenStopped = true;
            }
        }

        return needRetryWhenStopped;
    }

    private bool ApplyReverseXYToCamera(CameraParameters parameters)
    {
        if (_camera == null) return false;

        bool needRetryWhenStopped = false;
        bool hwX = _hardwareReverseXApplied;
        bool hwY = _hardwareReverseYApplied;

        try
        {
            int retX = _camera.MV_CC_SetBoolValue_NET("ReverseX", parameters.ReverseX);
            bool actualValX = false;
            int getRetX = _camera.MV_CC_GetBoolValue_NET("ReverseX", ref actualValX);
            hwX = (getRetX == MyCamera.MV_OK) ? actualValX : (retX == MyCamera.MV_OK && parameters.ReverseX);
            if (retX != MyCamera.MV_OK && hwX != parameters.ReverseX)
            {
                needRetryWhenStopped = true;
            }
        }
        catch { hwX = false; }

        try
        {
            int retY = _camera.MV_CC_SetBoolValue_NET("ReverseY", parameters.ReverseY);
            bool actualValY = false;
            int getRetY = _camera.MV_CC_GetBoolValue_NET("ReverseY", ref actualValY);
            hwY = (getRetY == MyCamera.MV_OK) ? actualValY : (retY == MyCamera.MV_OK && parameters.ReverseY);
            if (retY != MyCamera.MV_OK && hwY != parameters.ReverseY)
            {
                needRetryWhenStopped = true;
            }
        }
        catch { hwY = false; }

        lock (_lock)
        {
            _hardwareReverseXApplied = hwX;
            _hardwareReverseYApplied = hwY;
        }

        return needRetryWhenStopped;
    }

    private void ApplyGigEPacketParameters(CameraParameters parameters)
    {
        if (_camera == null || _deviceInfo.InterfaceType != CameraInterfaceType.GigE) return;

        try
        {
            int targetPacketSize = parameters.PacketSize;
            if (targetPacketSize <= 1500)
            {
                int optimalPkt = _camera.MV_CC_GetOptimalPacketSize_NET();
                if (optimalPkt > 0) targetPacketSize = optimalPkt;
            }

            if (targetPacketSize > 0)
            {
                _camera.MV_GIGE_SetGevSCPSPacketSize_NET((uint)targetPacketSize);
                _camera.MV_CC_SetIntValueEx_NET("GevSCPSPacketSize", targetPacketSize);
            }
            _camera.MV_CC_SetIntValueEx_NET("GevSCPD", parameters.PacketDelay);
        }
        catch { }
    }

    private void ApplyGrabLockedParameters(CameraParameters parameters, bool needReverseWhileStopped, bool needTriggerWhileStopped, CameraParameterApplyReport report)
    {
        if (_camera == null) return;

        var curW = new MyCamera.MVCC_INTVALUE_EX();
        var curH = new MyCamera.MVCC_INTVALUE_EX();
        var curOx = new MyCamera.MVCC_INTVALUE_EX();
        var curOy = new MyCamera.MVCC_INTVALUE_EX();
        var curWMax = new MyCamera.MVCC_INTVALUE_EX();
        var curHMax = new MyCamera.MVCC_INTVALUE_EX();

        bool hasCurW = _camera.MV_CC_GetIntValueEx_NET("Width", ref curW) == MyCamera.MV_OK;
        bool hasCurH = _camera.MV_CC_GetIntValueEx_NET("Height", ref curH) == MyCamera.MV_OK;
        bool hasCurOx = _camera.MV_CC_GetIntValueEx_NET("OffsetX", ref curOx) == MyCamera.MV_OK;
        bool hasCurOy = _camera.MV_CC_GetIntValueEx_NET("OffsetY", ref curOy) == MyCamera.MV_OK;
        bool hasWMax = _camera.MV_CC_GetIntValueEx_NET("WidthMax", ref curWMax) == MyCamera.MV_OK;
        bool hasHMax = _camera.MV_CC_GetIntValueEx_NET("HeightMax", ref curHMax) == MyCamera.MV_OK;

        if (hasWMax && curWMax.nCurValue > 0) _sensorMaxWidth = (int)curWMax.nCurValue;
        if (hasHMax && curHMax.nCurValue > 0) _sensorMaxHeight = (int)curHMax.nCurValue;

        bool needPixelFormatChange = false;
        if (!string.IsNullOrWhiteSpace(parameters.PixelFormat))
        {
            var curPix = new MyCamera.MVCC_ENUMVALUE();
            uint targetPixUint = MapPixelFormatToUint(parameters.PixelFormat);
            if (_camera.MV_CC_GetEnumValue_NET("PixelFormat", ref curPix) != MyCamera.MV_OK || curPix.nCurValue != targetPixUint)
            {
                needPixelFormatChange = true;
            }
        }

        bool needRoiChange;
        if (!hasCurW || !hasCurH || !hasCurOx || !hasCurOy || !hasWMax || !hasHMax)
        {
            needRoiChange = true;
        }
        else if (parameters.EnableHardwareRoi && parameters.RoiWidth > 0 && parameters.RoiHeight > 0)
        {
            CameraHardwareCapabilities capsSnapshot;
            lock (_lock)
            {
                capsSnapshot = _cachedCapabilities.Clone();
            }

            long maxW = curWMax.nCurValue > 0 ? curWMax.nCurValue : Math.Max(1, _sensorMaxWidth);
            long maxH = curHMax.nCurValue > 0 ? curHMax.nCurValue : Math.Max(1, _sensorMaxHeight);
            long wMin = Math.Clamp(capsSnapshot.RoiWidthMin, 1, maxW);
            long hMin = Math.Clamp(capsSnapshot.RoiHeightMin, 1, maxH);
            long expectedW = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiWidth, wMin, maxW, Math.Max(1, capsSnapshot.RoiWidthInc));
            long expectedH = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiHeight, hMin, maxH, Math.Max(1, capsSnapshot.RoiHeightInc));
            long expectedOx = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetX, 0, Math.Max(0, maxW - expectedW), Math.Max(1, capsSnapshot.RoiOffsetXInc));
            long expectedOy = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetY, 0, Math.Max(0, maxH - expectedH), Math.Max(1, capsSnapshot.RoiOffsetYInc));

            needRoiChange = curW.nCurValue != expectedW ||
                            curH.nCurValue != expectedH ||
                            curOx.nCurValue != expectedOx ||
                            curOy.nCurValue != expectedOy;
        }
        else
        {
            needRoiChange = curW.nCurValue != curWMax.nCurValue ||
                            curH.nCurValue != curHMax.nCurValue ||
                            curOx.nCurValue != 0 ||
                            curOy.nCurValue != 0;
        }

        if (!needPixelFormatChange && !needRoiChange && !needReverseWhileStopped && !needTriggerWhileStopped)
        {
            report.RoiApplied = true;
            report.AppliedRoiWidth = (int)curW.nCurValue;
            report.AppliedRoiHeight = (int)curH.nCurValue;
            report.AppliedRoiOffsetX = (int)curOx.nCurValue;
            report.AppliedRoiOffsetY = (int)curOy.nCurValue;
            return;
        }

        bool wasGrabbing = StopGrabbingForReconfig();
        try
        {
            if (needTriggerWhileStopped)
            {
                ApplyTriggerModeToCamera(parameters);
            }

            if (needPixelFormatChange && !string.IsNullOrWhiteSpace(parameters.PixelFormat))
            {
                try
                {
                    uint pixelUint = MapPixelFormatToUint(parameters.PixelFormat);
                    int ret = _camera.MV_CC_SetPixelFormat_NET(pixelUint);
                    if (ret != MyCamera.MV_OK)
                    {
                        string genicamStr = MapPixelFormatToGenICam(parameters.PixelFormat);
                        _camera.MV_CC_SetEnumValueByString_NET("PixelFormat", genicamStr);
                    }
                }
                catch { }
            }

            if (needReverseWhileStopped)
            {
                ApplyReverseXYToCamera(parameters);
            }

            if (needRoiChange)
            {
                ApplyHardwareRoiWhileStopped(parameters, report);
            }
            else if (hasCurW && hasCurH)
            {
                report.RoiApplied = true;
                report.AppliedRoiWidth = (int)curW.nCurValue;
                report.AppliedRoiHeight = (int)curH.nCurValue;
                report.AppliedRoiOffsetX = (int)curOx.nCurValue;
                report.AppliedRoiOffsetY = (int)curOy.nCurValue;
            }
        }
        finally
        {
            if (wasGrabbing)
            {
                ResumeGrabbingAfterReconfig(parameters.TriggerMode == CameraTriggerMode.On);
            }
            else if (parameters.TriggerMode == CameraTriggerMode.On)
            {
                try { _camera.MV_CC_ClearImageBuffer_NET(); } catch { }
            }
        }
    }

    private void ApplyHardwareRoiWhileStopped(CameraParameters parameters, CameraParameterApplyReport report)
    {
        if (_camera == null) return;

        // Tắt CenterX/CenterY nếu camera có bật để OffsetX/OffsetY cho phép ghi
        TrySetBoolIfSupported("CenterX", false);
        TrySetBoolIfSupported("CenterY", false);

        var stWidthMax = new MyCamera.MVCC_INTVALUE_EX();
        var stHeightMax = new MyCamera.MVCC_INTVALUE_EX();
        _camera.MV_CC_GetIntValueEx_NET("WidthMax", ref stWidthMax);
        _camera.MV_CC_GetIntValueEx_NET("HeightMax", ref stHeightMax);

        if (stWidthMax.nCurValue > 0) _sensorMaxWidth = (int)stWidthMax.nCurValue;
        if (stHeightMax.nCurValue > 0) _sensorMaxHeight = (int)stHeightMax.nCurValue;

        long maxW = stWidthMax.nCurValue > 0 ? stWidthMax.nCurValue : (_sensorMaxWidth > 0 ? _sensorMaxWidth : 5472);
        long maxH = stHeightMax.nCurValue > 0 ? stHeightMax.nCurValue : (_sensorMaxHeight > 0 ? _sensorMaxHeight : 3648);

        // Bắt buộc đưa OffsetX/Y về 0 trước khi đọc min/max/inc của Width/Height
        _camera.MV_CC_SetIntValueEx_NET("OffsetX", 0);
        _camera.MV_CC_SetIntValueEx_NET("OffsetY", 0);

        if (parameters.EnableHardwareRoi && parameters.RoiWidth > 0 && parameters.RoiHeight > 0)
        {
            var stW = new MyCamera.MVCC_INTVALUE_EX();
            var stH = new MyCamera.MVCC_INTVALUE_EX();
            int retGetW = _camera.MV_CC_GetIntValueEx_NET("Width", ref stW);
            int retGetH = _camera.MV_CC_GetIntValueEx_NET("Height", ref stH);

            long wMin = (retGetW == MyCamera.MV_OK && stW.nMin > 0) ? stW.nMin : Math.Min(32, maxW);
            long wMax = (retGetW == MyCamera.MV_OK && stW.nMax >= wMin) ? stW.nMax : maxW;
            long wInc = (retGetW == MyCamera.MV_OK && stW.nInc > 0) ? stW.nInc : 4;

            long hMin = (retGetH == MyCamera.MV_OK && stH.nMin > 0) ? stH.nMin : Math.Min(32, maxH);
            long hMax = (retGetH == MyCamera.MV_OK && stH.nMax >= hMin) ? stH.nMax : maxH;
            long hInc = (retGetH == MyCamera.MV_OK && stH.nInc > 0) ? stH.nInc : 2;

            long targetW = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiWidth, wMin, wMax, wInc);
            long targetH = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiHeight, hMin, hMax, hInc);

            int retW = _camera.MV_CC_SetIntValueEx_NET("Width", targetW);
            int retH = _camera.MV_CC_SetIntValueEx_NET("Height", targetH);

            // Đọc OffsetX/Y SAU khi đã ghi Width/Height (lúc này nMax của Offset đã mở rộng)
            var stOx = new MyCamera.MVCC_INTVALUE_EX();
            var stOy = new MyCamera.MVCC_INTVALUE_EX();
            int retGetOx = _camera.MV_CC_GetIntValueEx_NET("OffsetX", ref stOx);
            int retGetOy = _camera.MV_CC_GetIntValueEx_NET("OffsetY", ref stOy);

            long oxMin = (retGetOx == MyCamera.MV_OK) ? stOx.nMin : 0;
            long oxMax = (retGetOx == MyCamera.MV_OK && stOx.nMax >= oxMin) ? stOx.nMax : Math.Max(0, maxW - targetW);
            long oxInc = (retGetOx == MyCamera.MV_OK && stOx.nInc > 0) ? stOx.nInc : 4;

            long oyMin = (retGetOy == MyCamera.MV_OK) ? stOy.nMin : 0;
            long oyMax = (retGetOy == MyCamera.MV_OK && stOy.nMax >= oyMin) ? stOy.nMax : Math.Max(0, maxH - targetH);
            long oyInc = (retGetOy == MyCamera.MV_OK && stOy.nInc > 0) ? stOy.nInc : 2;

            long targetOx = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetX, oxMin, oxMax, oxInc);
            long targetOy = CameraHardwareCapabilities.AlignIntToGenICamStep(parameters.RoiOffsetY, oyMin, oyMax, oyInc);

            int retOx = _camera.MV_CC_SetIntValueEx_NET("OffsetX", targetOx);
            int retOy = _camera.MV_CC_SetIntValueEx_NET("OffsetY", targetOy);

            // Đọc ngược giá trị thực tế sau khi camera áp dụng
            var actWSt = new MyCamera.MVCC_INTVALUE_EX();
            var actHSt = new MyCamera.MVCC_INTVALUE_EX();
            var actOxSt = new MyCamera.MVCC_INTVALUE_EX();
            var actOySt = new MyCamera.MVCC_INTVALUE_EX();
            int actW = _camera.MV_CC_GetIntValueEx_NET("Width", ref actWSt) == MyCamera.MV_OK ? (int)actWSt.nCurValue : (int)targetW;
            int actH = _camera.MV_CC_GetIntValueEx_NET("Height", ref actHSt) == MyCamera.MV_OK ? (int)actHSt.nCurValue : (int)targetH;
            int actOx = _camera.MV_CC_GetIntValueEx_NET("OffsetX", ref actOxSt) == MyCamera.MV_OK ? (int)actOxSt.nCurValue : (int)targetOx;
            int actOy = _camera.MV_CC_GetIntValueEx_NET("OffsetY", ref actOySt) == MyCamera.MV_OK ? (int)actOySt.nCurValue : (int)targetOy;

            lock (_lock)
            {
                _cachedCapabilities.SensorMaxWidth = (int)maxW;
                _cachedCapabilities.SensorMaxHeight = (int)maxH;
                _cachedCapabilities.RoiWidthMin = (int)wMin;
                _cachedCapabilities.RoiWidthInc = (int)wInc;
                _cachedCapabilities.RoiHeightMin = (int)hMin;
                _cachedCapabilities.RoiHeightInc = (int)hInc;
                _cachedCapabilities.RoiOffsetXInc = (int)oxInc;
                _cachedCapabilities.RoiOffsetYInc = (int)oyInc;
                _hasCapabilities = true;
            }

            report.AppliedRoiWidth = actW;
            report.AppliedRoiHeight = actH;
            report.AppliedRoiOffsetX = actOx;
            report.AppliedRoiOffsetY = actOy;

            bool anyError = retW != MyCamera.MV_OK || retH != MyCamera.MV_OK || retOx != MyCamera.MV_OK || retOy != MyCamera.MV_OK;
            bool requestedCrop = targetW < maxW || targetH < maxH || targetOx > 0 || targetOy > 0;
            bool actualFullSensor = actW >= maxW && actH >= maxH && actOx == 0 && actOy == 0;

            if (anyError || (requestedCrop && actualFullSensor))
            {
                report.RoiApplied = false;
                report.RoiMessage = $"Camera giữ {actW}×{actH} @ ({actOx},{actOy}) (W=0x{retW:X8}, H=0x{retH:X8}, X=0x{retOx:X8}, Y=0x{retOy:X8})";
            }
            else
            {
                report.RoiApplied = true;
                lock (_lock)
                {
                    _parameters.RoiWidth = actW;
                    _parameters.RoiHeight = actH;
                    _parameters.RoiOffsetX = actOx;
                    _parameters.RoiOffsetY = actOy;
                }

                if (actW != parameters.RoiWidth || actH != parameters.RoiHeight || actOx != parameters.RoiOffsetX || actOy != parameters.RoiOffsetY)
                {
                    report.RoiMessage = $"Đã căn ROI theo bước nhảy phần cứng (Inc W={wInc}, H={hInc}, X={oxInc}, Y={oyInc}): {actW}×{actH} @ ({actOx}, {actOy})";
                }
            }
        }
        else
        {
            var stW = new MyCamera.MVCC_INTVALUE_EX();
            var stH = new MyCamera.MVCC_INTVALUE_EX();
            long fullW = (_camera.MV_CC_GetIntValueEx_NET("Width", ref stW) == MyCamera.MV_OK && stW.nMax > 0) ? stW.nMax : maxW;
            long fullH = (_camera.MV_CC_GetIntValueEx_NET("Height", ref stH) == MyCamera.MV_OK && stH.nMax > 0) ? stH.nMax : maxH;

            int retW = _camera.MV_CC_SetIntValueEx_NET("Width", fullW);
            int retH = _camera.MV_CC_SetIntValueEx_NET("Height", fullH);

            report.AppliedRoiWidth = (int)fullW;
            report.AppliedRoiHeight = (int)fullH;
            report.AppliedRoiOffsetX = 0;
            report.AppliedRoiOffsetY = 0;
            report.RoiApplied = retW == MyCamera.MV_OK && retH == MyCamera.MV_OK;
            if (!report.RoiApplied)
            {
                report.RoiMessage = $"Không thể khôi phục Full Sensor (W=0x{retW:X8}, H=0x{retH:X8})";
            }
        }
    }

    private void TrySetBoolIfSupported(string featureName, bool value)
    {
        if (_camera == null) return;
        try
        {
            bool cur = false;
            if (_camera.MV_CC_GetBoolValue_NET(featureName, ref cur) == MyCamera.MV_OK && cur != value)
            {
                _camera.MV_CC_SetBoolValue_NET(featureName, value);
            }
        }
        catch { }
    }

    public override async Task<CameraParameters> ReadParametersAsync()
    {
        if (!_isOpened || _camera == null || !IsMvSdkAvailable())
        {
            return await base.ReadParametersAsync();
        }

        return await Task.Run(() =>
        {
            CameraParameters p;
            lock (_lock)
            {
                p = _parameters.Clone();
            }

            try
            {
                RefreshHardwareCapabilitiesInternal();

                // 1. Exposure Time & Auto
                var stExpAuto = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("ExposureAuto", ref stExpAuto) == MyCamera.MV_OK)
                {
                    p.AutoExposure = (stExpAuto.nCurValue != 0);
                }
                var stExp = new MyCamera.MVCC_FLOATVALUE();
                if (_camera.MV_CC_GetFloatValue_NET("ExposureTime", ref stExp) == MyCamera.MV_OK)
                {
                    p.ExposureTimeUs = stExp.fCurValue;
                }

                // 2. Gain & Auto Gain
                var stGainAuto = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("GainAuto", ref stGainAuto) == MyCamera.MV_OK)
                {
                    p.AutoGain = (stGainAuto.nCurValue != 0);
                }
                var stGain = new MyCamera.MVCC_FLOATVALUE();
                if (_camera.MV_CC_GetFloatValue_NET("Gain", ref stGain) == MyCamera.MV_OK)
                {
                    p.GainDb = stGain.fCurValue;
                }
                else
                {
                    var stPreamp = new MyCamera.MVCC_ENUMVALUE();
                    if (_camera.MV_CC_GetEnumValue_NET("PreampGain", ref stPreamp) == MyCamera.MV_OK)
                    {
                        var preampSteps = ReadPreampGainStepsInternal();
                        var matched = preampSteps.FirstOrDefault(s => s.EnumValue == stPreamp.nCurValue)
                                      ?? CameraHardwareCapabilities.BuildPreampGainStep(stPreamp.nCurValue, null);
                        if (matched != null)
                        {
                            p.GainDb = matched.GainDb;
                        }
                    }
                    else
                    {
                        var stGainRaw = new MyCamera.MVCC_INTVALUE_EX();
                        if (_camera.MV_CC_GetIntValueEx_NET("GainRaw", ref stGainRaw) == MyCamera.MV_OK)
                        {
                            p.GainDb = stGainRaw.nCurValue;
                        }
                    }
                }

                // 3. Gamma
                var stGamma = new MyCamera.MVCC_FLOATVALUE();
                if (_camera.MV_CC_GetFloatValue_NET("Gamma", ref stGamma) == MyCamera.MV_OK)
                {
                    p.Gamma = stGamma.fCurValue;
                }

                // 4. White Balance & BalanceRatio (Red / Blue)
                var stWb = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("BalanceWhiteAuto", ref stWb) == MyCamera.MV_OK)
                {
                    p.AutoWhiteBalance = (stWb.nCurValue != 0);
                }
                try
                {
                    _camera.MV_CC_SetEnumValueByString_NET("BalanceRatioSelector", "Red");
                    var stRed = new MyCamera.MVCC_INTVALUE_EX();
                    if (_camera.MV_CC_GetIntValueEx_NET("BalanceRatio", ref stRed) == MyCamera.MV_OK && stRed.nCurValue > 0)
                    {
                        p.RedGain = (float)stRed.nCurValue / 1024.0f;
                    }
                    else
                    {
                        var stRedF = new MyCamera.MVCC_FLOATVALUE();
                        if (_camera.MV_CC_GetFloatValue_NET("BalanceRatio", ref stRedF) == MyCamera.MV_OK)
                            p.RedGain = stRedF.fCurValue;
                    }

                    _camera.MV_CC_SetEnumValueByString_NET("BalanceRatioSelector", "Blue");
                    var stBlue = new MyCamera.MVCC_INTVALUE_EX();
                    if (_camera.MV_CC_GetIntValueEx_NET("BalanceRatio", ref stBlue) == MyCamera.MV_OK && stBlue.nCurValue > 0)
                    {
                        p.BlueGain = (float)stBlue.nCurValue / 1024.0f;
                    }
                    else
                    {
                        var stBlueF = new MyCamera.MVCC_FLOATVALUE();
                        if (_camera.MV_CC_GetFloatValue_NET("BalanceRatio", ref stBlueF) == MyCamera.MV_OK)
                            p.BlueGain = stBlueF.fCurValue;
                    }
                }
                catch { }

                // 4.1. Đọc Pixel Format hiện thời của Camera từ phần cứng
                try
                {
                    var stPix = new MyCamera.MVCC_ENUMVALUE();
                    if (_camera.MV_CC_GetEnumValue_NET("PixelFormat", ref stPix) == MyCamera.MV_OK)
                    {
                        string fmt = MapUintToPixelFormat((uint)stPix.nCurValue);
                        if (!string.IsNullOrWhiteSpace(fmt))
                        {
                            p.PixelFormat = fmt;
                        }
                    }
                }
                catch { }

                // 5. Trigger Mode & Source
                var stTrig = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("TriggerMode", ref stTrig) == MyCamera.MV_OK)
                {
                    p.TriggerMode = (stTrig.nCurValue == 1) ? CameraTriggerMode.On : CameraTriggerMode.Off;
                }
                var stTrigSrc = new MyCamera.MVCC_ENUMVALUE();
                if (_camera.MV_CC_GetEnumValue_NET("TriggerSource", ref stTrigSrc) == MyCamera.MV_OK)
                {
                    p.TriggerSource = stTrigSrc.nCurValue switch
                    {
                        0 => CameraTriggerSource.Line0,
                        1 => CameraTriggerSource.Line1,
                        2 => CameraTriggerSource.Line2,
                        7 => CameraTriggerSource.Software,
                        _ => CameraTriggerSource.Software
                    };
                }

                // 6. Reverse X / Y
                bool hwX = false;
                if (_camera.MV_CC_GetBoolValue_NET("ReverseX", ref hwX) == MyCamera.MV_OK)
                {
                    p.ReverseX = hwX;
                }
                bool hwY = false;
                if (_camera.MV_CC_GetBoolValue_NET("ReverseY", ref hwY) == MyCamera.MV_OK)
                {
                    p.ReverseY = hwY;
                }

                // 7. GigE Packet Size & Delay
                if (_deviceInfo.InterfaceType == CameraInterfaceType.GigE)
                {
                    var stPktSize = new MyCamera.MVCC_INTVALUE_EX();
                    if (_camera.MV_CC_GetIntValueEx_NET("GevSCPSPacketSize", ref stPktSize) == MyCamera.MV_OK)
                    {
                        p.PacketSize = (int)stPktSize.nCurValue;
                    }
                    var stPktDelay = new MyCamera.MVCC_INTVALUE_EX();
                    if (_camera.MV_CC_GetIntValueEx_NET("GevSCPD", ref stPktDelay) == MyCamera.MV_OK)
                    {
                        p.PacketDelay = (int)stPktDelay.nCurValue;
                    }
                }

                // 8. ROI (Width, Height, OffsetX, OffsetY)
                var stW = new MyCamera.MVCC_INTVALUE_EX();
                var stH = new MyCamera.MVCC_INTVALUE_EX();
                var stOx = new MyCamera.MVCC_INTVALUE_EX();
                var stOy = new MyCamera.MVCC_INTVALUE_EX();
                var stWmax = new MyCamera.MVCC_INTVALUE_EX();
                var stHmax = new MyCamera.MVCC_INTVALUE_EX();
                _camera.MV_CC_GetIntValueEx_NET("Width", ref stW);
                _camera.MV_CC_GetIntValueEx_NET("Height", ref stH);
                _camera.MV_CC_GetIntValueEx_NET("OffsetX", ref stOx);
                _camera.MV_CC_GetIntValueEx_NET("OffsetY", ref stOy);
                _camera.MV_CC_GetIntValueEx_NET("WidthMax", ref stWmax);
                _camera.MV_CC_GetIntValueEx_NET("HeightMax", ref stHmax);

                if (stWmax.nCurValue > 0 && stHmax.nCurValue > 0)
                {
                    _sensorMaxWidth = (int)stWmax.nCurValue;
                    _sensorMaxHeight = (int)stHmax.nCurValue;
                    bool isCropped = (stW.nCurValue < stWmax.nCurValue || stH.nCurValue < stHmax.nCurValue || stOx.nCurValue > 0 || stOy.nCurValue > 0);
                    p.EnableHardwareRoi = isCropped;
                    p.RoiWidth = (int)stW.nCurValue;
                    p.RoiHeight = (int)stH.nCurValue;
                    p.RoiOffsetX = (int)stOx.nCurValue;
                    p.RoiOffsetY = (int)stOy.nCurValue;
                }

                lock (_lock)
                {
                    _hardwareReverseXApplied = p.ReverseX;
                    _hardwareReverseYApplied = p.ReverseY;
                    _parameters = p.Clone();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HikCameraDriver] ReadParameters exception: {ex.Message}");
            }

            return p;
        });
    }
}
