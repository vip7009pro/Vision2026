using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application.AiAssistant;

namespace VisionInspectionApp.UI.Services.AiAssistant;

public sealed record McpActivityEntry(DateTime Timestamp, string Channel, string ToolName, bool Success, string Summary);

/// <summary>
/// Local loopback HTTP + Streamable HTTP MCP Server (`http://127.0.0.1:{Port}/`).
/// Phục vụ đồng thời:
///  - GET  /api/v1/health | /mcp/health
///  - GET  /api/v1/tools
///  - POST /api/v1/tools/call
///  - GET  /api/v1/resources?uri=...
///  - POST /mcp  (chuẩn Streamable HTTP MCP JSON-RPC 2.0)
/// </summary>
public sealed class VisionAiBridgeServer : IDisposable
{
    private readonly IJobAutomationBridge _bridge;
    private readonly McpProtocolHandler _mcpHandler;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private bool _requireAuth;
    private string? _authToken;

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public event Action<McpActivityEntry>? ActivityLogged;
    public event Action<bool>? RunningStateChanged;

    public VisionAiBridgeServer(IJobAutomationBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _mcpHandler = new McpProtocolHandler(bridge);
        _mcpHandler.ToolInvoked += (name, ok, summary) =>
            ActivityLogged?.Invoke(new McpActivityEntry(DateTime.Now, "MCP", name, ok, summary));
    }

    public void Start(int port, bool requireAuth = false, string? authToken = null)
    {
        Stop();

        Port = port is >= 1024 and <= 65535 ? port : 47891;
        _requireAuth = requireAuth;
        _authToken = authToken;

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        listener.Start();

        _listener = listener;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        RunningStateChanged?.Invoke(true);
    }

    public void Stop()
    {
        var cts = _cts;
        var listener = _listener;
        _cts = null;
        _listener = null;

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        try { cts?.Dispose(); } catch { }
        _acceptLoop = null;
        RunningStateChanged?.Invoke(false);
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Cache-Control"] = "no-store";

        try
        {
            var path = req.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;
            if (string.IsNullOrEmpty(path)) path = "/";

            // Health check cho phép kiểm tra trạng thái không cần token
            if (req.HttpMethod == "GET" && (path == "/api/v1/health" || path == "/mcp/health"))
            {
                await WriteJsonAsync(res, 200, JsonSerializer.Serialize(_bridge.GetHealthSnapshot())).ConfigureAwait(false);
                return;
            }

            if (_requireAuth && !string.IsNullOrWhiteSpace(_authToken))
            {
                var authHeader = req.Headers["Authorization"] ?? string.Empty;
                var expected = $"Bearer {_authToken.Trim()}";
                if (!string.Equals(authHeader.Trim(), expected, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(res, 401, JsonSerializer.Serialize(new { error = "Unauthorized: invalid or missing Bearer token." })).ConfigureAwait(false);
                    return;
                }
            }

            if (req.HttpMethod == "GET" && path == "/api/v1/tools")
            {
                await WriteJsonAsync(res, 200, JsonSerializer.Serialize(new { tools = AiToolCatalog.All })).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/v1/resources")
            {
                var uri = req.QueryString["uri"] ?? "vision2026://job/current";
                var (mime, content) = await _bridge.ReadResourceAsync(uri, ct).ConfigureAwait(false);
                await WriteRawAsync(res, 200, mime, content).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/v1/tools/call")
            {
                var body = await ReadBodyAsync(req).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var name = doc.RootElement.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                using var empty = JsonDocument.Parse("{}");
                var argsEl = doc.RootElement.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                    ? aEl
                    : empty.RootElement;

                var toolRes = await _bridge.ExecuteToolAsync(name, argsEl, ct).ConfigureAwait(false);
                ActivityLogged?.Invoke(new McpActivityEntry(DateTime.Now, "REST", name, toolRes.Success, toolRes.Summary));
                await WriteJsonAsync(res, 200, JsonSerializer.Serialize(toolRes)).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/mcp")
            {
                var body = await ReadBodyAsync(req).ConfigureAwait(false);
                var responseJson = await _mcpHandler.HandleRequestAsync(body, ct).ConfigureAwait(false);
                if (responseJson == null)
                {
                    res.StatusCode = 202;
                    res.Close();
                    return;
                }
                await WriteJsonAsync(res, 200, responseJson).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(res, 404, JsonSerializer.Serialize(new { error = $"Not found: {req.HttpMethod} {path}" })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(res, 500, JsonSerializer.Serialize(new { error = ex.Message })).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        return await sr.ReadToEndAsync().ConfigureAwait(false);
    }

    private static Task WriteJsonAsync(HttpListenerResponse res, int statusCode, string json) =>
        WriteRawAsync(res, statusCode, "application/json; charset=utf-8", json);

    private static async Task WriteRawAsync(HttpListenerResponse res, int statusCode, string contentType, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        res.StatusCode = statusCode;
        res.ContentType = contentType;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        res.Close();
    }

    public void Dispose()
    {
        Stop();
    }
}
