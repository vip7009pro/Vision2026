using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Client tương thích chuẩn OpenAI Chat Completions API:
/// dùng chung cho OpenAI/ChatGPT, DeepSeek, OpenRouter, Ollama và mọi Custom OpenAI-Compatible / OpenAPI server.
/// </summary>
public sealed class OpenAiCompatibleLlmClient : IAiLlmClient
{
    private readonly HttpClient _http;

    public OpenAiCompatibleLlmClient(HttpMessageHandler? handler = null)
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
        var endpoint = BuildChatCompletionsUrl(profile.BaseUrl);
        var payload = BuildRequestBody(profile, messages, tools, temperature);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        ApplyHeaders(req, profile, apiKey);

        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"[{profile.DisplayName}] HTTP {(int)res.StatusCode}: {Truncate(body, 600)}");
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

            return (true, $"Kết nối thành công tới {profile.DisplayName} ({reply.RawModel ?? profile.Model}): \"{Truncate(reply.Text.Trim(), 80)}\"");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<string>> FetchModelsAsync(
        AiProviderProfile profile,
        string apiKey,
        CancellationToken ct = default)
    {
        var fallback = profile.DefaultModels?.ToList() ?? new List<string>();
        try
        {
            var modelsUrl = BuildModelsUrl(profile.BaseUrl);
            using var req = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
            ApplyHeaders(req, profile, apiKey);

            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return fallback;

            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataArr.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var id = idEl.GetString();
                        if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
                    }
                }
            }

            if (ids.Count > 0)
            {
                return ids.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            }
        }
        catch { }

        return fallback;
    }

    public static JsonObject BuildRequestBody(
        AiProviderProfile profile,
        IReadOnlyList<AiLlmMessage> messages,
        IReadOnlyList<AiToolDefinition> tools,
        double temperature)
    {
        bool allowVision = profile.SupportsVision && profile.Kind != AiProviderKind.DeepSeek;
        var msgArray = new JsonArray();
        foreach (var m in messages)
        {
            switch (m.Role)
            {
                case AiChatRole.System:
                    msgArray.Add(new JsonObject { ["role"] = "system", ["content"] = m.Text });
                    break;

                case AiChatRole.User:
                    if (!string.IsNullOrWhiteSpace(m.ImageBase64) && allowVision)
                    {
                        var contentArr = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = m.Text },
                            new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject
                                {
                                    ["url"] = $"data:{m.ImageMimeType ?? "image/jpeg"};base64,{m.ImageBase64}"
                                }
                            }
                        };
                        msgArray.Add(new JsonObject { ["role"] = "user", ["content"] = contentArr });
                    }
                    else
                    {
                        msgArray.Add(new JsonObject { ["role"] = "user", ["content"] = m.Text });
                    }
                    break;

                case AiChatRole.Assistant:
                    var aObj = new JsonObject { ["role"] = "assistant" };
                    aObj["content"] = m.ToolCalls.Count > 0
                        ? (string.IsNullOrEmpty(m.Text) ? "" : m.Text)
                        : (m.Text ?? string.Empty);

                    if (!string.IsNullOrEmpty(m.ReasoningContent))
                    {
                        aObj["reasoning_content"] = m.ReasoningContent;
                    }

                    if (m.ToolCalls.Count > 0)
                    {
                        var tcArr = new JsonArray();
                        foreach (var tc in m.ToolCalls)
                        {
                            tcArr.Add(new JsonObject
                            {
                                ["id"] = string.IsNullOrWhiteSpace(tc.Id) ? Guid.NewGuid().ToString("N")[..12] : tc.Id,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = tc.Name,
                                    ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                                }
                            });
                        }
                        aObj["tool_calls"] = tcArr;
                    }
                    msgArray.Add(aObj);
                    break;

                case AiChatRole.Tool:
                    msgArray.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = m.ToolCallId ?? string.Empty,
                        ["content"] = m.Text
                    });
                    break;
            }
        }

        var root = new JsonObject
        {
            ["model"] = profile.Model,
            ["messages"] = msgArray,
            ["temperature"] = temperature
        };

        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var t in tools)
            {
                var schemaNode = JsonNode.Parse(string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{}" : t.InputSchemaJson);
                toolArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = schemaNode
                    }
                });
            }
            root["tools"] = toolArr;
            root["tool_choice"] = "auto";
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

        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
        {
            if (usageEl.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var pti)) resp.InputTokens = pti;
            if (usageEl.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var cti)) resp.OutputTokens = cti;
        }

        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                resp.FinishReason = fr.GetString();

            if (first.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            {
                if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    resp.Text = content.GetString() ?? string.Empty;

                if (msg.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                    resp.ReasoningContent = rc.GetString();

                if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var rawId = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                        var id = string.IsNullOrWhiteSpace(rawId) ? $"call_{Guid.NewGuid():N}"[..16] : rawId;
                        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            var name = fn.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                            var args = fn.TryGetProperty("arguments", out var aEl)
                                ? (aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "{}" : aEl.GetRawText())
                                : "{}";

                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                resp.ToolCalls.Add(new AiToolCallRequest
                                {
                                    Id = id,
                                    Name = name,
                                    ArgumentsJson = string.IsNullOrWhiteSpace(args) ? "{}" : args
                                });
                            }
                        }
                    }
                }
            }
        }

        return resp;
    }

    private static void ApplyHeaders(HttpRequestMessage req, AiProviderProfile profile, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        if (profile.Kind == AiProviderKind.OpenRouter)
        {
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://vision2026.local");
            req.Headers.TryAddWithoutValidation("X-Title", "Vision2026 AI Assistant");
        }

        if (!string.IsNullOrWhiteSpace(profile.ExtraHeadersJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(profile.ExtraHeadersJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            req.Headers.TryAddWithoutValidation(prop.Name, prop.Value.GetString());
                        }
                    }
                }
            }
            catch { }
        }
    }

    private static string BuildChatCompletionsUrl(string baseUrl)
    {
        var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return b;
        return $"{b}/chat/completions";
    }

    private static string BuildModelsUrl(string baseUrl)
    {
        var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            b = b[..^"/chat/completions".Length];
        return $"{b}/models";
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";
}
