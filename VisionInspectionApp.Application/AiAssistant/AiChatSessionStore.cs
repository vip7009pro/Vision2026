using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.AiAssistant;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Lưu trữ lịch sử chat AI Assistant theo từng phiên (mỗi phiên 1 tệp JSON độc lập).
/// Tự động lược bỏ ImageBase64 khi ghi đĩa và ghi nguyên tử (atomic .tmp -> Move) để không bao giờ hỏng file.
/// </summary>
public sealed class AiChatSessionStore
{
    private const string LastSessionFileName = "last_session.txt";
    private readonly string _directory;
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public AiChatSessionStore(string? customDirectory = null)
    {
        _directory = string.IsNullOrWhiteSpace(customDirectory)
            ? AppStoragePaths.AiChatSessionsDirectory
            : customDirectory;
    }

    public string DirectoryPath => _directory;

    public IReadOnlyList<AiChatSessionSummary> ListSessions()
    {
        lock (_lock)
        {
            var list = new List<AiChatSessionSummary>();
            if (!Directory.Exists(_directory)) return list;

            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file, Encoding.UTF8);
                    var session = JsonSerializer.Deserialize<AiChatSession>(json, JsonOptions);
                    if (session == null || string.IsNullOrWhiteSpace(session.Id)) continue;

                    list.Add(new AiChatSessionSummary
                    {
                        Id = session.Id,
                        Title = string.IsNullOrWhiteSpace(session.Title) ? "Phiên chat không tên" : session.Title,
                        ProductCode = session.ProductCode ?? string.Empty,
                        JobFilePath = session.JobFilePath,
                        ProviderId = session.ProviderId ?? string.Empty,
                        Model = session.Model ?? string.Empty,
                        MessageCount = session.DisplayMessages?.Count ?? 0,
                        CreatedAtUtc = session.CreatedAtUtc,
                        UpdatedAtUtc = session.UpdatedAtUtc
                    });
                }
                catch
                {
                    // Bỏ qua tệp lỗi để không chặn các phiên hợp lệ khác.
                }
            }

            return list.OrderByDescending(s => s.UpdatedAtUtc).ToList();
        }
    }

    public AiChatSession? LoadSession(string? sessionId)
    {
        var safeId = SanitizeSessionId(sessionId);
        if (safeId == null) return null;

        lock (_lock)
        {
            var path = GetSessionFilePath(safeId);
            if (!File.Exists(path)) return null;

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var session = JsonSerializer.Deserialize<AiChatSession>(json, JsonOptions);
                if (session == null) return null;

                session.DisplayMessages ??= new List<AiChatSessionMessage>();
                session.LlmConversation = SanitizeConversationForResume(session.LlmConversation ?? new List<AiLlmMessage>());
                return session;
            }
            catch
            {
                return null;
            }
        }
    }

    public void SaveSession(AiChatSession session)
    {
        if (session == null) throw new ArgumentNullException(nameof(session));

        var safeId = SanitizeSessionId(session.Id);
        if (safeId == null)
        {
            safeId = Guid.NewGuid().ToString("N");
            session.Id = safeId;
        }

        if (session.CreatedAtUtc == default) session.CreatedAtUtc = DateTime.UtcNow;
        session.UpdatedAtUtc = DateTime.UtcNow;

        // Clone nhẹ để lược bỏ ImageBase64 khỏi dữ liệu lưu trữ đĩa (tránh phình JSON & token khi mở lại).
        var cleanSession = new AiChatSession
        {
            Id = safeId,
            Title = string.IsNullOrWhiteSpace(session.Title) ? "Phiên chat mới" : session.Title.Trim(),
            ProductCode = session.ProductCode ?? string.Empty,
            JobFilePath = session.JobFilePath,
            ProviderId = session.ProviderId ?? string.Empty,
            Model = session.Model ?? string.Empty,
            CreatedAtUtc = session.CreatedAtUtc,
            UpdatedAtUtc = session.UpdatedAtUtc,
            DisplayMessages = session.DisplayMessages ?? new List<AiChatSessionMessage>(),
            LlmConversation = (session.LlmConversation ?? new List<AiLlmMessage>())
                .Select(m => new AiLlmMessage
                {
                    Role = m.Role,
                    Text = m.Text ?? string.Empty,
                    ImageBase64 = null,
                    ImageMimeType = null,
                    ToolCalls = m.ToolCalls?.Select(tc => new AiToolCallRequest
                    {
                        Id = tc.Id,
                        Name = tc.Name,
                        ArgumentsJson = tc.ArgumentsJson
                    }).ToList() ?? new List<AiToolCallRequest>(),
                    ToolCallId = m.ToolCallId,
                    ToolName = m.ToolName,
                    ReasoningContent = m.ReasoningContent
                })
                .ToList()
        };

        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            var targetPath = GetSessionFilePath(safeId);
            var tmpPath = targetPath + ".tmp";
            var json = JsonSerializer.Serialize(cleanSession, JsonOptions);
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
    }

    public bool DeleteSession(string? sessionId)
    {
        var safeId = SanitizeSessionId(sessionId);
        if (safeId == null) return false;

        lock (_lock)
        {
            bool deleted = false;
            var path = GetSessionFilePath(safeId);
            if (File.Exists(path))
            {
                File.Delete(path);
                deleted = true;
            }

            var lastPath = Path.Combine(_directory, LastSessionFileName);
            if (File.Exists(lastPath))
            {
                var currentLast = File.ReadAllText(lastPath, Encoding.UTF8).Trim();
                if (string.Equals(currentLast, safeId, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(lastPath); } catch { }
                }
            }

            return deleted;
        }
    }

    public string? GetLastActiveSessionId()
    {
        lock (_lock)
        {
            var lastPath = Path.Combine(_directory, LastSessionFileName);
            if (!File.Exists(lastPath)) return null;
            try
            {
                var raw = File.ReadAllText(lastPath, Encoding.UTF8).Trim();
                return SanitizeSessionId(raw);
            }
            catch
            {
                return null;
            }
        }
    }

    public void SetLastActiveSessionId(string? sessionId)
    {
        lock (_lock)
        {
            var lastPath = Path.Combine(_directory, LastSessionFileName);
            var safeId = SanitizeSessionId(sessionId);
            if (safeId == null)
            {
                if (File.Exists(lastPath))
                {
                    try { File.Delete(lastPath); } catch { }
                }
                return;
            }

            Directory.CreateDirectory(_directory);
            File.WriteAllText(lastPath, safeId, Encoding.UTF8);
        }
    }

    public static string BuildAutoTitle(string? firstUserPrompt)
    {
        if (string.IsNullOrWhiteSpace(firstUserPrompt)) return "Phiên chat mới";
        var firstLine = firstUserPrompt
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "Phiên chat mới";

        return firstLine.Length <= 60 ? firstLine : firstLine[..57].TrimEnd() + "...";
    }

    /// <summary>
    /// Đảm bảo lịch sử LLM nạp lại từ đĩa không chứa tin `assistant.tool_calls` mồ côi
    /// (thiếu các tin `role: tool` đáp ứng liền kề) tránh gây lỗi HTTP 400 khi ra lệnh tiếp.
    /// </summary>
    public static List<AiLlmMessage> SanitizeConversationForResume(List<AiLlmMessage> messages)
    {
        var result = new List<AiLlmMessage>(messages.Count);
        int i = 0;
        while (i < messages.Count)
        {
            var m = messages[i];
            if (m.Role == AiChatRole.Assistant && m.ToolCalls != null && m.ToolCalls.Count > 0)
            {
                var expectedIds = new HashSet<string>(
                    m.ToolCalls.Where(tc => !string.IsNullOrWhiteSpace(tc.Id)).Select(tc => tc.Id),
                    StringComparer.Ordinal);

                var followingTools = new List<AiLlmMessage>();
                int j = i + 1;
                while (j < messages.Count && messages[j].Role == AiChatRole.Tool)
                {
                    followingTools.Add(messages[j]);
                    j++;
                }

                var answeredIds = new HashSet<string>(
                    followingTools.Where(t => !string.IsNullOrWhiteSpace(t.ToolCallId)).Select(t => t.ToolCallId!),
                    StringComparer.Ordinal);

                if (expectedIds.Count > 0 && expectedIds.IsSubsetOf(answeredIds))
                {
                    result.Add(m);
                    result.AddRange(followingTools);
                }
                // Nếu thiếu tool response -> bỏ qua cụm hỏng này để tránh HTTP 400.
                i = j;
                continue;
            }

            if (m.Role == AiChatRole.Tool)
            {
                // Bỏ qua tin tool lạc không có assistant.tool_calls trước đó.
                i++;
                continue;
            }

            result.Add(m);
            i++;
        }

        return result;
    }

    private string GetSessionFilePath(string safeId) => Path.Combine(_directory, $"{safeId}.json");

    private static string? SanitizeSessionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var clean = id.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        if (clean.Any(c => invalid.Contains(c) || c == '/' || c == '\\' || c == '.'))
            return null;
        return clean;
    }
}
