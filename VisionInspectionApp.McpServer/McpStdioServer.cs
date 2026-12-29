using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.McpServer;

/// <summary>
/// MCP JSON-RPC 2.0 server qua stdio (chỉ ghi JSON-RPC ra stdout; mọi log đều ghi ra stderr).
/// Hỗ trợ cả framing NDJSON (dòng JSON kết thúc \n) lẫn Content-Length header framing.
/// Ủy quyền tools/list, tools/call, resources/list, resources/read sang endpoint POST /mcp của app Vision2026.
/// </summary>
public sealed class McpStdioServer
{
    private const string ServerName = "vision2026-mcp";
    private const string ServerVersion = "1.0.0";
    private const string DefaultProtocolVersion = "2024-11-05";

    private readonly string _mcpEndpoint;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public McpStdioServer(string bridgeUrl, string? authToken = null)
    {
        var trimmed = (bridgeUrl ?? "http://127.0.0.1:47891").Trim().TrimEnd('/');
        _mcpEndpoint = trimmed.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ? trimmed : $"{trimmed}/mcp";

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        if (!string.IsNullOrWhiteSpace(authToken))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken.Trim());
        }
    }

    public async Task RunAsync(Stream input, Stream output, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);

        while (!ct.IsCancellationRequested)
        {
            var (messageJson, usedContentLength) = await ReadMessageAsync(reader, ct).ConfigureAwait(false);
            if (messageJson == null) break;
            if (string.IsNullOrWhiteSpace(messageJson)) continue;

            string? responseJson = await ProcessRequestAsync(messageJson, ct).ConfigureAwait(false);
            if (responseJson != null)
            {
                await WriteMessageAsync(output, responseJson, usedContentLength, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<string?> ProcessRequestAsync(string requestJson, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(requestJson);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[vision2026-mcp] Parse error: {ex.Message}");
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
                idNode = JsonNode.Parse(idEl.GetRawText());

            var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? string.Empty
                : string.Empty;

            if (method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                return null;

            // Xử lý initialize & ping cục bộ ngay cả khi app Vision2026 chưa khởi động
            if (method == "initialize")
            {
                var proto = DefaultProtocolVersion;
                if (root.TryGetProperty("params", out var pEl) && pEl.TryGetProperty("protocolVersion", out var pvEl) && pvEl.ValueKind == JsonValueKind.String)
                {
                    var cv = pvEl.GetString();
                    if (cv is "2024-11-05" or "2025-03-26" or "2025-06-18")
                        proto = cv;
                }

                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode,
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = proto,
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
                        ["instructions"] = "Điều khiển trực tiếp ứng dụng Vision2026 qua local MCP Bridge. Hãy mở Vision2026 trước khi gọi tools/call."
                    }
                }.ToJsonString();
            }

            if (method == "ping")
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode,
                    ["result"] = new JsonObject()
                }.ToJsonString();
            }

            // Proxy tất cả method còn lại sang app Vision2026 HTTP /mcp
            try
            {
                using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_mcpEndpoint, content, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    var msg = $"Vision2026 Bridge HTTP {(int)resp.StatusCode} ({_mcpEndpoint}): {body}";
                    Console.Error.WriteLine($"[vision2026-mcp] {msg}");
                    if (!hasId) return null;
                    if (method == "tools/call") return BuildToolErrorResult(idNode, msg);
                    return BuildErrorResponse(idNode, -32000, msg);
                }

                return hasId ? body : null;
            }
            catch (Exception ex)
            {
                var errMsg = $"Không thể kết nối tới ứng dụng Vision2026 tại {_mcpEndpoint}. Hãy đảm bảo Vision2026 đang mở và MCP Server đã được bật trong AI Assistant -> Cài đặt. Chi tiết: {ex.Message}";
                Console.Error.WriteLine($"[vision2026-mcp] {errMsg}");
                if (!hasId) return null;
                if (method == "tools/call") return BuildToolErrorResult(idNode, errMsg);
                return BuildErrorResponse(idNode, -32000, errMsg);
            }
        }
    }

    private static async Task<(string? Json, bool UsedContentLength)> ReadMessageAsync(StreamReader reader, CancellationToken ct)
    {
        var firstLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (firstLine == null) return (null, false);

        while (firstLine.Length == 0)
        {
            firstLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (firstLine == null) return (null, false);
        }

        if (firstLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
        {
            int contentLength = int.Parse(firstLine["Content-Length:".Length..].Trim());
            string? headerLine;
            while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync(ct).ConfigureAwait(false)))
            {
                // skip other headers
            }

            var buffer = new char[contentLength];
            int totalRead = 0;
            while (totalRead < contentLength)
            {
                int n = await reader.ReadAsync(buffer.AsMemory(totalRead, contentLength - totalRead), ct).ConfigureAwait(false);
                if (n <= 0) break;
                totalRead += n;
            }
            return (new string(buffer, 0, totalRead), true);
        }

        return (firstLine, false);
    }

    private async Task WriteMessageAsync(Stream output, string json, bool useContentLength, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var payloadBytes = Encoding.UTF8.GetBytes(json);
            if (useContentLength)
            {
                var header = Encoding.ASCII.GetBytes($"Content-Length: {payloadBytes.Length}\r\n\r\n");
                await output.WriteAsync(header, ct).ConfigureAwait(false);
                await output.WriteAsync(payloadBytes, ct).ConfigureAwait(false);
            }
            else
            {
                await output.WriteAsync(payloadBytes, ct).ConfigureAwait(false);
                await output.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string BuildToolErrorResult(JsonNode? id, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject
            {
                ["isError"] = true,
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = message }
                }
            }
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
