using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Application.AiAssistant;
using VisionInspectionApp.Models.AiAssistant;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Services.AiAssistant;

/// <summary>
/// Cầu nối thực thi 20 công cụ biên tập Job trực tiếp trên ToolEditorViewModel.
/// Tự động marshal về WPF Dispatcher khi chạy trong ứng dụng thật và chạy trực tiếp khi chạy headless test.
/// </summary>
public sealed partial class ToolEditorJobAutomationBridge : IJobAutomationBridge
{
    private readonly ToolEditorViewModel _vm;
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    public ToolEditorJobAutomationBridge(ToolEditorViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
    }

    public object GetHealthSnapshot()
    {
        return new
        {
            ok = true,
            service = "Vision2026 AI Bridge",
            version = McpProtocolHandler.ServerVersion,
            jobFilePath = _vm.CurrentJobFilePath,
            productCode = _vm.ProductCode,
            nodeCount = _vm.Nodes.Count,
            edgeCount = _vm.Edges.Count,
            isRunningContinuous = _vm.IsRunningContinuous,
            toolCount = AiToolCatalog.All.Count
        };
    }

    public async Task<AiToolExecutionResult> ExecuteToolAsync(string toolName, JsonElement arguments, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return AiToolExecutionResult.Fail(string.Empty, "Thiếu tên công cụ.");

        await _executionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunOnUiOrInlineAsync(() => DispatchToolAsync(toolName.Trim(), arguments, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AiToolExecutionResult.Fail(toolName, ex.Message);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    public async Task<(string MimeType, string Content)> ReadResourceAsync(string uri, CancellationToken ct = default)
    {
        await _executionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunOnUiOrInlineAsync(() =>
            {
                return uri.ToLowerInvariant() switch
                {
                    "vision2026://job/current" => ("application/json", BuildJobStateJson()),
                    "vision2026://tools/catalog" => ("application/json", BuildAvailableToolsJson(null)),
                    "vision2026://job/last-result" => ("application/json", BuildLastRunJson(includeDetails: true)),
                    _ => ("text/plain", $"Unknown resource URI: {uri}")
                };
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    private Task<AiToolExecutionResult> DispatchToolAsync(string toolName, JsonElement args, CancellationToken ct) =>
        toolName.ToLowerInvariant() switch
        {
            "get_job_state" => Task.FromResult(ExecuteGetJobState()),
            "list_available_tools" => Task.FromResult(ExecuteListAvailableTools(args)),
            "get_tool_schema" => Task.FromResult(ExecuteGetToolSchema(args)),
            "get_node_config" => Task.FromResult(ExecuteGetNodeConfig(args)),
            "get_source_image" => Task.FromResult(ExecuteGetSourceImage(args)),
            "analyze_image_features" => Task.FromResult(ExecuteAnalyzeImageFeatures(args)),
            "new_job" => Task.FromResult(ExecuteNewJob(args)),
            "configure_image_source" => Task.FromResult(ExecuteConfigureImageSource(args)),
            "add_node" => Task.FromResult(ExecuteAddNode(args)),
            "update_node_config" => Task.FromResult(ExecuteUpdateNodeConfig(args)),
            "remove_node" => Task.FromResult(ExecuteRemoveNode(args)),
            "connect_nodes" => Task.FromResult(ExecuteConnectNodes(args)),
            "disconnect_nodes" => Task.FromResult(ExecuteDisconnectNodes(args)),
            "teach_template" => Task.FromResult(ExecuteTeachTemplate(args)),
            "auto_layout_graph" => Task.FromResult(ExecuteAutoLayoutGraph(args)),
            "run_job" => ExecuteRunJobAsync(args, ct),
            "set_job_settings" => Task.FromResult(ExecuteSetJobSettings(args)),
            "save_job" => Task.FromResult(ExecuteSaveJob(args)),
            "open_job" => Task.FromResult(ExecuteOpenJob(args)),
            "select_node" => Task.FromResult(ExecuteSelectNode(args)),
            _ => Task.FromResult(AiToolExecutionResult.Fail(toolName, $"Không hỗ trợ công cụ '{toolName}'."))
        };

    private static async Task<T> RunOnUiOrInlineAsync<T>(Func<T> func, CancellationToken ct)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
        {
            return await dispatcher.InvokeAsync(func, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
        }
        return func();
    }

    private static async Task<T> RunOnUiOrInlineAsync<T>(Func<Task<T>> func, CancellationToken ct)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
        {
            var innerTask = await dispatcher.InvokeAsync(func, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
            return await innerTask.ConfigureAwait(false);
        }
        return await func().ConfigureAwait(false);
    }

    private static string? GetStringArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? GetIntArg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number) return (int)Math.Round(el.GetDouble());
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var i)) return i;
        return null;
    }

    private static double? GetDoubleArg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number) return el.GetDouble();
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static bool? GetBoolArg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var b)) return b;
        return null;
    }
}
