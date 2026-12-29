using System.Net.Http;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

public sealed class AiLlmClientFactory
{
    private readonly OpenAiCompatibleLlmClient _openAiClient;
    private readonly GeminiLlmClient _geminiClient;
    private readonly AnthropicLlmClient _anthropicClient;

    public AiLlmClientFactory(HttpMessageHandler? handler = null)
    {
        _openAiClient = new OpenAiCompatibleLlmClient(handler);
        _geminiClient = new GeminiLlmClient(handler);
        _anthropicClient = new AnthropicLlmClient(handler);
    }

    public IAiLlmClient GetClient(AiProviderKind kind) => kind switch
    {
        AiProviderKind.GoogleGemini => _geminiClient,
        AiProviderKind.Anthropic => _anthropicClient,
        _ => _openAiClient
    };
}
