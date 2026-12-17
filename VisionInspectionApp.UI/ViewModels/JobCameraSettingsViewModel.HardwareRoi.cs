using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class JobCameraSettingsViewModel
{
    private const int DefaultSensorWidth = 5472;
    private const int DefaultSensorHeight = 3648;
    private const int MinHardwareRoiSize = 32;

    private static readonly SolidColorBrush HardwareRoiStrokeBrush = CreateFrozenBrush(Color.FromRgb(255, 215, 0));
    private static readonly SolidColorBrush HardwareRoiFillBrush = CreateFrozenBrush(Color.FromArgb(18, 255, 215, 0));
    private static readonly SolidColorBrush HardwareRoiOutsideMaskBrush = CreateFrozenBrush(Color.FromArgb(120, 0, 0, 0));
    private static readonly SolidColorBrush HardwareRoiLabelForegroundBrush = CreateFrozenBrush(Color.FromRgb(255, 215, 0));
    private static readonly SolidColorBrush HardwareRoiLabelBackgroundBrush = CreateFrozenBrush(Color.FromArgb(216, 18, 22, 32));

    private static readonly SolidColorBrush StatusEditingBgBrush = CreateFrozenBrush(Color.FromArgb(38, 33, 150, 243));
    private static readonly SolidColorBrush StatusEditingBorderBrush = CreateFrozenBrush(Color.FromRgb(33, 150, 243));
    private static readonly SolidColorBrush StatusEditingFgBrush = CreateFrozenBrush(Color.FromRgb(100, 181, 246));

    private static readonly SolidColorBrush StatusAppliedBgBrush = CreateFrozenBrush(Color.FromArgb(38, 255, 152, 0));
    private static readonly SolidColorBrush StatusAppliedBorderBrush = CreateFrozenBrush(Color.FromRgb(255, 152, 0));
    private static readonly SolidColorBrush StatusAppliedFgBrush = CreateFrozenBrush(Color.FromRgb(255, 183, 77));

    private static readonly SolidColorBrush StatusDisabledBgBrush = CreateFrozenBrush(Color.FromArgb(24, 158, 158, 158));
    private static readonly SolidColorBrush StatusDisabledBorderBrush = CreateFrozenBrush(Color.FromRgb(117, 117, 117));
    private static readonly SolidColorBrush StatusDisabledFgBrush = CreateFrozenBrush(Color.FromRgb(176, 176, 176));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private int _sensorMaxWidth = DefaultSensorWidth;
    private int _sensorMaxHeight = DefaultSensorHeight;
    private int _roiWidthMin = MinHardwareRoiSize;
    private int _roiWidthStep = 4;
    private int _roiHeightMin = MinHardwareRoiSize;
    private int _roiHeightStep = 2;
    private int _roiOffsetXStep = 4;
    private int _roiOffsetYStep = 2;
    private bool _hasAuthoritativeSensorMaxSize;
    private bool _isHardwareRoiAppliedToCamera;
    private bool _isApplyingHardwareRoiTransition;
    private bool _isUpdatingFromRoiDrag;
    private bool _isInternalRoiSync;

    public ObservableCollection<OverlayItem> OverlayItems { get; } = new();

    public IAsyncRelayCommand SwitchToFullSensorForRoiEditCommand { get; private set; } = null!;
    public IAsyncRelayCommand ApplyHardwareRoiCommand { get; private set; } = null!;
    public IAsyncRelayCommand SetFullSensorRoiCommand { get; private set; } = null!;
    public IRelayCommand CenterRoiCommand { get; private set; } = null!;
    public IRelayCommand<RoiSelection> RoiEditedCommand { get; private set; } = null!;
    public IRelayCommand<object> RoiSelectedCommand { get; private set; } = null!;

    public int SensorMaxWidth
    {
        get => _sensorMaxWidth;
        private set
        {
            int normalized = Math.Max(MinHardwareRoiSize, value);
            if (SetProperty(ref _sensorMaxWidth, normalized))
            {
                OnPropertyChanged(nameof(MaxRoiOffsetX));
                OnPropertyChanged(nameof(HardwareRoiModeSummaryText));
                OnPropertyChanged(nameof(HardwareRoiPreviewBannerText));
            }
        }
    }

    public int SensorMaxHeight
    {
        get => _sensorMaxHeight;
        private set
        {
            int normalized = Math.Max(MinHardwareRoiSize, value);
            if (SetProperty(ref _sensorMaxHeight, normalized))
            {
                OnPropertyChanged(nameof(MaxRoiOffsetY));
                OnPropertyChanged(nameof(HardwareRoiModeSummaryText));
                OnPropertyChanged(nameof(HardwareRoiPreviewBannerText));
            }
        }
    }

    public int RoiWidthMin
    {
        get => _roiWidthMin;
        private set
        {
            int normalized = Math.Clamp(value, 1, Math.Max(1, SensorMaxWidth));
            if (SetProperty(ref _roiWidthMin, normalized))
            {
                OnPropertyChanged(nameof(MaxRoiOffsetX));
            }
        }
    }

    public int RoiWidthStep
    {
        get => _roiWidthStep;
        private set => SetProperty(ref _roiWidthStep, Math.Max(1, value));
    }

    public int RoiHeightMin
    {
        get => _roiHeightMin;
        private set
        {
            int normalized = Math.Clamp(value, 1, Math.Max(1, SensorMaxHeight));
            if (SetProperty(ref _roiHeightMin, normalized))
            {
                OnPropertyChanged(nameof(MaxRoiOffsetY));
            }
        }
    }

    public int RoiHeightStep
    {
        get => _roiHeightStep;
        private set => SetProperty(ref _roiHeightStep, Math.Max(1, value));
    }

    public int RoiOffsetXStep
    {
        get => _roiOffsetXStep;
        private set => SetProperty(ref _roiOffsetXStep, Math.Max(1, value));
    }

    public int RoiOffsetYStep
    {
        get => _roiOffsetYStep;
        private set => SetProperty(ref _roiOffsetYStep, Math.Max(1, value));
    }

    public int MaxRoiOffsetX => Math.Max(0, SensorMaxWidth - Math.Min(RoiWidthMin, SensorMaxWidth));
    public int MaxRoiOffsetY => Math.Max(0, SensorMaxHeight - Math.Min(RoiHeightMin, SensorMaxHeight));

    /// <summary>
    /// True khi cấu hình Hardware ROI đã được áp dụng xuống phần cứng camera (ảnh preview đang là ảnh đã cắt ROI).
    /// Khi đó khung ROI trên preview bị ẩn và các điều khiển chỉnh ROI bị khóa; muốn chỉnh lại phải về Full Size trước.
    /// </summary>
    public bool IsHardwareRoiAppliedToCamera
    {
        get => _isHardwareRoiAppliedToCamera;
        private set
        {
            if (SetProperty(ref _isHardwareRoiAppliedToCamera, value))
            {
                NotifyHardwareRoiStateProperties();
            }
        }
    }

    public bool IsCameraAtFullSensor => !IsHardwareRoiAppliedToCamera;
    public bool CanEditRoiOnPreview => EnableHardwareRoi && !IsHardwareRoiAppliedToCamera;
    public bool ShowHardwareRoiPreviewBanner => IsIndustrialCamera && EnableHardwareRoi;

    public string HardwareRoiModeSummaryText
    {
        get
        {
            if (!EnableHardwareRoi)
            {
                return $"Camera đang chạy Full Sensor ({SensorMaxWidth} × {SensorMaxHeight}). Tích 'Kích hoạt Hardware ROI' để vẽ hoặc kéo khung cắt trực quan trên ảnh gốc.";
            }

            if (IsHardwareRoiAppliedToCamera)
            {
                return $"Camera đang xuất ảnh đã cắt ROI ({RoiWidth} × {RoiHeight} tại {RoiOffsetX}, {RoiOffsetY}). Bấm 'Về Full Size Để Chỉnh ROI' nếu muốn thay đổi vùng cắt.";
            }

            return $"Đang căn ROI trên Full Sensor ({SensorMaxWidth} × {SensorMaxHeight}): kéo khung vàng hoặc Ctrl + Kéo để vẽ lại, rồi bấm 'Áp Dụng ROI Xuống Camera'.";
        }
    }

    public string HardwareRoiPreviewBannerText
    {
        get
        {
            if (IsHardwareRoiAppliedToCamera)
            {
                return $"✂️ Đang xuất Hardware ROI: {RoiWidth} × {RoiHeight} @ ({RoiOffsetX}, {RoiOffsetY}) — Về Full Size để chỉnh lại ROI";
            }

            return $"📐 Đang chỉnh ROI trên Full Size ({SensorMaxWidth} × {SensorMaxHeight}) • ROI: {RoiWidth} × {RoiHeight} @ ({RoiOffsetX}, {RoiOffsetY}) • Kéo khung vàng hoặc Ctrl+Kéo";
        }
    }

    public Brush HardwareRoiStatusBackgroundBrush => !EnableHardwareRoi
        ? StatusDisabledBgBrush
        : (IsHardwareRoiAppliedToCamera ? StatusAppliedBgBrush : StatusEditingBgBrush);

    public Brush HardwareRoiStatusBorderBrush => !EnableHardwareRoi
        ? StatusDisabledBorderBrush
        : (IsHardwareRoiAppliedToCamera ? StatusAppliedBorderBrush : StatusEditingBorderBrush);

    public Brush HardwareRoiStatusForegroundBrush => !EnableHardwareRoi
        ? StatusDisabledFgBrush
        : (IsHardwareRoiAppliedToCamera ? StatusAppliedFgBrush : StatusEditingFgBrush);

    public bool EnableHardwareRoi
    {
        get => _cameraParams.EnableHardwareRoi;
        set
        {
            if (_cameraParams.EnableHardwareRoi == value)
            {
                return;
            }

            if (value)
            {
                _cameraParams.EnableHardwareRoi = true;
                IsHardwareRoiAppliedToCamera = false;
                TryUpdateSensorMaxSizeFromDriver();

                bool isCurrentlyFullFrame = _cameraParams.RoiOffsetX <= 0
                    && _cameraParams.RoiOffsetY <= 0
                    && _cameraParams.RoiWidth >= SensorMaxWidth
                    && _cameraParams.RoiHeight >= SensorMaxHeight;

                if (isCurrentlyFullFrame || _cameraParams.RoiWidth <= 0 || _cameraParams.RoiHeight <= 0)
                {
                    InitializeDefaultCenteredDraftRoi();
                }
                else
                {
                    ClampAndAlignRoiToSensorBounds();
                }

                OnPropertyChanged();
                NotifyHardwareRoiStateProperties();
                RefreshOverlayItems();
                StatusMessage = $"📐 Bật chế độ chọn Hardware ROI trên ảnh Full Size ({SensorMaxWidth}×{SensorMaxHeight}). Kéo khung vàng rồi bấm 'Áp Dụng ROI Xuống Camera'.";
            }
            else
            {
                bool wasApplied = IsHardwareRoiAppliedToCamera;
                _cameraParams.EnableHardwareRoi = false;
                IsHardwareRoiAppliedToCamera = false;
                OnPropertyChanged();
                NotifyHardwareRoiStateProperties();
                RefreshOverlayItems();

                if (wasApplied)
                {
                    _ = ApplyFullSensorHardwareAsync(captureIfStandby: true);
                }
                else
                {
                    StatusMessage = $"Đã tắt Hardware ROI. Camera giữ nguyên Full Sensor ({SensorMaxWidth}×{SensorMaxHeight}).";
                }
            }
        }
    }

    public int RoiOffsetX
    {
        get => _cameraParams.RoiOffsetX;
        set
        {
            if (!CanEditRoiOnPreview && !_isInternalRoiSync)
            {
                OnPropertyChanged();
                return;
            }

            int maxW = SensorMaxWidth;
            int minW = Math.Min(RoiWidthMin, maxW);
            int curW = Math.Clamp(_cameraParams.RoiWidth, minW, maxW);
            int maxOx = Math.Max(0, maxW - curW);
            int clamped = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(Math.Max(0, value), 0, maxOx, RoiOffsetXStep);

            if (_cameraParams.RoiOffsetX != clamped)
            {
                _cameraParams.RoiOffsetX = clamped;
                OnPropertyChanged();
                if (!_isUpdatingFromRoiDrag && !_isInternalRoiSync)
                {
                    NotifyHardwareRoiTextProperties();
                    RefreshOverlayItems();
                }
            }
        }
    }

    public int RoiOffsetY
    {
        get => _cameraParams.RoiOffsetY;
        set
        {
            if (!CanEditRoiOnPreview && !_isInternalRoiSync)
            {
                OnPropertyChanged();
                return;
            }

            int maxH = SensorMaxHeight;
            int minH = Math.Min(RoiHeightMin, maxH);
            int curH = Math.Clamp(_cameraParams.RoiHeight, minH, maxH);
            int maxOy = Math.Max(0, maxH - curH);
            int clamped = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(Math.Max(0, value), 0, maxOy, RoiOffsetYStep);

            if (_cameraParams.RoiOffsetY != clamped)
            {
                _cameraParams.RoiOffsetY = clamped;
                OnPropertyChanged();
                if (!_isUpdatingFromRoiDrag && !_isInternalRoiSync)
                {
                    NotifyHardwareRoiTextProperties();
                    RefreshOverlayItems();
                }
            }
        }
    }

    public int RoiWidth
    {
        get => _cameraParams.RoiWidth;
        set
        {
            if (!CanEditRoiOnPreview && !_isInternalRoiSync)
            {
                OnPropertyChanged();
                return;
            }

            int maxW = SensorMaxWidth;
            int minW = Math.Min(RoiWidthMin, maxW);
            int clamped = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(value, minW, maxW, RoiWidthStep);
            int maxOx = Math.Max(0, maxW - clamped);
            int newOx = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(_cameraParams.RoiOffsetX, 0, maxOx, RoiOffsetXStep);

            bool widthChanged = _cameraParams.RoiWidth != clamped;
            bool offsetChanged = _cameraParams.RoiOffsetX != newOx;
            if (widthChanged || offsetChanged)
            {
                _cameraParams.RoiWidth = clamped;
                _cameraParams.RoiOffsetX = Math.Max(0, newOx);
                if (widthChanged) OnPropertyChanged();
                if (offsetChanged) OnPropertyChanged(nameof(RoiOffsetX));
                if (!_isUpdatingFromRoiDrag && !_isInternalRoiSync)
                {
                    NotifyHardwareRoiTextProperties();
                    RefreshOverlayItems();
                }
            }
        }
    }

    public int RoiHeight
    {
        get => _cameraParams.RoiHeight;
        set
        {
            if (!CanEditRoiOnPreview && !_isInternalRoiSync)
            {
                OnPropertyChanged();
                return;
            }

            int maxH = SensorMaxHeight;
            int minH = Math.Min(RoiHeightMin, maxH);
            int clamped = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(value, minH, maxH, RoiHeightStep);
            int maxOy = Math.Max(0, maxH - clamped);
            int newOy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(_cameraParams.RoiOffsetY, 0, maxOy, RoiOffsetYStep);

            bool heightChanged = _cameraParams.RoiHeight != clamped;
            bool offsetChanged = _cameraParams.RoiOffsetY != newOy;
            if (heightChanged || offsetChanged)
            {
                _cameraParams.RoiHeight = clamped;
                _cameraParams.RoiOffsetY = Math.Max(0, newOy);
                if (heightChanged) OnPropertyChanged();
                if (offsetChanged) OnPropertyChanged(nameof(RoiOffsetY));
                if (!_isUpdatingFromRoiDrag && !_isInternalRoiSync)
                {
                    NotifyHardwareRoiTextProperties();
                    RefreshOverlayItems();
                }
            }
        }
    }

    private void InitializeHardwareRoiCommandsAndState()
    {
        SwitchToFullSensorForRoiEditCommand = new AsyncRelayCommand(SwitchToFullSensorForRoiEditAsync);
        ApplyHardwareRoiCommand = new AsyncRelayCommand(ApplyHardwareRoiAsync);
        SetFullSensorRoiCommand = new AsyncRelayCommand(SetFullSensorRoiAsync);
        CenterRoiCommand = new RelayCommand(CenterRoi);
        RoiEditedCommand = new RelayCommand<RoiSelection>(OnRoiEdited);
        RoiSelectedCommand = new RelayCommand<object>(OnRoiSelected);

        _isHardwareRoiAppliedToCamera = _cameraParams.EnableHardwareRoi;
        TryUpdateSensorMaxSizeFromDriver();
        if (!_isHardwareRoiAppliedToCamera && _cameraParams.EnableHardwareRoi)
        {
            ClampAndAlignRoiToSensorBounds();
        }
    }

    private void SetIsHardwareRoiAppliedToCamera(bool applied)
    {
        IsHardwareRoiAppliedToCamera = applied;
    }

    private void NotifyHardwareRoiStateProperties()
    {
        OnPropertyChanged(nameof(IsCameraAtFullSensor));
        OnPropertyChanged(nameof(CanEditRoiOnPreview));
        OnPropertyChanged(nameof(ShowHardwareRoiPreviewBanner));
        OnPropertyChanged(nameof(HardwareRoiStatusBackgroundBrush));
        OnPropertyChanged(nameof(HardwareRoiStatusBorderBrush));
        OnPropertyChanged(nameof(HardwareRoiStatusForegroundBrush));
        NotifyHardwareRoiTextProperties();
    }

    private void NotifyHardwareRoiTextProperties()
    {
        OnPropertyChanged(nameof(HardwareRoiModeSummaryText));
        OnPropertyChanged(nameof(HardwareRoiPreviewBannerText));
    }

    private CameraParameters BuildEffectiveParametersForCamera(bool forceApplyConfiguredRoi = false)
    {
        var effective = _cameraParams.Clone();
        if (!forceApplyConfiguredRoi && !IsHardwareRoiAppliedToCamera)
        {
            effective.EnableHardwareRoi = false;
        }
        return effective;
    }

    private bool TryUpdateSensorMaxSizeFromDriver()
    {
        if (SyncHardwareCapabilitiesFromDriver())
        {
            return true;
        }

        if (_cameraService.TryGetSensorMaxSize(out int w, out int h) && w > 0 && h > 0)
        {
            _hasAuthoritativeSensorMaxSize = true;
            bool changed = SensorMaxWidth != w || SensorMaxHeight != h;
            SensorMaxWidth = w;
            SensorMaxHeight = h;
            if (changed && !IsHardwareRoiAppliedToCamera)
            {
                ClampAndAlignRoiToSensorBounds();
            }
            return true;
        }

        return false;
    }

    private bool SyncHardwareCapabilitiesFromDriver()
    {
        if (!_cameraService.TryGetHardwareCapabilities(out var caps))
        {
            return false;
        }

        bool sizeChanged = false;
        if (caps.SensorMaxWidth > 0 && caps.SensorMaxHeight > 0)
        {
            _hasAuthoritativeSensorMaxSize = true;
            sizeChanged = SensorMaxWidth != caps.SensorMaxWidth || SensorMaxHeight != caps.SensorMaxHeight;
            SensorMaxWidth = caps.SensorMaxWidth;
            SensorMaxHeight = caps.SensorMaxHeight;
        }

        int newWMin = Math.Clamp(caps.RoiWidthMin, 1, Math.Max(1, SensorMaxWidth));
        int newHMin = Math.Clamp(caps.RoiHeightMin, 1, Math.Max(1, SensorMaxHeight));
        int newWStep = Math.Max(1, caps.RoiWidthInc);
        int newHStep = Math.Max(1, caps.RoiHeightInc);
        int newOxStep = Math.Max(1, caps.RoiOffsetXInc);
        int newOyStep = Math.Max(1, caps.RoiOffsetYInc);

        bool stepChanged = _roiWidthMin != newWMin || _roiWidthStep != newWStep ||
                           _roiHeightMin != newHMin || _roiHeightStep != newHStep ||
                           _roiOffsetXStep != newOxStep || _roiOffsetYStep != newOyStep;

        RoiWidthMin = newWMin;
        RoiWidthStep = newWStep;
        RoiHeightMin = newHMin;
        RoiHeightStep = newHStep;
        RoiOffsetXStep = newOxStep;
        RoiOffsetYStep = newOyStep;

        if (caps.UsesPreampGain && caps.PreampGainSteps.Count > 0)
        {
            bool stepsChanged = PreampGainSteps.Count != caps.PreampGainSteps.Count ||
                                PreampGainSteps.Where((s, idx) => s.EnumValue != caps.PreampGainSteps[idx].EnumValue).Any();
            if (stepsChanged)
            {
                _isSyncingGainStep = true;
                try
                {
                    PreampGainSteps.Clear();
                    foreach (var step in caps.PreampGainSteps)
                    {
                        PreampGainSteps.Add(step.Clone());
                    }
                }
                finally
                {
                    _isSyncingGainStep = false;
                }
            }

            UsesPreampGain = true;
            GainMinDb = caps.GainMinDb;
            GainMaxDb = caps.GainMaxDb;
            string stepList = string.Join(", ", caps.PreampGainSteps.Select(s => $"{s.Multiplier.ToString("0.##", CultureInfo.InvariantCulture)}x"));
            GainRangeHintText = $"PreampGain phần cứng ({caps.GainMinDb:F2} – {caps.GainMaxDb:F2} dB): {stepList}";
            SyncSelectedPreampGainStepFromGainDb(_cameraParams.GainDb);
        }
        else
        {
            UsesPreampGain = false;
            if (PreampGainSteps.Count > 0)
            {
                _isSyncingGainStep = true;
                try
                {
                    PreampGainSteps.Clear();
                    SelectedPreampGainStep = null;
                }
                finally
                {
                    _isSyncingGainStep = false;
                }
            }

            if (caps.HasGainRange && caps.GainMaxDb >= caps.GainMinDb)
            {
                GainMinDb = caps.GainMinDb;
                GainMaxDb = caps.GainMaxDb;
                GainRangeHintText = $"Dải phần cứng: {caps.GainMinDb:F2} – {caps.GainMaxDb:F2} dB";
            }
            else
            {
                GainRangeHintText = string.Empty;
            }
        }

        if (caps.IsSoftwareGammaFallback)
        {
            GammaMin = caps.HasGammaRange && caps.GammaMax > caps.GammaMin ? caps.GammaMin : 0.1f;
            GammaMax = caps.HasGammaRange && caps.GammaMax > caps.GammaMin ? caps.GammaMax : 4.0f;
            string pf = string.IsNullOrWhiteSpace(caps.ActivePixelFormat) ? "Bayer" : caps.ActivePixelFormat;
            GammaRangeHintText = caps.IsGammaLockedByBayerPixelFormat
                ? $"ℹ️ Đang áp Gamma phần mềm (LUT 256) do {pf} khóa Gamma ISP; đổi sang RGB 8 / BGR 8 / Mono 8 để dùng Gamma phần cứng."
                : "ℹ️ Đang áp Gamma phần mềm (LUT 256) do camera không hỗ trợ Gamma phần cứng.";
        }
        else if (!caps.IsGammaSupported)
        {
            GammaRangeHintText = "⚠️ Camera không hỗ trợ Gamma phần cứng";
        }
        else if (caps.HasGammaRange && caps.GammaMax > caps.GammaMin)
        {
            GammaMin = caps.GammaMin;
            GammaMax = caps.GammaMax;
            GammaRangeHintText = $"✅ Gamma phần cứng ({caps.GammaMin:F2} – {caps.GammaMax:F2})";
        }
        else
        {
            GammaRangeHintText = string.Empty;
        }

        if ((sizeChanged || stepChanged) && !IsHardwareRoiAppliedToCamera)
        {
            ClampAndAlignRoiToSensorBounds();
        }

        return true;
    }

    private bool UpdateSensorMaxSizeFromObservedFrame(int frameW, int frameH)
    {
        if (_hasAuthoritativeSensorMaxSize || _isApplyingHardwareRoiTransition || IsHardwareRoiAppliedToCamera)
        {
            return false;
        }

        if (frameW <= 0 || frameH <= 0)
        {
            return false;
        }

        if (SensorMaxWidth == frameW && SensorMaxHeight == frameH)
        {
            return false;
        }

        SensorMaxWidth = frameW;
        SensorMaxHeight = frameH;
        if (EnableHardwareRoi)
        {
            bool exceedsBounds = _cameraParams.RoiOffsetX + _cameraParams.RoiWidth > frameW
                              || _cameraParams.RoiOffsetY + _cameraParams.RoiHeight > frameH;
            if (exceedsBounds)
            {
                if (_cameraParams.RoiOffsetX == 0 && _cameraParams.RoiOffsetY == 0
                    && _cameraParams.RoiWidth >= frameW && _cameraParams.RoiHeight >= frameH)
                {
                    InitializeDefaultCenteredDraftRoi();
                }
                else
                {
                    ClampAndAlignRoiToSensorBounds();
                }
            }
        }
        return true;
    }

    private void InitializeDefaultCenteredDraftRoi()
    {
        int maxW = SensorMaxWidth;
        int maxH = SensorMaxHeight;
        int minW = Math.Min(RoiWidthMin, maxW);
        int minH = Math.Min(RoiHeightMin, maxH);

        int w = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((long)Math.Round(maxW * 0.6), minW, maxW, RoiWidthStep);
        int h = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((long)Math.Round(maxH * 0.6), minH, maxH, RoiHeightStep);

        int ox = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((maxW - w) / 2, 0, Math.Max(0, maxW - w), RoiOffsetXStep);
        int oy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((maxH - h) / 2, 0, Math.Max(0, maxH - h), RoiOffsetYStep);

        SetRoiFieldsInternal(ox, oy, w, h);
    }

    private void ClampAndAlignRoiToSensorBounds()
    {
        int maxW = SensorMaxWidth;
        int maxH = SensorMaxHeight;
        int minW = Math.Min(RoiWidthMin, maxW);
        int minH = Math.Min(RoiHeightMin, maxH);

        int rawW = _cameraParams.RoiWidth > 0 ? _cameraParams.RoiWidth : maxW;
        int rawH = _cameraParams.RoiHeight > 0 ? _cameraParams.RoiHeight : maxH;
        int w = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(rawW, minW, maxW, RoiWidthStep);
        int h = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(rawH, minH, maxH, RoiHeightStep);

        int ox = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(Math.Max(0, _cameraParams.RoiOffsetX), 0, Math.Max(0, maxW - w), RoiOffsetXStep);
        int oy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(Math.Max(0, _cameraParams.RoiOffsetY), 0, Math.Max(0, maxH - h), RoiOffsetYStep);

        SetRoiFieldsInternal(ox, oy, w, h);
    }

    private void SetRoiFieldsInternal(int ox, int oy, int w, int h)
    {
        _isInternalRoiSync = true;
        try
        {
            _cameraParams.RoiOffsetX = ox;
            _cameraParams.RoiOffsetY = oy;
            _cameraParams.RoiWidth = w;
            _cameraParams.RoiHeight = h;

            OnPropertyChanged(nameof(RoiOffsetX));
            OnPropertyChanged(nameof(RoiOffsetY));
            OnPropertyChanged(nameof(RoiWidth));
            OnPropertyChanged(nameof(RoiHeight));
            NotifyHardwareRoiTextProperties();
        }
        finally
        {
            _isInternalRoiSync = false;
        }
    }

    private static int AlignDown(int value, int step, int minValue)
    {
        if (step <= 1) return Math.Max(minValue, value);
        int aligned = (value / step) * step;
        return Math.Max(minValue, aligned);
    }

    private void ApplyRoiFromPreviewRect(Roi roi, string actionLabel)
    {
        if (!CanEditRoiOnPreview)
        {
            if (IsHardwareRoiAppliedToCamera)
            {
                StatusMessage = "⚠️ Camera đang xuất ảnh đã cắt ROI. Bấm 'Về Full Size Để Chỉnh ROI' trước khi kéo chọn lại ROI.";
            }
            return;
        }

        _isUpdatingFromRoiDrag = true;
        try
        {
            int maxW = SensorMaxWidth;
            int maxH = SensorMaxHeight;
            int minW = Math.Min(RoiWidthMin, maxW);
            int minH = Math.Min(RoiHeightMin, maxH);

            int ox = Math.Max(0, (int)Math.Round((double)roi.X));
            int oy = Math.Max(0, (int)Math.Round((double)roi.Y));
            int w = Math.Max(minW, (int)Math.Round((double)roi.Width));
            int h = Math.Max(minH, (int)Math.Round((double)roi.Height));

            w = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(w, minW, maxW, RoiWidthStep);
            h = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(h, minH, maxH, RoiHeightStep);
            ox = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(ox, 0, Math.Max(0, maxW - w), RoiOffsetXStep);
            oy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep(oy, 0, Math.Max(0, maxH - h), RoiOffsetYStep);

            SetRoiFieldsInternal(ox, oy, w, h);
            RefreshOverlayItems();
            StatusMessage = $"📐 {actionLabel}: {RoiWidth}×{RoiHeight} tại ({RoiOffsetX}, {RoiOffsetY}) trên Full Size ({SensorMaxWidth}×{SensorMaxHeight}). Bấm 'Áp Dụng ROI Xuống Camera' để áp dụng.";
        }
        finally
        {
            _isUpdatingFromRoiDrag = false;
        }
    }

    private void OnRoiEdited(RoiSelection? sel)
    {
        if (sel?.Roi == null) return;
        ApplyRoiFromPreviewRect(sel.Roi, "Đã chỉnh ROI");
    }

    private void OnRoiSelected(object? arg)
    {
        Roi? roi = arg switch
        {
            RoiSelection sel => sel.Roi,
            Roi directRoi => directRoi,
            _ => null
        };

        if (roi == null) return;
        ApplyRoiFromPreviewRect(roi, "Đã vẽ ROI mới");
    }

    public void RefreshOverlayItems()
    {
        OverlayItems.Clear();
        if (!CanEditRoiOnPreview)
        {
            return;
        }

        int fullW = Math.Max(RoiWidthMin, SensorMaxWidth);
        int fullH = Math.Max(RoiHeightMin, SensorMaxHeight);
        int minW = Math.Min(RoiWidthMin, fullW);
        int minH = Math.Min(RoiHeightMin, fullH);

        int w = Math.Clamp(RoiWidth, minW, fullW);
        int h = Math.Clamp(RoiHeight, minH, fullH);
        int ox = Math.Clamp(RoiOffsetX, 0, Math.Max(0, fullW - w));
        int oy = Math.Clamp(RoiOffsetY, 0, Math.Max(0, fullH - h));

        var outerRect = new RectangleGeometry(new Rect(0, 0, fullW, fullH));
        var innerRect = new RectangleGeometry(new Rect(ox, oy, w, h));
        var outsideMaskGeometry = new CombinedGeometry(GeometryCombineMode.Exclude, outerRect, innerRect);
        outsideMaskGeometry.Freeze();

        OverlayItems.Add(new OverlayMaskRegionItem
        {
            Geometry = outsideMaskGeometry,
            Fill = HardwareRoiOutsideMaskBrush,
            Stroke = Brushes.Transparent,
            StrokeThickness = 0
        });

        OverlayItems.Add(new OverlayRectItem
        {
            Label = "CamROI",
            X = ox,
            Y = oy,
            Width = w,
            Height = h,
            Stroke = HardwareRoiStrokeBrush,
            StrokeThickness = 2.5,
            Fill = HardwareRoiFillBrush,
            AllowRotation = false,
            AllowInteriorMove = true
        });

        double labelX = ox + 6;
        double labelY = oy >= 44 ? oy - 34 : oy + 10;
        OverlayItems.Add(new OverlayTextItem
        {
            Text = $"ROI: {w} × {h} @ ({ox}, {oy})  |  Full: {fullW} × {fullH}",
            X = labelX,
            Y = labelY,
            Foreground = HardwareRoiLabelForegroundBrush,
            Background = HardwareRoiLabelBackgroundBrush,
            Stroke = HardwareRoiStrokeBrush,
            StrokeThickness = 1.0
        });
    }

    public async Task SwitchToFullSensorForRoiEditAsync()
    {
        _isApplyingHardwareRoiTransition = true;
        try
        {
            _debounceTimer.Stop();
            _cameraParams.EnableHardwareRoi = true;
            OnPropertyChanged(nameof(EnableHardwareRoi));
            IsHardwareRoiAppliedToCamera = false;

            await ApplyCameraParametersAsync();
            TryUpdateSensorMaxSizeFromDriver();
            ClampAndAlignRoiToSensorBounds();

            bool canAutoCaptureStandby = IsCameraRunning
                                      && !IsLiveViewing
                                      && (!TriggerModeOn || SelectedTriggerSource == CameraTriggerSource.Software);

            if (canAutoCaptureStandby)
            {
                await CaptureSnapshotToPreviewAsync(updateStatusOnSuccess: false);
            }
            else if (IsCameraRunning && !IsLiveViewing && LiveImage is BitmapSource bmp)
            {
                bmp.TryGetSourcePixelSize(out int curW, out int curH);
                if (curW < SensorMaxWidth || curH < SensorMaxHeight)
                {
                    LiveImage = null;
                }
            }

            RefreshOverlayItems();
            StatusMessage = (IsCameraRunning && !IsLiveViewing && TriggerModeOn && SelectedTriggerSource != CameraTriggerSource.Software)
                ? $"🖥️ Camera đã chuyển về Full Sensor ({SensorMaxWidth}×{SensorMaxHeight}). Hãy kích hoạt Trigger hoặc bấm 'Chụp Thử' / 'Bật Live View' để thấy ảnh Full Size và kéo chỉnh ROI."
                : $"🖥️ Đã đưa camera về Full Size ({SensorMaxWidth}×{SensorMaxHeight}). Hãy kéo chỉnh khung vàng ROI trên ảnh gốc rồi bấm 'Áp Dụng ROI Xuống Camera'.";
        }
        finally
        {
            _isApplyingHardwareRoiTransition = false;
        }
    }

    public async Task ApplyHardwareRoiAsync()
    {
        _isApplyingHardwareRoiTransition = true;
        try
        {
            _debounceTimer.Stop();
            _cameraParams.EnableHardwareRoi = true;
            OnPropertyChanged(nameof(EnableHardwareRoi));
            ClampAndAlignRoiToSensorBounds();
            IsHardwareRoiAppliedToCamera = true;
            RefreshOverlayItems();

            await ApplyCameraParametersAsync(forceApplyConfiguredRoi: true);

            var report = _cameraService.LastApplyReport;
            if (report != null && report.RoiRequested)
            {
                if (!report.RoiApplied)
                {
                    IsHardwareRoiAppliedToCamera = false;
                    RefreshOverlayItems();
                    StatusMessage = $"❌ Không thể áp dụng Hardware ROI xuống camera: {report.RoiMessage ?? "Phần cứng từ chối thông số ROI."}";
                    return;
                }

                if (report.AppliedRoiWidth > 0 && report.AppliedRoiHeight > 0)
                {
                    SetRoiFieldsInternal(
                        report.AppliedRoiOffsetX,
                        report.AppliedRoiOffsetY,
                        report.AppliedRoiWidth,
                        report.AppliedRoiHeight);
                }
            }

            bool canAutoCaptureStandby = IsCameraRunning
                                      && !IsLiveViewing
                                      && (!TriggerModeOn || SelectedTriggerSource == CameraTriggerSource.Software);

            if (canAutoCaptureStandby)
            {
                await CaptureSnapshotToPreviewAsync(updateStatusOnSuccess: false);
            }

            if (report != null && !string.IsNullOrWhiteSpace(report.RoiMessage))
            {
                StatusMessage = $"✂️ Đã áp dụng Hardware ROI ({RoiWidth}×{RoiHeight} tại {RoiOffsetX}, {RoiOffsetY}). {report.RoiMessage}";
            }
            else if (IsCameraRunning && !IsLiveViewing && TriggerModeOn && SelectedTriggerSource != CameraTriggerSource.Software)
            {
                StatusMessage = $"✂️ Đã áp dụng Hardware ROI ({RoiWidth}×{RoiHeight} tại {RoiOffsetX}, {RoiOffsetY}). Kích hoạt Trigger hoặc bấm 'Chụp Thử'/'Bật Live View' để xem ảnh đã cắt.";
            }
            else
            {
                StatusMessage = $"✂️ Đã áp dụng Hardware ROI ({RoiWidth}×{RoiHeight} tại {RoiOffsetX}, {RoiOffsetY}) xuống camera. Muốn chỉnh lại hãy bấm 'Về Full Size Để Chỉnh ROI'.";
            }
        }
        finally
        {
            _isApplyingHardwareRoiTransition = false;
        }
    }

    public async Task SetFullSensorRoiAsync()
    {
        await ApplyFullSensorHardwareAsync(captureIfStandby: true, resetRectToFullSensor: true);
    }

    private async Task ApplyFullSensorHardwareAsync(bool captureIfStandby, bool resetRectToFullSensor = false)
    {
        _isApplyingHardwareRoiTransition = true;
        try
        {
            _debounceTimer.Stop();
            _cameraParams.EnableHardwareRoi = false;
            OnPropertyChanged(nameof(EnableHardwareRoi));
            IsHardwareRoiAppliedToCamera = false;

            await ApplyCameraParametersAsync();
            TryUpdateSensorMaxSizeFromDriver();

            if (resetRectToFullSensor)
            {
                SetRoiFieldsInternal(0, 0, SensorMaxWidth, SensorMaxHeight);
            }

            RefreshOverlayItems();

            bool canAutoCaptureStandby = captureIfStandby
                                      && IsCameraRunning
                                      && !IsLiveViewing
                                      && LiveImage != null
                                      && (!TriggerModeOn || SelectedTriggerSource == CameraTriggerSource.Software);

            if (canAutoCaptureStandby)
            {
                await CaptureSnapshotToPreviewAsync(updateStatusOnSuccess: false);
            }

            StatusMessage = $"Đã đặt lại về toàn bộ cảm biến (Full Sensor {SensorMaxWidth}×{SensorMaxHeight}).";
        }
        finally
        {
            _isApplyingHardwareRoiTransition = false;
        }
    }

    private void CenterRoi()
    {
        if (!CanEditRoiOnPreview)
        {
            return;
        }

        int sensorW = SensorMaxWidth;
        int sensorH = SensorMaxHeight;
        int minW = Math.Min(RoiWidthMin, sensorW);
        int minH = Math.Min(RoiHeightMin, sensorH);

        int targetW = _cameraParams.RoiWidth > 0 ? (int)CameraHardwareCapabilities.AlignIntToGenICamStep(_cameraParams.RoiWidth, minW, sensorW, RoiWidthStep) : Math.Min(1920, sensorW);
        int targetH = _cameraParams.RoiHeight > 0 ? (int)CameraHardwareCapabilities.AlignIntToGenICamStep(_cameraParams.RoiHeight, minH, sensorH, RoiHeightStep) : Math.Min(1080, sensorH);

        int ox = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((sensorW - targetW) / 2, 0, Math.Max(0, sensorW - targetW), RoiOffsetXStep);
        int oy = (int)CameraHardwareCapabilities.AlignIntToGenICamStep((sensorH - targetH) / 2, 0, Math.Max(0, sensorH - targetH), RoiOffsetYStep);

        SetRoiFieldsInternal(ox, oy, targetW, targetH);
        RefreshOverlayItems();
        StatusMessage = $"🎯 Đã căn giữa ROI trên Full Size: {RoiWidth}×{RoiHeight} tại Offset ({RoiOffsetX}, {RoiOffsetY}). Bấm 'Áp Dụng ROI Xuống Camera' để áp dụng.";
    }
}
