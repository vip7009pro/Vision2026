using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models.AiAssistant;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.Services.AiAssistant;

namespace VisionInspectionApp.UI.ViewModels.AiAssistant;

public sealed partial class AiToolStepViewModel : ObservableObject
{
    public string CallId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;
    public string ArgumentsJson { get; init; } = "{}";

    [ObservableProperty]
    private string _statusIcon = "⏳";

    [ObservableProperty]
    private string _summary = "Đang chạy...";

    [ObservableProperty]
    private string _resultJson = string.Empty;

    [ObservableProperty]
    private bool _isSuccess;

    [ObservableProperty]
    private bool _isCompleted;

    public Brush BadgeBackgroundBrush => !IsCompleted
        ? new SolidColorBrush(Color.FromArgb(40, 245, 158, 11))
        : IsSuccess
            ? new SolidColorBrush(Color.FromArgb(40, 16, 185, 129))
            : new SolidColorBrush(Color.FromArgb(40, 239, 68, 68));

    partial void OnIsCompletedChanged(bool value) => OnPropertyChanged(nameof(BadgeBackgroundBrush));
    partial void OnIsSuccessChanged(bool value) => OnPropertyChanged(nameof(BadgeBackgroundBrush));
}

public sealed partial class AiChatMessageItemViewModel : ObservableObject
{
    public string Role { get; init; } = "user";
    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;
    public string TimestampText { get; init; } = DateTime.Now.ToString("HH:mm");

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private bool _isError;

    public ObservableCollection<AiToolStepViewModel> ToolSteps { get; } = new();
    public bool HasToolSteps => ToolSteps.Count > 0;

    public void AddToolStep(AiToolStepViewModel step)
    {
        ToolSteps.Add(step);
        OnPropertyChanged(nameof(HasToolSteps));
    }
}

public sealed partial class AiAssistantViewModel : ObservableObject
{
    private readonly GlobalAppSettingsService _settingsService;
    private readonly AiSecretStore _secretStore;
    private readonly AiChatSessionStore _sessionStore;
    private readonly IJobAutomationBridge _bridge;
    private readonly VisionAiBridgeServer _bridgeServer;
    private readonly AiLlmClientFactory _clientFactory;
    private readonly JobAiAgentOrchestrator _orchestrator;
    private readonly List<AiLlmMessage> _conversation = new();
    private CancellationTokenSource? _generationCts;

    public event Action? RequestCloseDrawer;
    public event Action? RequestPopOut;
    public event Action? RequestToggleDrawerWidth;
    public event Action? RequestScrollToBottom;

    public ObservableCollection<AiChatMessageItemViewModel> Messages { get; } = new();
    public ObservableCollection<AiProviderProfile> Providers { get; } = new();
    public ObservableCollection<string> AvailableModels { get; } = new();
    public ObservableCollection<McpActivityEntry> McpActivityLogs { get; } = new();

    public IReadOnlyList<string> QuickPrompts { get; } = new[]
    {
        "Phân tích ảnh nguồn hiện tại và đề xuất các tool kiểm tra phù hợp.",
        "Tự động tìm đặc trưng tốt nhất, đặt SearchRoi/TemplateRoi và dạy mẫu Origin rồi chạy thử.",
        "Thêm tool ObjectCounting để đếm các đối tượng giống nhau trên ảnh, dạy mẫu và chạy thử.",
        "Thêm tool đọc mã QR/Barcode hoặc OCR đọc chữ trên ảnh nguồn rồi kiểm tra kết quả.",
        "Thêm tool BlobDetection để phát hiện và đếm các vật thể tối/lỗi bề mặt rồi chạy thử."
    };

    [ObservableProperty]
    private bool _isSettingsView;

    [ObservableProperty]
    private bool _isGenerating;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _sendSourceImageAutomatically = true;

    [ObservableProperty]
    private AiProviderProfile? _selectedProvider;

    [ObservableProperty]
    private string _providerBaseUrl = string.Empty;

    [ObservableProperty]
    private string _providerModel = string.Empty;

    [ObservableProperty]
    private bool _providerSupportsVision = true;

    [ObservableProperty]
    private string _providerApiKeyInput = string.Empty;

    [ObservableProperty]
    private string _apiKeyStatusText = string.Empty;

    [ObservableProperty]
    private double _temperature = 0.2;

    [ObservableProperty]
    private int _maxToolIterations = 15;

    [ObservableProperty]
    private string _connectionTestStatus = string.Empty;

    [ObservableProperty]
    private bool _isTestingConnection;

    // MCP settings
    [ObservableProperty]
    private bool _mcpAutoStart = true;

    [ObservableProperty]
    private int _mcpPort = McpServerSettings.DefaultPort;

    [ObservableProperty]
    private bool _mcpRequireAuthToken;

    [ObservableProperty]
    private string _mcpAuthTokenInput = string.Empty;

    [ObservableProperty]
    private bool _isMcpRunning;

    [ObservableProperty]
    private string _mcpStatusMessage = string.Empty;

    [ObservableProperty]
    private string _mcpStdioConfigPreview = string.Empty;

    [ObservableProperty]
    private string _mcpHttpConfigPreview = string.Empty;

    public bool HasMessages => Messages.Count > 0;
    public bool IsChatView => !IsSettingsView && !IsHistoryView;
    public string ActiveProviderBadgeText => SelectedProvider == null ? "AI" : $"{SelectedProvider.DisplayName} · {ProviderModel}";
    public string McpStatusDotColor => IsMcpRunning ? "#10B981" : "#EF4444";
    public string McpStatusBadgeText => IsMcpRunning ? $"MCP :{McpPort}" : "MCP OFF";
    public string McpToggleButtonText => IsMcpRunning ? "⏹ Dừng MCP" : "▶ Khởi động MCP";

    partial void OnIsSettingsViewChanged(bool value)
    {
        if (value && IsHistoryView)
        {
            IsHistoryView = false;
        }
        OnPropertyChanged(nameof(IsChatView));
    }
    partial void OnProviderModelChanged(string value) => OnPropertyChanged(nameof(ActiveProviderBadgeText));
    partial void OnIsMcpRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(McpStatusDotColor));
        OnPropertyChanged(nameof(McpStatusBadgeText));
        OnPropertyChanged(nameof(McpToggleButtonText));
    }
    partial void OnMcpPortChanged(int value)
    {
        OnPropertyChanged(nameof(McpStatusBadgeText));
        RebuildMcpConfigPreviews();
    }
    partial void OnMcpRequireAuthTokenChanged(bool value) => RebuildMcpConfigPreviews();
    partial void OnMcpAuthTokenInputChanged(string value) => RebuildMcpConfigPreviews();

    public AiAssistantViewModel(
        GlobalAppSettingsService settingsService,
        AiSecretStore secretStore,
        IJobAutomationBridge bridge,
        VisionAiBridgeServer bridgeServer,
        AiLlmClientFactory? clientFactory = null,
        AiChatSessionStore? sessionStore = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _sessionStore = sessionStore ?? new AiChatSessionStore();
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _bridgeServer = bridgeServer ?? throw new ArgumentNullException(nameof(bridgeServer));
        _clientFactory = clientFactory ?? new AiLlmClientFactory();
        _orchestrator = new JobAiAgentOrchestrator(_bridge, _clientFactory);

        _orchestrator.ToolCallStarted += OnToolCallStarted;
        _orchestrator.ToolCallCompleted += OnToolCallCompleted;
        _bridgeServer.ActivityLogged += OnMcpActivityLogged;
        _bridgeServer.RunningStateChanged += running => RunOnUi(() => IsMcpRunning = running);

        Messages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMessages));
        LoadFromSettings();
        InitializeSessions();
    }

    private AiChatMessageItemViewModel? _activeAssistantBubble;

    private void OnToolCallStarted(AiToolCallRequest req)
    {
        RunOnUi(() =>
        {
            if (_activeAssistantBubble == null) return;
            _activeAssistantBubble.AddToolStep(new AiToolStepViewModel
            {
                CallId = req.Id,
                ToolName = req.Name,
                ArgumentsJson = req.ArgumentsJson,
                StatusIcon = "⏳",
                Summary = "Đang thực thi..."
            });
            RequestScrollToBottom?.Invoke();
        });
    }

    private void OnToolCallCompleted(AiToolCallRequest req, AiToolExecutionResult res)
    {
        RunOnUi(() =>
        {
            if (_activeAssistantBubble == null) return;
            var step = _activeAssistantBubble.ToolSteps.FirstOrDefault(s => s.CallId == req.Id);
            if (step != null)
            {
                step.IsCompleted = true;
                step.IsSuccess = res.Success;
                step.StatusIcon = res.Success ? "✅" : "❌";
                step.Summary = res.Summary;
                step.ResultJson = string.IsNullOrWhiteSpace(res.Error) ? res.DataJson : $"{res.Error}\n{res.DataJson}";
            }
            RequestScrollToBottom?.Invoke();
        });
    }

    private void OnMcpActivityLogged(McpActivityEntry entry)
    {
        RunOnUi(() =>
        {
            McpActivityLogs.Insert(0, entry);
            while (McpActivityLogs.Count > 25)
            {
                McpActivityLogs.RemoveAt(McpActivityLogs.Count - 1);
            }
        });
    }

    public void LoadFromSettings()
    {
        var ai = _settingsService.Settings.AiAssistant;
        ai.EnsureDefaults();

        Providers.Clear();
        foreach (var p in ai.Providers) Providers.Add(p);

        SendSourceImageAutomatically = ai.SendSourceImageAutomatically;
        Temperature = ai.Temperature;
        MaxToolIterations = ai.MaxToolIterations;

        McpAutoStart = ai.Mcp.AutoStart;
        McpPort = ai.Mcp.Port;
        McpRequireAuthToken = ai.Mcp.RequireAuthToken;
        McpAuthTokenInput = _secretStore.GetSecret(AiSecretStore.McpAuthTokenKey) ?? string.Empty;
        IsMcpRunning = _bridgeServer.IsRunning;

        SelectedProvider = ai.GetActiveProvider();
        SyncProviderFieldsFromSelection();
        RebuildMcpConfigPreviews();
    }

    partial void OnSelectedProviderChanged(AiProviderProfile? value)
    {
        SyncProviderFieldsFromSelection();
        OnPropertyChanged(nameof(ActiveProviderBadgeText));
    }

    private void SyncProviderFieldsFromSelection()
    {
        if (SelectedProvider == null) return;
        ProviderBaseUrl = SelectedProvider.BaseUrl;
        ProviderModel = SelectedProvider.Model;
        ProviderSupportsVision = SelectedProvider.SupportsVision;
        AvailableModels.Clear();
        foreach (var m in SelectedProvider.DefaultModels) AvailableModels.Add(m);
        if (!string.IsNullOrWhiteSpace(SelectedProvider.Model) && !AvailableModels.Contains(SelectedProvider.Model))
            AvailableModels.Insert(0, SelectedProvider.Model);

        var savedKey = _secretStore.GetSecret(AiSecretStore.ProviderKey(SelectedProvider.Id));
        ProviderApiKeyInput = savedKey ?? string.Empty;
        ApiKeyStatusText = !string.IsNullOrWhiteSpace(savedKey)
            ? "🔑 Đã lưu API Key (mã hóa DPAPI)"
            : (SelectedProvider.RequiresApiKey ? "⚠ Chưa nhập API Key" : "ℹ Không bắt buộc API Key cho Local");
        ConnectionTestStatus = string.Empty;
    }

    [RelayCommand]
    private void ToggleSettingsView() => IsSettingsView = !IsSettingsView;

    [RelayCommand]
    private void CloseDrawer() => RequestCloseDrawer?.Invoke();

    [RelayCommand]
    private void PopOutWindow() => RequestPopOut?.Invoke();

    [RelayCommand]
    private void ToggleDrawerWidth() => RequestToggleDrawerWidth?.Invoke();

    [RelayCommand]
    private void CopyMessageText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch { }
    }

    [RelayCommand]
    private void ClearChat() => NewChatSession();

    [RelayCommand]
    private void ApplyQuickPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        InputText = prompt;
        IsSettingsView = false;
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        var prompt = InputText?.Trim();
        if (string.IsNullOrWhiteSpace(prompt) || IsGenerating) return;

        var provider = SelectedProvider;
        if (provider == null)
        {
            Messages.Add(new AiChatMessageItemViewModel { Role = "assistant", IsError = true, Text = "Vui lòng chọn AI Provider trong phần Cài đặt." });
            return;
        }

        ApplyCurrentProviderEditsToProfile();
        var apiKey = _secretStore.GetSecret(AiSecretStore.ProviderKey(provider.Id)) ?? ProviderApiKeyInput.Trim();
        if (provider.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
        {
            IsSettingsView = true;
            ConnectionTestStatus = $"⚠ Vui lòng nhập API Key cho {provider.DisplayName} và bấm Lưu.";
            return;
        }

        EnsureSessionInitializedForPrompt(prompt);
        InputText = string.Empty;
        Messages.Add(new AiChatMessageItemViewModel { Role = "user", Text = prompt });

        var assistantBubble = new AiChatMessageItemViewModel { Role = "assistant", Text = "Đang suy nghĩ & phân tích Job..." };
        Messages.Add(assistantBubble);
        _activeAssistantBubble = assistantBubble;
        RequestScrollToBottom?.Invoke();

        IsGenerating = true;
        _generationCts = new CancellationTokenSource();

        try
        {
            var settings = _settingsService.Settings.AiAssistant;
            settings.SendSourceImageAutomatically = SendSourceImageAutomatically;
            var reply = await _orchestrator.RunTurnAsync(
                provider,
                apiKey,
                settings,
                _conversation,
                prompt,
                SendSourceImageAutomatically,
                _generationCts.Token).ConfigureAwait(true);

            assistantBubble.Text = reply;
            assistantBubble.IsError = false;
            PersistCurrentSession();
        }
        catch (OperationCanceledException)
        {
            assistantBubble.Text = "⏹ Đã hủy yêu cầu bởi người dùng.";
            assistantBubble.IsError = false;
        }
        catch (Exception ex)
        {
            assistantBubble.Text = $"❌ Lỗi: {ex.Message}";
            assistantBubble.IsError = true;
        }
        finally
        {
            _activeAssistantBubble = null;
            IsGenerating = false;
            _generationCts?.Dispose();
            _generationCts = null;
            RequestScrollToBottom?.Invoke();
        }
    }

    [RelayCommand]
    private void CancelGeneration() => _generationCts?.Cancel();

    [RelayCommand]
    private void SaveAiSettings()
    {
        var ai = _settingsService.Settings.AiAssistant;
        ai.EnsureDefaults();
        ApplyCurrentProviderEditsToProfile();

        if (SelectedProvider != null)
        {
            ai.ActiveProviderId = SelectedProvider.Id;
            if (!string.IsNullOrWhiteSpace(ProviderApiKeyInput))
            {
                _secretStore.SetSecret(AiSecretStore.ProviderKey(SelectedProvider.Id), ProviderApiKeyInput.Trim());
                ApiKeyStatusText = "🔑 Đã lưu API Key (mã hóa DPAPI)";
            }
            else
            {
                _secretStore.DeleteSecret(AiSecretStore.ProviderKey(SelectedProvider.Id));
                ApiKeyStatusText = SelectedProvider.RequiresApiKey ? "⚠ Chưa nhập API Key" : "ℹ Không bắt buộc API Key cho Local";
            }
        }

        ai.Temperature = Math.Clamp(Temperature, 0.0, 2.0);
        ai.MaxToolIterations = Math.Clamp(MaxToolIterations, 1, 50);
        ai.SendSourceImageAutomatically = SendSourceImageAutomatically;
        ai.Mcp.AutoStart = McpAutoStart;
        ai.Mcp.Port = McpPort is >= 1024 and <= 65535 ? McpPort : McpServerSettings.DefaultPort;
        ai.Mcp.RequireAuthToken = McpRequireAuthToken;
        McpPort = ai.Mcp.Port;

        if (!string.IsNullOrWhiteSpace(McpAuthTokenInput))
            _secretStore.SetSecret(AiSecretStore.McpAuthTokenKey, McpAuthTokenInput.Trim());
        else
            _secretStore.DeleteSecret(AiSecretStore.McpAuthTokenKey);

        _settingsService.Save();
        RebuildMcpConfigPreviews();
        ConnectionTestStatus = "💾 Đã lưu cấu hình AI Assistant & MCP (API Key mã hóa DPAPI).";
        OnPropertyChanged(nameof(ActiveProviderBadgeText));
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (SelectedProvider == null || IsTestingConnection) return;
        ApplyCurrentProviderEditsToProfile();
        var key = !string.IsNullOrWhiteSpace(ProviderApiKeyInput)
            ? ProviderApiKeyInput.Trim()
            : (_secretStore.GetSecret(AiSecretStore.ProviderKey(SelectedProvider.Id)) ?? string.Empty);

        IsTestingConnection = true;
        ConnectionTestStatus = "Đang kiểm tra kết nối...";
        try
        {
            var client = _clientFactory.GetClient(SelectedProvider.Kind);
            var (ok, msg) = await client.TestConnectionAsync(SelectedProvider, key).ConfigureAwait(true);
            ConnectionTestStatus = (ok ? "✅ " : "❌ ") + msg;
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        if (SelectedProvider == null) return;
        ApplyCurrentProviderEditsToProfile();
        var key = !string.IsNullOrWhiteSpace(ProviderApiKeyInput)
            ? ProviderApiKeyInput.Trim()
            : (_secretStore.GetSecret(AiSecretStore.ProviderKey(SelectedProvider.Id)) ?? string.Empty);

        ConnectionTestStatus = "Đang tải danh sách model...";
        var client = _clientFactory.GetClient(SelectedProvider.Kind);
        var models = await client.FetchModelsAsync(SelectedProvider, key).ConfigureAwait(true);
        AvailableModels.Clear();
        foreach (var m in models) AvailableModels.Add(m);
        ConnectionTestStatus = $"✅ Đã tải {AvailableModels.Count} model.";
    }

    [RelayCommand]
    private void GenerateMcpAuthToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        McpAuthTokenInput = Convert.ToHexString(bytes).ToLowerInvariant();
        McpRequireAuthToken = true;
        McpStatusMessage = "Đã tạo token mới. Bấm 'Lưu cài đặt' và khởi động lại MCP để áp dụng.";
    }

    [RelayCommand]
    private void StartStopMcpServer()
    {
        try
        {
            if (_bridgeServer.IsRunning)
            {
                _bridgeServer.Stop();
                McpStatusMessage = "Đã dừng MCP Bridge Server.";
            }
            else
            {
                SaveAiSettings();
                var token = _secretStore.GetSecret(AiSecretStore.McpAuthTokenKey);
                _bridgeServer.Start(McpPort, McpRequireAuthToken, token);
                McpStatusMessage = $"✅ Đang lắng nghe tại {_bridgeServer.BaseUrl}/mcp";
            }
        }
        catch (Exception ex)
        {
            McpStatusMessage = $"❌ Lỗi MCP Server: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CopyStdioMcpConfig()
    {
        try
        {
            Clipboard.SetText(McpStdioConfigPreview);
            McpStatusMessage = "📋 Đã copy cấu hình MCP Stdio (Claude Desktop / Antigravity / Cursor).";
        }
        catch { }
    }

    [RelayCommand]
    private void CopyHttpMcpConfig()
    {
        try
        {
            Clipboard.SetText(McpHttpConfigPreview);
            McpStatusMessage = "📋 Đã copy cấu hình MCP Streamable HTTP.";
        }
        catch { }
    }

    private void ApplyCurrentProviderEditsToProfile()
    {
        if (SelectedProvider == null) return;
        if (!string.IsNullOrWhiteSpace(ProviderBaseUrl)) SelectedProvider.BaseUrl = ProviderBaseUrl.Trim();
        if (!string.IsNullOrWhiteSpace(ProviderModel)) SelectedProvider.Model = ProviderModel.Trim();
        SelectedProvider.SupportsVision = ProviderSupportsVision;
    }

    public string ResolveMcpServerExePath()
    {
        var candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mcp", "VisionInspectionApp.McpServer.exe");
        return candidate;
    }

    private void RebuildMcpConfigPreviews()
    {
        var exePath = ResolveMcpServerExePath();
        var args = new List<string> { "--bridge-url", $"http://127.0.0.1:{McpPort}" };
        if (McpRequireAuthToken && !string.IsNullOrWhiteSpace(McpAuthTokenInput))
        {
            args.Add("--token");
            args.Add(McpAuthTokenInput.Trim());
        }

        var stdioObj = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["vision2026"] = new
                {
                    command = exePath,
                    args
                }
            }
        };
        McpStdioConfigPreview = JsonSerializer.Serialize(stdioObj, new JsonSerializerOptions { WriteIndented = true });

        var httpServer = new Dictionary<string, object>
        {
            ["url"] = $"http://127.0.0.1:{McpPort}/mcp"
        };
        if (McpRequireAuthToken && !string.IsNullOrWhiteSpace(McpAuthTokenInput))
        {
            httpServer["headers"] = new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {McpAuthTokenInput.Trim()}"
            };
        }
        var httpObj = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["vision2026"] = httpServer
            }
        };
        McpHttpConfigPreview = JsonSerializer.Serialize(httpObj, new JsonSerializerOptions { WriteIndented = true });
    }

    private static void RunOnUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d != null && !d.HasShutdownStarted && !d.CheckAccess())
        {
            d.InvokeAsync(action);
            return;
        }
        action();
    }
}
