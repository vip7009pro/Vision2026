using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace VisionInspectionApp.Models;

/// <summary>
/// Chế độ đồng bộ chụp giữa nhiều camera trong cùng 1 Job.
/// </summary>
public enum MultiCameraSyncMode
{
    /// <summary>Nhận chung xung Hardware Trigger (VD: Line0 đấu song song cho các camera).</summary>
    HardwareLineParallel = 0,

    /// <summary>Vision PC phát lệnh Software Trigger song song cho tất cả camera.</summary>
    SoftwareBroadcast = 1,

    /// <summary>Đọc ảnh offline theo cặp index/tên file từ các thư mục tương ứng.</summary>
    FolderLockstep = 2,

    /// <summary>Các camera hoạt động độc lập (không ghép gói).</summary>
    Independent = 3
}

/// <summary>
/// Cấu hình đồng bộ Multi-Camera ở cấp độ Job.
/// </summary>
public sealed class MultiCameraSyncConfig
{
    public MultiCameraSyncMode SyncMode { get; set; } = MultiCameraSyncMode.HardwareLineParallel;

    /// <summary>
    /// Thời gian chờ tối đa (ms) để gom đủ ảnh từ tất cả camera trong cùng 1 chu kỳ trigger.
    /// Mặc định: 250ms.
    /// </summary>
    public int SyncTimeoutMs { get; set; } = 250;

    /// <summary>
    /// Nếu quá SyncTimeoutMs mà thiếu ảnh của 1 camera: vẫn phát gói NG (IsSyncTimeout = true)
    /// để bảo toàn đồng bộ 1-1 với hàng đợi PLC.
    /// </summary>
    public bool EmitNgOnSyncTimeout { get; set; } = true;

    /// <summary>
    /// Số lượng gói ảnh Multi-Camera tối đa được phép nằm chờ xử lý trong RAM cùng lúc.
    /// </summary>
    public int MaxInFlightBundles { get; set; } = 4;

    /// <summary>
    /// Chu kỳ phát Software Trigger (ms) khi dùng chế độ SoftwareBroadcast (0 = theo trigger ngoài).
    /// </summary>
    public int SoftwareTriggerIntervalMs { get; set; } = 0;

    /// <summary>
    /// Dòng phần cứng Trigger mặc định (VD: Line0).
    /// </summary>
    public string HardwareTriggerLine { get; set; } = "Line0";
}

/// <summary>
/// Quy tắc tổng hợp kết quả từ nhiều nhánh camera tại node MasterJudge.
/// </summary>
public enum MasterJudgeMode
{
    AllPass = 0,
    AnyPass = 1,
    CustomExpression = 2
}

/// <summary>
/// Định nghĩa node MasterJudge tổng hợp kết quả OK/NG và mã số PLC Int16 từ các nhánh camera.
/// </summary>
public sealed class MasterJudgeDefinition
{
    public string Name { get; set; } = "MasterJudge1";

    public bool IsEnabled { get; set; } = true;

    public MasterJudgeMode Mode { get; set; } = MasterJudgeMode.AllPass;

    /// <summary>
    /// Danh sách tên nhánh ImageSource hoặc CameraSlotId bắt buộc. Rỗng = lấy toàn bộ nhánh camera đang bật.
    /// </summary>
    public List<string> RequiredBranches { get; set; } = new();

    /// <summary>
    /// Biểu thức logic tùy biến khi Mode = CustomExpression (hỗ trợ &&, ||, !, dấu ngoặc, tên nhánh hoặc CameraSlotId).
    /// </summary>
    public string CustomExpression { get; set; } = string.Empty;

    public bool EmitPlcNumericCode { get; set; } = true;

    public short PassPlcCode { get; set; } = 2;

    public short NgPlcCode { get; set; } = 3;

    /// <summary>
    /// Mã số Int16 ưu tiên khi đúng một nhánh camera cụ thể bị NG (VD: "CAM1" -> 11, "CAM2" -> 12).
    /// </summary>
    public Dictionary<string, short> BranchNgPlcCodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Cấu hình xuất kết quả OK/NG riêng cho từng camera (hỗ trợ cả Bit Bool và Thanh ghi số Int16).
/// </summary>
public sealed class PerCameraPlcOutputConfig : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private string _cameraKey = "Camera 1";
    public string CameraKey
    {
        get => _cameraKey;
        set { if (_cameraKey != value) { _cameraKey = value ?? string.Empty; OnPropertyChanged(); } }
    }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); } }
    }

    private string _passTagName = string.Empty;
    public string PassTagName
    {
        get => _passTagName;
        set { if (_passTagName != value) { _passTagName = value ?? string.Empty; OnPropertyChanged(); } }
    }

    private string _ngTagName = string.Empty;
    public string NgTagName
    {
        get => _ngTagName;
        set { if (_ngTagName != value) { _ngTagName = value ?? string.Empty; OnPropertyChanged(); } }
    }

    private string _resultWordTagName = string.Empty;
    public string ResultWordTagName
    {
        get => _resultWordTagName;
        set { if (_resultWordTagName != value) { _resultWordTagName = value ?? string.Empty; OnPropertyChanged(); } }
    }

    private short _passNumericValue = 2;
    public short PassNumericValue
    {
        get => _passNumericValue;
        set { if (_passNumericValue != value) { _passNumericValue = value; OnPropertyChanged(); } }
    }

    private short _ngNumericValue = 3;
    public short NgNumericValue
    {
        get => _ngNumericValue;
        set { if (_ngNumericValue != value) { _ngNumericValue = value; OnPropertyChanged(); } }
    }

    private short _idleNumericValue = 0;
    public short IdleNumericValue
    {
        get => _idleNumericValue;
        set { if (_idleNumericValue != value) { _idleNumericValue = value; OnPropertyChanged(); } }
    }

    public bool HasConfiguredTags()
        => !string.IsNullOrWhiteSpace(PassTagName)
           || !string.IsNullOrWhiteSpace(NgTagName)
           || !string.IsNullOrWhiteSpace(ResultWordTagName);

    public PerCameraPlcOutputConfig Clone() => new()
    {
        CameraKey = CameraKey,
        IsEnabled = IsEnabled,
        PassTagName = PassTagName,
        NgTagName = NgTagName,
        ResultWordTagName = ResultWordTagName,
        PassNumericValue = PassNumericValue,
        NgNumericValue = NgNumericValue,
        IdleNumericValue = IdleNumericValue
    };
}

/// <summary>
/// Kết quả kiểm tra gửi xuống Handshake PLC (hỗ trợ cả chế độ 1 camera và đa camera).
/// </summary>
public sealed class PlcHandshakeOutcome
{
    public bool OverallIsPass { get; init; }

    public short? OverallNumericCodeOverride { get; init; }

    /// <summary>Bản đồ kết quả OK/NG theo tên nhánh ImageSource hoặc CameraSlotId.</summary>
    public IReadOnlyDictionary<string, bool>? CameraPassMap { get; init; }

    /// <summary>Bản đồ mã số Int16 ghi đè riêng theo từng camera (nếu có).</summary>
    public IReadOnlyDictionary<string, short>? CameraNumericCodeOverrides { get; init; }

    public static PlcHandshakeOutcome FromSingle(bool isPass) => new() { OverallIsPass = isPass };

    public static PlcHandshakeOutcome FromMulti(
        bool overallIsPass,
        short? overallNumericCodeOverride,
        IReadOnlyDictionary<string, bool>? cameraPassMap,
        IReadOnlyDictionary<string, short>? cameraNumericCodeOverrides = null) => new()
    {
        OverallIsPass = overallIsPass,
        OverallNumericCodeOverride = overallNumericCodeOverride,
        CameraPassMap = cameraPassMap,
        CameraNumericCodeOverrides = cameraNumericCodeOverrides
    };
}

/// <summary>
/// Khung nhóm Swimlane trên Graph Canvas cho từng nhánh camera (Approach 1).
/// </summary>
public sealed class ToolGraphGroupBox
{
    public string GroupId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string AccentColor { get; set; } = "#3B82F6";

    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; } = 600;

    public double Height { get; set; } = 220;

    public bool IsCollapsed { get; set; }
}

/// <summary>
/// Kết quả tổng hợp của riêng 1 nhánh camera sau khi chạy pipeline.
/// </summary>
public sealed class CameraBranchResult
{
    public string CameraSourceName { get; set; } = string.Empty;

    public string CameraSlotId { get; set; } = string.Empty;

    public bool IsPass { get; set; }

    public bool IsSyncTimeout { get; set; }

    public string? FailureReason { get; set; }

    public double ProcessingTimeMs { get; set; }

    public int PassedToolsCount { get; set; }

    public int FailedToolsCount { get; set; }
}

/// <summary>
/// Kết quả tổng hợp tại node MasterJudge từ nhiều nhánh camera.
/// </summary>
public sealed class MasterJudgeResult
{
    public string Name { get; set; } = "MasterJudge1";

    public bool IsPass { get; set; }

    public MasterJudgeMode Mode { get; set; } = MasterJudgeMode.AllPass;

    public short PlcNumericCode { get; set; } = 2;

    public string Summary { get; set; } = string.Empty;

    public Dictionary<string, bool> BranchPassMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Chế độ hiển thị khung Preview cho Multi-Camera.
/// </summary>
public enum PreviewLayoutMode
{
    Single = 0,
    Grid1x2 = 1,
    Grid2x2 = 2
}

/// <summary>
/// Bảng màu mặc định ổn định cho các nhánh camera trên Graph Canvas và Preview.
/// </summary>
public static class MultiCameraPalette
{
    public const string MasterHex = "#EAB308";

    private static readonly string[] BranchColors =
    {
        "#3B82F6", // CAM1: Blue
        "#10B981", // CAM2: Emerald
        "#F59E0B", // CAM3: Amber
        "#A855F7", // CAM4: Purple
        "#EC4899", // CAM5: Pink
        "#06B6D4"  // CAM6: Cyan
    };

    public static string GetAccentColor(int branchIndex)
    {
        if (branchIndex < 0) return MasterHex;
        return BranchColors[branchIndex % BranchColors.Length];
    }

    public static string SanitizeCameraFolderName(string? cameraName)
    {
        if (string.IsNullOrWhiteSpace(cameraName)) return "Camera";
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var cleaned = new string(cameraName.Trim().Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        while (cleaned.Contains("__", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("__", "_", StringComparison.Ordinal);
        }
        cleaned = cleaned.Trim('_', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Camera" : cleaned;
    }
}
