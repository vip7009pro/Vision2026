namespace VisionInspectionApp.Models;

// =====================================================================
// Lighting Controller 8-Channel ASCII Protocol — Data Models
// =====================================================================

/// <summary>Loại bộ điều khiển đèn chiếu sáng được hỗ trợ.</summary>
public enum LightingControllerType
{
    /// <summary>Bộ điều khiển chuẩn 4/8 kênh giao thức $CMD=VALUE# (F/L/T/TR/RD/SA/RS/LC).</summary>
    StandardAscii8Ch = 0,

    /// <summary>Bộ điều khiển VILIGHT VIL-SZ Series (4 kênh giao thức SW/SR, phản hồi RIGHT/WRONG).</summary>
    VilSz4Ch = 1
}

/// <summary>Mẫu lệnh gửi nhanh trên giao diện điều khiển đèn.</summary>
public sealed record LightingQuickCommandItem(string Label, string Command, string ToolTip);

/// <summary>Mô tả năng lực và nhãn giao diện của từng loại bộ điều khiển đèn.</summary>
public sealed class LightingControllerCapabilities
{
    public LightingControllerType ControllerType { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string ShortName { get; init; } = string.Empty;
    public int MaxChannels { get; init; } = 8;
    public IReadOnlyList<int> AvailableChannelCounts { get; init; } = Array.Empty<int>();
    public bool SupportsLightingTime { get; init; }
    public bool SupportsTriggerModeCommand { get; init; }
    public bool SupportsSaveRomCommand { get; init; }
    public bool SupportsLockCommand { get; init; }
    public bool SupportsFactoryResetCommand { get; init; }
    public string DefaultManualCommand { get; init; } = string.Empty;
    public string AutoReadLabel { get; init; } = string.Empty;
    public string ReadAllButtonText { get; init; } = string.Empty;
    public string ApplyAllButtonText { get; init; } = string.Empty;
    public IReadOnlyList<LightingQuickCommandItem> QuickCommands { get; init; } = Array.Empty<LightingQuickCommandItem>();
}

/// <summary>Danh sách hồ sơ bộ điều khiển đèn được hỗ trợ.</summary>
public static class LightingControllerProfile
{
    public static LightingControllerCapabilities StandardAsciiCapabilities { get; } = new()
    {
        ControllerType = LightingControllerType.StandardAscii8Ch,
        DisplayName = "Chuẩn 4/8 Kênh ASCII ($F/$L/$T)",
        ShortName = "ASCII",
        MaxChannels = 8,
        AvailableChannelCounts = new[] { 4, 8 },
        SupportsLightingTime = true,
        SupportsTriggerModeCommand = true,
        SupportsSaveRomCommand = true,
        SupportsLockCommand = true,
        SupportsFactoryResetCommand = true,
        DefaultManualCommand = "$F0=1#",
        AutoReadLabel = "Auto-read ($RD)",
        ReadAllButtonText = "📖 Read ($RD)",
        ApplyAllButtonText = "📤 Apply ($AP)",
        QuickCommands = new LightingQuickCommandItem[]
        {
            new("$F0=1#", "$F0=1#", "Bật Kênh 1"),
            new("$F0=0#", "$F0=0#", "Tắt Kênh 1"),
            new("$L0=255#", "$L0=255#", "Sáng Max Kênh 1"),
            new("$TR=0#", "$TR=0#", "Trigger 0 (Low level)"),
            new("$RD=0#", "$RD=0#", "Đọc Kênh 1"),
            new("$RD=9999#", "$RD=9999#", "Đọc Toàn Bộ")
        }
    };

    public static LightingControllerCapabilities VilSzCapabilities { get; } = new()
    {
        ControllerType = LightingControllerType.VilSz4Ch,
        DisplayName = "VILIGHT VIL-SZ (4 Kênh — SW/SR)",
        ShortName = "VIL-SZ",
        MaxChannels = 4,
        AvailableChannelCounts = new[] { 4 },
        SupportsLightingTime = false,
        SupportsTriggerModeCommand = false,
        SupportsSaveRomCommand = false,
        SupportsLockCommand = false,
        SupportsFactoryResetCommand = false,
        DefaultManualCommand = "SW1100HE",
        AutoReadLabel = "Auto-read (SRAE)",
        ReadAllButtonText = "📖 Read (SRAE)",
        ApplyAllButtonText = "📤 Apply (SW)",
        QuickCommands = new LightingQuickCommandItem[]
        {
            new("SW1100HE", "SW1100HE", "CH1 độ sáng 100, Bật (ON)"),
            new("SW1000LE", "SW1000LE", "CH1 độ sáng 000, Tắt (OFF)"),
            new("SW1255HE", "SW1255HE", "CH1 sáng Max 255, Bật (ON)"),
            new("SW1080H2120LE", "SW1080H2120LE", "CH1=80 ON, CH2=120 OFF"),
            new("SR1E", "SR1E", "Đọc trạng thái Kênh 1"),
            new("SRAE", "SRAE", "Đọc tất cả 4 Kênh")
        }
    };

    public static IReadOnlyList<LightingControllerCapabilities> AllOptions { get; } = new[]
    {
        StandardAsciiCapabilities,
        VilSzCapabilities
    };

    public static LightingControllerCapabilities GetCapabilities(LightingControllerType type) => type switch
    {
        LightingControllerType.VilSz4Ch => VilSzCapabilities,
        _ => StandardAsciiCapabilities
    };

    public static LightingControllerType ParseOrDefault(int rawValue)
        => Enum.IsDefined(typeof(LightingControllerType), rawValue)
            ? (LightingControllerType)rawValue
            : LightingControllerType.StandardAscii8Ch;
}

/// <summary>Connection state of the Lighting Controller.</summary>
public enum LightingConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Error = 3
}

/// <summary>Physical communication interface type.</summary>
public enum LightingInterfaceType
{
    /// <summary>Ethernet (TCP/UDP)</summary>
    Ethernet = 0,

    /// <summary>Serial RS-232 / COM Port</summary>
    SerialCom = 1
}

/// <summary>Trigger mode of the Lighting Controller.</summary>
public enum LightingTriggerMode
{
    /// <summary>External trigger, active low (TR=0)</summary>
    ExternalLow = 0,

    /// <summary>External trigger, active high (TR=1)</summary>
    ExternalHigh = 1,

    /// <summary>External trigger, falling edge (TR=2)</summary>
    FallingEdge = 2,

    /// <summary>External trigger, rising edge (TR=3)</summary>
    RisingEdge = 3
}

/// <summary>Network mode of the Lighting Controller.</summary>
public enum LightingNetworkMode
{
    /// <summary>TCP Server (NE=0)</summary>
    TcpServer = 0,

    /// <summary>TCP Client (NE=1)</summary>
    TcpClient = 1,

    /// <summary>UDP Broadcast (NE=2)</summary>
    UdpBroadcast = 2
}

/// <summary>State of a single lighting channel (0-7).</summary>
public sealed class LightingChannelState
{
    /// <summary>Channel index 0-7.</summary>
    public int ChannelIndex { get; set; }

    /// <summary>Whether the channel is ON (F0-F7).</summary>
    public bool IsEnabled { get; set; }

    /// <summary>Brightness 0-255 (L0-L7).</summary>
    public int Brightness { get; set; } = 100;

    /// <summary>Lighting time 1-999 ms (T0-T7).</summary>
    public int LightingTimeMs { get; set; } = 100;
}

/// <summary>Full state of the Lighting Controller (parsed from RD=9999 response).</summary>
public sealed class LightingControllerState
{
    public const int MaxChannels = 8;

    public LightingChannelState[] Channels { get; set; } = CreateDefaultChannels();

    public LightingTriggerMode TriggerMode { get; set; } = LightingTriggerMode.ExternalLow;

    public LightingNetworkMode NetworkMode { get; set; } = LightingNetworkMode.TcpServer;

    public string IpAddress { get; set; } = "192.168.1.2";

    public string SubnetMask { get; set; } = "255.255.255.0";

    public string Gateway { get; set; } = "192.168.1.1";

    public int LocalPort { get; set; } = 1200;

    public string DestinationIp { get; set; } = "192.168.1.3";

    public int DestinationPort { get; set; } = 1200;

    // Extra fields that may appear in RD=9999 response
    public int Id { get; set; }
    public int FQ { get; set; }
    public int FI { get; set; }
    public int LC { get; set; }
    public int PW { get; set; }
    public string MC { get; set; } = string.Empty;

    private static LightingChannelState[] CreateDefaultChannels()
    {
        var channels = new LightingChannelState[MaxChannels];
        for (int i = 0; i < MaxChannels; i++)
        {
            channels[i] = new LightingChannelState { ChannelIndex = i };
        }
        return channels;
    }
}

/// <summary>Result of a command sent to the Lighting Controller.</summary>
public sealed class LightingCommandResult
{
    public bool IsSuccess { get; set; }

    /// <summary>Error code string if not success (E1, E2, ..., E7, ER).</summary>
    public string? ErrorCode { get; set; }

    /// <summary>Human-readable error description.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Raw response string from controller.</summary>
    public string RawResponse { get; set; } = string.Empty;

    /// <summary>Parsed data if the response contains parameter data.</summary>
    public LightingControllerState? Data { get; set; }

    /// <summary>Channel indices (0-based) updated by partial read responses (e.g. SR2E).</summary>
    public HashSet<int>? UpdatedChannels { get; set; }

    /// <summary>Create a success result.</summary>
    public static LightingCommandResult Ok(string raw = "+OK") => new()
    {
        IsSuccess = true,
        RawResponse = raw
    };

    /// <summary>Create an error result from a controller error code.</summary>
    public static LightingCommandResult Error(string errorCode, string raw) => new()
    {
        IsSuccess = false,
        ErrorCode = errorCode,
        ErrorMessage = GetErrorDescription(errorCode),
        RawResponse = raw
    };

    /// <summary>Create a data result (from RD/SR response).</summary>
    public static LightingCommandResult WithData(LightingControllerState data, string raw, HashSet<int>? updatedChannels = null) => new()
    {
        IsSuccess = true,
        Data = data,
        UpdatedChannels = updatedChannels,
        RawResponse = raw
    };

    /// <summary>Map error codes to human-readable descriptions.</summary>
    public static string GetErrorDescription(string code) => code switch
    {
        "E1" => "Command format error",
        "E2" => "Data format error",
        "E3" => "Invalid command name",
        "E4" => "Invalid channel name",
        "E5" => "Command name length error",
        "E6" => "Data length error",
        "E7" => "Channel name length error",
        "ER" => "Other command error",
        "WRONG" => "Controller rejected command frame (WRONG)",
        "UNSUPPORTED" => "Command not supported by selected lighting controller",
        _ => $"Unknown error: {code}"
    };
}

/// <summary>
/// Cấu hình khởi động cho từng kênh đèn (lưu trong GlobalAppSettings).
/// </summary>
public sealed class LightingStartupChannelSettings
{
    public int ChannelIndex { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int Brightness { get; set; } = 120; // 0-255 (Mức sáng vừa phải mặc định để quan sát Live view)
    public int LightingTimeMs { get; set; } = 100; // 1-999 ms

    public static List<LightingStartupChannelSettings> CreateDefaults(int count = 8)
    {
        var list = new List<LightingStartupChannelSettings>();
        int total = count == 4 ? 4 : 8;
        for (int i = 0; i < total; i++)
        {
            list.Add(new LightingStartupChannelSettings
            {
                ChannelIndex = i,
                IsEnabled = i == 0,
                Brightness = 120,
                LightingTimeMs = 100
            });
        }
        return list;
    }
}

/// <summary>
/// Cấu hình từng kênh đèn được lưu cùng tệp Job.
/// </summary>
public sealed class JobLightingChannelParams
{
    public int ChannelIndex { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int Brightness { get; set; } = 120; // 0-255
    public int LightingTimeMs { get; set; } = 100; // 1-999 ms
}

/// <summary>
/// Cấu hình thông số Đèn chiếu sáng lưu kèm theo Job (gán cho node ImageSource).
/// </summary>
public sealed class JobLightingParameters
{
    /// <summary>Bật/tắt tự động áp dụng thông số đèn khi nạp Job.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Số lượng kênh (4 hoặc 8).</summary>
    public int ChannelCount { get; set; } = 4;

    /// <summary>Danh sách cấu hình cho từng kênh đèn.</summary>
    public List<JobLightingChannelParams> Channels { get; set; } = new();

    public JobLightingParameters Clone()
    {
        var clone = new JobLightingParameters
        {
            Enabled = Enabled,
            ChannelCount = ChannelCount,
            Channels = new List<JobLightingChannelParams>()
        };
        foreach (var ch in Channels)
        {
            clone.Channels.Add(new JobLightingChannelParams
            {
                ChannelIndex = ch.ChannelIndex,
                IsEnabled = ch.IsEnabled,
                Brightness = ch.Brightness,
                LightingTimeMs = ch.LightingTimeMs
            });
        }
        return clone;
    }
}
