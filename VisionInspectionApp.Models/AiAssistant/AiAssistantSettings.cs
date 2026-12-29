using System;
using System.Collections.Generic;
using System.Linq;

namespace VisionInspectionApp.Models.AiAssistant;

public enum AiProviderKind
{
    GoogleGemini = 0,
    OpenAi = 1,
    DeepSeek = 2,
    OpenRouter = 3,
    Anthropic = 4,
    Ollama = 5,
    CustomOpenAi = 6
}

public sealed class AiProviderProfile
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public AiProviderKind Kind { get; set; } = AiProviderKind.GoogleGemini;
    public string BaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool SupportsVision { get; set; } = true;
    public string ExtraHeadersJson { get; set; } = string.Empty;
    public List<string> DefaultModels { get; set; } = new();

    public bool RequiresApiKey => Kind != AiProviderKind.Ollama && Kind != AiProviderKind.CustomOpenAi;

    public override string ToString() => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName;
}

public sealed class McpServerSettings
{
    public const int DefaultPort = 47891;

    public bool AutoStart { get; set; } = true;
    public int Port { get; set; } = DefaultPort;
    public bool RequireAuthToken { get; set; } = false;

    public void Sanitize()
    {
        if (Port < 1024 || Port > 65535)
        {
            Port = DefaultPort;
        }
    }
}

public sealed class AiAssistantSettings
{
    public string ActiveProviderId { get; set; } = "gemini";
    public double Temperature { get; set; } = 0.2;
    public int MaxToolIterations { get; set; } = 15;
    public bool SendSourceImageAutomatically { get; set; } = true;
    public int MaxImageDimensionPx { get; set; } = 1024;
    public string SystemPromptExtra { get; set; } = string.Empty;
    public List<AiProviderProfile> Providers { get; set; } = CreateDefaultProviders();
    public McpServerSettings Mcp { get; set; } = new();

    public static List<AiProviderProfile> CreateDefaultProviders() => new()
    {
        new AiProviderProfile
        {
            Id = "gemini",
            DisplayName = "Google Gemini",
            Kind = AiProviderKind.GoogleGemini,
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
            Model = "gemini-2.5-flash",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "gemini-2.5-flash",
                "gemini-2.5-pro",
                "gemini-2.0-flash"
            }
        },
        new AiProviderProfile
        {
            Id = "openai",
            DisplayName = "OpenAI / ChatGPT",
            Kind = AiProviderKind.OpenAi,
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "gpt-4.1",
                "gpt-4o",
                "gpt-4o-mini",
                "o4-mini"
            }
        },
        new AiProviderProfile
        {
            Id = "deepseek",
            DisplayName = "DeepSeek",
            Kind = AiProviderKind.DeepSeek,
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-chat",
            SupportsVision = false,
            DefaultModels = new List<string>
            {
                "deepseek-chat",
                "deepseek-reasoner"
            }
        },
        new AiProviderProfile
        {
            Id = "openrouter",
            DisplayName = "OpenRouter",
            Kind = AiProviderKind.OpenRouter,
            BaseUrl = "https://openrouter.ai/api/v1",
            Model = "anthropic/claude-sonnet-4",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "anthropic/claude-sonnet-4",
                "google/gemini-2.5-pro",
                "openai/gpt-4o",
                "deepseek/deepseek-chat-v3-0324"
            }
        },
        new AiProviderProfile
        {
            Id = "anthropic",
            DisplayName = "Anthropic Claude",
            Kind = AiProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.com/v1",
            Model = "claude-sonnet-4-20250514",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "claude-sonnet-4-20250514",
                "claude-3-7-sonnet-20250219",
                "claude-3-5-haiku-20241022"
            }
        },
        new AiProviderProfile
        {
            Id = "ollama",
            DisplayName = "Ollama (Local)",
            Kind = AiProviderKind.Ollama,
            BaseUrl = "http://127.0.0.1:11434/v1",
            Model = "qwen2.5:14b",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "qwen2.5:14b",
                "llama3.2-vision",
                "gemma3:12b"
            }
        },
        new AiProviderProfile
        {
            Id = "custom",
            DisplayName = "Custom OpenAI-Compatible / OpenAPI",
            Kind = AiProviderKind.CustomOpenAi,
            BaseUrl = "http://127.0.0.1:8000/v1",
            Model = "gpt-4o",
            SupportsVision = true,
            DefaultModels = new List<string>
            {
                "gpt-4o"
            }
        }
    };

    public void EnsureDefaults()
    {
        Providers ??= new List<AiProviderProfile>();
        var defaults = CreateDefaultProviders();

        foreach (var def in defaults)
        {
            var existing = Providers.FirstOrDefault(p => string.Equals(p.Id, def.Id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                Providers.Add(def);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(existing.DisplayName)) existing.DisplayName = def.DisplayName;
                if (string.IsNullOrWhiteSpace(existing.BaseUrl)) existing.BaseUrl = def.BaseUrl;
                if (string.IsNullOrWhiteSpace(existing.Model)) existing.Model = def.Model;
                if (existing.DefaultModels == null || existing.DefaultModels.Count == 0)
                {
                    existing.DefaultModels = new List<string>(def.DefaultModels);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(ActiveProviderId) ||
            !Providers.Any(p => string.Equals(p.Id, ActiveProviderId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveProviderId = Providers.First().Id;
        }

        Temperature = Math.Clamp(Temperature, 0.0, 2.0);
        MaxToolIterations = Math.Clamp(MaxToolIterations, 1, 50);
        MaxImageDimensionPx = Math.Clamp(MaxImageDimensionPx, 320, 2048);
        Mcp ??= new McpServerSettings();
        Mcp.Sanitize();
    }

    public AiProviderProfile GetActiveProvider()
    {
        EnsureDefaults();
        return Providers.FirstOrDefault(p => string.Equals(p.Id, ActiveProviderId, StringComparison.OrdinalIgnoreCase))
               ?? Providers.First();
    }
}
