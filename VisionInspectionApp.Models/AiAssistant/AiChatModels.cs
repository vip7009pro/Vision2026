using System.Collections.Generic;

namespace VisionInspectionApp.Models.AiAssistant;

public enum AiChatRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3
}

public sealed class AiToolCallRequest
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ArgumentsJson { get; set; } = "{}";
}

public sealed class AiToolExecutionResult
{
    public bool Success { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string DataJson { get; set; } = "{}";
    public string? Error { get; set; }
    public string? ImageBase64 { get; set; }
    public string ImageMimeType { get; set; } = "image/jpeg";
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }

    public static AiToolExecutionResult Ok(string toolName, string summary, string dataJson = "{}") => new()
    {
        Success = true,
        ToolName = toolName,
        Summary = summary,
        DataJson = dataJson
    };

    public static AiToolExecutionResult Fail(string toolName, string error, string dataJson = "{}") => new()
    {
        Success = false,
        ToolName = toolName,
        Summary = error,
        Error = error,
        DataJson = dataJson
    };
}

public sealed class AiLlmMessage
{
    public AiChatRole Role { get; set; } = AiChatRole.User;
    public string Text { get; set; } = string.Empty;
    public string? ImageBase64 { get; set; }
    public string? ImageMimeType { get; set; }
    public List<AiToolCallRequest> ToolCalls { get; set; } = new();
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
    public string? ReasoningContent { get; set; }
}

public sealed class AiLlmResponse
{
    public string Text { get; set; } = string.Empty;
    public List<AiToolCallRequest> ToolCalls { get; set; } = new();
    public string? FinishReason { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public string? RawModel { get; set; }
    public string? ReasoningContent { get; set; }
}

public sealed class AiToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InputSchemaJson { get; set; } = "{}";
    public string Category { get; set; } = "General";
}
