using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Xử lý giao thức chuẩn Model Context Protocol (MCP) JSON-RPC 2.0:
/// initialize, notifications/initialized, ping, tools/list, tools/call, resources/list, resources/read.
/// </summary>
public sealed class McpProtocolHandler
{
    public const string DefaultProtocolVersion = "2024-11-05";
    public const string ServerName = "vision2026-mcp";
    public const string ServerVersion = "1.0.0";

    private readonly IJobAutomationBridge _bridge;

    public event Action<string, bool, string>? ToolInvoked;

    public McpProtocolHandler(IJobAutomationBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <summary>
    /// Xử lý một bản tin JSON-RPC 2.0. Trả về null nếu bản tin là notification (không có id).
    /// </summary>
    public async Task<string?> HandleRequestAsync(string requestJson, CancellationToken ct = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(requestJson);
        }
        catch (Exception ex)
        {
            return BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return BuildErrorResponse(null, -32600, "Invalid Request");

            JsonNode? idNode = null;
            bool hasId = root.TryGetProperty("id", out var idEl);
            if (hasId && idEl.ValueKind != JsonValueKind.Null)
            {
                idNode = JsonNode.Parse(idEl.GetRawText());
            }

            if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
                return hasId ? BuildErrorResponse(idNode, -32600, "Missing method") : null;

            var method = methodEl.GetString() ?? string.Empty;
            var hasParams = root.TryGetProperty("params", out var paramsEl);

            if (method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                    {
                        var clientVersion = DefaultProtocolVersion;
                        if (hasParams && paramsEl.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                        {
                            var cv = pv.GetString();
                            if (cv is "2024-11-05" or "2025-03-26" or "2025-06-18")
                                clientVersion = cv;
                        }

                        var result = new JsonObject
                        {
                            ["protocolVersion"] = clientVersion,
                            ["capabilities"] = new JsonObject
                            {
                                ["tools"] = new JsonObject { ["listChanged"] = false },
                                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false }
                            },
                            ["serverInfo"] = new JsonObject
                            {
                                ["name"] = ServerName,
                                ["version"] = ServerVersion
                            },
                            ["instructions"] = "Điều khiển trực tiếp ứng dụng Vision2026 đang mở. Quy trình gợi ý: get_job_state -> get_source_image / analyze_image_features -> get_tool_schema -> add_node / update_node_config / teach_template -> auto_layout_graph -> run_job."
                        };
                        return BuildResultResponse(idNode, result);
                    }

                    case "ping":
                        return BuildResultResponse(idNode, new JsonObject());

                    case "tools/list":
                    {
                        var toolsArr = new JsonArray();
                        foreach (var t in AiToolCatalog.All)
                        {
                            toolsArr.Add(new JsonObject
                            {
                                ["name"] = t.Name,
                                ["description"] = t.Description,
                                ["inputSchema"] = JsonNode.Parse(string.IsNullOrWhiteSpace(t.InputSchemaJson) ? "{}" : t.InputSchemaJson)
                            });
                        }
                        return BuildResultResponse(idNode, new JsonObject { ["tools"] = toolsArr });
                    }

                    case "tools/call":
                    {
                        if (!hasParams || !paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                            return BuildErrorResponse(idNode, -32602, "tools/call requires params.name");

                        var toolName = nameEl.GetString() ?? string.Empty;
                        using var emptyArgsDoc = JsonDocument.Parse("{}");
                        var argsEl = paramsEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                            ? aEl
                            : emptyArgsDoc.RootElement;

                        var res = await _bridge.ExecuteToolAsync(toolName, argsEl, ct).ConfigureAwait(false);
                        ToolInvoked?.Invoke(toolName, res.Success, res.Summary);

                        var content = new JsonArray();
                        var textObj = new JsonObject
                        {
                            ["success"] = res.Success,
                            ["summary"] = res.Summary
                        };
                        if (!string.IsNullOrWhiteSpace(res.Error))
                            textObj["error"] = res.Error;
                        if (!string.IsNullOrWhiteSpace(res.DataJson) && res.DataJson != "{}")
                        {
                            try { textObj["data"] = JsonNode.Parse(res.DataJson); }
                            catch { textObj["data"] = res.DataJson; }
                        }

                        content.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = textObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                        });

                        if (!string.IsNullOrWhiteSpace(res.ImageBase64))
                        {
                            content.Add(new JsonObject
                            {
                                ["type"] = "image",
                                ["data"] = res.ImageBase64,
                                ["mimeType"] = res.ImageMimeType ?? "image/jpeg"
                            });
                        }

                        return BuildResultResponse(idNode, new JsonObject
                        {
                            ["content"] = content,
                            ["isError"] = !res.Success
                        });
                    }

                    case "resources/list":
                    {
                        var resources = new JsonArray
                        {
                            new JsonObject
                            {
                                ["uri"] = "vision2026://job/current",
                                ["name"] = "Current Job State",
                                ["description"] = "Trạng thái cấu trúc Job và Tool Graph đang mở trong Vision2026.",
                                ["mimeType"] = "application/json"
                            },
                            new JsonObject
                            {
                                ["uri"] = "vision2026://tools/catalog",
                                ["name"] = "Vision Tools Catalog",
                                ["description"] = "Danh sách toàn bộ các Vision Tool được Vision2026 hỗ trợ.",
                                ["mimeType"] = "application/json"
                            },
                            new JsonObject
                            {
                                ["uri"] = "vision2026://job/last-result",
                                ["name"] = "Last Inspection Result",
                                ["description"] = "Kết quả chạy thử kiểm tra gần nhất của Job hiện tại.",
                                ["mimeType"] = "application/json"
                            }
                        };
                        return BuildResultResponse(idNode, new JsonObject { ["resources"] = resources });
                    }

                    case "resources/read":
                    {
                        if (!hasParams || !paramsEl.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
                            return BuildErrorResponse(idNode, -32602, "resources/read requires params.uri");

                        var uri = uriEl.GetString() ?? string.Empty;
                        var (mimeType, text) = await _bridge.ReadResourceAsync(uri, ct).ConfigureAwait(false);
                        return BuildResultResponse(idNode, new JsonObject
                        {
                            ["contents"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["uri"] = uri,
                                    ["mimeType"] = mimeType,
                                    ["text"] = text
                                }
                            }
                        });
                    }

                    default:
                        return hasId ? BuildErrorResponse(idNode, -32601, $"Method not found: {method}") : null;
                }
            }
            catch (Exception ex)
            {
                return hasId ? BuildErrorResponse(idNode, -32603, ex.Message) : null;
            }
        }
    }

    private static string BuildResultResponse(JsonNode? id, JsonNode result) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        }.ToJsonString();

    private static string BuildErrorResponse(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        }.ToJsonString();
}
