using System;
using System.Collections.Generic;

namespace VisionInspectionApp.Models.AiAssistant;

public sealed class AiChatSessionToolStep
{
    public string CallId { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public string ArgumentsJson { get; set; } = "{}";
    public string StatusIcon { get; set; } = "✅";
    public string Summary { get; set; } = string.Empty;
    public string ResultJson { get; set; } = string.Empty;
    public bool IsSuccess { get; set; }
    public bool IsCompleted { get; set; }
}

public sealed class AiChatSessionMessage
{
    public string Role { get; set; } = "user";
    public string Text { get; set; } = string.Empty;
    public string TimestampText { get; set; } = string.Empty;
    public bool IsError { get; set; }
    public List<AiChatSessionToolStep> ToolSteps { get; set; } = new();
}

public sealed class AiChatSession
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = "Phiên chat mới";
    public string ProductCode { get; set; } = string.Empty;
    public string? JobFilePath { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<AiChatSessionMessage> DisplayMessages { get; set; } = new();
    public List<AiLlmMessage> LlmConversation { get; set; } = new();
}

public sealed class AiChatSessionSummary
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = "Phiên chat mới";
    public string ProductCode { get; set; } = string.Empty;
    public string? JobFilePath { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int MessageCount { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public string UpdatedLocalText => UpdatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm");

    public string MetaBadgeText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ProductCode)) parts.Add(ProductCode);
            if (!string.IsNullOrWhiteSpace(Model)) parts.Add(Model);
            parts.Add($"{MessageCount} tin");
            return string.Join(" · ", parts);
        }
    }
}
