using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using VisionInspectionApp.Application.LightingController;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Controls;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.Camera;
using VisionInspectionApp.UI.Services.Camera.Drivers;

namespace VisionInspectionApp.UI.ViewModels;

public sealed partial class JobCameraSettingsViewModel : ObservableObject, IDisposable
{
    private readonly CameraService _cameraService;
    private readonly LightingControllerService? _lightingService;
    private readonly GlobalAppSettingsService? _settingsService;
    private readonly Action<CameraParameters, JobLightingParameters>? _onSaveCallbackWithLighting;
    private readonly Action<CameraParameters>? _onSaveCallback;
    private readonly EventHandler<LightingControllerType>? _lightingControllerTypeChangedHandler;
    private readonly EventHandler<LightingConnectionState>? _lightingConnectionStateChangedHandler;
    private ImageSource? _liveImage;
    private string _statusMessage = "Cấu hình thông số Camera & Đèn chiếu sáng riêng biệt cho Job hiện tại.";
    private int _fps;
    private int _frameCount;
    private DateTime _lastFrameTime = DateTime.Now;

    private CameraDeviceInfo? _selectedDevice;
    private bool _isCameraRunning;
    private CameraParameters _cameraParams;
    private JobLightingParameters _lightingParams;
    private readonly JobLightingParameters _originalLightingParams;
    private LightingControllerType _selectedLightingControllerType = LightingControllerType.StandardAscii8Ch;

    public string JobName { get; }
    public Action? RequestClose { get; set; }

    public JobLightingParameters LightingParams => _lightingParams;

    public System.Collections.Generic.IReadOnlyList<LightingControllerCapabilities> AvailableLightingControllerTypes
        => LightingControllerProfile.AllOptions;

    public LightingControllerType SelectedLightingControllerType
    {
        get => _selectedLightingControllerType;
        set
        {
            if (_selectedLightingControllerType == value) return;
            _selectedLightingControllerType = value;

            if (_lightingService != null)
            {
                _lightingService.ControllerType = value;
            }
            if (_settingsService != null)
            {
                _settingsService.Settings.Lighting.ControllerType = (int)value;
                _settingsService.Settings.LightingServer.ControllerType = (int)value;
                _settingsService.Save();
            }

            RefreshAvailableLightingChannelCounts();
            OnPropertyChanged();
            OnPropertyChanged(nameof(LightingChannelCount));
            OnPropertyChanged(nameof(LightingControllerHintText));
            SyncLightingChannels();
        }
    }

    public bool CanChangeLightingControllerType => _lightingService == null || !_lightingService.IsConnected;

    public string LightingControllerHintText
    {
        get
        {
            var baseText = _selectedLightingControllerType == LightingControllerType.VilSz4Ch
                ? "ℹ️ VIL-SZ (4 kênh): dùng tập lệnh SW/SR; tự bỏ qua CH5-8 nếu Job cũ có 8 kênh."
                : "ℹ️ Chuẩn ASCII 4/8 kênh: hỗ trợ tập lệnh $F/$L/$T/$RD.";
            return CanChangeLightingControllerType
                ? baseText
                : $"{baseText} (Ngắt kết nối đèn để đổi loại bộ điều khiển)";
        }
    }

    public bool EnableLighting
    {
        get => _lightingParams?.Enabled ?? true;
        set
        {
            if (_lightingParams == null || _lightingParams.Enabled == value) return;
            _lightingParams.Enabled = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<int> AvailableLightingChannelCounts { get; } = new() { 4, 8 };

    public int LightingChannelCount
    {
        get
        {
            int maxCh = LightingControllerProfile.GetCapabilities(_selectedLightingControllerType).MaxChannels;
            return (_lightingParams?.ChannelCount == 8 && maxCh >= 8) ? 8 : 4;
        }
        set
        {
            int maxCh = LightingControllerProfile.GetCapabilities(_selectedLightingControllerType).MaxChannels;
            int count = (value == 8 && maxCh >= 8) ? 8 : 4;
            if (_lightingParams == null || _lightingParams.ChannelCount == count) return;
            _lightingParams.ChannelCount = count;
            OnPropertyChanged();
            SyncLightingChannels();
        }
    }

    private void RefreshAvailableLightingChannelCounts()
    {
        var caps = LightingControllerProfile.GetCapabilities(_selectedLightingControllerType);
        AvailableLightingChannelCounts.Clear();
        foreach (int ch in caps.AvailableChannelCounts)
        {
            AvailableLightingChannelCounts.Add(ch);
        }
    }

    public ObservableCollection<JobCameraLightingChannelViewModel> LightingChannels { get; } = new();

    public IRelayCommand ApplyLightingToDeviceCommand { get; }
    public IRelayCommand ReadLightingFromDeviceCommand { get; }

    public ObservableCollection<CameraDeviceInfo> AvailableDevices { get; } = new();

    public CameraDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                OnPropertyChanged(nameof(IsAndroidCamera));
                OnPropertyChanged(nameof(IsIndustrialCamera));
                OnPropertyChanged(nameof(ShowHardwareRoiPreviewBanner));
                if (value != null && value.Vendor == CameraVendor.AndroidCamera)
                {
                    if (value.AndroidPort > 0) AndroidPort = value.AndroidPort;
                    if (!string.IsNullOrWhiteSpace(value.AndroidHost)) AndroidHost = value.AndroidHost;
                    AndroidConnectionMode = value.AndroidConnectionMode;
                }
            }
        }
    }

    public bool IsAndroidCamera => SelectedDevice?.Vendor == CameraVendor.AndroidCamera;
    public bool IsIndustrialCamera => !IsAndroidCamera;

    public AndroidConnectionMode AndroidConnectionMode
    {
        get => _cameraParams.AndroidConnectionMode;
        set
        {
            if (_cameraParams.AndroidConnectionMode != value)
            {
                _cameraParams.AndroidConnectionMode = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public string AndroidHost
    {
        get => string.IsNullOrWhiteSpace(_cameraParams.AndroidHost) ? "127.0.0.1" : _cameraParams.AndroidHost;
        set
        {
            if (_cameraParams.AndroidHost != value)
            {
                _cameraParams.AndroidHost = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public int AndroidPort
    {
        get => _cameraParams.AndroidPort > 0 ? _cameraParams.AndroidPort : 8080;
        set
        {
            if (_cameraParams.AndroidPort != value)
            {
                _cameraParams.AndroidPort = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public AndroidCameraLens AndroidLens
    {
        get => _cameraParams.AndroidLens;
        set
        {
            if (_cameraParams.AndroidLens != value)
            {
                _cameraParams.AndroidLens = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public float AndroidEv
    {
        get => _cameraParams.AndroidEv;
        set
        {
            if (Math.Abs(_cameraParams.AndroidEv - value) > 0.05f)
            {
                _cameraParams.AndroidEv = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public string AndroidIso
    {
        get => string.IsNullOrWhiteSpace(_cameraParams.AndroidIso) ? "Auto" : _cameraParams.AndroidIso;
        set
        {
            if (_cameraParams.AndroidIso != value)
            {
                _cameraParams.AndroidIso = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public AndroidFocusMode AndroidFocusMode
    {
        get => _cameraParams.AndroidFocusMode;
        set
        {
            if (_cameraParams.AndroidFocusMode != value)
            {
                _cameraParams.AndroidFocusMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAndroidManualFocus));
                ScheduleApplyParameters();
            }
        }
    }

    public float AndroidFocusDistance
    {
        get => _cameraParams.AndroidFocusDistance;
        set
        {
            if (Math.Abs(_cameraParams.AndroidFocusDistance - value) > 0.05f)
            {
                _cameraParams.AndroidFocusDistance = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public string AndroidWhiteBalance
    {
        get => string.IsNullOrWhiteSpace(_cameraParams.AndroidWhiteBalance) ? "Auto" : _cameraParams.AndroidWhiteBalance;
        set
        {
            if (_cameraParams.AndroidWhiteBalance != value)
            {
                _cameraParams.AndroidWhiteBalance = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool AndroidEnableTorch
    {
        get => _cameraParams.AndroidEnableTorch;
        set
        {
            if (_cameraParams.AndroidEnableTorch != value)
            {
                _cameraParams.AndroidEnableTorch = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool AndroidHighResSnapshot
    {
        get => _cameraParams.AndroidHighResSnapshot;
        set
        {
            if (_cameraParams.AndroidHighResSnapshot != value)
            {
                _cameraParams.AndroidHighResSnapshot = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsAndroidManualFocus => AndroidFocusMode == AndroidFocusMode.Manual;

    public ObservableCollection<AndroidConnectionMode> AvailableAndroidConnectionModes { get; } = new(Enum.GetValues<AndroidConnectionMode>());
    public ObservableCollection<AndroidCameraLens> AvailableAndroidLenses { get; } = new(Enum.GetValues<AndroidCameraLens>());
    public ObservableCollection<AndroidFocusMode> AvailableAndroidFocusModes { get; } = new(Enum.GetValues<AndroidFocusMode>());
    public ObservableCollection<string> AvailableAndroidIsoOptions { get; } = new()
    {
        "Auto", "50", "100", "200", "400", "800", "1600", "3200"
    };
    public ObservableCollection<string> AvailableAndroidWhiteBalances { get; } = new()
    {
        "Auto", "Incandescent", "Fluorescent", "Daylight", "Cloudy"
    };

    public bool IsCameraRunning
    {
        get => _isCameraRunning;
        private set => SetProperty(ref _isCameraRunning, value);
    }

    public bool IsLiveViewing => _cameraService.ActiveDriver?.IsGrabbing ?? false;

    public string LiveViewButtonIcon => IsLiveViewing ? "⏸" : "👁️";
    public string LiveViewButtonText => IsLiveViewing ? "Dừng Live View" : "Bật Live View";
    public Brush LiveViewButtonBackgroundBrush => IsLiveViewing 
        ? new SolidColorBrush(Color.FromRgb(211, 47, 47))
        : new SolidColorBrush(Color.FromRgb(33, 150, 243));

    public string StreamStatusText => IsCameraRunning
        ? (IsLiveViewing ? "🔴 Live Streaming (Băng thông cao)" : "⏸ Standby (0 Mbps Ethernet)")
        : "Offline";

    public ImageSource? LiveImage
    {
        get => _liveImage;
        private set => SetProperty(ref _liveImage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public int Fps
    {
        get => _fps;
        private set => SetProperty(ref _fps, value);
    }

    private string _resolutionText = "Unknown";
    public string ResolutionText
    {
        get => _resolutionText;
        private set => SetProperty(ref _resolutionText, value);
    }

    private bool _showCrosshair = true; // Mặc định bật theo yêu cầu để công nhân căn hàng vào tâm cho chuẩn
    public bool ShowCrosshair
    {
        get => _showCrosshair;
        set => SetProperty(ref _showCrosshair, value);
    }

    public ObservableCollection<string> ResolutionOptions { get; } = new()
    {
        "1920 x 1080 (1080p Full HD - Mặc định)",
        "1280 x 720 (720p HD)",
        "2560 x 1440 (2K QHD)",
        "3840 x 2160 (4K UHD)",
        "5472 x 3648 (20MP Full Sensor)",
        "640 x 480 (VGA)"
    };

    public ObservableCollection<int> FpsOptions { get; } = new()
    {
        120,
        60,
        30
    };

    public string SelectedResolution
    {
        get
        {
            int w = _cameraParams.Width;
            int h = _cameraParams.Height;
            return ResolutionOptions.FirstOrDefault(r => r.StartsWith($"{w} x {h}")) ?? ResolutionOptions[0];
        }
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (value.StartsWith("1920")) { _cameraParams.Width = 1920; _cameraParams.Height = 1080; }
            else if (value.StartsWith("1280")) { _cameraParams.Width = 1280; _cameraParams.Height = 720; }
            else if (value.StartsWith("2560")) { _cameraParams.Width = 2560; _cameraParams.Height = 1440; }
            else if (value.StartsWith("3840")) { _cameraParams.Width = 3840; _cameraParams.Height = 2160; }
            else if (value.StartsWith("5472")) { _cameraParams.Width = 5472; _cameraParams.Height = 3648; }
            else if (value.StartsWith("640")) { _cameraParams.Width = 640; _cameraParams.Height = 480; }
            OnPropertyChanged();
            _ = ApplyCameraParametersAsync();
        }
    }

    public int SelectedFps
    {
        get => _cameraParams.TargetFps;
        set
        {
            _cameraParams.TargetFps = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    // Industrial Camera Parameters Binding
    public float ExposureTimeUs
    {
        get => _cameraParams.ExposureTimeUs;
        set
        {
            if (Math.Abs(_cameraParams.ExposureTimeUs - value) > 0.001f)
            {
                _cameraParams.ExposureTimeUs = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool AutoExposure
    {
        get => _cameraParams.AutoExposure;
        set
        {
            if (_cameraParams.AutoExposure != value)
            {
                _cameraParams.AutoExposure = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    private float _gainMinDb = 0.0f;
    private float _gainMaxDb = 24.0f;
    private string _gainRangeHintText = string.Empty;
    private bool _usesPreampGain;
    private CameraPreampGainStep? _selectedPreampGainStep;
    private bool _isSyncingGainStep;
    private float _gammaMin = 0.1f;
    private float _gammaMax = 4.0f;
    private string _gammaRangeHintText = string.Empty;

    public ObservableCollection<CameraPreampGainStep> PreampGainSteps { get; } = new();

    public bool UsesPreampGain
    {
        get => _usesPreampGain;
        private set => SetProperty(ref _usesPreampGain, value);
    }

    public CameraPreampGainStep? SelectedPreampGainStep
    {
        get => _selectedPreampGainStep;
        set
        {
            if (!SetProperty(ref _selectedPreampGainStep, value) || _isSyncingGainStep || value == null)
            {
                return;
            }

            if (Math.Abs(_cameraParams.GainDb - value.GainDb) > 0.001f)
            {
                _cameraParams.GainDb = value.GainDb;
                OnPropertyChanged(nameof(GainDb));
                ScheduleApplyParameters();
            }
        }
    }

    public float GainMinDb
    {
        get => _gainMinDb;
        private set => SetProperty(ref _gainMinDb, value);
    }

    public float GainMaxDb
    {
        get => _gainMaxDb;
        private set => SetProperty(ref _gainMaxDb, Math.Max(_gainMinDb, value));
    }

    public string GainRangeHintText
    {
        get => _gainRangeHintText;
        private set
        {
            if (SetProperty(ref _gainRangeHintText, value))
            {
                OnPropertyChanged(nameof(HasGainRangeHint));
            }
        }
    }

    public bool HasGainRangeHint => !string.IsNullOrWhiteSpace(GainRangeHintText);

    public float GammaMin
    {
        get => _gammaMin;
        private set => SetProperty(ref _gammaMin, value);
    }

    public float GammaMax
    {
        get => _gammaMax;
        private set => SetProperty(ref _gammaMax, Math.Max(_gammaMin + 0.01f, value));
    }

    public string GammaRangeHintText
    {
        get => _gammaRangeHintText;
        private set
        {
            if (SetProperty(ref _gammaRangeHintText, value))
            {
                OnPropertyChanged(nameof(HasGammaRangeHint));
            }
        }
    }

    public bool HasGammaRangeHint => !string.IsNullOrWhiteSpace(GammaRangeHintText);

    public float GainDb
    {
        get => _cameraParams.GainDb;
        set
        {
            float clamped = CameraHardwareCapabilities.ClampFloatToRange(value, GainMinDb, GainMaxDb);
            if (Math.Abs(_cameraParams.GainDb - clamped) > 0.001f)
            {
                _cameraParams.GainDb = clamped;
                OnPropertyChanged();
                SyncSelectedPreampGainStepFromGainDb(clamped);
                ScheduleApplyParameters();
            }
        }
    }

    private void SyncSelectedPreampGainStepFromGainDb(float gainDb)
    {
        if (!UsesPreampGain || PreampGainSteps.Count == 0)
        {
            if (_selectedPreampGainStep != null)
            {
                _isSyncingGainStep = true;
                try { SelectedPreampGainStep = null; }
                finally { _isSyncingGainStep = false; }
            }
            return;
        }

        var closest = CameraHardwareCapabilities.FindClosestPreampGainStep(PreampGainSteps, gainDb);
        if (closest != null && !ReferenceEquals(_selectedPreampGainStep, closest))
        {
            _isSyncingGainStep = true;
            try { SelectedPreampGainStep = closest; }
            finally { _isSyncingGainStep = false; }
        }
    }

    public bool AutoGain
    {
        get => _cameraParams.AutoGain;
        set
        {
            if (_cameraParams.AutoGain != value)
            {
                _cameraParams.AutoGain = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public float Gamma
    {
        get => _cameraParams.Gamma;
        set
        {
            float clamped = CameraHardwareCapabilities.ClampFloatToRange(value, GammaMin, GammaMax);
            if (Math.Abs(_cameraParams.Gamma - clamped) > 0.001f)
            {
                _cameraParams.Gamma = clamped;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool AutoWhiteBalance
    {
        get => _cameraParams.AutoWhiteBalance;
        set
        {
            if (_cameraParams.AutoWhiteBalance != value)
            {
                _cameraParams.AutoWhiteBalance = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public float RedGain
    {
        get => _cameraParams.RedGain;
        set
        {
            if (Math.Abs(_cameraParams.RedGain - value) > 0.001f)
            {
                _cameraParams.RedGain = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public float GreenGain
    {
        get => _cameraParams.GreenGain;
        set
        {
            if (Math.Abs(_cameraParams.GreenGain - value) > 0.001f)
            {
                _cameraParams.GreenGain = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public float BlueGain
    {
        get => _cameraParams.BlueGain;
        set
        {
            if (Math.Abs(_cameraParams.BlueGain - value) > 0.001f)
            {
                _cameraParams.BlueGain = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool TriggerModeOn
    {
        get => _cameraParams.TriggerMode == CameraTriggerMode.On;
        set
        {
            _cameraParams.TriggerMode = value ? CameraTriggerMode.On : CameraTriggerMode.Off;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public ObservableCollection<CameraTriggerSource> TriggerSources { get; } = new()
    {
        CameraTriggerSource.Software,
        CameraTriggerSource.Line0,
        CameraTriggerSource.Line1,
        CameraTriggerSource.Line2
    };

    public CameraTriggerSource SelectedTriggerSource
    {
        get => _cameraParams.TriggerSource;
        set
        {
            _cameraParams.TriggerSource = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public float TriggerDelayUs
    {
        get => _cameraParams.TriggerDelayUs;
        set
        {
            _cameraParams.TriggerDelayUs = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public bool ReverseX
    {
        get => _cameraParams.ReverseX;
        set
        {
            _cameraParams.ReverseX = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public bool ReverseY
    {
        get => _cameraParams.ReverseY;
        set
        {
            _cameraParams.ReverseY = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public int PacketSize
    {
        get => _cameraParams.PacketSize;
        set
        {
            _cameraParams.PacketSize = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public int PacketDelay
    {
        get => _cameraParams.PacketDelay;
        set
        {
            _cameraParams.PacketDelay = value;
            OnPropertyChanged();
            ScheduleApplyParameters();
        }
    }

    public double Brightness
    {
        get => _cameraParams.Brightness;
        set
        {
            if (Math.Abs(_cameraParams.Brightness - value) > 0.01)
            {
                _cameraParams.Brightness = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public double Contrast
    {
        get => _cameraParams.Contrast;
        set
        {
            if (Math.Abs(_cameraParams.Contrast - value) > 0.01)
            {
                _cameraParams.Contrast = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    public bool IsGrayscale
    {
        get => _cameraParams.IsGrayscale;
        set
        {
            if (_cameraParams.IsGrayscale != value)
            {
                _cameraParams.IsGrayscale = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    // Pixel Format chuẩn MVS (Mono, Color RGB/BGR, YUV, Bayer GB)
    public ObservableCollection<string> PixelFormatOptions { get; } = new()
    {
        "Bayer BG 8",
        "Bayer RG 8",
        "Bayer GB 8",
        "Bayer GR 8",
        "Mono 8",
        "Mono 10",
        "Mono 12",
        "RGB 8",
        "BGR 8",
        "YUV 422 (YUYV) Packed",
        "YUV 422 Packed",
        "Bayer BG 10",
        "Bayer RG 10",
        "Bayer GB 10",
        "Bayer GR 10",
        "Bayer BG 10 Packed",
        "Bayer RG 10 Packed",
        "Bayer GB 10 Packed",
        "Bayer GR 10 Packed",
        "Bayer BG 12",
        "Bayer RG 12",
        "Bayer GB 12",
        "Bayer GR 12",
        "Bayer BG 12 Packed",
        "Bayer RG 12 Packed",
        "Bayer GB 12 Packed",
        "Bayer GR 12 Packed"
    };

    public string SelectedPixelFormat
    {
        get => string.IsNullOrWhiteSpace(_cameraParams.PixelFormat) ? "Bayer BG 8" : _cameraParams.PixelFormat;
        set
        {
            if (_cameraParams.PixelFormat != value && !string.IsNullOrWhiteSpace(value))
            {
                _cameraParams.PixelFormat = value;
                OnPropertyChanged();
                ScheduleApplyParameters();
            }
        }
    }

    // Hardware Camera ROI properties and commands are in JobCameraSettingsViewModel.HardwareRoi.cs
    public CameraParameters CameraParams => _cameraParams;

    public IAsyncRelayCommand StartCameraCommand { get; }
    public IAsyncRelayCommand StopCameraCommand { get; }
    public IAsyncRelayCommand ToggleLiveViewCommand { get; }
    public IAsyncRelayCommand SnapFrameCommand { get; }
    public IAsyncRelayCommand AutoWhiteBalanceOnceCommand { get; }
    public IAsyncRelayCommand SyncFromCameraCommand { get; }
    public IAsyncRelayCommand ExecuteSoftwareTriggerCommand { get; }
    public IRelayCommand ResetSettingsCommand { get; }
    public IRelayCommand SaveJobCameraSettingsCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand AdbPortForwardCommand { get; }
    public IRelayCommand ToggleAndroidTorchCommand { get; }

    private const string LiveConsumerId = "JobCameraSettings";
    private readonly System.Windows.Threading.DispatcherTimer _debounceTimer;
    private readonly CameraParameters _originalParams;
    private bool _hasSaved;
    private bool _hasReleasedOnClose;

    public JobCameraSettingsViewModel(
        CameraService cameraService,
        CameraParameters initialParams,
        JobLightingParameters? initialLightingParams = null,
        LightingControllerService? lightingService = null,
        string jobName = "",
        Action<CameraParameters, JobLightingParameters>? onSaveCallbackWithLighting = null,
        Action<CameraParameters>? onSaveCallback = null,
        GlobalAppSettingsService? settingsService = null)
    {
        _cameraService = cameraService;
        _lightingService = lightingService;
        _settingsService = settingsService;
        _originalParams = initialParams != null ? initialParams.Clone() : new CameraParameters();
        _cameraParams = initialParams != null ? initialParams.Clone() : new CameraParameters();
        
        _originalLightingParams = initialLightingParams != null ? initialLightingParams.Clone() : new JobLightingParameters();
        _lightingParams = initialLightingParams != null ? initialLightingParams.Clone() : new JobLightingParameters();

        _selectedLightingControllerType = _lightingService != null
            ? _lightingService.ControllerType
            : (_settingsService != null
                ? LightingControllerProfile.ParseOrDefault(_settingsService.Settings.Lighting.ControllerType)
                : LightingControllerType.StandardAscii8Ch);
        RefreshAvailableLightingChannelCounts();

        JobName = string.IsNullOrWhiteSpace(jobName) ? "Job Hiện Tại" : jobName;
        _onSaveCallbackWithLighting = onSaveCallbackWithLighting;
        _onSaveCallback = onSaveCallback;

        _debounceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _debounceTimer.Tick += OnDebounceTimerTick;

        _cameraService.FrameCaptured += OnFrameCaptured;
        _cameraService.ErrorOccurred += OnCameraError;

        if (_lightingService != null)
        {
            _lightingControllerTypeChangedHandler = (_, type) =>
            {
                System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    if (_selectedLightingControllerType != type)
                    {
                        _selectedLightingControllerType = type;
                        RefreshAvailableLightingChannelCounts();
                        OnPropertyChanged(nameof(SelectedLightingControllerType));
                        OnPropertyChanged(nameof(LightingChannelCount));
                        OnPropertyChanged(nameof(LightingControllerHintText));
                        SyncLightingChannels();
                    }
                });
            };
            _lightingService.OnControllerTypeChanged += _lightingControllerTypeChangedHandler;

            _lightingConnectionStateChangedHandler = (_, _) =>
            {
                System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    OnPropertyChanged(nameof(CanChangeLightingControllerType));
                    OnPropertyChanged(nameof(LightingControllerHintText));
                });
            };
            _lightingService.OnConnectionStateChanged += _lightingConnectionStateChangedHandler;
        }

        StartCameraCommand = new AsyncRelayCommand(StartCameraAsync);
        StopCameraCommand = new AsyncRelayCommand(StopCameraAsync);
        ToggleLiveViewCommand = new AsyncRelayCommand(ToggleLiveViewAsync);
        SnapFrameCommand = new AsyncRelayCommand(SnapFrameAsync);
        AutoWhiteBalanceOnceCommand = new AsyncRelayCommand(AutoWhiteBalanceOnceAsync);
        SyncFromCameraCommand = new AsyncRelayCommand(SyncFromCameraAsync);
        ExecuteSoftwareTriggerCommand = new AsyncRelayCommand(ExecuteSoftwareTriggerAsync);
        ResetSettingsCommand = new RelayCommand(ResetSettings);
        SaveJobCameraSettingsCommand = new RelayCommand(SaveJobCameraSettings);
        CancelCommand = new RelayCommand(ExecuteCancel);

        InitializeHardwareRoiCommandsAndState();

        ApplyLightingToDeviceCommand = new AsyncRelayCommand(ApplyLightingToDeviceAsync);
        ReadLightingFromDeviceCommand = new AsyncRelayCommand(ReadLightingFromDeviceAsync);

        AdbPortForwardCommand = new RelayCommand(ExecuteAdbPortForward);
        ToggleAndroidTorchCommand = new RelayCommand(ExecuteToggleAndroidTorch);

        SyncLightingChannels();

        RefreshAvailableCameras();
        IsCameraRunning = _cameraService.IsRunning;
        TryUpdateSensorMaxSizeFromDriver();
        RefreshOverlayItems();

        // Tự động áp dụng thông số của Job xuống Camera khi mở cửa sổ
        _ = ApplyCameraParametersAsync();
    }

    public JobCameraSettingsViewModel(CameraService cameraService, CameraParameters initialParams, string jobName, Action<CameraParameters>? onSaveCallback = null)
        : this(cameraService, initialParams, null, null, jobName, null, onSaveCallback)
    {
    }

    private void ScheduleApplyParameters()
    {
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private async void OnDebounceTimerTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        await ApplyCameraParametersAsync();
    }

    public void RefreshAvailableCameras()
    {
        AvailableDevices.Clear();
        var scanned = CameraDriverFactory.ScanAllDevices();
        foreach (var dev in scanned)
        {
            AvailableDevices.Add(dev);
        }

        if (AvailableDevices.Count > 0)
        {
            if (_cameraService.ActiveDeviceInfo != null)
            {
                SelectedDevice = AvailableDevices.FirstOrDefault(d => d.Vendor == _cameraService.ActiveDeviceInfo.Vendor && d.Index == _cameraService.ActiveDeviceInfo.Index) ?? AvailableDevices[0];
            }
            else
            {
                SelectedDevice = AvailableDevices.FirstOrDefault(d => d.Vendor == CameraVendor.Hikrobot) ?? AvailableDevices[0];
            }
        }
    }

    private async Task StartCameraAsync()
    {
        if (SelectedDevice == null)
        {
            StatusMessage = "Vui lòng chọn camera từ danh sách";
            return;
        }

        try
        {
            StatusMessage = $"Đang kết nối [{SelectedDevice.Vendor}] {SelectedDevice.ModelName}...";
            _hasAuthoritativeSensorMaxSize = false;
            bool success = await _cameraService.StartDriverCameraAsync(SelectedDevice, BuildEffectiveParametersForCamera());

            if (success)
            {
                IsCameraRunning = true;
                TryUpdateSensorMaxSizeFromDriver();
                RefreshOverlayItems();
                StatusMessage = $"Đã kết nối [{SelectedDevice.Vendor}] {SelectedDevice.ModelName}. " +
                                (_cameraParams.IsLiveViewEnabled ? "Đang phát Live View." : "Trạng thái: Sẵn sàng (0 Mbps Ethernet). Bấm 'Bật Live View' để xem trực tiếp.");
            }
            else
            {
                IsCameraRunning = false;
                StatusMessage = $"Không thể kết nối camera {SelectedDevice.ModelName}.";
            }

            UpdateLiveViewButtonState();
        }
        catch (Exception ex)
        {
            IsCameraRunning = false;
            StatusMessage = $"Lỗi kết nối: {ex.Message}";
            UpdateLiveViewButtonState();
        }
    }

    private async Task StopCameraAsync()
    {
        try
        {
            await _cameraService.StopCameraAsync();
            IsCameraRunning = false;
            _hasAuthoritativeSensorMaxSize = false;
            StatusMessage = "Camera đã dừng";
            LiveImage = null;
            UpdateLiveViewButtonState();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi: {ex.Message}";
            UpdateLiveViewButtonState();
        }
    }

    private async Task ToggleLiveViewAsync()
    {
        if (!IsCameraRunning)
        {
            StatusMessage = "Vui lòng bấm ▶ Start Camera trước khi bật Live View.";
            return;
        }

        bool targetState = !IsLiveViewing;
        StatusMessage = targetState ? "Đang bật Live View..." : "Đang dừng Live View...";

        bool ok = await _cameraService.RequestLiveStreamAsync(LiveConsumerId, targetState);
        _cameraParams.IsLiveViewEnabled = targetState;

        if (ok)
        {
            StatusMessage = targetState 
                ? "🔴 Live View: Đang phát trực tiếp thời gian thực." 
                : "⏸ Live View: Đã tạm dừng. Băng thông Ethernet = 0 Mbps.";
        }
        else
        {
            StatusMessage = "Không thể thay đổi trạng thái Live View.";
        }

        UpdateLiveViewButtonState();
    }

    private async Task SnapFrameAsync()
    {
        try
        {
            _debounceTimer.Stop();
            await ApplyCameraParametersAsync();

            StatusMessage = "📸 Đang chụp 1 frame từ camera...";
            await CaptureSnapshotToPreviewAsync(updateStatusOnSuccess: true);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi chụp ảnh: {ex.Message}";
        }
    }

    private async Task<bool> CaptureSnapshotToPreviewAsync(bool updateStatusOnSuccess)
    {
        var mat = await _cameraService.CaptureSnapshotAsync();
        if (mat != null && !mat.IsDisposed && !mat.Empty())
        {
            try
            {
                if (!IsHardwareRoiAppliedToCamera && !_isApplyingHardwareRoiTransition)
                {
                    UpdateSensorMaxSizeFromObservedFrame(mat.Width, mat.Height);
                }

                var bitmap = mat.ToBitmapSourceForDisplay(1920, 1080);
                if (bitmap != null)
                {
                    LiveImage = bitmap;
                    ResolutionText = $"{mat.Width} × {mat.Height}";
                    RefreshOverlayItems();
                    if (updateStatusOnSuccess)
                    {
                        StatusMessage = $"✅ Chụp thành công 1 frame ({mat.Width}x{mat.Height})! Băng thông: 0 Mbps.";
                    }
                    return true;
                }
            }
            finally
            {
                mat.Dispose();
            }
        }
        else if (updateStatusOnSuccess)
        {
            StatusMessage = "❌ Không thể lấy ảnh từ camera.";
        }

        return false;
    }

    private async Task AutoWhiteBalanceOnceAsync()
    {
        if (!IsCameraRunning)
        {
            StatusMessage = "Vui lòng kết nối camera trước khi cân bằng trắng.";
            return;
        }

        try
        {
            StatusMessage = "⚡ Đang thực hiện Cân Bằng Trắng 1 lần (Once)...";
            _cameraParams.AutoWhiteBalanceOnce = true;
            await ApplyCameraParametersAsync();
            _cameraParams.AutoWhiteBalanceOnce = false;
            StatusMessage = "✅ Đã áp dụng Cân Bằng Trắng 1 lần thành công!";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi Cân Bằng Trắng: {ex.Message}";
        }
    }

    private async Task SyncFromCameraAsync()
    {
        if (!IsCameraRunning)
        {
            StatusMessage = "Vui lòng kết nối camera trước khi đọc thông số.";
            return;
        }

        try
        {
            StatusMessage = "🔄 Đang đọc trạng thái thực tế từ phần cứng Camera...";
            var p = await _cameraService.ReadParametersFromCameraAsync();
            if (p != null)
            {
                _cameraParams = p.Clone();
                TryUpdateSensorMaxSizeFromDriver();
                SyncSelectedPreampGainStepFromGainDb(_cameraParams.GainDb);
                SetIsHardwareRoiAppliedToCamera(_cameraParams.EnableHardwareRoi);
                OnPropertyChanged(nameof(EnableHardwareRoi));
                OnPropertyChanged(nameof(RoiOffsetX));
                OnPropertyChanged(nameof(RoiOffsetY));
                OnPropertyChanged(nameof(RoiWidth));
                OnPropertyChanged(nameof(RoiHeight));

                OnPropertyChanged(nameof(Brightness));
                OnPropertyChanged(nameof(Contrast));
                OnPropertyChanged(nameof(IsGrayscale));
                OnPropertyChanged(nameof(ExposureTimeUs));
                OnPropertyChanged(nameof(GainDb));
                OnPropertyChanged(nameof(Gamma));
                OnPropertyChanged(nameof(ReverseX));
                OnPropertyChanged(nameof(ReverseY));
                OnPropertyChanged(nameof(TriggerModeOn));
                OnPropertyChanged(nameof(AutoWhiteBalance));
                OnPropertyChanged(nameof(AutoExposure));
                OnPropertyChanged(nameof(AutoGain));
                OnPropertyChanged(nameof(SelectedTriggerSource));
                OnPropertyChanged(nameof(TriggerDelayUs));
                OnPropertyChanged(nameof(PacketSize));
                OnPropertyChanged(nameof(PacketDelay));
                OnPropertyChanged(nameof(SelectedPixelFormat));

                RefreshOverlayItems();
                StatusMessage = $"✅ Đã đọc thông số từ Camera vào Job! (ReverseX: {(ReverseX ? "BẬT" : "TẮT")}, ReverseY: {(ReverseY ? "BẬT" : "TẮT")})";
            }
            else
            {
                StatusMessage = "❌ Không thể đọc thông số từ Camera.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi đọc camera: {ex.Message}";
        }
    }

    private async Task ExecuteSoftwareTriggerAsync()
    {
        if (_cameraService.IsRunning)
        {
            bool ok = await _cameraService.ExecuteSoftwareTriggerAsync();
            StatusMessage = ok ? "⚡ Software Trigger thành công!" : "Lỗi thực thi Software Trigger.";
        }
    }

    private async Task ApplyCameraParametersAsync(bool forceApplyConfiguredRoi = false)
    {
        try
        {
            await _cameraService.ApplyParametersAsync(BuildEffectiveParametersForCamera(forceApplyConfiguredRoi));
            SyncHardwareCapabilitiesFromDriver();

            if (!_isApplyingHardwareRoiTransition)
            {
                var report = _cameraService.LastApplyReport;
                if (report != null)
                {
                    if (report.GainApplied && report.AppliedGainDb.HasValue && !AutoGain && Math.Abs(_cameraParams.GainDb - report.AppliedGainDb.Value) > 0.05f)
                    {
                        _cameraParams.GainDb = report.AppliedGainDb.Value;
                        OnPropertyChanged(nameof(GainDb));
                    }

                    SyncSelectedPreampGainStepFromGainDb(_cameraParams.GainDb);

                    if (report.GammaApplied && report.AppliedGamma.HasValue && Math.Abs(_cameraParams.Gamma - report.AppliedGamma.Value) > 0.02f)
                    {
                        _cameraParams.Gamma = report.AppliedGamma.Value;
                        OnPropertyChanged(nameof(Gamma));
                    }

                    if (!report.GainApplied || !report.GammaApplied || !string.IsNullOrWhiteSpace(report.GainMessage) || !string.IsNullOrWhiteSpace(report.GammaMessage))
                    {
                        var warn = string.Join(" | ", new[] { report.GainMessage, report.GammaMessage }.Where(s => !string.IsNullOrWhiteSpace(s)));
                        if (!string.IsNullOrWhiteSpace(warn))
                        {
                            StatusMessage = $"⚠️ {warn}";
                        }
                    }
                    else if (StatusMessage.StartsWith("⚠️", StringComparison.Ordinal))
                    {
                        StatusMessage = "✅ Đã áp dụng thông số camera.";
                    }
                }
            }
        }
        catch { }
    }

    private void UpdateLiveViewButtonState()
    {
        OnPropertyChanged(nameof(IsLiveViewing));
        OnPropertyChanged(nameof(LiveViewButtonText));
        OnPropertyChanged(nameof(LiveViewButtonIcon));
        OnPropertyChanged(nameof(LiveViewButtonBackgroundBrush));
        OnPropertyChanged(nameof(StreamStatusText));
    }

    private void SaveJobCameraSettings()
    {
        try
        {
            IsViewActive = false;
            _cameraParams.IsLiveViewEnabled = false;
            _hasSaved = true;
            _hasReleasedOnClose = true;
            _debounceTimer.Stop();
            if (EnableHardwareRoi)
            {
                ClampAndAlignRoiToSensorBounds();
                SetIsHardwareRoiAppliedToCamera(true);
                RefreshOverlayItems();
            }
            var targetParams = BuildEffectiveParametersForCamera(forceApplyConfiguredRoi: true);
            _ = ReleaseLiveStreamAndApplyAsync(targetParams);
            _onSaveCallback?.Invoke(_cameraParams.Clone());
            _onSaveCallbackWithLighting?.Invoke(_cameraParams.Clone(), _lightingParams.Clone());
            RequestClose?.Invoke();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi lưu cấu hình: {ex.Message}";
        }
    }

    private void ExecuteCancel()
    {
        try
        {
            IsViewActive = false;
            _debounceTimer.Stop();
            if (!_hasReleasedOnClose)
            {
                _hasReleasedOnClose = true;
                _ = ReleaseLiveStreamAndApplyAsync(_originalParams);
            }
            RequestClose?.Invoke();
        }
        catch { }
    }

    private async Task ReleaseLiveStreamAndApplyAsync(CameraParameters targetParams)
    {
        try
        {
            await _cameraService.RequestLiveStreamAsync(LiveConsumerId, false);
        }
        catch { }

        try
        {
            await _cameraService.ApplyParametersAsync(targetParams);
        }
        catch { }
    }

    private void ExecuteAdbPortForward()
    {
        try
        {
            bool ok = AndroidCameraDriver.EnsureAdbPortForward(AndroidPort);
            StatusMessage = ok
                ? $"✅ Đã mở cổng ADB Forward tcp:{AndroidPort} -> tcp:{AndroidPort} thành công!"
                : $"⚠️ Cảnh báo: Không thể chạy ADB Forward cho cổng {AndroidPort}. Vui lòng kiểm tra đã bật USB Debugging và cài adb.exe.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Lỗi ADB Forward: {ex.Message}";
        }
    }

    private void ExecuteToggleAndroidTorch()
    {
        AndroidEnableTorch = !AndroidEnableTorch;
        StatusMessage = AndroidEnableTorch ? "💡 Đã bật đèn Flash LED (Torch)." : "💡 Đã tắt đèn Flash LED (Torch).";
    }

    public bool IsViewActive { get; set; } = true;
    private readonly WriteableBitmapRenderer _liveRenderer = new();
    private bool _isRenderingFrame;

    private void OnFrameCaptured(object? sender, Mat frame)
    {
        try
        {
            if (!IsViewActive || frame == null || frame.IsDisposed || frame.Empty()) return;

            _frameCount++;
            var now = DateTime.Now;
            var elapsed = (now - _lastFrameTime).TotalSeconds;
            if (elapsed >= 1.0)
            {
                var fpsVal = (int)(_frameCount / elapsed);
                _frameCount = 0;
                _lastFrameTime = now;
                int frameW = frame.Width;
                int frameH = frame.Height;
                System.Windows.Application.Current?.Dispatcher?.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    Fps = fpsVal;
                    ResolutionText = $"{frameW} × {frameH}";
                    UpdateLiveViewButtonState();
                });
            }

            if (_isRenderingFrame) return;
            _isRenderingFrame = true;

            Mat? renderFrameCopy = null;
            try
            {
                renderFrameCopy = frame.Clone();
            }
            catch
            {
                _isRenderingFrame = false;
                return;
            }

            System.Windows.Application.Current?.Dispatcher?.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                try
                {
                    if (IsViewActive && renderFrameCopy != null && !renderFrameCopy.IsDisposed && !renderFrameCopy.Empty())
                    {
                        if (!IsHardwareRoiAppliedToCamera && !_isApplyingHardwareRoiTransition && !_hasAuthoritativeSensorMaxSize)
                        {
                            if (UpdateSensorMaxSizeFromObservedFrame(renderFrameCopy.Width, renderFrameCopy.Height))
                            {
                                RefreshOverlayItems();
                            }
                        }

                        var bitmap = _liveRenderer.UpdateFromMat(renderFrameCopy, 1920, 1080);
                        if (bitmap != null && !ReferenceEquals(LiveImage, bitmap))
                        {
                            LiveImage = bitmap;
                        }
                        if (_cameraService.IsRunning)
                        {
                            IsCameraRunning = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[JobCameraSettings] Live render error: {ex.Message}");
                }
                finally
                {
                    renderFrameCopy?.Dispose();
                    _isRenderingFrame = false;
                }
            });
        }
        catch (Exception ex)
        {
            _isRenderingFrame = false;
        }
    }

    private void OnCameraError(object? sender, string error)
    {
        System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            StatusMessage = $"Lỗi camera: {error}";
            IsCameraRunning = false;
            Fps = 0;
            UpdateLiveViewButtonState();
        });
    }

    private void ResetSettings()
    {
        _cameraParams.Brightness = 0.0;
        _cameraParams.Contrast = 1.0;
        _cameraParams.IsGrayscale = false;
        _cameraParams.ExposureTimeUs = 10000.0f;
        _cameraParams.GainDb = 0.0f;
        _cameraParams.Gamma = 1.0f;
        _cameraParams.ReverseX = false;
        _cameraParams.ReverseY = false;
        _cameraParams.TriggerMode = CameraTriggerMode.Off;
        _cameraParams.AutoWhiteBalance = true;
        _cameraParams.PixelFormat = "Bayer GB 8";
        _cameraParams.EnableHardwareRoi = false;
        _cameraParams.RoiOffsetX = 0;
        _cameraParams.RoiOffsetY = 0;
        _cameraParams.RoiWidth = SensorMaxWidth;
        _cameraParams.RoiHeight = SensorMaxHeight;
        SetIsHardwareRoiAppliedToCamera(false);
        
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(IsGrayscale));
        OnPropertyChanged(nameof(ExposureTimeUs));
        OnPropertyChanged(nameof(GainDb));
        OnPropertyChanged(nameof(Gamma));
        OnPropertyChanged(nameof(ReverseX));
        OnPropertyChanged(nameof(ReverseY));
        OnPropertyChanged(nameof(TriggerModeOn));
        OnPropertyChanged(nameof(AutoWhiteBalance));
        OnPropertyChanged(nameof(SelectedPixelFormat));
        OnPropertyChanged(nameof(EnableHardwareRoi));
        OnPropertyChanged(nameof(RoiOffsetX));
        OnPropertyChanged(nameof(RoiOffsetY));
        OnPropertyChanged(nameof(RoiWidth));
        OnPropertyChanged(nameof(RoiHeight));

        RefreshOverlayItems();
        StatusMessage = "Đã khôi phục cài đặt mặc định.";
        _ = ApplyCameraParametersAsync();
    }

    private void SyncLightingChannels()
    {
        _lightingParams ??= new JobLightingParameters();
        _lightingParams.Channels ??= new System.Collections.Generic.List<JobLightingChannelParams>();

        int maxSupported = LightingControllerProfile.GetCapabilities(_selectedLightingControllerType).MaxChannels;
        int requestedCount = _lightingParams.ChannelCount == 8 ? 8 : 4;
        int targetCount = Math.Min(requestedCount, maxSupported);
        while (_lightingParams.Channels.Count < targetCount)
        {
            int i = _lightingParams.Channels.Count;
            _lightingParams.Channels.Add(new JobLightingChannelParams
            {
                ChannelIndex = i,
                IsEnabled = i == 0,
                Brightness = 100,
                LightingTimeMs = 100
            });
        }

        while (LightingChannels.Count < targetCount && LightingChannels.Count < _lightingParams.Channels.Count)
        {
            int idx = LightingChannels.Count;
            LightingChannels.Add(new JobCameraLightingChannelViewModel(_lightingParams.Channels[idx]));
        }
        while (LightingChannels.Count > targetCount)
        {
            LightingChannels.RemoveAt(LightingChannels.Count - 1);
        }

        for (int i = 0; i < LightingChannels.Count && i < _lightingParams.Channels.Count; i++)
        {
            LightingChannels[i].SyncFromParams(_lightingParams.Channels[i]);
        }
    }

    private async Task ApplyLightingToDeviceAsync()
    {
        if (_lightingService == null || !_lightingService.IsConnected)
        {
            StatusMessage = "❌ Bộ điều khiển đèn chưa kết nối! Vui lòng vào menu Chiếu Sáng -> Lighting Controller để kết nối trước.";
            System.Windows.MessageBox.Show(
                "Bộ điều khiển đèn (Lighting Controller) chưa kết nối!\nVui lòng vào menu Chiếu Sáng -> Lighting Controller để kết nối trước.",
                "Chưa kết nối đèn",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        try
        {
            StatusMessage = "⚡ Đang gửi thông số độ sáng xuống bộ điều khiển đèn...";
            int count = Math.Min(_lightingParams.ChannelCount == 8 ? 8 : 4, _lightingService.MaxChannels);
            var jobSnapshot = _lightingParams.Clone();
            jobSnapshot.Enabled = true;

            var res = await _lightingService.ApplyJobLightingAsync(
                jobSnapshot,
                includeLightingTime: _lightingService.Capabilities.SupportsLightingTime).ConfigureAwait(false);

            if (!res.IsSuccess)
            {
                var errMsg = !string.IsNullOrWhiteSpace(res.ErrorMessage) ? res.ErrorMessage : (res.ErrorCode ?? "Timeout/Lỗi giao tiếp");
                StatusMessage = $"❌ Lỗi gửi cấu hình đèn ({_lightingService.Capabilities.ShortName}): {errMsg}";
                return;
            }

            StatusMessage = $"✅ Đã áp dụng thông số {count} kênh đèn ({_lightingService.Capabilities.ShortName}) xuống thiết bị thành công!";
        }
        catch (Exception ex)
        {
            StatusMessage = $"❌ Lỗi khi gửi cấu hình đèn: {ex.Message}";
        }
    }

    private async Task ReadLightingFromDeviceAsync()
    {
        if (_lightingService == null || !_lightingService.IsConnected)
        {
            StatusMessage = "❌ Bộ điều khiển đèn chưa kết nối! Vui lòng vào menu Chiếu Sáng -> Lighting Controller để kết nối trước.";
            System.Windows.MessageBox.Show(
                "Bộ điều khiển đèn (Lighting Controller) chưa kết nối!\nVui lòng vào menu Chiếu Sáng -> Lighting Controller để kết nối trước.",
                "Chưa kết nối đèn",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        try
        {
            StatusMessage = "📥 Đang đọc thông số các kênh đèn từ thiết bị...";
            int count = Math.Min(_lightingParams.ChannelCount == 8 ? 8 : 4, _lightingService.MaxChannels);
            var result = await _lightingService.ReadAllParametersAsync(count).ConfigureAwait(false);
            if (result.IsSuccess && result.Data?.Channels != null)
            {
                for (int i = 0; i < count && i < result.Data.Channels.Length; i++)
                {
                    var ch = result.Data.Channels[i];
                    if (i < _lightingParams.Channels.Count)
                    {
                        _lightingParams.Channels[i].ChannelIndex = i;
                        _lightingParams.Channels[i].IsEnabled = ch.IsEnabled;
                        _lightingParams.Channels[i].Brightness = ch.Brightness;
                        _lightingParams.Channels[i].LightingTimeMs = ch.LightingTimeMs;
                    }
                    else
                    {
                        _lightingParams.Channels.Add(new JobLightingChannelParams
                        {
                            ChannelIndex = i,
                            IsEnabled = ch.IsEnabled,
                            Brightness = ch.Brightness,
                            LightingTimeMs = ch.LightingTimeMs
                        });
                    }
                }

                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    SyncLightingChannels();
                    StatusMessage = $"✅ Đã đọc thành công thông số {count} kênh đèn từ thiết bị vào Job!";
                });
            }
            else
            {
                var errMsg = !string.IsNullOrWhiteSpace(result.ErrorMessage) ? result.ErrorMessage : (result.ErrorCode ?? "Lỗi phản hồi");
                StatusMessage = $"❌ Không thể đọc thông số đèn: {errMsg}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"❌ Lỗi đọc thông số đèn: {ex.Message}";
        }
    }

    public void Dispose()
    {
        IsViewActive = false;
        _debounceTimer.Stop();
        _cameraService.FrameCaptured -= OnFrameCaptured;
        _cameraService.ErrorOccurred -= OnCameraError;
        if (_lightingService != null)
        {
            if (_lightingControllerTypeChangedHandler != null)
                _lightingService.OnControllerTypeChanged -= _lightingControllerTypeChangedHandler;
            if (_lightingConnectionStateChangedHandler != null)
                _lightingService.OnConnectionStateChanged -= _lightingConnectionStateChangedHandler;
        }
        _liveRenderer.Dispose();
        if (!_hasReleasedOnClose)
        {
            _hasReleasedOnClose = true;
            if (!_hasSaved)
            {
                _ = ReleaseLiveStreamAndApplyAsync(_originalParams);
            }
            else
            {
                _ = _cameraService.RequestLiveStreamAsync(LiveConsumerId, false);
            }
        }
    }
}

/// <summary>
/// ViewModel cho từng kênh đèn của Job trong cửa sổ JobCameraSettingsWindow.
/// </summary>
public sealed class JobCameraLightingChannelViewModel : ObservableObject
{
    private readonly JobLightingChannelParams _model;

    public int ChannelIndex => _model.ChannelIndex;
    public int ChannelNumber => ChannelIndex + 1;
    public string ChannelLabel => $"CH{ChannelNumber}";

    public bool IsEnabled
    {
        get => _model.IsEnabled;
        set
        {
            if (_model.IsEnabled == value) return;
            _model.IsEnabled = value;
            OnPropertyChanged();
        }
    }

    public int Brightness
    {
        get => _model.Brightness;
        set
        {
            int clamped = Math.Clamp(value, 0, 255);
            if (_model.Brightness == clamped) return;
            _model.Brightness = clamped;
            OnPropertyChanged();
        }
    }

    public int LightingTimeMs
    {
        get => _model.LightingTimeMs;
        set
        {
            int clamped = Math.Clamp(value, 1, 999);
            if (_model.LightingTimeMs == clamped) return;
            _model.LightingTimeMs = clamped;
            OnPropertyChanged();
        }
    }

    public JobCameraLightingChannelViewModel(JobLightingChannelParams model)
    {
        _model = model;
    }

    internal void SyncFromParams(JobLightingChannelParams param)
    {
        _model.IsEnabled = param.IsEnabled;
        _model.Brightness = param.Brightness;
        _model.LightingTimeMs = param.LightingTimeMs;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(LightingTimeMs));
    }
}
