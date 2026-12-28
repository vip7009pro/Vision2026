using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application.PLC.Drivers;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.PLC.Services;

public sealed class PlcManagerService : IPlcManagerService, IDisposable
{
    private readonly ConcurrentDictionary<string, IPlcDriver> _drivers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastConnectAttemptTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Func<IEnumerable<PlcTag>>> _dynamicTagProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _scanIntervalOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _globalConfigFilePath;
    private readonly object _collectionSyncLock = new();
    private bool _disposed;
    private bool _isLoading;
    private PlcIndustrialConfig _industrialConfig = new();

    public PlcIndustrialConfig IndustrialConfig
    {
        get => _industrialConfig;
        set
        {
            _industrialConfig = value ?? new();
            if (_isLoading)
            {
                OnIndustrialConfigChanged?.Invoke(this, _industrialConfig ??= new());
            }
            else
            {
                SaveGlobalConfig();
            }
        }
    }

    public ObservableCollection<PlcModel> Plcs { get; } = new();

    public ObservableCollection<PlcTag> Tags { get; } = new();

    public PlcTagCache Cache { get; } = new();

    public IPlcLogger Logger { get; } = new PlcLogger();

    public PlcPollingEngine PollingEngine { get; }

    public event EventHandler<TagChangedEventArgs>? OnTagChanged;

    public event EventHandler<BatchPolledEventArgs>? OnBatchPolled;

    public event EventHandler<string>? OnConnected;

    public event EventHandler<string>? OnDisconnected;

    public event EventHandler<(string PlcId, string Message)>? OnError;

    public event EventHandler<PlcIndustrialConfig>? OnIndustrialConfigChanged;

    public string ConfigFilePath => _globalConfigFilePath;

    public PlcManagerService(string? customConfigFilePath = null)
    {
        PollingEngine = new PlcPollingEngine(Cache, Logger);
        PollingEngine.OnTagChanged += (s, e) => OnTagChanged?.Invoke(this, e);
        PollingEngine.OnBatchPolled += (s, e) => OnBatchPolled?.Invoke(this, e);

        if (!string.IsNullOrWhiteSpace(customConfigFilePath))
        {
            _globalConfigFilePath = customConfigFilePath;
            var dir = Path.GetDirectoryName(_globalConfigFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        }
        else
        {
            AppStoragePaths.EnsureStorageStructureAndMigrate();
            _globalConfigFilePath = AppStoragePaths.PlcConfigFilePath;
        }

        Plcs.CollectionChanged += (s, e) =>
        {
            if (e.NewItems != null)
            {
                foreach (PlcModel p in e.NewItems)
                {
                    p.PropertyChanged += Item_PropertyChanged;
                }
            }
            if (e.OldItems != null)
            {
                foreach (PlcModel p in e.OldItems)
                {
                    p.PropertyChanged -= Item_PropertyChanged;
                }
            }
            if (!_isLoading) SaveGlobalConfig();
        };

        Tags.CollectionChanged += (s, e) =>
        {
            if (e.NewItems != null)
            {
                foreach (PlcTag t in e.NewItems)
                {
                    t.PropertyChanged += Item_PropertyChanged;
                }
            }
            if (e.OldItems != null)
            {
                foreach (PlcTag t in e.OldItems)
                {
                    t.PropertyChanged -= Item_PropertyChanged;
                }
            }
            if (!_isLoading) SaveGlobalConfig();
        };

        LoadGlobalConfig();
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlcModel.State) || e.PropertyName == nameof(PlcModel.CpuName))
        {
            return;
        }
        if (!_isLoading) SaveGlobalConfig();
    }

    private readonly object _saveLock = new();

    /// <summary>
    /// Thử phục hồi cấu hình Handshake hợp lệ từ các tệp sao lưu hoặc thư mục gốc nếu RAM bị rỗng.
    /// </summary>
    private IndustrialHandshakeConfig? TryRecoverHandshakeFromDiskOrBackup(string configFilePath)
    {
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(configFilePath))
        {
            candidates.Add(configFilePath);
            candidates.Add(configFilePath + ".backup");
        }

        candidates.Add(Path.Combine(AppStoragePaths.AppSeedConfigDirectory, "plc_config.json"));
        candidates.Add(Path.Combine(AppStoragePaths.AppBaseDirectory, "plc_config.json"));

        // Thêm các đường dẫn Debug/Release khi đang chạy trong môi trường phát triển
        try
        {
            string baseDir = AppStoragePaths.AppBaseDirectory;
            string debugCandidate = Path.Combine(baseDir, "..", "..", "..", "VisionInspectionApp.UI", "bin", "Debug", "net8.0-windows", "plc_config.json");
            if (File.Exists(debugCandidate)) candidates.Add(Path.GetFullPath(debugCandidate));
        }
        catch { }

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path))
                {
                    string text = File.ReadAllText(path);
                    var parsed = JsonSerializer.Deserialize<PlcConfigContainer>(text);
                    if (parsed?.IndustrialConfig?.Handshake != null && parsed.IndustrialConfig.Handshake.HasConfiguredTags())
                    {
                        return parsed.IndustrialConfig.Handshake;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// Đảm bảo các tag của cấu hình Bắt tay 24/7 (Ready, Busy, Done, Pass, Ng, Ack) được đăng ký đầy đủ vào danh mục Tags.
    /// </summary>
    public void EnsureIndustrialTagsRegistered()
    {
        if (_industrialConfig?.Handshake == null) return;
        var handshake = _industrialConfig.Handshake;

        var plcId = string.IsNullOrWhiteSpace(handshake.PlcId)
            ? (GetPlcsSnapshot().FirstOrDefault()?.Id ?? "PLC1")
            : handshake.PlcId;

        string finalPlcId;
        lock (_collectionSyncLock)
        {
            var targetPlcModel = Plcs.FirstOrDefault(p =>
                string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase));
            finalPlcId = targetPlcModel?.Id ?? plcId;
        }

        var handshakeTags = new List<(string? addr, string desc, PlcDataType? type)>
        {
            (handshake.ReadyTagName, "Vision Ready (Sẵn sàng nhận trigger)", PlcDataType.Bool),
            (handshake.BusyTagName, "Vision Busy (Đang xử lý ảnh)", PlcDataType.Bool),
            (handshake.DoneTagName, "Vision Done (Hoàn tất kiểm tra)", PlcDataType.Bool),
            (handshake.PassTagName, "Vision Pass (Kết quả ĐẠT/OK dạng Bit)", PlcDataType.Bool),
            (handshake.NgTagName, "Vision NG (Kết quả LỖI/NG dạng Bit)", PlcDataType.Bool),
            (handshake.PlcAckTagName, "PLC Ack (Xác nhận nhận kết quả)", PlcDataType.Bool),
            (handshake.ResetQueueTagName, "Vision Reset Queue (Xóa sạch hàng đợi về 0)", PlcDataType.Bool),
            (handshake.PlcRunTagName, "PLC Trạng thái Đang chạy (RUN)", PlcDataType.Bool),
            (handshake.PlcIdleTagName, "PLC Trạng thái Chờ (IDLE)", PlcDataType.Bool),
            (handshake.PlcStopTagName, "PLC Trạng thái Dừng (STOP)", PlcDataType.Bool),
            (handshake.PlcErrorTagName, "PLC Trạng thái Lỗi (ERROR)", PlcDataType.Bool)
        };

        if (!string.IsNullOrWhiteSpace(handshake.ResultWordTagName))
        {
            handshakeTags.Add((handshake.ResultWordTagName, $"Vision Result Word (Kết quả ĐẠT={handshake.PassNumericValue}, LỖI={handshake.NgNumericValue} dạng Số Int16)", PlcDataType.Int16));
        }

        if (!string.IsNullOrWhiteSpace(handshake.StopPointAddress))
        {
            handshakeTags.Add((handshake.StopPointAddress, "Tham số Điểm dừng theo Job (Int16)", PlcDataType.Int16));
        }

        if (!string.IsNullOrWhiteSpace(handshake.StepSizeAddress))
        {
            handshakeTags.Add((handshake.StepSizeAddress, "Tham số Bước nhảy theo Job (Int16)", PlcDataType.Int16));
        }

        if (!string.IsNullOrWhiteSpace(handshake.StopEaPulseTagName))
        {
            handshakeTags.Add((handshake.StopEaPulseTagName, "Xung báo cuộn đủ hàng (Stop EA)", PlcDataType.Bool));
        }

        // Đăng ký thêm các tag xuất kết quả OK/NG riêng theo từng camera (Bit Bool & Word Int16)
        if (handshake.CameraOutputs != null)
        {
            foreach (var cam in handshake.CameraOutputs)
            {
                if (cam == null || !cam.IsEnabled) continue;
                string camLabel = string.IsNullOrWhiteSpace(cam.CameraKey) ? "Camera" : cam.CameraKey.Trim();
                if (!string.IsNullOrWhiteSpace(cam.PassTagName))
                {
                    handshakeTags.Add((cam.PassTagName, $"[{camLabel}] Pass (OK dạng Bit)", PlcDataType.Bool));
                }
                if (!string.IsNullOrWhiteSpace(cam.NgTagName))
                {
                    handshakeTags.Add((cam.NgTagName, $"[{camLabel}] NG (Lỗi dạng Bit)", PlcDataType.Bool));
                }
                if (!string.IsNullOrWhiteSpace(cam.ResultWordTagName))
                {
                    handshakeTags.Add((cam.ResultWordTagName, $"[{camLabel}] Result Word (OK={cam.PassNumericValue}, NG={cam.NgNumericValue} Int16)", PlcDataType.Int16));
                }
            }
        }

        bool anyAdded = false;
        lock (_collectionSyncLock)
        {
            foreach (var (addr, desc, defaultType) in handshakeTags)
            {
                if (string.IsNullOrWhiteSpace(addr)) continue;
                var trimmed = addr.Trim();
                var existingTag = Tags.FirstOrDefault(t =>
                    string.Equals(t.PlcId, finalPlcId, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(t.Address, trimmed, StringComparison.OrdinalIgnoreCase)));

                if (existingTag == null)
                {
                    Tags.Add(new PlcTag
                    {
                        PlcId = finalPlcId,
                        Name = trimmed,
                        Address = trimmed,
                        DataType = InferDataTypeFromAddress(trimmed, defaultType),
                        Description = desc,
                        Category = "Handshake"
                    });
                    anyAdded = true;
                }
                else if (string.Equals(existingTag.Category, "Handshake", StringComparison.OrdinalIgnoreCase) &&
                         defaultType == PlcDataType.Int16 &&
                         existingTag.DataType != PlcDataType.Int16)
                {
                    existingTag.DataType = PlcDataType.Int16;
                    anyAdded = true;
                }
            }
        }

        if (anyAdded && !_isLoading)
        {
            SaveGlobalConfig();
        }
    }

    /// <summary>
    /// Đảm bảo một tag/địa chỉ cụ thể (như Trigger tag M10, X2, Sensor...) được đăng ký vào Tags và tự động đọc Polling
    /// </summary>
    public bool EnsureTagRegistered(string? plcId, string? addressOrName, PlcDataType dataType = PlcDataType.Bool, string? description = null, string category = "Trigger")
    {
        if (string.IsNullOrWhiteSpace(addressOrName)) return false;
        var trimmed = addressOrName.Trim();

        bool added = false;
        lock (_collectionSyncLock)
        {
            var defaultPlcId = Plcs.FirstOrDefault()?.Id ?? "PLC1";
            string targetPlc = string.IsNullOrWhiteSpace(plcId) ? defaultPlcId : plcId.Trim();
            var targetPlcModel = Plcs.FirstOrDefault(p =>
                string.Equals(p.Id, targetPlc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, targetPlc, StringComparison.OrdinalIgnoreCase));
            string finalPlcId = targetPlcModel?.Id ?? targetPlc;

            bool exists = Tags.Any(t =>
                (string.Equals(t.PlcId, finalPlcId, StringComparison.OrdinalIgnoreCase) ||
                 (targetPlcModel != null && string.Equals(t.PlcId, targetPlcModel.Name, StringComparison.OrdinalIgnoreCase))) &&
                (string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(t.Address, trimmed, StringComparison.OrdinalIgnoreCase)));

            if (!exists)
            {
                Tags.Add(new PlcTag
                {
                    Id = "tag_" + Guid.NewGuid().ToString("N")[..8],
                    PlcId = finalPlcId,
                    Name = trimmed,
                    Address = trimmed,
                    DataType = InferDataTypeFromAddress(trimmed, dataType),
                    Description = description ?? $"Tự động đăng ký ({trimmed})",
                    Category = category
                });
                added = true;
            }
        }

        if (added && !_isLoading)
        {
            SaveGlobalConfig();
        }

        return added;
    }

    public void SaveGlobalConfig()
    {
        if (_isLoading) return;
        lock (_saveLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_globalConfigFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // SAFE GUARD CHO INDUSTRIAL HANDSHAKE:
                // Nếu trong RAM _industrialConfig.Handshake bị rỗng (tất cả các tag đều null/empty)
                // nhưng file trên đĩa hoặc file backup có cấu hình tag hợp lệ:
                // Tự động khôi phục từ đĩa để chống ghi đè xóa sạch cấu hình!
                if (_industrialConfig?.Handshake != null && !_industrialConfig.Handshake.HasConfiguredTags())
                {
                    var recoveredHandshake = TryRecoverHandshakeFromDiskOrBackup(_globalConfigFilePath);
                    if (recoveredHandshake != null && recoveredHandshake.HasConfiguredTags())
                    {
                        _industrialConfig.Handshake.CopyFrom(recoveredHandshake);
                        Logger.LogWarning("PLC", "Safe Guard kích hoạt: Bảo toàn tag Handshake hợp lệ từ đĩa trước khi ghi đè.");
                    }
                }

                List<PlcModel> plcsSnapshot;
                List<PlcTag> tagsSnapshot;
                lock (_collectionSyncLock)
                {
                    plcsSnapshot = Plcs.ToList();
                    tagsSnapshot = Tags.ToList();
                }

                var container = new PlcConfigContainer
                {
                    Plcs = plcsSnapshot,
                    Tags = tagsSnapshot,
                    IndustrialConfig = _industrialConfig
                };
                string json = JsonSerializer.Serialize(container, new JsonSerializerOptions { WriteIndented = true });
                
                // 1. Tạo bản sao lưu dự phòng an toàn trước khi ghi đè file chính
                if (File.Exists(_globalConfigFilePath))
                {
                    try
                    {
                        string backupPath = _globalConfigFilePath + ".backup";
                        File.Copy(_globalConfigFilePath, backupPath, true);
                    }
                    catch { }
                }

                // 2. Lưu vào thư mục chuẩn %AppData%\Vision2026
                File.WriteAllText(_globalConfigFilePath, json);

                // 3. Đồng bộ bản sao sang thư mục ứng dụng (configs\system) để phục vụ deploy/release
                AppStoragePaths.SyncConfigToAppBackup("plc_config.json", json);
            }
            catch (Exception ex)
            {
                Logger.LogWriteError("SYSTEM", "SaveGlobalConfig", ex.Message);
            }
        }

        OnIndustrialConfigChanged?.Invoke(this, _industrialConfig ??= new());
    }

    public void LoadGlobalConfig()
    {
        _isLoading = true;
        try
        {
            string? loadPath = null;
            if (File.Exists(_globalConfigFilePath))
            {
                loadPath = _globalConfigFilePath;
            }
            else
            {
                // Fallback 1: Tìm trong thư mục hạt giống configs\system
                string seedInConfigs = Path.Combine(AppStoragePaths.AppSeedConfigDirectory, "plc_config.json");
                if (File.Exists(seedInConfigs))
                {
                    loadPath = seedInConfigs;
                }
                else
                {
                    // Fallback 2: Tìm ở thư mục gốc BaseDirectory
                    string seedInBase = Path.Combine(AppStoragePaths.AppBaseDirectory, "plc_config.json");
                    if (File.Exists(seedInBase))
                    {
                        loadPath = seedInBase;
                    }
                }
            }

            if (loadPath != null)
            {
                string json = File.ReadAllText(loadPath);
                var container = JsonSerializer.Deserialize<PlcConfigContainer>(json);
                if (container != null)
                {
                    if (container.IndustrialConfig != null)
                    {
                        _industrialConfig = container.IndustrialConfig;
                    }
                    else
                    {
                        _industrialConfig = new PlcIndustrialConfig();
                    }

                    // TỰ PHỤC HỒI HANDSHAKE NẾU BỊ RỖNG TAGS:
                    if (_industrialConfig.Handshake == null || !_industrialConfig.Handshake.HasConfiguredTags())
                    {
                        var recovered = TryRecoverHandshakeFromDiskOrBackup(_globalConfigFilePath);
                        if (recovered != null && recovered.HasConfiguredTags())
                        {
                            _industrialConfig.Handshake ??= new IndustrialHandshakeConfig();
                            _industrialConfig.Handshake.CopyFrom(recovered);
                            Logger.LogInfo("PLC", "Đã tự động phục hồi cấu hình Handshake 24/7 từ tệp backup/seed.");
                        }
                        else
                        {
                            // Nếu không có bản backup nào, tự động áp dụng cấu hình chuẩn FX5U (M101..M105)
                            string defaultPlc = container.Plcs?.FirstOrDefault()?.Name ?? container.Plcs?.FirstOrDefault()?.Id ?? "PLC1";
                            _industrialConfig.Handshake ??= new IndustrialHandshakeConfig();
                            _industrialConfig.Handshake.ApplyFx5uDefaults(defaultPlc);
                            Logger.LogInfo("PLC", "Áp dụng cấu hình Handshake chuẩn FX5U (M101..M105) cho lần đầu khởi tạo.");
                        }
                    }

                    OnIndustrialConfigChanged?.Invoke(this, _industrialConfig ??= new());

                    if (container.Plcs != null && container.Plcs.Count > 0)
                    {
                        foreach (var plc in container.Plcs)
                        {
                            plc.State = PlcConnectionState.Disconnected;
                            plc.CpuName = string.Empty;
                        }
                        LoadConfigInternal(container.Plcs, container.Tags ?? new List<PlcTag>());

                        // Đảm bảo các tag của Handshake được nhận diện trong danh bạ Tags
                        EnsureIndustrialTagsRegistered();

                        // Nếu nạp từ hạt giống fallback hoặc vừa phục hồi, lưu ngay vào đường dẫn chuẩn
                        if (loadPath != _globalConfigFilePath)
                        {
                            SaveGlobalConfig();
                        }
                        return;
                    }
                }
            }
        }
        catch { }
        finally
        {
            _isLoading = false;
        }

        if (Plcs.Count == 0)
        {
            var defaultPlc = new PlcModel
            {
                Id = "plc_1",
                Name = "PLC1",
                DriverType = PlcDriverType.MitsubishiMxComponent,
                LogicalStationNumber = 1,
                Enabled = true
            };

            var sampleTags = new List<PlcTag>
            {
                new PlcTag { PlcId = defaultPlc.Id, Name = "X0_Trigger", Address = "X0", DataType = PlcDataType.Bool },
                new PlcTag { PlcId = defaultPlc.Id, Name = "X1_Sensor", Address = "X1", DataType = PlcDataType.Bool },
                new PlcTag { PlcId = defaultPlc.Id, Name = "D100_Data", Address = "D100", DataType = PlcDataType.Int16 }
            };

            // Khởi tạo Handshake FX5U chuẩn
            _industrialConfig.Handshake ??= new IndustrialHandshakeConfig();
            _industrialConfig.Handshake.ApplyFx5uDefaults(defaultPlc.Name);

            LoadConfigInternal(new[] { defaultPlc }, sampleTags);
            EnsureIndustrialTagsRegistered();
            SaveGlobalConfig();
        }
    }

    public void LoadConfig(IEnumerable<PlcModel> plcs, IEnumerable<PlcTag> tags)
    {
        LoadConfigInternal(plcs, tags);
        SaveGlobalConfig();
    }

    public static PlcDataType InferDataTypeFromAddress(string address, object? valueHint = null)
    {
        if (string.IsNullOrWhiteSpace(address)) return PlcDataType.Bool;

        string trimmed = address.Trim();
        string upper = trimmed.ToUpperInvariant();

        // 1. Word prefixes - Ưu tiên nhận diện trước để tránh MW bị nhầm thành M (Bit), SD bị nhầm thành S (Bit)
        if (upper.StartsWith("MW") || upper.StartsWith("IW") || upper.StartsWith("QW") ||
            upper.StartsWith("SW") || upper.StartsWith("ZR") || upper.StartsWith("TN") ||
            upper.StartsWith("CN") || upper.StartsWith("SD") || upper.StartsWith("3X") ||
            upper.StartsWith("4X") || upper.StartsWith("HOLDING") || upper.StartsWith("INPUT") ||
            (upper.StartsWith("D") && !upper.StartsWith("DX") && !upper.StartsWith("DY")) ||
            upper.StartsWith("W") || upper.StartsWith("R") || upper.StartsWith("Z"))
        {
            if (valueHint is PlcDataType pdtW) return pdtW;
            if (valueHint is float || valueHint is double) return PlcDataType.Float;
            if (valueHint is int || valueHint is uint) return PlcDataType.Int32;
            if (valueHint is string) return PlcDataType.String;
            return PlcDataType.Int16;
        }

        // 2. Bit prefixes - Luôn luôn là Bool vì PLC MC Protocol không thể đọc Float/Dword trên bit đơn
        if (upper.StartsWith("SM") || upper.StartsWith("TS") || upper.StartsWith("TC") ||
            upper.StartsWith("SS") || upper.StartsWith("SC") || upper.StartsWith("CS") ||
            upper.StartsWith("CC") || upper.StartsWith("DX") || upper.StartsWith("DY") ||
            upper.StartsWith("0X") || upper.StartsWith("1X") || upper.StartsWith("COIL") ||
            upper.StartsWith("DISCRETE") ||
            upper.StartsWith("X") || upper.StartsWith("Y") || upper.StartsWith("M") ||
            upper.StartsWith("L") || upper.StartsWith("B") || upper.StartsWith("F") ||
            upper.StartsWith("S"))
        {
            return PlcDataType.Bool;
        }

        // 3. Nếu có hint rõ ràng từ tham số (PlcDataType hoặc object type)
        if (valueHint is PlcDataType pdt) return pdt;
        if (valueHint is bool) return PlcDataType.Bool;
        if (valueHint is short || valueHint is ushort || valueHint is int || valueHint is uint) return PlcDataType.Int16;
        if (valueHint is float || valueHint is double) return PlcDataType.Float;
        if (valueHint is string) return PlcDataType.String;

        return PlcDataType.Bool;
    }

    public IReadOnlyList<PlcTag> GetAllTagsToPoll()
    {
        List<PlcModel> plcsSnapshot;
        List<PlcTag> result;
        lock (_collectionSyncLock)
        {
            plcsSnapshot = Plcs.ToList();
            result = new List<PlcTag>(Tags);
        }
        var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in result)
        {
            if (!string.IsNullOrWhiteSpace(t.Name)) existingKeys.Add($"{t.PlcId}:{t.Name}");
            if (!string.IsNullOrWhiteSpace(t.Address)) existingKeys.Add($"{t.PlcId}:{t.Address}");
        }

        var defaultPlcId = plcsSnapshot.FirstOrDefault()?.Id ?? "PLC1";

        void EnsureTagAddress(string? plcId, string? addressOrName, PlcDataType defaultType)
        {
            if (string.IsNullOrWhiteSpace(addressOrName)) return;
            string targetPlc = string.IsNullOrWhiteSpace(plcId) ? defaultPlcId : plcId;
            var targetPlcModel = plcsSnapshot.FirstOrDefault(p => string.Equals(p.Id, targetPlc, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, targetPlc, StringComparison.OrdinalIgnoreCase));
            string finalPlcId = targetPlcModel?.Id ?? targetPlc;

            string keyName = $"{finalPlcId}:{addressOrName}";
            if (!existingKeys.Contains(keyName))
            {
                existingKeys.Add(keyName);
                result.Add(new PlcTag
                {
                    PlcId = finalPlcId,
                    Name = addressOrName,
                    Address = addressOrName,
                    DataType = InferDataTypeFromAddress(addressOrName, defaultType)
                });
            }
        }

        if (IndustrialConfig != null)
        {
            // Handshake
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.ReadyTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.BusyTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.DoneTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PassTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.NgTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PlcAckTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.ResetQueueTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PlcRunTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PlcIdleTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PlcStopTagName, PlcDataType.Bool);
            EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.PlcErrorTagName, PlcDataType.Bool);
            if (!string.IsNullOrWhiteSpace(IndustrialConfig.Handshake.ResultWordTagName))
            {
                EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.ResultWordTagName, PlcDataType.Int16);
            }
            if (!string.IsNullOrWhiteSpace(IndustrialConfig.Handshake.StopPointAddress))
            {
                EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.StopPointAddress, PlcDataType.Int16);
            }
            if (!string.IsNullOrWhiteSpace(IndustrialConfig.Handshake.StepSizeAddress))
            {
                EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.StepSizeAddress, PlcDataType.Int16);
            }
            if (!string.IsNullOrWhiteSpace(IndustrialConfig.Handshake.StopEaPulseTagName))
            {
                EnsureTagAddress(IndustrialConfig.Handshake.PlcId, IndustrialConfig.Handshake.StopEaPulseTagName, PlcDataType.Bool);
            }

            // Heartbeat
            if (IndustrialConfig.Heartbeat != null && (IndustrialConfig.Heartbeat.IsEnabled || !string.IsNullOrWhiteSpace(IndustrialConfig.Heartbeat.PlcHeartbeatTagName) || !string.IsNullOrWhiteSpace(IndustrialConfig.Heartbeat.VisionHeartbeatTagName)))
            {
                EnsureTagAddress(IndustrialConfig.Heartbeat.PlcId, IndustrialConfig.Heartbeat.VisionHeartbeatTagName, PlcDataType.Bool);
                EnsureTagAddress(IndustrialConfig.Heartbeat.PlcId, IndustrialConfig.Heartbeat.PlcHeartbeatTagName, PlcDataType.Bool);
                EnsureTagAddress(IndustrialConfig.Heartbeat.PlcId, IndustrialConfig.Heartbeat.EmergencyStopTagName, PlcDataType.Bool);
            }

            // Motion
            if (IndustrialConfig.Motion != null && (IndustrialConfig.Motion.IsEnabled || !string.IsNullOrWhiteSpace(IndustrialConfig.Motion.EncoderTagName) || !string.IsNullOrWhiteSpace(IndustrialConfig.Motion.SpeedTagName)))
            {
                EnsureTagAddress(IndustrialConfig.Motion.PlcId, IndustrialConfig.Motion.EncoderTagName, PlcDataType.Int32);
                EnsureTagAddress(IndustrialConfig.Motion.PlcId, IndustrialConfig.Motion.SpeedTagName, PlcDataType.Float);
            }

            // Shift Register
            if (IndustrialConfig.ShiftRegister != null && IndustrialConfig.ShiftRegister.IsEnabled)
            {
                EnsureTagAddress(IndustrialConfig.ShiftRegister.PlcId, IndustrialConfig.ShiftRegister.RejectTagName, PlcDataType.Bool);
            }
        }

        // Dynamic Tag Providers (e.g. Oscilloscope channels, High-speed debug monitors)
        foreach (var provider in _dynamicTagProviders.Values)
        {
            try
            {
                var dynTags = provider();
                if (dynTags != null)
                {
                    foreach (var dt in dynTags)
                    {
                        if (dt != null)
                        {
                            string addr = !string.IsNullOrWhiteSpace(dt.Address) ? dt.Address : dt.Name;
                            EnsureTagAddress(dt.PlcId, addr, dt.DataType);
                        }
                    }
                }
            }
            catch { }
        }

        return result;
    }

    public void RegisterDynamicTagProvider(string providerId, Func<IEnumerable<PlcTag>> provider)
    {
        if (string.IsNullOrWhiteSpace(providerId) || provider == null) return;
        _dynamicTagProviders[providerId] = provider;
    }

    public void UnregisterDynamicTagProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        _dynamicTagProviders.TryRemove(providerId, out _);
    }

    public void RequestScanInterval(string sourceId, int intervalMs)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        if (intervalMs > 0)
        {
            _scanIntervalOverrides[sourceId] = intervalMs;
        }
    }

    public void ReleaseScanInterval(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        _scanIntervalOverrides.TryRemove(sourceId, out _);
    }

    public int GetEffectiveMinScanInterval(int baseScanMs)
    {
        if (_scanIntervalOverrides.Count > 0)
        {
            int minOverride = _scanIntervalOverrides.Values.Min();
            return Math.Min(baseScanMs, minOverride);
        }
        return baseScanMs;
    }

    public async Task<object?> ReadTagValueAsync(string plcId, string tagOrAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tagOrAddress)) return null;

        PlcModel? plc;
        string targetPlcId;
        PlcTag? tag;
        lock (_collectionSyncLock)
        {
            plc = Plcs.FirstOrDefault(p => string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase))
                  ?? Plcs.FirstOrDefault();
            targetPlcId = plc?.Id ?? plcId;

            tag = Tags.FirstOrDefault(t => (string.Equals(t.PlcId, targetPlcId, StringComparison.OrdinalIgnoreCase) || string.Equals(t.PlcId, plcId, StringComparison.OrdinalIgnoreCase))
                                           && (string.Equals(t.Name, tagOrAddress, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Address, tagOrAddress, StringComparison.OrdinalIgnoreCase)));
        }

        if (tag == null)
        {
            tag = new PlcTag
            {
                PlcId = targetPlcId,
                Name = tagOrAddress,
                Address = tagOrAddress,
                DataType = InferDataTypeFromAddress(tagOrAddress)
            };
        }

        var driver = GetDriver(targetPlcId);
        if (driver == null && plc != null)
        {
            CreateDriverForPlc(plc);
            driver = GetDriver(targetPlcId);
        }

        if (driver == null)
        {
            return GetTagValue(targetPlcId, tagOrAddress)?.CurrentValue;
        }

        if (!driver.IsConnected)
        {
            var now = DateTime.UtcNow;
            if (!_lastConnectAttemptTimes.TryGetValue(targetPlcId, out var lastAttempt) || (now - lastAttempt).TotalSeconds > 5)
            {
                _lastConnectAttemptTimes[targetPlcId] = now;
                try
                {
                    using var connCts = new CancellationTokenSource(500);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connCts.Token);
                    await driver.ConnectAsync(linkedCts.Token);
                }
                catch { }
            }

            if (!driver.IsConnected)
            {
                return GetTagValue(targetPlcId, tagOrAddress)?.CurrentValue;
            }
        }

        try
        {
            using var readCts = new CancellationTokenSource(2000);
            using var linkedReadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readCts.Token);
            var results = await driver.ReadBatchAsync(new[] { tag }, linkedReadCts.Token);
            if (results.TryGetValue(tag.Name, out var val))
            {
                Cache.Set(targetPlcId, tag.Name, val, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address))
                {
                    Cache.Set(targetPlcId, tag.Address, val, TagQuality.Good);
                }
                if (plc != null)
                {
                    Cache.Set(plc.Name, tag.Name, val, TagQuality.Good);
                    if (!string.IsNullOrWhiteSpace(tag.Address))
                    {
                        Cache.Set(plc.Name, tag.Address, val, TagQuality.Good);
                    }
                }
                return val;
            }
        }
        catch (Exception ex)
        {
            Logger.LogReadError(targetPlcId, tagOrAddress, ex.Message);
        }

        return GetTagValue(targetPlcId, tagOrAddress)?.CurrentValue;
    }

    public async Task<bool> WriteTagValueAsync(string plcId, string tagName, object value, CancellationToken cancellationToken = default)
    {
        PlcModel? plc;
        string targetPlcId;
        PlcTag? tag;
        lock (_collectionSyncLock)
        {
            plc = Plcs.FirstOrDefault(p => string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase))
                  ?? Plcs.FirstOrDefault();
            targetPlcId = plc?.Id ?? plcId;

            tag = Tags.FirstOrDefault(t => (string.Equals(t.PlcId, targetPlcId, StringComparison.OrdinalIgnoreCase) || string.Equals(t.PlcId, plcId, StringComparison.OrdinalIgnoreCase))
                                           && (string.Equals(t.Name, tagName, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Address, tagName, StringComparison.OrdinalIgnoreCase)));
        }

        if (tag == null)
        {
            tag = new PlcTag
            {
                PlcId = targetPlcId,
                Name = tagName,
                Address = tagName,
                DataType = InferDataTypeFromAddress(tagName, value)
            };
        }
        else if (value is short &&
                 tag.DataType != PlcDataType.Int16 &&
                 tag.DataType != PlcDataType.UInt16 &&
                 InferDataTypeFromAddress(tag.Address, PlcDataType.Int16) == PlcDataType.Int16)
        {
            // Bảo vệ ghi đúng 1 Word 16-bit khi truyền short (D240, D500, D501...) ngay cả khi tag cũ trong danh bạ khai báo Int32/Bool
            tag = new PlcTag
            {
                Id = tag.Id,
                PlcId = tag.PlcId,
                Name = tag.Name,
                Address = tag.Address,
                DataType = PlcDataType.Int16,
                ReadOnly = tag.ReadOnly,
                DefaultValue = tag.DefaultValue,
                Scale = tag.Scale,
                Unit = tag.Unit,
                Description = tag.Description,
                Category = tag.Category
            };
        }

        if (tag.ReadOnly)
        {
            Logger.LogWriteError(targetPlcId, tagName, "Tag is read-only.");
            return false;
        }

        var driver = GetDriver(targetPlcId);
        if (driver == null && plc != null)
        {
            CreateDriverForPlc(plc);
            driver = GetDriver(targetPlcId);
        }

        if (driver == null)
        {
            Cache.Set(targetPlcId, tag.Name, value, TagQuality.Good);
            if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(targetPlcId, tag.Address, value, TagQuality.Good);
            Cache.Set(plcId, tag.Name, value, TagQuality.Good);
            if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(plcId, tag.Address, value, TagQuality.Good);
            if (plc != null)
            {
                Cache.Set(plc.Name, tag.Name, value, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(plc.Name, tag.Address, value, TagQuality.Good);
            }
            NotifyTagChanged(targetPlcId, plcId, plc, tag, value);
            return true;
        }

        if (!driver.IsConnected)
        {
            var now = DateTime.UtcNow;
            if (!_lastConnectAttemptTimes.TryGetValue(targetPlcId, out var lastAttempt) || (now - lastAttempt).TotalSeconds > 5)
            {
                _lastConnectAttemptTimes[targetPlcId] = now;
                try
                {
                    using var connCts = new CancellationTokenSource(500);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connCts.Token);
                    await driver.ConnectAsync(linkedCts.Token);
                }
                catch { }
            }

            if (!driver.IsConnected)
            {
                Cache.Set(targetPlcId, tag.Name, value, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(targetPlcId, tag.Address, value, TagQuality.Good);
                Cache.Set(plcId, tag.Name, value, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(plcId, tag.Address, value, TagQuality.Good);
                if (plc != null)
                {
                    Cache.Set(plc.Name, tag.Name, value, TagQuality.Good);
                    if (!string.IsNullOrWhiteSpace(tag.Address)) Cache.Set(plc.Name, tag.Address, value, TagQuality.Good);
                }
                NotifyTagChanged(targetPlcId, plcId, plc, tag, value);
                return true;
            }
        }

        try
        {
            using var writeCts = new CancellationTokenSource(2000);
            using var linkedWriteCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, writeCts.Token);
            bool success = await driver.WriteAsync(tag, value, linkedWriteCts.Token);
            if (success)
            {
                Cache.Set(targetPlcId, tag.Name, value, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address))
                {
                    Cache.Set(targetPlcId, tag.Address, value, TagQuality.Good);
                }

                Cache.Set(plcId, tag.Name, value, TagQuality.Good);
                if (!string.IsNullOrWhiteSpace(tag.Address))
                {
                    Cache.Set(plcId, tag.Address, value, TagQuality.Good);
                }

                if (plc != null)
                {
                    Cache.Set(plc.Name, tag.Name, value, TagQuality.Good);
                    if (!string.IsNullOrWhiteSpace(tag.Address))
                    {
                        Cache.Set(plc.Name, tag.Address, value, TagQuality.Good);
                    }
                }

                NotifyTagChanged(targetPlcId, plcId, plc, tag, value);
            }
            else
            {
                Logger.LogWriteError(targetPlcId, tagName, "Write operation failed.");
            }
            return success;
        }
        catch (Exception ex)
        {
            Logger.LogWriteError(targetPlcId, tagName, ex.Message);
            OnError?.Invoke(this, (targetPlcId, ex.Message));
            return false;
        }
    }

    private void NotifyTagChanged(string targetPlcId, string originalPlcId, PlcModel? plc, PlcTag tag, object value)
    {
        var sentPlcIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RaiseEvent(string? pid, string? tName)
        {
            if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(tName)) return;
            string key = $"{pid}:{tName}";
            if (sentPlcIds.Add(key))
            {
                OnTagChanged?.Invoke(this, new TagChangedEventArgs(pid, tName, null, value, DateTime.Now));
            }
        }

        RaiseEvent(targetPlcId, tag.Name);
        RaiseEvent(originalPlcId, tag.Name);
        if (plc != null) RaiseEvent(plc.Name, tag.Name);

        if (!string.IsNullOrWhiteSpace(tag.Address))
        {
            RaiseEvent(targetPlcId, tag.Address);
            RaiseEvent(originalPlcId, tag.Address);
            if (plc != null) RaiseEvent(plc.Name, tag.Address);
        }
    }

    private void LoadConfigInternal(IEnumerable<PlcModel> plcs, IEnumerable<PlcTag> tags)
    {
        _isLoading = true;
        try
        {
            PollingEngine.Stop();

            foreach (var d in _drivers.Values)
            {
                try { d.Dispose(); } catch { }
            }
            lock (_collectionSyncLock)
            {
                _drivers.Clear();
                Plcs.Clear();
                Tags.Clear();
                Cache.Clear();

                if (plcs != null)
                {
                    foreach (var p in plcs)
                    {
                        p.PropertyChanged += Item_PropertyChanged;
                        Plcs.Add(p);
                        CreateDriverForPlc(p);
                    }
                }

                if (tags != null)
                {
                    foreach (var t in tags)
                    {
                        // Lọc bỏ tag ảo hệ thống không phải địa chỉ phần cứng thực tế
                        if (string.Equals(t.Name, "Y0_VisionHeartbeat", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Address, "Y0_VisionHeartbeat", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Name, "X0_PlcHeartbeat", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Address, "X0_PlcHeartbeat", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Name, "Y10_VisionFault", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Address, "Y10_VisionFault", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        t.PropertyChanged += Item_PropertyChanged;
                        Tags.Add(t);
                    }
                }
            }

            // Tự động kiểm tra và làm sạch IndustrialConfig: nếu IsEnabled = true nhưng thiếu cấu hình tag thì tắt để tránh lỗi tranh chấp
            if (IndustrialConfig != null)
            {
                if (IndustrialConfig.Heartbeat != null && IndustrialConfig.Heartbeat.IsEnabled)
                {
                    if (string.IsNullOrWhiteSpace(IndustrialConfig.Heartbeat.PlcId) ||
                        string.IsNullOrWhiteSpace(IndustrialConfig.Heartbeat.VisionHeartbeatTagName) ||
                        string.IsNullOrWhiteSpace(IndustrialConfig.Heartbeat.PlcHeartbeatTagName))
                    {
                        IndustrialConfig.Heartbeat.IsEnabled = false;
                    }
                }

                if (IndustrialConfig.Motion != null && IndustrialConfig.Motion.IsEnabled)
                {
                    if (string.IsNullOrWhiteSpace(IndustrialConfig.Motion.PlcId) ||
                        string.IsNullOrWhiteSpace(IndustrialConfig.Motion.EncoderTagName))
                    {
                        IndustrialConfig.Motion.IsEnabled = false;
                    }
                }

                if (IndustrialConfig.ShiftRegister != null && IndustrialConfig.ShiftRegister.IsEnabled)
                {
                    if (string.IsNullOrWhiteSpace(IndustrialConfig.ShiftRegister.PlcId) ||
                        string.IsNullOrWhiteSpace(IndustrialConfig.ShiftRegister.RejectTagName))
                    {
                        IndustrialConfig.ShiftRegister.IsEnabled = false;
                    }
                }
            }

            if (IsPollingActive)
            {
                Task.Run(() => StartPollingAsync());
            }
        }
        finally
        {
            _isLoading = false;
        }
    }

    public IPlcDriver? GetDriver(string plcId)
    {
        if (string.IsNullOrWhiteSpace(plcId))
        {
            var firstPlc = Plcs.FirstOrDefault();
            if (firstPlc != null) plcId = firstPlc.Id;
            else return _drivers.Values.FirstOrDefault();
        }

        var plc = Plcs.FirstOrDefault(p => string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase));
        if (plc == null) return _drivers.Values.FirstOrDefault();

        if (_drivers.TryGetValue(plc.Id, out var existingDriver))
        {
            bool isMxDriver = existingDriver is MitsubishiMxComponentDriver;
            bool shouldBeMx = plc.DriverType == PlcDriverType.MitsubishiMxComponent;

            // Tự động kiểm tra thay đổi IP / Port / Station No
            bool configChanged = false;
            if (existingDriver is MitsubishiDriver md)
            {
                if (!string.Equals(md.Config.IPAddress, plc.IPAddress, StringComparison.OrdinalIgnoreCase) || md.Config.Port != plc.Port)
                {
                    configChanged = true;
                }
            }
            else if (existingDriver is MitsubishiMxComponentDriver mxd)
            {
                if (mxd.Config.LogicalStationNumber != plc.LogicalStationNumber)
                {
                    configChanged = true;
                }
            }

            if (isMxDriver != shouldBeMx || configChanged)
            {
                try { existingDriver.Dispose(); } catch { }
                _drivers.TryRemove(plc.Id, out _);
                CreateDriverForPlc(plc);
                _drivers.TryGetValue(plc.Id, out existingDriver);
            }
            return existingDriver;
        }

        CreateDriverForPlc(plc);
        _drivers.TryGetValue(plc.Id, out var newDriver);
        return newDriver;
    }

    public IPlcDriver? GetDriverByName(string plcName)
    {
        var plc = Plcs.FirstOrDefault(p => string.Equals(p.Name, plcName, StringComparison.OrdinalIgnoreCase));
        if (plc != null) return GetDriver(plc.Id);
        return null;
    }

    public bool IsPlcConnected(string plcId)
    {
        if (string.IsNullOrWhiteSpace(plcId)) return false;
        var driver = GetDriver(plcId) ?? GetDriverByName(plcId);
        return driver != null && driver.IsConnected;
    }

    public PlcTagValue? GetTagValue(string plcId, string tagName)
    {
        if (string.IsNullOrWhiteSpace(plcId) || string.IsNullOrWhiteSpace(tagName)) return null;

        var plc = Plcs.FirstOrDefault(p => string.Equals(p.Id, plcId, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, plcId, StringComparison.OrdinalIgnoreCase))
                  ?? Plcs.FirstOrDefault();
        string targetPlcId = plc?.Id ?? plcId;
        string targetPlcName = plc?.Name ?? plcId;

        // 1. Direct cache check by Name / Address
        var val = Cache.Get(targetPlcId, tagName) ?? Cache.Get(targetPlcName, tagName) ?? Cache.Get(plcId, tagName);
        if (val != null) return val;

        // 2. Cross-check with configured Tags (if user queried address vs name)
        var matchedTag = Tags.FirstOrDefault(t => (string.Equals(t.PlcId, targetPlcId, StringComparison.OrdinalIgnoreCase) || string.Equals(t.PlcId, targetPlcName, StringComparison.OrdinalIgnoreCase) || string.Equals(t.PlcId, plcId, StringComparison.OrdinalIgnoreCase))
                                                   && (string.Equals(t.Name, tagName, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Address, tagName, StringComparison.OrdinalIgnoreCase)));
        if (matchedTag != null)
        {
            var valByName = Cache.Get(targetPlcId, matchedTag.Name) ?? Cache.Get(targetPlcName, matchedTag.Name);
            if (valByName != null) return valByName;

            var valByAddr = Cache.Get(targetPlcId, matchedTag.Address) ?? Cache.Get(targetPlcName, matchedTag.Address);
            if (valByAddr != null) return valByAddr;
        }

        return null;
    }

    public async Task ConnectAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var plc in Plcs.Where(p => p.Enabled))
        {
            plc.IsManuallyDisconnected = false;
            var driver = GetDriver(plc.Id);
            if (driver != null)
            {
                if (!driver.IsConnected)
                {
                    plc.State = PlcConnectionState.Connecting;
                    try
                    {
                        using var connCts = new CancellationTokenSource(2000);
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connCts.Token);
                        bool ok = await driver.ConnectAsync(linkedCts.Token);
                        if (ok)
                        {
                            plc.State = PlcConnectionState.Connected;
                            Logger.LogConnect(plc.Id, plc.Name);
                            OnConnected?.Invoke(this, plc.Id);
                        }
                        else
                        {
                            plc.State = PlcConnectionState.Error;
                            Logger.LogDisconnect(plc.Id, plc.Name);
                            OnDisconnected?.Invoke(this, plc.Id);
                        }
                    }
                    catch
                    {
                        plc.State = PlcConnectionState.Error;
                    }
                }
                else
                {
                    plc.State = PlcConnectionState.Connected;
                }
            }
        }
    }

    public async Task AutoConnectStartupAsync(CancellationToken cancellationToken = default)
    {
        var enabledPlcs = Plcs.Where(p => p.Enabled).ToList();
        if (enabledPlcs.Count == 0) return;

        foreach (var plc in enabledPlcs)
        {
            plc.IsManuallyDisconnected = false;
        }

        await ConnectAllAsync(cancellationToken);
        AcquirePollingLock("AutoStartup");
    }

    public async Task DisconnectAllAsync()
    {
        foreach (var plc in Plcs)
        {
            plc.IsManuallyDisconnected = true;
            var driver = GetDriver(plc.Id);
            if (driver != null)
            {
                try
                {
                    await driver.DisconnectAsync();
                }
                catch { }
                plc.State = PlcConnectionState.Disconnected;
                plc.CpuName = string.Empty;
                Logger.LogDisconnect(plc.Id, plc.Name);
                OnDisconnected?.Invoke(this, plc.Id);
            }
        }
    }

    private readonly HashSet<string> _pollingSources = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPollingActive
    {
        get
        {
            lock (_pollingSources)
            {
                return _pollingSources.Count > 0;
            }
        }
    }

    public void AcquirePollingLock(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        bool shouldStart = false;
        lock (_pollingSources)
        {
            _pollingSources.Add(sourceId);
            shouldStart = _pollingSources.Count > 0;
        }

        if (shouldStart)
        {
            Task.Run(() => StartPollingAsync());
        }
    }

    public void ReleasePollingLock(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        bool shouldStop = false;
        lock (_pollingSources)
        {
            _pollingSources.Remove(sourceId);
            shouldStop = _pollingSources.Count == 0;
        }

        if (shouldStop)
        {
            Task.Run(() => StopPollingAsync());
        }
    }

    private IReadOnlyList<PlcModel> GetPlcsSnapshot()
    {
        lock (_collectionSyncLock)
        {
            return Plcs.ToList();
        }
    }

    public async Task StartPollingAsync()
    {
        await ConnectAllAsync();
        PollingEngine.Start(GetPlcsSnapshot, GetAllTagsToPoll, GetDriver, GetEffectiveMinScanInterval);
    }

    public Task StopPollingAsync()
    {
        PollingEngine.Stop();
        return Task.CompletedTask;
    }

    private void CreateDriverForPlc(PlcModel plc)
    {
        IPlcDriver driver = plc.DriverType switch
        {
            PlcDriverType.Mitsubishi => new MitsubishiDriver(plc),
            PlcDriverType.MitsubishiMxComponent => new MitsubishiMxComponentDriver(plc),
            _ => new MitsubishiDriver(plc)
        };

        _drivers[plc.Id] = driver;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        PollingEngine.Stop();

        foreach (var d in _drivers.Values)
        {
            try { d.Dispose(); } catch { }
        }
        _drivers.Clear();
    }
}
