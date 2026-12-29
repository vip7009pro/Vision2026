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
/// Client gọi trực tiếp Google Gemini REST API (`generateContent` + `functionDeclarations` + inline image).
/// </summary>
public sealed class GeminiLlmClient : IAiLlmClient
{
    private readonly HttpClient _http;

    public GeminiLlmClient(HttpMessageHandler? handler = null)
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
        var baseUrl = (profile.BaseUrl ?? "https://generativelanguage.googleapis.com/v1beta").Trim().TrimEnd('/');
        var model = profile.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? profile.Model["models/".Length..]
            : profile.Model;
        var url = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var bodyObj = BuildRequestBody(profile, messages, tools, temperature);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyObj.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"[Google Gemini] HTTP {(int)res.StatusCode}: {Truncate(body, 600)}");
        }

        return ParseResponse(body, model);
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

            return (true, $"Kết nối thành công tới Google Gemini ({reply.RawModel ?? profile.Model}): \"{Truncate(reply.Text.Trim(), 80)}\"");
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
            var baseUrl = (profile.BaseUrl ?? "https://generativelanguage.googleapis.com/v1beta").Trim().TrimEnd('/');
            var url = $"{baseUrl}/models?key={Uri.EscapeDataString(apiKey.Trim())}";
            using var res = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return fallback;

            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in arr.EnumerateArray())
                {
                    bool supportsGen = false;
                    if (m.TryGetProperty("supportedGenerationMethods", out var methods) && methods.ValueKind == JsonValueKind.Array)
                    {
                        supportsGen = methods.EnumerateArray().Any(x => x.GetString() == "generateContent");
                    }
                    if (!supportsGen) continue;

                    var name = m.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        list.Add(name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name["models/".Length..] : name);
                    }
                }
            }
            if (list.Count > 0) return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
        var systemParts = new List<string>();
        var contents = new JsonArray();

        foreach (var m in messages)
        {
            switch (m.Role)
            {
                case AiChatRole.System:
                    if (!string.IsNullOrWhiteSpace(m.Text)) systemParts.Add(m.Text);
                    break;

                case AiChatRole.User:
                {
                    var parts = new JsonArray();
                    if (!string.IsNullOrEmpty(m.Text))
                        parts.Add(new JsonObject { ["text"] = m.Text });
                    if (!string.IsNullOrWhiteSpace(m.ImageBase64) && profile.SupportsVision)
                    {
                        parts.Add(new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = m.ImageMimeType ?? "image/jpeg",
                                ["data"] = m.ImageBase64
                            }
                        });
                    }
                    contents.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
                    break;
                }

                case AiChatRole.Assistant:
                {
                    var parts = new JsonArray();
                    if (!string.IsNullOrEmpty(m.Text))
                        parts.Add(new JsonObject { ["text"] = m.Text });

                    foreach (var tc in m.ToolCalls)
                    {
                        var argsNode = TryParseJsonObject(tc.ArgumentsJson);
                        parts.Add(new JsonObject
                        {
                            ["functionCall"] = new JsonObject
                            {
                                ["name"] = tc.Name,
                                ["args"] = argsNode
                            }
                        });
                    }
                    if (parts.Count > 0)
                        contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                    break;
                }

                case AiChatRole.Tool:
                {
                    var respObj = new JsonObject { ["result"] = TryParseAnyJsonOrString(m.Text) };
                    JsonArray targetParts;
                    if (contents.Count > 0 &&
                        contents[^1] is JsonObject prevObj &&
                        prevObj["role"]?.GetValue<string>() == "user" &&
                        prevObj["parts"] is JsonArray prevParts &&
                        prevParts.Any(p => p is JsonObject po && po.ContainsKey("functionResponse")))
                    {
                        targetParts = prevParts;
                    }
                    else
                    {
                        targetParts = new JsonArray();
                        contents.Add(new JsonObject { ["role"] = "user", ["parts"] = targetParts });
                    }

                    targetParts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = m.ToolName ?? "tool",
                            ["response"] = respObj
                        }
                    });
                    if (!string.IsNullOrWhiteSpace(m.ImageBase64) && profile.SupportsVision)
                    {
                        targetParts.Add(new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = m.ImageMimeType ?? "image/jpeg",
                                ["data"] = m.ImageBase64
                            }
                        });
                    }
                    break;
                }
            }
        }

        var root = new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = temperature
            }
        };

        if (systemParts.Count > 0)
        {
            root["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = string.Join("\n\n", systemParts) }
                }
            };
        }

        if (tools.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var t in tools)
            {
                var schemaNode = JsonNode.Parse(string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{}" : t.InputSchemaJson);
                if (schemaNode != null) SanitizeSchemaForGemini(schemaNode);
                decls.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = schemaNode
                });
            }
            root["tools"] = new JsonArray
            {
                new JsonObject { ["functionDeclarations"] = decls }
            };
        }

        return root;
    }

    public static AiLlmResponse ParseResponse(string body, string fallbackModel)
    {
        using var doc = JsonDocument.Parse(body);
        var resp = new AiLlmResponse { RawModel = fallbackModel };
        var root = doc.RootElement;

        if (root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("promptTokenCount", out var pt) && pt.TryGetInt32(out var pti)) resp.InputTokens = pti;
            if (usage.TryGetProperty("candidatesTokenCount", out var ct) && ct.TryGetInt32(out var cti)) resp.OutputTokens = cti;
        }

        if (root.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
        {
            var first = cands[0];
            if (first.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String)
                resp.FinishReason = fr.GetString();

            if (first.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                var textParts = new List<string>();
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    {
                        textParts.Add(txt.GetString() ?? string.Empty);
                    }
                    else if (p.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                    {
                        var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var args = fc.TryGetProperty("args", out var aEl) ? aEl.GetRawText() : "{}";
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            resp.ToolCalls.Add(new AiToolCallRequest
                            {
                                Id = $"call_{Guid.NewGuid():N}"[..16],
                                Name = name,
                                ArgumentsJson = args
                            });
                        }
                    }
                }
                resp.Text = string.Join("\n", textParts);
            }
        }

        return resp;
    }

    private static void SanitizeSchemaForGemini(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("$schema");
            obj.Remove("additionalProperties");
            foreach (var kv in obj.ToList())
            {
                if (kv.Value != null) SanitizeSchemaForGemini(kv.Value);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item != null) SanitizeSchemaForGemini(item);
            }
        }
    }

    private static JsonObject TryParseJsonObject(string? json)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonObject obj)
                return obj;
        }
        catch { }
        return new JsonObject();
    }

    private static JsonNode TryParseAnyJsonOrString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return JsonValue.Create("")!;
        try
        {
            var parsed = JsonNode.Parse(text);
            if (parsed != null) return parsed;
        }
        catch { }
        return JsonValue.Create(text)!;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";
}
