using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

public interface IAiLlmClient
{
    Task<AiLlmResponse> CompleteAsync(
        AiProviderProfile profile,
        string apiKey,
        IReadOnlyList<AiLlmMessage> messages,
        IReadOnlyList<AiToolDefinition> tools,
        double temperature,
        CancellationToken ct = default);

    Task<(bool Ok, string Message)> TestConnectionAsync(
        AiProviderProfile profile,
        string apiKey,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> FetchModelsAsync(
        AiProviderProfile profile,
        string apiKey,
        CancellationToken ct = default);
}
