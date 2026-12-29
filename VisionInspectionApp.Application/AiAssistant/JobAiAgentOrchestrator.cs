using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

public sealed record AiAgentStepEvent(AiToolCallRequest Request, AiToolExecutionResult? Result);

/// <summary>
/// Điều phối vòng lặp Agentic Tool-Calling nhiều bước giữa LLM Provider và Vision2026 Job Automation Bridge.
/// </summary>
public sealed class JobAiAgentOrchestrator
{
    private readonly IJobAutomationBridge _bridge;
    private readonly AiLlmClientFactory _clientFactory;

    public event Action<AiToolCallRequest>? ToolCallStarted;
    public event Action<AiToolCallRequest, AiToolExecutionResult>? ToolCallCompleted;

    public JobAiAgentOrchestrator(IJobAutomationBridge bridge, AiLlmClientFactory? clientFactory = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _clientFactory = clientFactory ?? new AiLlmClientFactory();
    }

    public static string BuildDefaultSystemPrompt(string? extraInstruction = null)
    {
        var prompt = """
            Bạn là **Vision2026 AI Assistant**, kỹ sư tự động hóa thị giác máy công nghiệp tích hợp trực tiếp trong phần mềm Vision2026.
            Nhiệm vụ của bạn là biên tập, cấu hình, dạy mẫu (template), chạy thử và tinh chỉnh **Job kiểm tra thị giác** cho tới khi Job đầy đủ tính năng theo yêu cầu và chạy được (`run_job` PASS hoặc phản ánh đúng lỗi thực tế trên ảnh).

            ### Quy trình làm việc chuẩn (bắt buộc tuân thủ):
            1. **Quan sát trạng thái & ảnh nguồn trước tiên**:
               - Gọi `get_job_state` để nắm cấu trúc Tool Graph hiện tại.
               - Gọi `analyze_image_features` (và `get_source_image` nếu provider hỗ trợ vision) để đọc chính xác kích thước ảnh gốc, độ sáng, ngưỡng Otsu, tọa độ pixel các vật thể/blob/circle/line/code.
            2. **Định vị Origin nếu Job có node `Origin`**:
               - Trước khi chạy `run_job`, node `Origin` phải có `SearchRoi`, `TemplateRoi` hợp lệ và phải được dạy mẫu bằng `teach_template`.
               - Nếu người dùng không yêu cầu dùng `Origin`, có thể giữ/dạy `Origin` ở vùng đặc trưng cố định hoặc nối thẳng tool vào nguồn ảnh / `Preprocess`.
            3. **Tra cứu schema trước khi cấu hình tool mới**:
               - Gọi `get_tool_schema` cho từng `toolType` trước khi truyền `configPatch`/`patch` để dùng đúng tên trường và enum.
            4. **Xây dựng Graph đầy đủ & nối dây đúng cổng**:
               - Gọi `add_node` + `connect_nodes` (hoặc `connectFrom` trong `add_node`).
               - Với `ObjectCounting`, `SurfaceCompare`, `ContourCompare`, `Point` (chế độ TemplateMatch), bắt buộc gọi `teach_template` sau khi đặt `TemplateRoi`.
            5. **Sắp xếp & kiểm chứng thực tế**:
               - Gọi `auto_layout_graph` để Canvas gọn gàng.
               - Bắt buộc gọi `run_job` để kiểm tra thực tế. Nếu lỗi hoặc kết quả chưa đạt yêu cầu, hãy phân tích dữ liệu trả về, điều chỉnh thông số (`update_node_config` / `teach_template`) và chạy lại `run_job`.
            6. **Báo cáo ngắn gọn bằng tiếng Việt**:
               - Nêu rõ các tool đã thêm/sửa, thông số chính đã chọn (ROI, ngưỡng, spec), và kết quả chạy thử cuối cùng (`PASS`/`NG`, số liệu đo, thời gian xử lý).

            ### Quy tắc an toàn:
            - Không bao giờ bịa kết quả kiểm tra; luôn dựa vào dữ liệu trả về từ `run_job` và `analyze_image_features`.
            - Chỉ gọi `save_job` khi người dùng yêu cầu lưu hoặc đã có đường dẫn file rõ ràng.
            - Tọa độ ROI luôn tính theo pixel của ảnh gốc (`width × height`).
            """;

        if (!string.IsNullOrWhiteSpace(extraInstruction))
        {
            prompt += "\n\n### Chỉ dẫn bổ sung của người dùng:\n" + extraInstruction.Trim();
        }

        return prompt;
    }

    public async Task<string> RunTurnAsync(
        AiProviderProfile profile,
        string apiKey,
        AiAssistantSettings settings,
        IList<AiLlmMessage> conversation,
        string userMessage,
        bool attachSourceImage,
        CancellationToken ct = default)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        if (settings == null) throw new ArgumentNullException(nameof(settings));

        bool effectiveVision = profile.SupportsVision && profile.Kind != AiProviderKind.DeepSeek;
        int turnCheckpoint = conversation.Count;

        if (!conversation.Any(m => m.Role == AiChatRole.System))
        {
            conversation.Insert(0, new AiLlmMessage
            {
                Role = AiChatRole.System,
                Text = BuildDefaultSystemPrompt(settings.SystemPromptExtra)
            });
            turnCheckpoint = conversation.Count;
        }

        string? initialImgBase64 = null;
        string initialMime = "image/jpeg";
        if (attachSourceImage && effectiveVision)
        {
            try
            {
                using var imgArgs = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    overlayGrid = true,
                    includeCurrentOverlays = true,
                    maxDimension = settings.MaxImageDimensionPx
                }));
                var imgRes = await _bridge.ExecuteToolAsync("get_source_image", imgArgs.RootElement, ct).ConfigureAwait(false);
                if (imgRes.Success && !string.IsNullOrWhiteSpace(imgRes.ImageBase64))
                {
                    initialImgBase64 = imgRes.ImageBase64;
                    initialMime = imgRes.ImageMimeType;
                }
            }
            catch { }
        }

        conversation.Add(new AiLlmMessage
        {
            Role = AiChatRole.User,
            Text = userMessage,
            ImageBase64 = initialImgBase64,
            ImageMimeType = initialImgBase64 != null ? initialMime : null
        });

        var client = _clientFactory.GetClient(profile.Kind);
        int maxIterations = Math.Clamp(settings.MaxToolIterations, 1, 50);

        try
        {
            for (int iter = 0; iter < maxIterations; iter++)
            {
                ct.ThrowIfCancellationRequested();

                var response = await client.CompleteAsync(
                    profile,
                    apiKey,
                    conversation.ToList(),
                    AiToolCatalog.All,
                    settings.Temperature,
                    ct).ConfigureAwait(false);

                if (response.ToolCalls.Count == 0)
                {
                    var finalReply = string.IsNullOrWhiteSpace(response.Text)
                        ? "(AI không trả về nội dung văn bản.)"
                        : response.Text.Trim();

                    conversation.Add(new AiLlmMessage
                    {
                        Role = AiChatRole.Assistant,
                        Text = finalReply,
                        ReasoningContent = response.ReasoningContent
                    });

                    return finalReply;
                }

                conversation.Add(new AiLlmMessage
                {
                    Role = AiChatRole.Assistant,
                    Text = response.Text ?? string.Empty,
                    ToolCalls = response.ToolCalls.ToList(),
                    ReasoningContent = response.ReasoningContent
                });

                // OpenAI-compatible APIs (DeepSeek, OpenAI, OpenRouter, Ollama...) bắt buộc TẤT CẢ tin `role: "tool"`
                // phải đứng LIỀN KỀ ngay sau tin `assistant.tool_calls` — KHÔNG được chèn tin `user` chứa ảnh xen giữa.
                var pendingFollowUpImages = new List<AiLlmMessage>();

                foreach (var call in response.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    ToolCallStarted?.Invoke(call);

                    AiToolExecutionResult execResult;
                    try
                    {
                        var argsJson = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
                        using var doc = JsonDocument.Parse(argsJson);
                        execResult = await _bridge.ExecuteToolAsync(call.Name, doc.RootElement, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        execResult = AiToolExecutionResult.Fail(call.Name, $"Lỗi thực thi tool '{call.Name}': {ex.Message}");
                    }

                    ToolCallCompleted?.Invoke(call, execResult);

                    bool hasImage = !string.IsNullOrWhiteSpace(execResult.ImageBase64);
                    bool attachImgInline = hasImage && effectiveVision &&
                                           (profile.Kind == AiProviderKind.GoogleGemini || profile.Kind == AiProviderKind.Anthropic);
                    bool deferImgAsUserMsg = hasImage && effectiveVision && !attachImgInline;

                    var toolPayload = JsonSerializer.Serialize(new
                    {
                        success = execResult.Success,
                        summary = execResult.Summary,
                        error = execResult.Error,
                        visionNote = (hasImage && !effectiveVision)
                            ? "Provider/model hiện tại là text-only (không nhận ảnh trực tiếp). Hãy dựa vào kết quả analyze_image_features và kích thước ảnh gốc để chọn ROI."
                            : null,
                        data = TryParseRawJson(execResult.DataJson)
                    });

                    conversation.Add(new AiLlmMessage
                    {
                        Role = AiChatRole.Tool,
                        ToolCallId = call.Id,
                        ToolName = call.Name,
                        Text = toolPayload,
                        ImageBase64 = attachImgInline ? execResult.ImageBase64 : null,
                        ImageMimeType = attachImgInline ? execResult.ImageMimeType : null
                    });

                    if (deferImgAsUserMsg)
                    {
                        pendingFollowUpImages.Add(new AiLlmMessage
                        {
                            Role = AiChatRole.User,
                            Text = $"[Ảnh trả về từ tool `{call.Name}`: {execResult.ImageWidth}x{execResult.ImageHeight}px]",
                            ImageBase64 = execResult.ImageBase64,
                            ImageMimeType = execResult.ImageMimeType
                        });
                    }
                }

                // Chỉ thêm tin nhắn user chứa ảnh SAU KHI đã trả đủ mọi tool_call_id của lượt này.
                foreach (var imgMsg in pendingFollowUpImages)
                {
                    conversation.Add(imgMsg);
                }
            }

            var stopMsg = $"Đã đạt giới hạn tối đa {maxIterations} bước tự động (MaxToolIterations). Hãy gửi yêu cầu tiếp theo nếu muốn AI tiếp tục tinh chỉnh.";
            conversation.Add(new AiLlmMessage { Role = AiChatRole.Assistant, Text = stopMsg });
            return stopMsg;
        }
        catch
        {
            // Rollback để không bao giờ để sót assistant.tool_calls thiếu tool response làm hỏng các lượt chat tiếp theo.
            while (conversation.Count > turnCheckpoint)
            {
                conversation.RemoveAt(conversation.Count - 1);
            }
            throw;
        }
    }

    private static object? TryParseRawJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch
        {
            return json;
        }
    }
}
