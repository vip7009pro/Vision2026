using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Cầu nối thực thi các công cụ biên tập Job trên ứng dụng Vision2026.
/// Dùng chung bởi cả JobAiAgentOrchestrator (In-App Chat) và McpProtocolHandler (External MCP Server).
/// </summary>
public interface IJobAutomationBridge
{
    Task<AiToolExecutionResult> ExecuteToolAsync(string toolName, JsonElement arguments, CancellationToken ct = default);
    Task<(string MimeType, string Content)> ReadResourceAsync(string uri, CancellationToken ct = default);
    object GetHealthSnapshot();
}
