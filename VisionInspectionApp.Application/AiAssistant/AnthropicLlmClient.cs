using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Client gọi trực tiếp Anthropic Claude Messages API (`/v1/messages`, `tool_use`/`tool_result`, Vision base64).
/// </summary>
public sealed class AnthropicLlmClient : IAiLlmClient
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly HttpClient _http;

    public AnthropicLlmClient(HttpMessageHandler? handler = null)
    {
        _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(120);
    }

    public async Task<AiLlmResponse> CompleteAsync(
        AiProviderProfile profile,
        string apiKey,
        IReadOnlyList<AiLlmMessage> messages,
        IReadOnlyList<AiToolDefinition> tools,
        double temperature,
        CancellationToken ct = default)
    {
        var baseUrl = (profile.BaseUrl ?? "https://api.anthropic.com/v1").Trim().TrimEnd('/');
        var url = baseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase) ? baseUrl : $"{baseUrl}/messages";

        var bodyObj = BuildRequestBody(profile, messages, tools, temperature);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyObj.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("x-api-key", apiKey.Trim());
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);

        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"[Anthropic Claude] HTTP {(int)res.StatusCode}: {Truncate(body, 600)}");
        }

        return ParseResponse(body);
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        AiProviderProfile profile,
        string apiKey,
        CancellationToken ct = default)
    {
        try
        {
            var reply = await CompleteAsync(
                profile,
                apiKey,
                new[] { new AiLlmMessage { Role = AiChatRole.User, Text = "Reply strictly with OK." } },
                Array.Empty<AiToolDefinition>(),
                0.0,
                ct).ConfigureAwait(false);

            return (true, $"Kết nối thành công tới Anthropic ({reply.RawModel ?? profile.Model}): \"{Truncate(reply.Text.Trim(), 80)}\"");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public Task<IReadOnlyList<string>> FetchModelsAsync(
        AiProviderProfile profile,
        string apiKey,
        CancellationToken ct = default)
    {
        IReadOnlyList<string> list = profile.DefaultModels?.ToList() ?? new List<string>();
        return Task.FromResult(list);
    }

    public static JsonObject BuildRequestBody(
        AiProviderProfile profile,
        IReadOnlyList<AiLlmMessage> messages,
        IReadOnlyList<AiToolDefinition> tools,
        double temperature)
    {
        var systemParts = new List<string>();
        var msgArray = new JsonArray();

        foreach (var m in messages)
        {
            switch (m.Role)
            {
                case AiChatRole.System:
                    if (!string.IsNullOrWhiteSpace(m.Text)) systemParts.Add(m.Text);
                    break;

                case AiChatRole.User:
                {
                    var content = new JsonArray();
                    if (!string.IsNullOrWhiteSpace(m.ImageBase64) && profile.SupportsVision)
                    {
                        content.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = m.ImageMimeType ?? "image/jpeg",
                                ["data"] = m.ImageBase64
                            }
                        });
                    }
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = m.Text });
                    msgArray.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                    break;
                }

                case AiChatRole.Assistant:
                {
                    var content = new JsonArray();
                    if (!string.IsNullOrEmpty(m.Text))
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = m.Text });
                    foreach (var tc in m.ToolCalls)
                    {
                        JsonObject inputObj;
                        try
                        {
                            inputObj = JsonNode.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson) as JsonObject ?? new JsonObject();
                        }
                        catch
                        {
                            inputObj = new JsonObject();
                        }
                        content.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = tc.Id,
                            ["name"] = tc.Name,
                            ["input"] = inputObj
                        });
                    }
                    msgArray.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
                    break;
                }

                case AiChatRole.Tool:
                {
                    var toolResultContent = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = m.Text }
                    };
                    if (!string.IsNullOrWhiteSpace(m.ImageBase64) && profile.SupportsVision)
                    {
                        toolResultContent.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = m.ImageMimeType ?? "image/jpeg",
                                ["data"] = m.ImageBase64
                            }
                        });
                    }
                    var toolResultBlock = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = m.ToolCallId ?? string.Empty,
                        ["content"] = toolResultContent
                    };

                    if (msgArray.Count > 0 &&
                        msgArray[^1] is JsonObject prevObj &&
                        prevObj["role"]?.GetValue<string>() == "user" &&
                        prevObj["content"] is JsonArray prevContent &&
                        prevContent.Any(c => c is JsonObject co && co["type"]?.GetValue<string>() == "tool_result"))
                    {
                        prevContent.Add(toolResultBlock);
                    }
                    else
                    {
                        msgArray.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonArray { toolResultBlock }
                        });
                    }
                    break;
                }
            }
        }

        var root = new JsonObject
        {
            ["model"] = profile.Model,
            ["max_tokens"] = 4096,
            ["temperature"] = temperature,
            ["messages"] = msgArray
        };

        if (systemParts.Count > 0)
        {
            root["system"] = string.Join("\n\n", systemParts);
        }

        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var t in tools)
            {
                toolArr.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["input_schema"] = JsonNode.Parse(string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{}" : t.InputSchemaJson)
                });
            }
            root["tools"] = toolArr;
        }

        return root;
    }

    public static AiLlmResponse ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var resp = new AiLlmResponse();
        var root = doc.RootElement;

        if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
            resp.RawModel = modelEl.GetString();

        if (root.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
            resp.FinishReason = sr.GetString();

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("input_tokens", out var pt) && pt.TryGetInt32(out var pti)) resp.InputTokens = pti;
            if (usage.TryGetProperty("output_tokens", out var ct) && ct.TryGetInt32(out var cti)) resp.OutputTokens = cti;
        }

        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (type == "text" && block.TryGetProperty("text", out var txt))
                {
                    texts.Add(txt.GetString() ?? string.Empty);
                }
                else if (type == "tool_use")
                {
                    var id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : Guid.NewGuid().ToString("N")[..12];
                    var name = block.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var input = block.TryGetProperty("input", out var inEl) ? inEl.GetRawText() : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        resp.ToolCalls.Add(new AiToolCallRequest
                        {
                            Id = id,
                            Name = name,
                            ArgumentsJson = input
                        });
                    }
                }
            }
            resp.Text = string.Join("\n", texts);
        }

        return resp;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";
}
