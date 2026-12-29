using System;
using System.Collections.Generic;

namespace VisionInspectionApp.Models;

public sealed class GlobalAppSettings
{
    public double ManualPixelsPerMm { get; set; } = 1.0;
    public bool ManualApplyGlobalUndistort { get; set; } = false;
    public bool IsDarkMode { get; set; } = true;
    public string ThemeId { get; set; } = "MidnightBlue";

    public PlcSettings Plc { get; set; } = new();
    public LightingControllerSettings Lighting { get; set; } = new();
    public LightingServerConfig LightingServer { get; set; } = new();
    public LightingClientConfig LightingClient { get; set; } = new();

    // Preview Display Quality (false = reduced quality proxy, true = 100% full original resolution)
    public bool UseOriginalQualityPreview { get; set; } = false;

    // Crosshair display on live camera preview
    public bool ShowCrosshair { get; set; } = false;

    public string DefaultJobTemplatePath { get; set; } = string.Empty;

    // Đường dẫn tệp thiết kế HMI (.hmi) được chọn để hiển thị tại hàng dưới cột Preview Tool Editor (nhớ khi mở lại app)
    public string ToolEditorSelectedHmiPath { get; set; } = string.Empty;

    // Trạng thái hiển thị hàng HMI giám sát trên Tool Editor (nhớ khi mở lại app)
    public bool ToolEditorIsHmiVisible { get; set; } = false;

    // Chiều hiển thị thanh Queue 16 nấc & Recent 20 nấc trên Tool Editor (false = Trái -> Phải, true = Phải -> Trái)
    public bool ToolEditorQueueRightToLeft { get; set; } = false;

    // OTA Update Settings (Local Server / GitHub Releases)
    public OtaSettings Ota { get; set; } = new();

    // Cấu hình hiệu năng & đa luồng CPU (0 = Tự động tối ưu theo số nhân/luồng của máy)
    public PerformanceSettings Performance { get; set; } = new();

    // Cảnh báo dung lượng ổ đĩa lưu ảnh (Disk Space Guard - chỉ cảnh báo UI, không tự xóa ảnh)
    public DiskSpaceGuardSettings DiskSpaceGuard { get; set; } = new();

    // Cấu hình AI Assistant & MCP Server (API Key được lưu riêng mã hóa DPAPI tại ai_assistant_secrets.json)
    public AiAssistant.AiAssistantSettings AiAssistant { get; set; } = new();
}

public sealed class OtaSettings
{
    public const string DefaultUpdateServerUrl = "http://192.168.1.192/update/version.json";
    public const string DefaultPublishServerUploadUrl = "http://192.168.1.192/ota_server.php";
    public const string DefaultPublishServerStorageFolder = "update";

    public bool AutoCheckOnStartup { get; set; } = true;
    /// <summary>
    /// Nguồn kiểm tra: "Auto" (tự động nhận biết theo URL), "CustomManifest" (Local/HTTP Server), hoặc "GitHub" (GitHub Releases API)
    /// </summary>
    public string UpdateSourceType { get; set; } = "Auto";
    /// <summary>Đường dẫn API máy chủ nội bộ hoặc URL tệp version.json</summary>
    public string UpdateServerUrl { get; set; } = DefaultUpdateServerUrl;
    /// <summary>Repository GitHub dạng "owner/repo" (ví dụ "cmsvina/VisionInspectionApp")</summary>
    public string GitHubRepo { get; set; } = "";
    /// <summary>Kênh cập nhật: "Stable" hoặc "Beta"</summary>
    public string UpdateChannel { get; set; } = "Stable";
    public DateTime? LastCheckedTime { get; set; }
    public string IgnoredVersion { get; set; } = "";

    // Cấu hình đóng gói và phát hành OTA
    public string PublishServerUploadUrl { get; set; } = DefaultPublishServerUploadUrl;
    public string PublishServerStorageFolder { get; set; } = DefaultPublishServerStorageFolder;
    public string PublishApiToken { get; set; } = "";
    public string PublishSourceDirectory { get; set; } = "";
    public bool PublishAutoUpdateCsproj { get; set; } = true;
    public bool PublishAutoBuildProject { get; set; } = true;
    public string PublishReleaseChannel { get; set; } = "Stable";

    /// <summary>
    /// Khôi phục toàn bộ đường dẫn OTA về cấu hình tiêu chuẩn của nhà xưởng (192.168.1.192)
    /// </summary>
    public void ResetToFactoryDefaults()
    {
        UpdateServerUrl = DefaultUpdateServerUrl;
        PublishServerUploadUrl = DefaultPublishServerUploadUrl;
        PublishServerStorageFolder = DefaultPublishServerStorageFolder;
    }

    /// <summary>
    /// Bảo vệ cấu hình thực tế khỏi việc vô tình lưu dính URL giả lập hoặc giá trị rỗng
    /// </summary>
    public void SanitizeProductionUrls()
    {
        if (string.IsNullOrWhiteSpace(UpdateServerUrl) ||
            UpdateServerUrl.Contains("10.0.0.99", StringComparison.OrdinalIgnoreCase) ||
            UpdateServerUrl.Contains("192.168.1.200:9090", StringComparison.OrdinalIgnoreCase) ||
            UpdateServerUrl.Contains("192.168.1.100:8080", StringComparison.OrdinalIgnoreCase))
        {
            UpdateServerUrl = DefaultUpdateServerUrl;
        }

        if (string.IsNullOrWhiteSpace(PublishServerUploadUrl) ||
            PublishServerUploadUrl.Contains("10.0.0.99", StringComparison.OrdinalIgnoreCase) ||
            PublishServerUploadUrl.Contains("192.168.1.200/publish", StringComparison.OrdinalIgnoreCase))
        {
            PublishServerUploadUrl = DefaultPublishServerUploadUrl;
        }

        if (string.IsNullOrWhiteSpace(PublishServerStorageFolder) ||
            PublishServerStorageFolder.Equals("ota_storage_pkg", StringComparison.OrdinalIgnoreCase) ||
            PublishServerStorageFolder.Equals("releases/v2", StringComparison.OrdinalIgnoreCase))
        {
            PublishServerStorageFolder = DefaultPublishServerStorageFolder;
        }
    }

    /// <summary>
    /// Đảm bảo các giá trị không bị null hoặc rỗng khi load từ file cấu hình cũ
    /// </summary>
    public void SanitizeOrFallback()
    {
        if (string.IsNullOrWhiteSpace(UpdateServerUrl))
            UpdateServerUrl = DefaultUpdateServerUrl;

        if (string.IsNullOrWhiteSpace(PublishServerUploadUrl))
            PublishServerUploadUrl = DefaultPublishServerUploadUrl;

        if (string.IsNullOrWhiteSpace(PublishServerStorageFolder))
            PublishServerStorageFolder = DefaultPublishServerStorageFolder;
    }
}

public sealed class LightingServerConfig
{
    public int ControllerType { get; set; } = (int)LightingControllerType.StandardAscii8Ch;
    public int Port { get; set; } = 5050;
    public string ComPort { get; set; } = "COM3";
    public int BaudRate { get; set; } = 19200;
    public bool AutoStartServer { get; set; } = true;
    public bool AutoConnectCom { get; set; } = true;
    public int ChannelCount { get; set; } = 4;
}

public sealed class LightingClientConfig
{
    public string ServerIp { get; set; } = "127.0.0.1";
    public int ServerPort { get; set; } = 5050;
    public bool AutoConnect { get; set; } = false;
    public int ChannelCount { get; set; } = 4;
}

public sealed class LightingControllerSettings
{
    public int ControllerType { get; set; } = (int)LightingControllerType.StandardAscii8Ch;
    public int InterfaceType { get; set; } = 0; // 0=Ethernet, 1=Serial COM

    // Ethernet settings
    public string ControllerIp { get; set; } = "192.168.1.2";
    public int Port { get; set; } = 1200;
    public int NetworkMode { get; set; } = 0; // 0=TCP Server, 1=TCP Client, 2=UDP
    public string SubnetMask { get; set; } = "255.255.255.0";
    public string Gateway { get; set; } = "192.168.1.1";
    public string DestinationIp { get; set; } = "192.168.1.3";
    public int DestinationPort { get; set; } = 1200;

    // Serial RS-232 / COM settings
    public string ComPort { get; set; } = "COM3";
    public int BaudRate { get; set; } = 19200;
    public int DataBits { get; set; } = 8;
    public int Parity { get; set; } = 0; // 0=None, 1=Odd, 2=Even
    public int StopBits { get; set; } = 1; // 1=One, 2=Two
    public int LineEnding { get; set; } = 0; // 0=None, 1=CRLF (\r\n), 2=CR (\r), 3=LF (\n)
    public bool DtrEnable { get; set; } = false;
    public bool RtsEnable { get; set; } = false;
    public bool AutoReadOnConnect { get; set; } = false;
    public int ChannelCount { get; set; } = 4; // 4 or 8 channels

    public bool AutoConnect { get; set; } = true;
    public bool EnableStartupLighting { get; set; } = true;
    public bool AutoTurnOffOnExit { get; set; } = true;
    public List<VisionInspectionApp.Models.LightingStartupChannelSettings> StartupChannels { get; set; } = CreateDefaultStartupChannels();

    // Blink Pattern Settings (Kịch bản hiệu ứng nháy đèn)
    public bool EnableStartupPattern { get; set; } = true;
    public string StartupPatternId { get; set; } = "pattern_welcome";
    public bool EnableShutdownPattern { get; set; } = true;
    public string ShutdownPatternId { get; set; } = "pattern_shutdown";
    public bool EnableNgPattern { get; set; } = true;
    public string NgPatternId { get; set; } = "pattern_ng_alert";
    public List<VisionInspectionApp.Models.LightingPatternModel> Patterns { get; set; } = VisionInspectionApp.Models.LightingPatternModel.CreateDefaultPatterns();

    public static List<VisionInspectionApp.Models.LightingStartupChannelSettings> CreateDefaultStartupChannels(int count = 8)
    {
        var list = new List<VisionInspectionApp.Models.LightingStartupChannelSettings>();
        for (int i = 0; i < count; i++)
        {
            list.Add(new VisionInspectionApp.Models.LightingStartupChannelSettings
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

public sealed class PlcSettings
{
    // MX Component: ActLogicalStationNumber
    public int LogicalStationNumber { get; set; } = 1;

    // Device addresses (examples: M100, D200)
    public string TriggerBitDevice { get; set; } = "M100";
    public string ClearErrorBitDevice { get; set; } = "M101";

    public string BusyBitDevice { get; set; } = "M110";
    public string DoneBitDevice { get; set; } = "M111";

    public string ResultCodeWordDevice { get; set; } = "D200";
    public string AppStateWordDevice { get; set; } = "D210";

    // Inspection selection (global)
    public string ProductCode { get; set; } = "ProductA";

    // Timing
    public int PollIntervalMs { get; set; } = 10;
    public int TriggerDebounceMs { get; set; } = 20;
    public int DonePulseMs { get; set; } = 50;
    public int ComTimeoutMs { get; set; } = 500;

    /// <summary>
    /// Bỏ qua hộp thoại nhắc nhở cài đặt .NET Desktop Runtime (x86) khi khởi động ứng dụng
    /// </summary>
    public bool SuppressDotnetX86Prompt { get; set; } = false;
}

public sealed class PerformanceSettings
{
    public static PerformanceSettings Default { get; } = new();
    public const int MaxWorkerCount = 16;
    public const int MaxHeavyToolsLimit = 16;
    public const int MaxOpenCvThreadsLimit = 32;

    /// <summary>Số Worker xử lý song song trong Chạy liên tục (0 = Tự động theo CPU).</summary>
    public int ContinuousWorkerCount { get; set; } = 0;

    /// <summary>Số Tool nặng chạy đồng thời trong mỗi frame (0 = Tự động theo CPU và số Worker).</summary>
    public int MaxConcurrentHeavyTools { get; set; } = 0;

    /// <summary>Số luồng nội bộ của OpenCV (0 = Tự động điều tiết tránh tranh chấp L3 Cache).</summary>
    public int OpenCvNumThreads { get; set; } = 0;

    /// <summary>Bỏ nén 4 ảnh PNG debug trong SurfaceCompare khi chạy liên tục.</summary>
    public bool SkipSurfaceCompareDebugImagesInContinuous { get; set; } = true;

    /// <summary>Bật Static RAM Cache cho ảnh mẫu Origin/Point (giảm đọc đĩa lặp lại).</summary>
    public bool EnableStaticTemplateCache { get; set; } = true;

    public void Sanitize()
    {
        ContinuousWorkerCount = Math.Clamp(ContinuousWorkerCount, 0, MaxWorkerCount);
        MaxConcurrentHeavyTools = Math.Clamp(MaxConcurrentHeavyTools, 0, MaxHeavyToolsLimit);
        OpenCvNumThreads = Math.Clamp(OpenCvNumThreads, 0, MaxOpenCvThreadsLimit);
    }

    public int ResolveEffectiveWorkerCount(int processorCount)
    {
        int safeCpu = Math.Max(1, processorCount);
        if (ContinuousWorkerCount > 0)
        {
            return Math.Clamp(ContinuousWorkerCount, 1, Math.Min(MaxWorkerCount, safeCpu));
        }

        if (safeCpu <= 4) return 1;
        if (safeCpu <= 8) return 2;
        if (safeCpu <= 16) return 3;
        return 4;
    }

    public int ResolveEffectiveWorkerCountForImage(int processorCount, int imageWidth, int imageHeight)
    {
        int safeCpu = Math.Max(1, processorCount);
        if (ContinuousWorkerCount > 0)
        {
            return Math.Clamp(ContinuousWorkerCount, 1, Math.Min(MaxWorkerCount, safeCpu));
        }

        if (imageWidth <= 0 || imageHeight <= 0)
        {
            return ResolveEffectiveWorkerCount(safeCpu);
        }

        long pixels = (long)imageWidth * imageHeight;
        if (pixels <= 2_100_000)
        {
            return Math.Clamp((int)Math.Round(safeCpu * 0.65), 2, Math.Min(12, safeCpu));
        }

        if (pixels <= 4_000_000)
        {
            return Math.Clamp(safeCpu / 2, 2, Math.Min(8, safeCpu));
        }

        return ResolveEffectiveWorkerCount(safeCpu);
    }

    /// <summary>
    /// Điều tiết số worker xử lý gói ảnh song song cho chế độ Multi-Camera nhằm bảo vệ RAM
    /// (đặc biệt với cấu hình 2×25MP = 50MP/sản phẩm ≈ 150MB RGB/bundle).
    /// </summary>
    public int ResolveEffectiveWorkerCountForMultiCamera(int processorCount, int activeCameraCount, double totalMegapixels)
    {
        int safeCpu = Math.Max(1, processorCount);
        int baseWorkers = ResolveEffectiveWorkerCount(safeCpu);
        if (activeCameraCount <= 1)
        {
            return baseWorkers;
        }

        if (totalMegapixels >= 40.0)
        {
            return Math.Clamp(Math.Min(baseWorkers, Math.Max(2, safeCpu / 4)), 1, 3);
        }

        return Math.Clamp(Math.Min(baseWorkers, Math.Max(2, safeCpu / 3)), 1, 4);
    }

    public int ResolveEffectiveMaxConcurrentHeavyTools(int processorCount, int activeWorkers, int jobConfigValue)
    {
        int safeCpu = Math.Max(1, processorCount);
        int safeWorkers = Math.Max(1, activeWorkers);

        if (MaxConcurrentHeavyTools > 0)
        {
            return Math.Clamp(MaxConcurrentHeavyTools, 1, safeCpu);
        }

        int autoVal = safeWorkers <= 1
            ? Math.Clamp(safeCpu / 2, 4, 8)
            : Math.Clamp((int)Math.Ceiling((double)safeCpu / safeWorkers / 2.0), 2, 4);

        // File .job cũ lưu mặc định MaxConcurrentHeavyTools = 2 -> tự động nâng lên ngưỡng tối ưu theo CPU
        if (jobConfigValue <= 2)
        {
            return Math.Clamp(autoVal, 1, safeCpu);
        }

        if (safeWorkers <= 1)
        {
            return Math.Clamp(Math.Max(autoVal, jobConfigValue), 1, safeCpu);
        }

        return Math.Clamp(autoVal, 1, safeCpu);
    }

    public int ResolveEffectiveOpenCvThreads(int processorCount, int activeWorkers)
    {
        int safeCpu = Math.Max(1, processorCount);
        int safeWorkers = Math.Max(1, activeWorkers);

        if (OpenCvNumThreads > 0)
        {
            return Math.Clamp(OpenCvNumThreads, 1, safeCpu);
        }

        if (safeWorkers <= 1)
        {
            return 0;
        }

        if (safeWorkers >= Math.Max(4, safeCpu / 2))
        {
            return 1;
        }

        return Math.Clamp(safeCpu / (safeWorkers * 2), 2, 4);
    }
}
