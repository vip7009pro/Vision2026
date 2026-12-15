using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.HMI;

namespace VisionInspectionApp.UI.ViewModels.HMI;

public partial class HmiControlViewModel : ObservableObject
{
    private readonly IPlcManagerService? _plcService;
    private readonly SemaphoreSlim _writeOpLock = new(1, 1);
    private readonly HashSet<string> _registeredAddressKeys = new(StringComparer.OrdinalIgnoreCase);
    private long _lastMomentaryPressTimestamp;
    private long _momentaryOnCompletedTimestamp;
    private long _momentaryPressGeneration;
    private volatile bool _isMomentaryInFlight;
    private volatile bool _momentaryOnWriteSucceeded;
    private Task? _activeMomentaryPressTask;

    public event Action<HmiControlViewModel, string>? WriteFailed;

    [ObservableProperty]
    private HmiControlModel _model;

    [ObservableProperty]
    private HmiScreenConfig? _parentScreenConfig;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isRunMode;

    [ObservableProperty]
    private bool _isOn;

    [ObservableProperty]
    private string _currentDisplayValue = "";

    [ObservableProperty]
    private bool _isDesignerSurface = false;

    [ObservableProperty]
    private ImageSource? _currentImageSource;

    public event Action<HmiControlViewModel>? ModelPropertiesChanged;

    public bool ShowDesignerChrome => IsDesignerSurface && !IsRunMode;

    public bool ShowSelectionHandles => IsSelected && ShowDesignerChrome;

    public bool HasPlcAddress => !string.IsNullOrWhiteSpace(EffectiveReadAddress);

    public bool ShowTagAddressBadge => ShowDesignerChrome && HasPlcAddress;

    public string PlcAddressBadgeText => HasPlcAddress ? EffectiveReadAddress : "—";

    public bool ShowValueOverlay => Model.Type is HmiControlType.ValueDisplay
        or HmiControlType.NumericDisplay
        or HmiControlType.NumericInput
        or HmiControlType.TextInput;

    public bool IsLabelOnly => Model.Type == HmiControlType.Label;

    public string TypeIconKey => Model.Type switch
    {
        HmiControlType.Button => "IconSmartButton",
        HmiControlType.Lamp => "IconLightbulb",
        HmiControlType.Switch => "IconToggleOn",
        HmiControlType.Label => "IconLabel",
        HmiControlType.ValueDisplay => "IconNumbers",
        HmiControlType.NumericDisplay => "IconNumbers",
        HmiControlType.NumericInput => "IconDialpad",
        HmiControlType.TextInput => "IconTitle",
        HmiControlType.Conveyor => "IconConveyor",
        HmiControlType.Cylinder => "IconCylinder",
        HmiControlType.CustomImage => "IconImage",
        _ => "IconWidgets"
    };

    public string TypeDisplayName => Model.Type switch
    {
        HmiControlType.Button => "Button",
        HmiControlType.Lamp => "Pilot Lamp",
        HmiControlType.Switch => "Switch",
        HmiControlType.Label => "Label",
        HmiControlType.ValueDisplay => "Value Display",
        HmiControlType.NumericDisplay => "Numeric Display",
        HmiControlType.NumericInput => "Numeric Input",
        HmiControlType.TextInput => "Text Input",
        HmiControlType.Conveyor => "Conveyor",
        HmiControlType.Cylinder => "Cylinder",
        HmiControlType.CustomImage => "Custom Image",
        _ => Model.Type.ToString()
    };

    public string DataTypeDisplayShort
    {
        get
        {
            if (IsBitAddress(EffectiveReadAddress) || Model.ValueDataType == PlcDataType.Bool)
                return "Bit (Coil)";

            return Model.ValueDataType switch
            {
                PlcDataType.Int16 => "Int16 (16-bit)",
                PlcDataType.UInt16 => "UInt16 (16-bit)",
                PlcDataType.Int32 => "Int32 (32-bit DINT)",
                PlcDataType.UInt32 => "UInt32 (32-bit)",
                PlcDataType.Float => "Float (32-bit REAL)",
                PlcDataType.Double => "Double (64-bit)",
                PlcDataType.String => "String (ASCII)",
                _ => Model.ValueDataType.ToString()
            };
        }
    }

    public string ModeSummary
    {
        get
        {
            return Model.Type switch
            {
                HmiControlType.Button => HasShortcutBadge
                    ? $"{Model.ButtonBehavior} · {ShortcutKey}"
                    : Model.ButtonBehavior.ToString(),
                HmiControlType.Switch => Model.ButtonBehavior.ToString(),
                HmiControlType.NumericInput or HmiControlType.TextInput => "Read & Write",
                HmiControlType.Label => "Hiển thị tĩnh",
                _ => "Chỉ đọc (Read)"
            };
        }
    }

    public string MappingStatusText => HasPlcAddress ? "Đã ánh xạ" : "Chưa gán";

    public string LiveValueSummary
    {
        get
        {
            if (Model.Type == HmiControlType.Label)
                return "—";
            if (IsBitAddress(EffectiveReadAddress) || Model.ValueDataType == PlcDataType.Bool)
                return IsOn ? "ON" : "OFF";
            return string.IsNullOrWhiteSpace(CurrentDisplayValue) ? "—" : CurrentDisplayValue;
        }
    }

    public string EffectiveReadPlcId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Model.ReadPlcId)) return Model.ReadPlcId;
            if (ParentScreenConfig != null && !string.IsNullOrWhiteSpace(ParentScreenConfig.TargetPlcId)) return ParentScreenConfig.TargetPlcId;
            return "PLC_01";
        }
    }

    public string EffectiveWritePlcId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Model.WritePlcId)) return Model.WritePlcId;
            return EffectiveReadPlcId;
        }
    }

    public string EffectiveReadAddress
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Model.ReadTagName)) return Model.ReadTagName;
            if (!Model.UseSeparateWriteAddress && !string.IsNullOrWhiteSpace(Model.WriteTagName)) return Model.WriteTagName;
            return "";
        }
    }
    public string EffectiveWriteAddress => Model.UseSeparateWriteAddress && !string.IsNullOrWhiteSpace(Model.WriteTagName)
        ? Model.WriteTagName
        : EffectiveReadAddress;

    public string Name
    {
        get => Model.Name;
        set { if (Model.Name != value) { Model.Name = value; NotifyModelChanged(); } }
    }

    public string LabelText
    {
        get => Model.LabelText;
        set { if (Model.LabelText != value) { Model.LabelText = value; NotifyModelChanged(); } }
    }

    public double FontSize
    {
        get => Model.FontSize;
        set { if (Math.Abs(Model.FontSize - value) > 0.01) { Model.FontSize = value; NotifyModelChanged(); } }
    }

    public double X
    {
        get => Model.X;
        set { if (Math.Abs(Model.X - value) > 0.01) { Model.X = value; NotifyModelChanged(); } }
    }

    public double Y
    {
        get => Model.Y;
        set { if (Math.Abs(Model.Y - value) > 0.01) { Model.Y = value; NotifyModelChanged(); } }
    }

    public double Width
    {
        get => Model.Width;
        set { if (Math.Abs(Model.Width - value) > 0.01) { Model.Width = value; NotifyModelChanged(); } }
    }

    public double Height
    {
        get => Model.Height;
        set { if (Math.Abs(Model.Height - value) > 0.01) { Model.Height = value; NotifyModelChanged(); } }
    }

    public HmiColorTheme Theme
    {
        get => Model.Theme;
        set { if (Model.Theme != value) { Model.Theme = value; UpdateVisualState(); NotifyModelChanged(); } }
    }

    public string ReadPlcId
    {
        get => Model.ReadPlcId ?? "";
        set
        {
            var val = value ?? "";
            if (Model.ReadPlcId != val)
            {
                Model.ReadPlcId = val;
                NotifyModelChanged();
            }
        }
    }

    public string ReadTagName
    {
        get => Model.ReadTagName ?? "";
        set
        {
            var val = value ?? "";
            if (Model.ReadTagName != val)
            {
                Model.ReadTagName = val;
                NotifyModelChanged();
            }
        }
    }

    public string WritePlcId
    {
        get => Model.WritePlcId ?? "";
        set
        {
            var val = value ?? "";
            if (Model.WritePlcId != val)
            {
                Model.WritePlcId = val;
                NotifyModelChanged();
            }
        }
    }

    public string WriteTagName
    {
        get => Model.WriteTagName ?? "";
        set
        {
            var val = value ?? "";
            if (Model.WriteTagName != val)
            {
                Model.WriteTagName = val;
                NotifyModelChanged();
            }
        }
    }

    public bool UseSeparateWriteAddress
    {
        get => Model.UseSeparateWriteAddress;
        set { if (Model.UseSeparateWriteAddress != value) { Model.UseSeparateWriteAddress = value; NotifyModelChanged(); } }
    }

    public HmiButtonBehavior ButtonBehavior
    {
        get => Model.ButtonBehavior;
        set { if (Model.ButtonBehavior != value) { Model.ButtonBehavior = value; NotifyModelChanged(); } }
    }

    public string WriteValueOn
    {
        get => Model.WriteValueOn;
        set { if (Model.WriteValueOn != value) { Model.WriteValueOn = value; NotifyModelChanged(); } }
    }

    public string WriteValueOff
    {
        get => Model.WriteValueOff;
        set { if (Model.WriteValueOff != value) { Model.WriteValueOff = value; NotifyModelChanged(); } }
    }

    public HmiControlType Type
    {
        get => Model.Type;
        set
        {
            if (Model.Type != value)
            {
                Model.Type = value;
                UpdateVisualState();
                NotifyModelChanged();
            }
        }
    }

    public bool IsButtonControl => Model.Type == HmiControlType.Button;

    public string ShortcutKey
    {
        get => Model.ShortcutKey ?? "";
        set
        {
            string normalized = HmiShortcutHelper.NormalizeShortcutString(value);
            if (!string.Equals(Model.ShortcutKey ?? "", normalized, StringComparison.Ordinal))
            {
                Model.ShortcutKey = normalized;
                NotifyModelChanged();
            }
        }
    }

    public bool HasShortcutBadge => IsButtonControl && !string.IsNullOrWhiteSpace(ShortcutKey);

    public string ShortcutToolTip => HasShortcutBadge
        ? $"{DisplayLabel} (Phím tắt: {ShortcutKey})"
        : DisplayLabel;

    public HmiControlViewModel(HmiControlModel model, IPlcManagerService? plcService = null, HmiScreenConfig? parentScreenConfig = null)
    {
        _model = model;
        _plcService = plcService;
        _parentScreenConfig = parentScreenConfig;
        _currentDisplayValue = model.DefaultText;

        UpdateVisualState();
    }

    private static bool IsBitAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        string clean = address.Trim().ToUpperInvariant();
        if (clean.StartsWith("SM") || clean.StartsWith("TS") || clean.StartsWith("TC") ||
            clean.StartsWith("SS") || clean.StartsWith("SC") || clean.StartsWith("CS") ||
            clean.StartsWith("CC") || clean.StartsWith("SB") || clean.StartsWith("DX") ||
            clean.StartsWith("DY")) return true;

        char first = clean[0];
        return first == 'X' || first == 'Y' || first == 'M' || first == 'L' || first == 'F' || first == 'B';
    }

    public void EnsureDirectAddressRegistered(string address)
    {
        if (_plcService == null || string.IsNullOrWhiteSpace(address)) return;

        string plcId = EffectiveReadPlcId;
        var realPlc = _plcService.Plcs.FirstOrDefault(p =>
            string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase)) ?? _plcService.Plcs.FirstOrDefault();

        string targetPlcId = realPlc != null ? realPlc.Id : (string.IsNullOrWhiteSpace(plcId) ? "PLC_01" : plcId);

        // Chuẩn hóa DataType: Tiếp điểm Bit (X, Y, M, L, F, B...) bắt buộc là Bool để chống lỗi MC Protocol
        PlcDataType targetDataType = IsBitAddress(address) ? PlcDataType.Bool : Model.ValueDataType;

        string regKey = $"{targetPlcId}|{address.Trim()}|{targetDataType}";
        bool needRegister;
        lock (_registeredAddressKeys)
        {
            if (_plcService.Tags.Count == 0)
            {
                _registeredAddressKeys.Clear();
            }
            needRegister = _registeredAddressKeys.Add(regKey);
        }

        if (needRegister)
        {
            _plcService.EnsureTagRegistered(targetPlcId, address, targetDataType, $"HMI {Model.LabelText}", "HMI");
        }
    }

    public PlcDataType ValueDataType
    {
        get => Model.ValueDataType;
        set
        {
            if (Model.ValueDataType != value)
            {
                Model.ValueDataType = value;
                NotifyModelChanged();
                if (IsRunMode)
                {
                    EnsureDirectAddressRegistered(EffectiveReadAddress);
                }
            }
        }
    }

    public string ValueFormat
    {
        get => Model.ValueFormat;
        set { if (Model.ValueFormat != value) { Model.ValueFormat = value; NotifyModelChanged(); } }
    }

    public HmiTextAlignment Alignment
    {
        get => Model.Alignment;
        set { if (Model.Alignment != value) { Model.Alignment = value; NotifyModelChanged(); } }
    }

    public void OnPlcTagUpdated(string plcId, string tagName, object newValue)
    {
        if (_isMomentaryInFlight && Model.ButtonBehavior == HmiButtonBehavior.Momentary)
        {
            return;
        }

        string readAddr = EffectiveReadAddress;
        if (string.IsNullOrWhiteSpace(readAddr)) return;

        bool tagMatch = string.Equals(readAddr, tagName, StringComparison.OrdinalIgnoreCase);

        if (tagMatch)
        {
            DispatchOnUiThread(() => ApplyTagValueToState(newValue));
        }
    }

    private void ApplyTagValueToState(object? newValue)
    {
        bool targetIsOn = false;
        string targetDisplay = "";

        switch (Model.ValueDataType)
        {
            case PlcDataType.Bool:
                if (newValue is bool b) targetIsOn = b;
                else if (newValue is IConvertible conv)
                {
                    try { targetIsOn = conv.ToDouble(null) != 0; } catch { }
                }
                else
                {
                    string s = newValue?.ToString() ?? "";
                    targetIsOn = s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
                }
                targetDisplay = targetIsOn ? "TRUE" : "FALSE";
                break;

            case PlcDataType.Float:
            case PlcDataType.Double:
                try
                {
                    double dVal = Convert.ToDouble(newValue);
                    // Triệt tiêu số mũ subnormal cực nhỏ (như 4.4E-323 khi đọc nhầm 32-bit DWord integer)
                    if (double.IsNaN(dVal) || double.IsInfinity(dVal) || Math.Abs(dVal) < 1e-9)
                    {
                        dVal = 0;
                    }
                    targetIsOn = Math.Abs(dVal) > 0.0001;
                    string fmt = !string.IsNullOrWhiteSpace(Model.ValueFormat) ? Model.ValueFormat : "0.##";
                    targetDisplay = dVal.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture);
                }
                catch
                {
                    targetDisplay = newValue?.ToString() ?? "0";
                }
                break;

            case PlcDataType.Int16:
            case PlcDataType.UInt16:
            case PlcDataType.Int32:
            case PlcDataType.UInt32:
                try
                {
                    long iVal = Convert.ToInt64(newValue);
                    targetIsOn = iVal != 0;
                    string fmt = !string.IsNullOrWhiteSpace(Model.ValueFormat) && !Model.ValueFormat.Contains('.') ? Model.ValueFormat : "0";
                    targetDisplay = iVal.ToString(fmt);
                }
                catch
                {
                    targetDisplay = newValue?.ToString() ?? "0";
                }
                break;

            case PlcDataType.String:
                targetDisplay = newValue?.ToString() ?? "";
                targetIsOn = !string.IsNullOrWhiteSpace(targetDisplay);
                break;

            default:
                targetDisplay = newValue?.ToString() ?? "";
                targetIsOn = !string.IsNullOrWhiteSpace(targetDisplay) && targetDisplay != "0";
                break;
        }

        if (IsOn != targetIsOn) IsOn = targetIsOn;
        if (CurrentDisplayValue != targetDisplay) CurrentDisplayValue = targetDisplay;
    }

    private void DispatchOnUiThread(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action, System.Windows.Threading.DispatcherPriority.Background);
        }
        else
        {
            action();
        }
    }

    public void UpdateVisualState()
    {
        if (Model.UseCustomImage)
        {
            string imgPath = IsOn ? Model.CustomImagePathOn : Model.CustomImagePathOff;
            if (!string.IsNullOrWhiteSpace(imgPath) && File.Exists(imgPath))
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(imgPath, UriKind.Absolute);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();
                    CurrentImageSource = bmp;
                    return;
                }
                catch
                {
                    // Fallback to vector drawing on image load failure
                }
            }
        }

        // Default Vector Asset Drawing
        CurrentImageSource = HmiVectorAssets.GetAssetDrawing(Model.Type, IsOn, Model.Theme);
    }

    partial void OnIsOnChanged(bool value)
    {
        UpdateVisualState();
        OnPropertyChanged(nameof(LiveValueSummary));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSelectionHandles));
    }

    partial void OnIsDesignerSurfaceChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDesignerChrome));
        OnPropertyChanged(nameof(ShowSelectionHandles));
        OnPropertyChanged(nameof(ShowTagAddressBadge));
    }

    partial void OnCurrentDisplayValueChanged(string value)
    {
        OnPropertyChanged(nameof(LiveValueSummary));
    }

    partial void OnIsRunModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDesignerChrome));
        OnPropertyChanged(nameof(ShowSelectionHandles));
        OnPropertyChanged(nameof(ShowTagAddressBadge));
        if (value)
        {
            if (!string.IsNullOrWhiteSpace(EffectiveReadAddress)) EnsureDirectAddressRegistered(EffectiveReadAddress);
            if (!string.IsNullOrWhiteSpace(EffectiveWriteAddress)) EnsureDirectAddressRegistered(EffectiveWriteAddress);
            RefreshCurrentValueFromPlc();
        }
    }

    /// <summary>
    /// Tự động nạp giá trị hiện tại của tag từ PLC Cache hoặc đọc trực tiếp từ PLC ngay khi mở/chạy HMI
    /// </summary>
    public void RefreshCurrentValueFromPlc()
    {
        if (_isMomentaryInFlight) return;
        string readAddr = EffectiveReadAddress;
        if (string.IsNullOrWhiteSpace(readAddr) || _plcService == null) return;

        EnsureDirectAddressRegistered(readAddr);

        // 1. Kiểm tra ngay trong Cache của PLC Service (nếu PollingEngine đã quét hoặc đã có giá trị)
        var cachedVal = _plcService.GetTagValue(EffectiveReadPlcId, readAddr);
        if (cachedVal != null && cachedVal.CurrentValue != null)
        {
            OnPlcTagUpdated(EffectiveReadPlcId, readAddr, cachedVal.CurrentValue);
        }
        else
        {
            // 2. Nếu chưa có trong cache và driver đang online, nạp tức thì bất đồng bộ từ PLC
            _ = Task.Run(async () =>
            {
                try
                {
                    var val = await _plcService.ReadTagValueAsync(EffectiveReadPlcId, readAddr);
                    if (val != null && IsRunMode && !_isMomentaryInFlight)
                    {
                        OnPlcTagUpdated(EffectiveReadPlcId, readAddr, val);
                    }
                }
                catch { }
            });
        }
    }

    public async Task HandleUserInteractionAsync()
    {
        if (!IsRunMode || _plcService == null) return;

        switch (Model.Type)
        {
            case HmiControlType.Button:
            case HmiControlType.Switch:
                await ExecuteButtonOrSwitchActionAsync();
                break;

            case HmiControlType.NumericInput:
                await PromptAndSetNumericValueAsync();
                break;

            case HmiControlType.TextInput:
                await PromptAndSetTextValueAsync();
                break;
        }
    }

    public async Task HandleMouseUpAsync()
    {
        await ReleaseMomentaryAsync(bypassRunModeCheck: false);
    }

    public async Task HandlePointerCaptureLostAsync()
    {
        await ReleaseMomentaryAsync(bypassRunModeCheck: true);
    }

    /// <summary>
    /// Kích hoạt nút nhấn HMI bằng phím tắt vật lý (hỗ trợ cả khi màn hình HMI trong Tool Editor đang ẩn).
    /// </summary>
    public async Task HandleShortcutKeyDownAsync(bool bypassRunModeCheck = false)
    {
        if ((!IsRunMode && !bypassRunModeCheck) || _plcService == null) return;
        if (Model.Type != HmiControlType.Button) return;

        // Khi HMI đang ẩn (IsRunMode = false), đồng bộ trước trạng thái hiện có từ PLC Cache để Toggle đảo đúng bit
        if (!IsRunMode && Model.ButtonBehavior == HmiButtonBehavior.Toggle)
        {
            string readAddr = EffectiveReadAddress;
            if (!string.IsNullOrWhiteSpace(readAddr))
            {
                var cachedVal = _plcService.GetTagValue(EffectiveReadPlcId, readAddr);
                if (cachedVal?.CurrentValue != null)
                {
                    ApplyTagValueToState(cachedVal.CurrentValue);
                }
            }
        }

        await ExecuteButtonOrSwitchActionAsync();
    }

    /// <summary>
    /// Nhả nút nhấn HMI Momentary khi người dùng nhả phím tắt vật lý trên bàn phím.
    /// </summary>
    public async Task HandleShortcutKeyUpAsync(bool bypassRunModeCheck = false)
    {
        if (Model.Type != HmiControlType.Button) return;
        await ReleaseMomentaryAsync(bypassRunModeCheck);
    }

    private async Task ReleaseMomentaryAsync(bool bypassRunModeCheck)
    {
        if (_plcService == null) return;
        if (Model.Type is not (HmiControlType.Button or HmiControlType.Switch) ||
            Model.ButtonBehavior != HmiButtonBehavior.Momentary)
        {
            return;
        }

        if (!IsRunMode && !bypassRunModeCheck && !_isMomentaryInFlight) return;
        if (!_isMomentaryInFlight && Volatile.Read(ref _activeMomentaryPressTask) == null) return;

        long pressGeneration = Interlocked.Read(ref _momentaryPressGeneration);

        var pendingPress = Volatile.Read(ref _activeMomentaryPressTask);
        if (pendingPress != null && !pendingPress.IsCompleted)
        {
            try
            {
                await pendingPress;
            }
            catch
            {
            }
        }

        if (Interlocked.Read(ref _momentaryPressGeneration) != pressGeneration)
        {
            return;
        }

        if (!_momentaryOnWriteSucceeded)
        {
            IsOn = false;
            _isMomentaryInFlight = false;
            return;
        }

        // Đảm bảo xung ON tồn tại tối thiểu 100ms trên PLC SAU KHI lệnh ghi ON đã hoàn tất xuống PLC,
        // tránh việc ON bị nghẽn và OFF ghi ngay sau đó 1-2ms làm PLC miss cạnh lên (LDP/PLS).
        long onCompletedAt = Volatile.Read(ref _momentaryOnCompletedTimestamp);
        long elapsedAfterOn = onCompletedAt > 0
            ? Environment.TickCount64 - onCompletedAt
            : Environment.TickCount64 - _lastMomentaryPressTimestamp;
        const int minHoldMs = 100;
        if (elapsedAfterOn < minHoldMs)
        {
            await Task.Delay((int)(minHoldMs - elapsedAfterOn));
        }

        // Bỏ qua lệnh nhả cũ nếu người dùng đã bấm giữ lượt mới trong lúc chờ minHoldMs
        if (Interlocked.Read(ref _momentaryPressGeneration) != pressGeneration)
        {
            return;
        }

        await _writeOpLock.WaitAsync();
        try
        {
            if (Interlocked.Read(ref _momentaryPressGeneration) != pressGeneration)
            {
                return;
            }

            IsOn = false;
            object writeVal = ParseWriteValue(!string.IsNullOrWhiteSpace(Model.WriteValueOff) ? Model.WriteValueOff : "False");
            string writeAddr = EffectiveWriteAddress;
            if (!string.IsNullOrWhiteSpace(writeAddr))
            {
                EnsureDirectAddressRegistered(writeAddr);
                bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, writeVal);
                if (!ok)
                {
                    NotifyWriteFailure(writeAddr, writeVal);
                }
            }
        }
        finally
        {
            if (Interlocked.Read(ref _momentaryPressGeneration) == pressGeneration)
            {
                _isMomentaryInFlight = false;
            }
            _writeOpLock.Release();
        }
    }

    private async Task<bool> WriteTagWithRetryAsync(string plcId, string writeAddr, object value)
    {
        if (_plcService == null) return false;

        bool ok = await _plcService.WriteTagValueAsync(plcId, writeAddr, value);
        if (!ok)
        {
            await Task.Delay(35);
            ok = await _plcService.WriteTagValueAsync(plcId, writeAddr, value);
        }

        return ok;
    }

    private void NotifyWriteFailure(string writeAddr, object value)
    {
        string msg = $"⚠️ [HMI] Ghi nút '{DisplayLabel}' ({EffectiveWritePlcId}.{writeAddr} = {value}) xuống PLC thất bại — PLC đang bận hoặc mất kết nối.";
        WriteFailed?.Invoke(this, msg);
    }

    private object ParseWriteValue(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return false;
        string s = rawValue.Trim();
        if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
        if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
        if (int.TryParse(s, out int intVal)) return intVal;
        if (double.TryParse(s, out double dblVal)) return dblVal;
        return rawValue;
    }

    private async Task ExecuteButtonOrSwitchActionAsync()
    {
        if (_plcService == null) return;
        string writeAddr = EffectiveWriteAddress;
        if (string.IsNullOrWhiteSpace(writeAddr)) return;

        EnsureDirectAddressRegistered(writeAddr);

        switch (Model.ButtonBehavior)
        {
            case HmiButtonBehavior.Momentary:
                _lastMomentaryPressTimestamp = Environment.TickCount64;
                long pressGeneration = Interlocked.Increment(ref _momentaryPressGeneration);
                _isMomentaryInFlight = true;
                _momentaryOnWriteSucceeded = false;
                Volatile.Write(ref _momentaryOnCompletedTimestamp, 0);
                IsOn = true;
                object valOn = ParseWriteValue(!string.IsNullOrWhiteSpace(Model.WriteValueOn) ? Model.WriteValueOn : "True");
                Task pressTask = RunMomentaryPressCoreAsync(pressGeneration, writeAddr, valOn);
                Volatile.Write(ref _activeMomentaryPressTask, pressTask);
                await pressTask;
                break;

            case HmiButtonBehavior.Toggle:
                await _writeOpLock.WaitAsync();
                try
                {
                    bool previousIsOn = IsOn;
                    IsOn = !previousIsOn;
                    object targetVal = IsOn
                        ? ParseWriteValue(!string.IsNullOrWhiteSpace(Model.WriteValueOn) ? Model.WriteValueOn : "True")
                        : ParseWriteValue(!string.IsNullOrWhiteSpace(Model.WriteValueOff) ? Model.WriteValueOff : "False");

                    bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, targetVal);
                    if (!ok)
                    {
                        IsOn = previousIsOn;
                        NotifyWriteFailure(writeAddr, targetVal);
                    }
                }
                finally
                {
                    _writeOpLock.Release();
                }
                break;

            case HmiButtonBehavior.SetTrue:
                await _writeOpLock.WaitAsync();
                try
                {
                    bool previousIsOn = IsOn;
                    IsOn = true;
                    bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, true);
                    if (!ok)
                    {
                        IsOn = previousIsOn;
                        NotifyWriteFailure(writeAddr, true);
                    }
                }
                finally
                {
                    _writeOpLock.Release();
                }
                break;

            case HmiButtonBehavior.SetFalse:
                await _writeOpLock.WaitAsync();
                try
                {
                    bool previousIsOn = IsOn;
                    IsOn = false;
                    bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, false);
                    if (!ok)
                    {
                        IsOn = previousIsOn;
                        NotifyWriteFailure(writeAddr, false);
                    }
                }
                finally
                {
                    _writeOpLock.Release();
                }
                break;
        }
    }

    private async Task RunMomentaryPressCoreAsync(long pressGeneration, string writeAddr, object valOn)
    {
        await _writeOpLock.WaitAsync();
        try
        {
            if (Interlocked.Read(ref _momentaryPressGeneration) != pressGeneration)
            {
                return;
            }

            bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, valOn);
            if (Interlocked.Read(ref _momentaryPressGeneration) != pressGeneration)
            {
                return;
            }

            _momentaryOnWriteSucceeded = ok;
            if (ok)
            {
                Volatile.Write(ref _momentaryOnCompletedTimestamp, Environment.TickCount64);
            }
            else
            {
                IsOn = false;
                _isMomentaryInFlight = false;
                NotifyWriteFailure(writeAddr, valOn);
            }
        }
        finally
        {
            _writeOpLock.Release();
        }
    }

    public string DisplayLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Model.LabelText))
                return Model.LabelText;

            string addr = EffectiveReadAddress;
            if (!string.IsNullOrWhiteSpace(addr))
                return $"{Model.Name} [{addr}]";

            return Model.Name;
        }
    }

    public void NotifyModelChanged()
    {
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(LabelText));
        OnPropertyChanged(nameof(FontSize));
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Width));
        OnPropertyChanged(nameof(Height));
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(ReadPlcId));
        OnPropertyChanged(nameof(ReadTagName));
        OnPropertyChanged(nameof(WritePlcId));
        OnPropertyChanged(nameof(WriteTagName));
        OnPropertyChanged(nameof(UseSeparateWriteAddress));
        OnPropertyChanged(nameof(ButtonBehavior));
        OnPropertyChanged(nameof(WriteValueOn));
        OnPropertyChanged(nameof(WriteValueOff));
        OnPropertyChanged(nameof(ValueDataType));
        OnPropertyChanged(nameof(ValueFormat));
        OnPropertyChanged(nameof(Alignment));
        OnPropertyChanged(nameof(Type));
        OnPropertyChanged(nameof(IsButtonControl));
        OnPropertyChanged(nameof(ShortcutKey));
        OnPropertyChanged(nameof(HasShortcutBadge));
        OnPropertyChanged(nameof(ShortcutToolTip));
        OnPropertyChanged(nameof(DisplayLabel));
        OnPropertyChanged(nameof(EffectiveReadPlcId));
        OnPropertyChanged(nameof(EffectiveWritePlcId));
        OnPropertyChanged(nameof(EffectiveReadAddress));
        OnPropertyChanged(nameof(EffectiveWriteAddress));
        OnPropertyChanged(nameof(HasPlcAddress));
        OnPropertyChanged(nameof(PlcAddressBadgeText));
        OnPropertyChanged(nameof(ShowTagAddressBadge));
        OnPropertyChanged(nameof(ShowValueOverlay));
        OnPropertyChanged(nameof(IsLabelOnly));
        OnPropertyChanged(nameof(TypeIconKey));
        OnPropertyChanged(nameof(TypeDisplayName));
        OnPropertyChanged(nameof(DataTypeDisplayShort));
        OnPropertyChanged(nameof(ModeSummary));
        OnPropertyChanged(nameof(MappingStatusText));
        OnPropertyChanged(nameof(LiveValueSummary));
        if (IsRunMode)
        {
            EnsureDirectAddressRegistered(EffectiveReadAddress);
        }
        ModelPropertiesChanged?.Invoke(this);
    }

    private async Task PromptAndSetNumericValueAsync()
    {
        if (_plcService == null) return;

        string title = $"Nhập giá trị số cho '{Model.Name}'";
        string prompt = $"Nhập giá trị (Từ {Model.MinValue} đến {Model.MaxValue}):";
        string defaultValue = CurrentDisplayValue;

        string resultStr = Microsoft.VisualBasic.Interaction.InputBox(prompt, title, defaultValue);
        if (double.TryParse(resultStr, out double numVal))
        {
            if (numVal >= Model.MinValue && numVal <= Model.MaxValue)
            {
                string prevDisplay = CurrentDisplayValue;
                CurrentDisplayValue = numVal.ToString();
                string writeAddr = EffectiveWriteAddress;
                if (!string.IsNullOrWhiteSpace(writeAddr))
                {
                    EnsureDirectAddressRegistered(writeAddr);
                    await _writeOpLock.WaitAsync();
                    try
                    {
                        bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, numVal);
                        if (!ok)
                        {
                            CurrentDisplayValue = prevDisplay;
                            NotifyWriteFailure(writeAddr, numVal);
                        }
                    }
                    finally
                    {
                        _writeOpLock.Release();
                    }
                }
            }
        }
    }

    private async Task PromptAndSetTextValueAsync()
    {
        if (_plcService == null) return;

        string title = $"Nhập chuỗi ký tự cho '{Model.Name}'";
        string prompt = "Nhập văn bản:";
        string defaultValue = CurrentDisplayValue;

        string resultStr = Microsoft.VisualBasic.Interaction.InputBox(prompt, title, defaultValue);
        if (resultStr != null)
        {
            string prevDisplay = CurrentDisplayValue;
            CurrentDisplayValue = resultStr;
            string writeAddr = EffectiveWriteAddress;
            if (!string.IsNullOrWhiteSpace(writeAddr))
            {
                EnsureDirectAddressRegistered(writeAddr);
                await _writeOpLock.WaitAsync();
                try
                {
                    bool ok = await WriteTagWithRetryAsync(EffectiveWritePlcId, writeAddr, resultStr);
                    if (!ok)
                    {
                        CurrentDisplayValue = prevDisplay;
                        NotifyWriteFailure(writeAddr, resultStr);
                    }
                }
                finally
                {
                    _writeOpLock.Release();
                }
            }
        }
    }
}
