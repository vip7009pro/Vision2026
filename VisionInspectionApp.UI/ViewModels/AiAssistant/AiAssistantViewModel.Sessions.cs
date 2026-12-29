using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.UI.ViewModels.AiAssistant;

public sealed partial class AiAssistantViewModel : ObservableObject
{
    public ObservableCollection<AiChatSessionSummary> Sessions { get; } = new();
    public ObservableCollection<AiChatSessionSummary> FilteredSessions { get; } = new();

    [ObservableProperty]
    private bool _isHistoryView;

    [ObservableProperty]
    private string _sessionSearchText = string.Empty;

    [ObservableProperty]
    private string? _currentSessionId;

    [ObservableProperty]
    private string _currentSessionTitle = "Phiên chat mới";

    private DateTime _currentSessionCreatedAtUtc = DateTime.UtcNow;

    public int SavedSessionsCount => Sessions.Count;
    public bool HasSavedSessions => FilteredSessions.Count > 0;
    public string HistoryBadgeText => Sessions.Count > 0 ? $"🕒 Phiên ({Sessions.Count})" : "🕒 Lịch sử";

    partial void OnIsHistoryViewChanged(bool value)
    {
        if (value && IsSettingsView)
        {
            IsSettingsView = false;
        }
        OnPropertyChanged(nameof(IsChatView));
    }

    partial void OnSessionSearchTextChanged(string value) => ApplySessionFilter();

    private void InitializeSessions()
    {
        RefreshSessionList();
        TryRestoreLastSession();
    }

    public void RefreshSessionList()
    {
        var list = _sessionStore.ListSessions();
        Sessions.Clear();
        foreach (var item in list)
        {
            Sessions.Add(item);
        }
        ApplySessionFilter();
        OnPropertyChanged(nameof(SavedSessionsCount));
        OnPropertyChanged(nameof(HistoryBadgeText));
    }

    private void ApplySessionFilter()
    {
        var query = SessionSearchText?.Trim();
        FilteredSessions.Clear();
        foreach (var s in Sessions)
        {
            if (string.IsNullOrEmpty(query) ||
                s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.ProductCode.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Model.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredSessions.Add(s);
            }
        }
        OnPropertyChanged(nameof(HasSavedSessions));
    }

    private void EnsureSessionInitializedForPrompt(string firstPrompt)
    {
        if (!string.IsNullOrWhiteSpace(CurrentSessionId)) return;
        CurrentSessionId = Guid.NewGuid().ToString("N");
        CurrentSessionTitle = AiChatSessionStore.BuildAutoTitle(firstPrompt);
        _currentSessionCreatedAtUtc = DateTime.UtcNow;
    }

    public void PersistCurrentSession()
    {
        if (Messages.Count == 0 || string.IsNullOrWhiteSpace(CurrentSessionId)) return;

        string productCode = string.Empty;
        string? jobFilePath = null;
        try
        {
            var snapJson = JsonSerializer.Serialize(_bridge.GetHealthSnapshot());
            using var doc = JsonDocument.Parse(snapJson);
            if (doc.RootElement.TryGetProperty("productCode", out var pc) && pc.ValueKind == JsonValueKind.String)
                productCode = pc.GetString() ?? string.Empty;
            if (doc.RootElement.TryGetProperty("jobFilePath", out var jf) && jf.ValueKind == JsonValueKind.String)
                jobFilePath = jf.GetString();
        }
        catch { }

        var session = new AiChatSession
        {
            Id = CurrentSessionId!,
            Title = string.IsNullOrWhiteSpace(CurrentSessionTitle) ? "Phiên chat mới" : CurrentSessionTitle,
            ProductCode = productCode,
            JobFilePath = jobFilePath,
            ProviderId = SelectedProvider?.Id ?? string.Empty,
            Model = ProviderModel ?? string.Empty,
            CreatedAtUtc = _currentSessionCreatedAtUtc,
            UpdatedAtUtc = DateTime.UtcNow,
            DisplayMessages = Messages.Select(m => new AiChatSessionMessage
            {
                Role = m.Role,
                Text = m.Text,
                TimestampText = m.TimestampText,
                IsError = m.IsError,
                ToolSteps = m.ToolSteps.Select(st => new AiChatSessionToolStep
                {
                    CallId = st.CallId,
                    ToolName = st.ToolName,
                    ArgumentsJson = st.ArgumentsJson,
                    StatusIcon = st.StatusIcon,
                    Summary = st.Summary,
                    ResultJson = st.ResultJson,
                    IsSuccess = st.IsSuccess,
                    IsCompleted = st.IsCompleted
                }).ToList()
            }).ToList(),
            LlmConversation = _conversation.ToList()
        };

        try
        {
            _sessionStore.SaveSession(session);
            _sessionStore.SetLastActiveSessionId(session.Id);
            RefreshSessionList();
        }
        catch { }
    }

    private void TryRestoreLastSession()
    {
        var lastId = _sessionStore.GetLastActiveSessionId();
        if (string.IsNullOrWhiteSpace(lastId)) return;

        var session = _sessionStore.LoadSession(lastId);
        if (session == null) return;

        LoadSessionIntoState(session);
    }

    private void LoadSessionIntoState(AiChatSession session)
    {
        _conversation.Clear();
        _conversation.AddRange(session.LlmConversation);

        Messages.Clear();
        foreach (var msg in session.DisplayMessages)
        {
            var vm = new AiChatMessageItemViewModel
            {
                Role = msg.Role,
                Text = msg.Text,
                TimestampText = string.IsNullOrWhiteSpace(msg.TimestampText) ? "--:--" : msg.TimestampText,
                IsError = msg.IsError
            };
            if (msg.ToolSteps != null)
            {
                foreach (var st in msg.ToolSteps)
                {
                    vm.AddToolStep(new AiToolStepViewModel
                    {
                        CallId = st.CallId,
                        ToolName = st.ToolName,
                        ArgumentsJson = st.ArgumentsJson,
                        StatusIcon = st.StatusIcon,
                        Summary = st.Summary,
                        ResultJson = st.ResultJson,
                        IsSuccess = st.IsSuccess,
                        IsCompleted = st.IsCompleted
                    });
                }
            }
            Messages.Add(vm);
        }

        CurrentSessionId = session.Id;
        CurrentSessionTitle = string.IsNullOrWhiteSpace(session.Title) ? "Phiên chat mới" : session.Title;
        _currentSessionCreatedAtUtc = session.CreatedAtUtc == default ? DateTime.UtcNow : session.CreatedAtUtc;
        ConnectionTestStatus = string.Empty;
        RequestScrollToBottom?.Invoke();
    }

    [RelayCommand]
    private void ToggleHistoryView()
    {
        if (!IsHistoryView)
        {
            RefreshSessionList();
            IsSettingsView = false;
            IsHistoryView = true;
        }
        else
        {
            IsHistoryView = false;
        }
    }

    [RelayCommand]
    private void NewChatSession()
    {
        if (IsGenerating) return;
        if (Messages.Count > 0 && !string.IsNullOrWhiteSpace(CurrentSessionId))
        {
            PersistCurrentSession();
        }

        _conversation.Clear();
        Messages.Clear();
        CurrentSessionId = null;
        CurrentSessionTitle = "Phiên chat mới";
        _currentSessionCreatedAtUtc = DateTime.UtcNow;
        _sessionStore.SetLastActiveSessionId(null);
        ConnectionTestStatus = string.Empty;
        IsHistoryView = false;
        IsSettingsView = false;
        RefreshSessionList();
    }

    [RelayCommand]
    private void OpenSession(AiChatSessionSummary? summary)
    {
        if (summary == null || IsGenerating) return;

        var session = _sessionStore.LoadSession(summary.Id);
        if (session == null)
        {
            RefreshSessionList();
            return;
        }

        LoadSessionIntoState(session);
        _sessionStore.SetLastActiveSessionId(session.Id);
        IsHistoryView = false;
        IsSettingsView = false;
    }

    [RelayCommand]
    private void DeleteSession(AiChatSessionSummary? summary)
    {
        if (summary == null || IsGenerating) return;

        bool wasCurrent = string.Equals(CurrentSessionId, summary.Id, StringComparison.OrdinalIgnoreCase);
        _sessionStore.DeleteSession(summary.Id);

        if (wasCurrent)
        {
            _conversation.Clear();
            Messages.Clear();
            CurrentSessionId = null;
            CurrentSessionTitle = "Phiên chat mới";
            _currentSessionCreatedAtUtc = DateTime.UtcNow;
        }

        RefreshSessionList();
    }
}
