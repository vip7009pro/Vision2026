using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Application.PLC.Services;
using VisionInspectionApp.Models;
using VisionInspectionApp.UI.Services;

namespace VisionInspectionApp.UI.ViewModels.HMI;

public sealed class HmiToolboxItem
{
    public HmiControlType Type { get; init; }
    public string Title { get; init; } = "";
    public string IconKey { get; init; } = "IconWidgets";
    public string ToolTip { get; init; } = "";
    public string Category { get; init; } = "";
    public string Keywords { get; init; } = "";
}

public sealed class HmiAlarmItem
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string Severity { get; init; } = "WARN";
    public string Source { get; init; } = "";
    public string Message { get; init; } = "";
    public string TimeText => Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

public partial class HmiManagerViewModel
{
    private const int MaxConnectionLogItems = 200;
    private const int MaxPlcAlarmHistory = 40;

    private static readonly IReadOnlyList<HmiToolboxItem> AllToolboxItems = new List<HmiToolboxItem>
    {
        // Nhóm 1: Điều khiển & Nhập liệu
        new() { Type = HmiControlType.Button, Title = "Nút Bấm", IconKey = "IconSmartButton", Category = "Control", ToolTip = "Tạo nút bấm Momentary, Toggle, SetTrue/False", Keywords = "nut bam button push momentary toggle phim tat" },
        new() { Type = HmiControlType.Switch, Title = "Công Tắc", IconKey = "IconToggleOn", Category = "Control", ToolTip = "Tạo công tắc gạt ON/OFF", Keywords = "cong tac switch toggle gat" },
        new() { Type = HmiControlType.NumericInput, Title = "Nhập Số", IconKey = "IconDialpad", Category = "Control", ToolTip = "Tạo ô nhập giá trị số xuống PLC", Keywords = "nhap so numeric input number" },
        new() { Type = HmiControlType.TextInput, Title = "Nhập Chuỗi", IconKey = "IconTitle", Category = "Control", ToolTip = "Tạo ô nhập văn bản xuống PLC", Keywords = "nhap chuoi text input string" },

        // Nhóm 2: Hiển thị & Giám sát
        new() { Type = HmiControlType.ValueDisplay, Title = "Hiển Thị Số", IconKey = "IconNumbers", Category = "Display", ToolTip = "Tạo ô hiển thị đọc giá trị PLC (Bool, Float, Int16, Int32, String)", Keywords = "hien thi so value display numeric monitor" },
        new() { Type = HmiControlType.Label, Title = "Nhãn Chữ", IconKey = "IconLabel", Category = "Display", ToolTip = "Tạo nhãn tiêu đề / văn bản tĩnh", Keywords = "nhan chu label text tieu de" },
        new() { Type = HmiControlType.Lamp, Title = "Đèn Báo", IconKey = "IconLightbulb", Category = "Display", ToolTip = "Tạo đèn báo trạng thái tín hiệu PLC", Keywords = "den bao pilot lamp indicator led" },

        // Nhóm 3: Cơ khí & Đồ họa
        new() { Type = HmiControlType.Conveyor, Title = "Băng Tải", IconKey = "IconConveyor", Category = "Mechanical", ToolTip = "Tạo băng tải động (Conveyor)", Keywords = "bang tai conveyor belt" },
        new() { Type = HmiControlType.Cylinder, Title = "Xi Lanh", IconKey = "IconCylinder", Category = "Mechanical", ToolTip = "Tạo xilanh khí nén duỗi/thu", Keywords = "xi lanh cylinder actuator" },
        new() { Type = HmiControlType.CustomImage, Title = "Ảnh Custom", IconKey = "IconImage", Category = "Mechanical", ToolTip = "Thêm ảnh tùy chỉnh từ bên ngoài", Keywords = "anh custom image hinh anh icon" }
    };

    private readonly HashSet<HmiControlViewModel> _subscribedControls = new();
    private readonly List<HmiAlarmItem> _runtimePlcAlarms = new();
    private bool _workspaceFeaturesInitialized;
    private EventHandler<string>? _plcConnectedHandler;
    private EventHandler<string>? _plcDisconnectedHandler;
    private EventHandler<(string PlcId, string Message)>? _plcErrorHandler;
    private EventHandler<PlcLogEntry>? _plcLogAddedHandler;

    [ObservableProperty]
    private bool _isDesignerSurface = false;

    [ObservableProperty]
    private string _toolboxSearchText = "";

    [ObservableProperty]
    private int _activeCanvasTabIndex = 0;

    [ObservableProperty]
    private double _canvasZoom = 1.0;

    [ObservableProperty]
    private bool _isBottomDrawerExpanded = true;

    [ObservableProperty]
    private int _activeDrawerTabIndex = 0;

    [ObservableProperty]
    private int _mappedControlsCount;

    [ObservableProperty]
    private int _totalControlsCount;

    [ObservableProperty]
    private string _activePlcStatusText = "PLC_01 · Simulation";

    [ObservableProperty]
    private string _activePlcShortStatus = "PLC_01: SIM";

    [ObservableProperty]
    private string _activePlcEndpointText = "MC Protocol · Chưa kết nối";

    [ObservableProperty]
    private string _activePlcDriverSummary = "Mitsubishi MC";

    [ObservableProperty]
    private bool _isActivePlcConnected;

    public ObservableCollection<HmiToolboxItem> ControlToolboxItems { get; } = new();
    public ObservableCollection<HmiToolboxItem> DisplayToolboxItems { get; } = new();
    public ObservableCollection<HmiToolboxItem> MechanicalToolboxItems { get; } = new();
    public ObservableCollection<HmiAlarmItem> SystemAlarms { get; } = new();
    public ObservableCollection<PlcLogEntry> ConnectionLogs { get; } = new();

    public bool HasControlToolboxItems => ControlToolboxItems.Count > 0;
    public bool HasDisplayToolboxItems => DisplayToolboxItems.Count > 0;
    public bool HasMechanicalToolboxItems => MechanicalToolboxItems.Count > 0;
    public bool HasNoToolboxMatches => !HasControlToolboxItems && !HasDisplayToolboxItems && !HasMechanicalToolboxItems;

    public int SystemAlarmsCount => SystemAlarms.Count;
    public bool HasNoSystemAlarms => SystemAlarms.Count == 0;
    public int ConnectionLogsCount => ConnectionLogs.Count;

    public string ModeBadgeText => IsRunMode ? "VẬN HÀNH" : "THIẾT KẾ";
    public string ScreenResolutionText => $"{ScreenConfig.Width:0} × {ScreenConfig.Height:0}";
    public string ScreenTitleUpperText => string.IsNullOrWhiteSpace(ScreenConfig.ScreenName)
        ? "MÀN HÌNH CHÍNH HMI"
        : ScreenConfig.ScreenName.ToUpper(CultureInfo.CurrentCulture);
    public string SnapGridButtonText => ScreenConfig.ShowGrid ? $"Bắt lưới {ScreenConfig.GridSize:0}px" : "Lưới: Tắt";
    public bool ShowCanvasDotGrid => ScreenConfig.ShowGrid && !IsRunMode;
    public string CanvasZoomText => $"{CanvasZoom * 100:0}%";

    public string SelectedControlCoordsText => SelectedControl != null
        ? $"X: {SelectedControl.X:0}  Y: {SelectedControl.Y:0}  W: {SelectedControl.Width:0}  H: {SelectedControl.Height:0}"
        : "Chưa chọn thiết bị";

    public string CanvasSelectionFooterText => SelectedControl != null
        ? $"Đang chọn: {SelectedControl.Name} ({SelectedControl.TypeDisplayName}{(SelectedControl.HasPlcAddress ? $" · {SelectedControl.EffectiveReadAddress}" : "")})"
        : $"Chưa chọn thiết bị · Tổng {Controls.Count} đối tượng";

    public string ScreenName
    {
        get => ScreenConfig.ScreenName;
        set
        {
            string normalized = value ?? "";
            if (!string.Equals(ScreenConfig.ScreenName, normalized, StringComparison.Ordinal))
            {
                ScreenConfig.ScreenName = normalized;
                IsDirty = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScreenTitleUpperText));
            }
        }
    }

    public string ScreenTargetPlcId
    {
        get => ScreenConfig.TargetPlcId;
        set
        {
            string normalized = value ?? "";
            if (!string.Equals(ScreenConfig.TargetPlcId, normalized, StringComparison.Ordinal))
            {
                ScreenConfig.TargetPlcId = normalized;
                IsDirty = true;
                OnPropertyChanged();
                RefreshActivePlcStatus();
                foreach (var ctrl in Controls)
                {
                    ctrl.NotifyModelChanged();
                }
            }
        }
    }

    public double ScreenWidth
    {
        get => ScreenConfig.Width;
        set
        {
            double clamped = Math.Max(320, Math.Min(4096, Math.Round(value)));
            if (Math.Abs(ScreenConfig.Width - clamped) > 0.01)
            {
                ScreenConfig.Width = clamped;
                IsDirty = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScreenResolutionText));
            }
        }
    }

    public double ScreenHeight
    {
        get => ScreenConfig.Height;
        set
        {
            double clamped = Math.Max(240, Math.Min(2160, Math.Round(value)));
            if (Math.Abs(ScreenConfig.Height - clamped) > 0.01)
            {
                ScreenConfig.Height = clamped;
                IsDirty = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScreenResolutionText));
            }
        }
    }

    public double ScreenGridSize
    {
        get => ScreenConfig.GridSize;
        set
        {
            double clamped = Math.Max(2, Math.Min(100, Math.Round(value)));
            if (Math.Abs(ScreenConfig.GridSize - clamped) > 0.01)
            {
                ScreenConfig.GridSize = clamped;
                IsDirty = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SnapGridButtonText));
            }
        }
    }

    public bool ScreenShowGrid
    {
        get => ScreenConfig.ShowGrid;
        set
        {
            if (ScreenConfig.ShowGrid != value)
            {
                ScreenConfig.ShowGrid = value;
                IsDirty = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowCanvasDotGrid));
                OnPropertyChanged(nameof(SnapGridButtonText));
            }
        }
    }

    public string ScreenBackgroundHex
    {
        get => ScreenConfig.BackgroundHex;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "#12151C" : value.Trim();
            if (!string.Equals(ScreenConfig.BackgroundHex, normalized, StringComparison.Ordinal))
            {
                ScreenConfig.BackgroundHex = normalized;
                IsDirty = true;
                OnPropertyChanged();
            }
        }
    }

    private void InitializeWorkspaceFeatures()
    {
        if (_workspaceFeaturesInitialized) return;
        _workspaceFeaturesInitialized = true;

        Controls.CollectionChanged += Controls_CollectionChanged;
        ApplyToolboxFilter();
        SyncControlSubscriptions();
        UpdateMappedCounts();

        if (_plcService != null)
        {
            _plcConnectedHandler = (_, _) => DispatchOnUiThread(RefreshActivePlcStatus);
            _plcDisconnectedHandler = (_, _) => DispatchOnUiThread(RefreshActivePlcStatus);
            _plcErrorHandler = (_, err) => DispatchOnUiThread(() => AddPlcAlarm("ERROR", err.PlcId, err.Message));

            _plcService.OnConnected += _plcConnectedHandler;
            _plcService.OnDisconnected += _plcDisconnectedHandler;
            _plcService.OnError += _plcErrorHandler;

            if (_plcService.Logger != null)
            {
                foreach (var log in _plcService.Logger.Logs.TakeLast(MaxConnectionLogItems))
                {
                    ConnectionLogs.Add(log);
                }
                OnPropertyChanged(nameof(ConnectionLogsCount));

                _plcLogAddedHandler = (_, entry) => DispatchOnUiThread(() => AppendConnectionLog(entry));
                _plcService.Logger.OnLogAdded += _plcLogAddedHandler;
            }
        }

        RefreshActivePlcStatus();
        RefreshSystemAlarms();
    }

    public void DisposeWorkspaceSubscriptions()
    {
        Controls.CollectionChanged -= Controls_CollectionChanged;
        foreach (var ctrl in _subscribedControls.ToArray())
        {
            ctrl.ModelPropertiesChanged -= Control_ModelPropertiesChanged;
            ctrl.WriteFailed -= Control_WriteFailed;
        }
        _subscribedControls.Clear();

        if (_plcService != null)
        {
            if (_plcConnectedHandler != null) _plcService.OnConnected -= _plcConnectedHandler;
            if (_plcDisconnectedHandler != null) _plcService.OnDisconnected -= _plcDisconnectedHandler;
            if (_plcErrorHandler != null) _plcService.OnError -= _plcErrorHandler;
            if (_plcService.Logger != null && _plcLogAddedHandler != null)
            {
                _plcService.Logger.OnLogAdded -= _plcLogAddedHandler;
            }
        }
    }

    public void SetDesignerSurface(bool isDesigner)
    {
        IsDesignerSurface = isDesigner;
        foreach (var ctrl in Controls)
        {
            ctrl.IsDesignerSurface = isDesigner;
        }
    }

    partial void OnIsDesignerSurfaceChanged(bool value)
    {
        foreach (var ctrl in Controls)
        {
            ctrl.IsDesignerSurface = value;
        }
    }

    partial void OnToolboxSearchTextChanged(string value)
    {
        ApplyToolboxFilter();
    }

    partial void OnCanvasZoomChanged(double value)
    {
        OnPropertyChanged(nameof(CanvasZoomText));
    }

    private void NotifyWorkspaceStateChanged()
    {
        OnPropertyChanged(nameof(ModeBadgeText));
        OnPropertyChanged(nameof(ShowCanvasDotGrid));
        OnPropertyChanged(nameof(ScreenName));
        OnPropertyChanged(nameof(ScreenTitleUpperText));
        OnPropertyChanged(nameof(ScreenTargetPlcId));
        OnPropertyChanged(nameof(ScreenWidth));
        OnPropertyChanged(nameof(ScreenHeight));
        OnPropertyChanged(nameof(ScreenGridSize));
        OnPropertyChanged(nameof(ScreenShowGrid));
        OnPropertyChanged(nameof(ScreenBackgroundHex));
        OnPropertyChanged(nameof(ScreenResolutionText));
        OnPropertyChanged(nameof(SnapGridButtonText));
        NotifySelectedControlGeometryChanged();
        RefreshActivePlcStatus();
        UpdateMappedCounts();
        RefreshSystemAlarms();
    }

    public void NotifySelectedControlGeometryChanged()
    {
        OnPropertyChanged(nameof(SelectedControlCoordsText));
        OnPropertyChanged(nameof(CanvasSelectionFooterText));
    }

    private void Controls_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncControlSubscriptions();
        UpdateMappedCounts();
        NotifySelectedControlGeometryChanged();
        RefreshSystemAlarms();
    }

    private void SyncControlSubscriptions()
    {
        var currentSet = new HashSet<HmiControlViewModel>(Controls);
        foreach (var removed in _subscribedControls.Where(c => !currentSet.Contains(c)).ToArray())
        {
            removed.ModelPropertiesChanged -= Control_ModelPropertiesChanged;
            removed.WriteFailed -= Control_WriteFailed;
            _subscribedControls.Remove(removed);
        }

        foreach (var ctrl in Controls)
        {
            ctrl.IsDesignerSurface = IsDesignerSurface;
            if (_subscribedControls.Add(ctrl))
            {
                ctrl.ModelPropertiesChanged += Control_ModelPropertiesChanged;
                ctrl.WriteFailed += Control_WriteFailed;
            }
        }
    }

    private void Control_ModelPropertiesChanged(HmiControlViewModel ctrl)
    {
        UpdateMappedCounts();
        if (ReferenceEquals(ctrl, SelectedControl))
        {
            NotifySelectedControlGeometryChanged();
        }
        RefreshSystemAlarms();
    }

    private void Control_WriteFailed(HmiControlViewModel ctrl, string message)
    {
        DispatchOnUiThread(() =>
        {
            StatusMessage = message;
            StatusBrush = System.Windows.Media.Brushes.Red;
            AddPlcAlarm("ERROR", ctrl.EffectiveWritePlcId, message);
            WriteErrorOccurred?.Invoke(this, message);
        });
    }

    private void UpdateMappedCounts()
    {
        TotalControlsCount = Controls.Count;
        MappedControlsCount = Controls.Count(c => c.HasPlcAddress);
    }

    public void ApplyControlResize(HmiControlViewModel ctrl, double newX, double newY, double newW, double newH)
    {
        if (ctrl == null || IsRunMode) return;

        double minW = 40;
        double minH = 36;
        double maxW = Math.Max(minW, ScreenConfig.Width);
        double maxH = Math.Max(minH, ScreenConfig.Height);

        newW = Math.Max(minW, Math.Min(maxW, newW));
        newH = Math.Max(minH, Math.Min(maxH, newH));

        if (ScreenConfig.ShowGrid && ScreenConfig.GridSize > 1)
        {
            double grid = ScreenConfig.GridSize;
            newX = Math.Round(newX / grid) * grid;
            newY = Math.Round(newY / grid) * grid;
            newW = Math.Round(newW / grid) * grid;
            newH = Math.Round(newH / grid) * grid;

            if (newW < minW) newW = Math.Ceiling(minW / grid) * grid;
            if (newH < minH) newH = Math.Ceiling(minH / grid) * grid;
        }

        newW = Math.Max(minW, Math.Min(maxW, newW));
        newH = Math.Max(minH, Math.Min(maxH, newH));
        newX = Math.Max(0, Math.Min(ScreenConfig.Width - newW, newX));
        newY = Math.Max(0, Math.Min(ScreenConfig.Height - newH, newY));

        ctrl.Model.X = newX;
        ctrl.Model.Y = newY;
        ctrl.Model.Width = newW;
        ctrl.Model.Height = newH;
        ctrl.NotifyModelChanged();
        IsDirty = true;
        NotifySelectedControlGeometryChanged();
    }

    public void CommitControlGeometryUndoAction(IReadOnlyList<(HmiControlViewModel Ctrl, double OldX, double OldY, double OldW, double OldH)> beforeSnapshots)
    {
        if (beforeSnapshots == null || beforeSnapshots.Count == 0) return;

        var diffs = beforeSnapshots
            .Select(s => (
                s.Ctrl,
                s.OldX, s.OldY, s.OldW, s.OldH,
                NewX: s.Ctrl.Model.X, NewY: s.Ctrl.Model.Y, NewW: s.Ctrl.Model.Width, NewH: s.Ctrl.Model.Height))
            .Where(d => Math.Abs(d.OldX - d.NewX) > 0.01 ||
                        Math.Abs(d.OldY - d.NewY) > 0.01 ||
                        Math.Abs(d.OldW - d.NewW) > 0.01 ||
                        Math.Abs(d.OldH - d.NewH) > 0.01)
            .ToList();

        if (diffs.Count == 0) return;

        // Trạng thái hiện tại đã là New*, chỉ đẩy vào undo stack (không chạy lại doAction lúc đăng ký nếu dùng action trực tiếp? UndoRedoManager.Execute luôn chạy doAction).
        _undoManager.Execute(new UndoRedoManager.DelegateAction(
            doAction: () =>
            {
                foreach (var d in diffs)
                {
                    d.Ctrl.Model.X = d.NewX;
                    d.Ctrl.Model.Y = d.NewY;
                    d.Ctrl.Model.Width = d.NewW;
                    d.Ctrl.Model.Height = d.NewH;
                    d.Ctrl.NotifyModelChanged();
                }
                IsDirty = true;
                NotifySelectedControlGeometryChanged();
            },
            undoAction: () =>
            {
                foreach (var d in diffs)
                {
                    d.Ctrl.Model.X = d.OldX;
                    d.Ctrl.Model.Y = d.OldY;
                    d.Ctrl.Model.Width = d.OldW;
                    d.Ctrl.Model.Height = d.OldH;
                    d.Ctrl.NotifyModelChanged();
                }
                IsDirty = true;
                NotifySelectedControlGeometryChanged();
            }));
    }

    public void ApplyToolboxFilter()
    {
        string query = NormalizeSearchText(ToolboxSearchText);
        bool Matches(HmiToolboxItem item)
        {
            if (string.IsNullOrEmpty(query)) return true;
            return NormalizeSearchText(item.Title).Contains(query, StringComparison.Ordinal) ||
                   NormalizeSearchText(item.Keywords).Contains(query, StringComparison.Ordinal) ||
                   item.Type.ToString().ToLowerInvariant().Contains(query, StringComparison.Ordinal);
        }

        ControlToolboxItems.Clear();
        DisplayToolboxItems.Clear();
        MechanicalToolboxItems.Clear();

        foreach (var item in AllToolboxItems)
        {
            if (!Matches(item)) continue;
            switch (item.Category)
            {
                case "Control": ControlToolboxItems.Add(item); break;
                case "Display": DisplayToolboxItems.Add(item); break;
                case "Mechanical": MechanicalToolboxItems.Add(item); break;
            }
        }

        OnPropertyChanged(nameof(HasControlToolboxItems));
        OnPropertyChanged(nameof(HasDisplayToolboxItems));
        OnPropertyChanged(nameof(HasMechanicalToolboxItems));
        OnPropertyChanged(nameof(HasNoToolboxMatches));
    }

    private static string NormalizeSearchText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string formD = input.Trim().ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public void RefreshActivePlcStatus()
    {
        string targetId = ScreenConfig?.TargetPlcId ?? "";
        var plc = _plcService?.Plcs.FirstOrDefault(p =>
                      string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(p.Name, targetId, StringComparison.OrdinalIgnoreCase))
                  ?? _plcService?.Plcs.FirstOrDefault();

        if (plc == null)
        {
            string fallbackName = string.IsNullOrWhiteSpace(targetId) ? "PLC_01" : targetId;
            IsActivePlcConnected = false;
            ActivePlcStatusText = $"{fallbackName} · Simulation";
            ActivePlcShortStatus = $"{fallbackName}: STANDBY";
            ActivePlcEndpointText = "MC Protocol · Chưa kết nối";
            ActivePlcDriverSummary = "Mitsubishi MC";
            return;
        }

        string name = string.IsNullOrWhiteSpace(plc.Name) ? plc.Id : plc.Name;
        string cpuSuffix = string.IsNullOrWhiteSpace(plc.CpuName) ? plc.DriverType.ToString() : plc.CpuName;
        bool connected = plc.State == PlcConnectionState.Connected;
        IsActivePlcConnected = connected;

        ActivePlcStatusText = $"{name} · {cpuSuffix}";
        ActivePlcShortStatus = $"{name}: {plc.State.ToString().ToUpperInvariant()}";
        ActivePlcEndpointText = $"{plc.DriverType} · {plc.IPAddress}:{plc.Port}";
        ActivePlcDriverSummary = plc.DriverType switch
        {
            PlcDriverType.Mitsubishi => "Mitsubishi MC",
            PlcDriverType.MitsubishiMxComponent => "Mitsubishi MX",
            _ => plc.DriverType.ToString()
        };
    }

    private void AddPlcAlarm(string severity, string source, string message)
    {
        _runtimePlcAlarms.Insert(0, new HmiAlarmItem
        {
            Timestamp = DateTime.Now,
            Severity = severity,
            Source = string.IsNullOrWhiteSpace(source) ? "PLC" : source,
            Message = message
        });
        if (_runtimePlcAlarms.Count > MaxPlcAlarmHistory)
        {
            _runtimePlcAlarms.RemoveRange(MaxPlcAlarmHistory, _runtimePlcAlarms.Count - MaxPlcAlarmHistory);
        }
        RefreshSystemAlarms();
    }

    private void AppendConnectionLog(PlcLogEntry entry)
    {
        if (entry == null) return;
        ConnectionLogs.Insert(0, entry);
        while (ConnectionLogs.Count > MaxConnectionLogItems)
        {
            ConnectionLogs.RemoveAt(ConnectionLogs.Count - 1);
        }
        OnPropertyChanged(nameof(ConnectionLogsCount));

        if (string.Equals(entry.Level, "ERROR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry.Level, "WARN", StringComparison.OrdinalIgnoreCase))
        {
            AddPlcAlarm(entry.Level, entry.PlcId, entry.Message);
        }
    }

    public void RefreshSystemAlarms()
    {
        SystemAlarms.Clear();

        // 1. Kiểm tra trùng phím tắt giữa các Button
        var shortcutGroups = Controls
            .Where(c => c.Model.Type == HmiControlType.Button && !string.IsNullOrWhiteSpace(c.ShortcutKey))
            .GroupBy(c => c.ShortcutKey, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var grp in shortcutGroups)
        {
            string names = string.Join(", ", grp.Select(c => c.Name));
            SystemAlarms.Add(new HmiAlarmItem
            {
                Timestamp = DateTime.Now,
                Severity = "WARN",
                Source = "HMI Designer",
                Message = $"Trùng phím tắt '{grp.Key}' ở các nút: {names}"
            });
        }

        // 2. Cảnh báo nút hoặc đèn chưa gán địa chỉ PLC
        foreach (var ctrl in Controls.Where(c => !c.HasPlcAddress && c.Model.Type != HmiControlType.Label))
        {
            SystemAlarms.Add(new HmiAlarmItem
            {
                Timestamp = DateTime.Now,
                Severity = "INFO",
                Source = ctrl.Name,
                Message = $"Thiết bị '{ctrl.Name}' ({ctrl.TypeDisplayName}) chưa được gán địa chỉ PLC."
            });
        }

        // 3. Lỗi/cảnh báo runtime từ PLC
        foreach (var alarm in _runtimePlcAlarms)
        {
            SystemAlarms.Add(alarm);
        }

        OnPropertyChanged(nameof(SystemAlarmsCount));
        OnPropertyChanged(nameof(HasNoSystemAlarms));
    }

    [RelayCommand]
    private void SelectCanvasTab(string? tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out int idx))
        {
            ActiveCanvasTabIndex = idx;
        }
    }

    [RelayCommand]
    private void SelectDrawerTab(string? tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out int idx))
        {
            ActiveDrawerTabIndex = idx;
            IsBottomDrawerExpanded = true;
        }
    }

    [RelayCommand]
    private void ToggleBottomDrawer()
    {
        IsBottomDrawerExpanded = !IsBottomDrawerExpanded;
    }

    [RelayCommand]
    private void ToggleSnapGrid()
    {
        ScreenShowGrid = !ScreenShowGrid;
    }

    [RelayCommand]
    private void ZoomIn()
    {
        CanvasZoom = Math.Min(2.0, Math.Round(CanvasZoom + 0.1, 2));
    }

    [RelayCommand]
    private void ZoomOut()
    {
        CanvasZoom = Math.Max(0.4, Math.Round(CanvasZoom - 0.1, 2));
    }

    [RelayCommand]
    private void ResetZoom()
    {
        CanvasZoom = 1.0;
    }

    [RelayCommand]
    private void ApplyScreenPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        var parts = preset.Split('x', 'X', '×');
        if (parts.Length == 2 &&
            double.TryParse(parts[0].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double w) &&
            double.TryParse(parts[1].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double h))
        {
            ScreenWidth = w;
            ScreenHeight = h;
        }
    }

    [RelayCommand]
    private void ClearConnectionLogs()
    {
        ConnectionLogs.Clear();
        _plcService?.Logger?.Clear();
        OnPropertyChanged(nameof(ConnectionLogsCount));
    }
}
