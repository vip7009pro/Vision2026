using System;
using System.IO;
using System.Linq;
using System.Text;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.Services;

/// <summary>
/// Ngữ cảnh phiên kiểm tra dùng để tổ chức thư mục lưu ảnh theo ProductName / Ngày / Phiên.
/// </summary>
public sealed record ImageOutputSessionContext(
    string? SessionCode,
    DateTime? SessionStartTime,
    string? ProductName);

/// <summary>
/// Chuẩn hóa đường dẫn thư mục lưu ảnh theo cấu trúc:
/// {SaveFolderPath}/{ProductName}/{yyyy-MM-dd}/{SessionCode}
/// </summary>
public static class ImageOutputPathHelper
{
    public const string DefaultRootFolder = @"C:\VisionOutput";

    public static string SanitizePathSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        bool prevWasSeparator = false;

        foreach (char ch in raw.Trim())
        {
            bool isInvalid = ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
                             || invalidChars.Contains(ch);
            if (isInvalid)
            {
                if (!prevWasSeparator && sb.Length > 0)
                {
                    sb.Append('_');
                    prevWasSeparator = true;
                }
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (!prevWasSeparator && sb.Length > 0)
                {
                    sb.Append('_');
                    prevWasSeparator = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevWasSeparator = ch == '_';
            }
        }

        string cleaned = sb.ToString().Trim('_', '.', ' ');
        if (cleaned.Length > 80)
            cleaned = cleaned[..80].Trim('_', '.', ' ');

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string ResolveBaseFolder(
        ImageOutputDefinition io,
        VisionConfig? config,
        DateTime referenceTime,
        string? productNameOverride = null)
    {
        var rawBase = string.IsNullOrWhiteSpace(io.SaveFolderPath) ? DefaultRootFolder : io.SaveFolderPath.Trim();
        var prodCode = SanitizePathSegment(config?.ProductCode, string.Empty);
        var prodNameRaw = FirstNonEmpty(config?.ProductName, productNameOverride, config?.ProductCode);
        var prodName = SanitizePathSegment(prodNameRaw, "DefaultProduct");

        return rawBase
            .Replace("{ProductCode}", prodCode, StringComparison.OrdinalIgnoreCase)
            .Replace("{ProductName}", prodName, StringComparison.OrdinalIgnoreCase)
            .Replace("{YYYY}", referenceTime.ToString("yyyy"), StringComparison.OrdinalIgnoreCase)
            .Replace("{MM}", referenceTime.ToString("MM"), StringComparison.OrdinalIgnoreCase)
            .Replace("{DD}", referenceTime.ToString("dd"), StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveOutputDirectory(
        ImageOutputDefinition io,
        VisionConfig? config,
        ImageOutputSessionContext? sessionContext,
        DateTime now,
        string? cameraName = null)
    {
        var refTime = sessionContext?.SessionStartTime ?? now;
        var baseFolder = ResolveBaseFolder(io, config, refTime, sessionContext?.ProductName);

        if (!io.OrganizeByProductDateSession)
            return baseFolder;

        string productSegment = SanitizePathSegment(
            FirstNonEmpty(config?.ProductName, sessionContext?.ProductName, config?.ProductCode),
            "DefaultProduct");
        string dateSegment = refTime.ToString("yyyy-MM-dd");
        string sessionSegment = SanitizePathSegment(
            sessionContext?.SessionCode,
            $"Manual_{refTime:yyyyMMdd}");

        var sessionDir = Path.Combine(baseFolder, productSegment, dateSegment, sessionSegment);
        if (!string.IsNullOrWhiteSpace(cameraName))
        {
            return Path.Combine(sessionDir, MultiCameraPalette.SanitizeCameraFolderName(cameraName));
        }
        return sessionDir;
    }

    public static string BuildSessionImageFolderPath(
        string baseSaveFolder,
        string? productName,
        DateTime sessionStartTime,
        string? sessionCode,
        string? cameraName = null)
    {
        var root = string.IsNullOrWhiteSpace(baseSaveFolder) ? DefaultRootFolder : baseSaveFolder.Trim();
        string productSegment = SanitizePathSegment(productName, "DefaultProduct");
        string dateSegment = sessionStartTime.ToString("yyyy-MM-dd");
        string sessionSegment = SanitizePathSegment(sessionCode, $"Manual_{sessionStartTime:yyyyMMdd}");

        var sessionDir = Path.Combine(root, productSegment, dateSegment, sessionSegment);
        if (!string.IsNullOrWhiteSpace(cameraName))
        {
            return Path.Combine(sessionDir, MultiCameraPalette.SanitizeCameraFolderName(cameraName));
        }
        return sessionDir;
    }

    public static string ResolvePrimaryExpectedFolderForSession(
        VisionConfig? config,
        InspectionSessionRecord? session)
    {
        if (config?.ImageOutputs is null || config.ImageOutputs.Count == 0 || session is null)
            return string.Empty;

        var io = config.ImageOutputs.FirstOrDefault(x => x.EnableOutput && !string.IsNullOrWhiteSpace(x.Name))
                 ?? config.ImageOutputs.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Name));
        if (io is null)
            return string.Empty;

        var ctx = new ImageOutputSessionContext(session.SessionCode, session.StartTime, session.ProductName);
        return ResolveOutputDirectory(io, config, ctx, session.StartTime);
    }

    public static string BuildDefaultFallbackFolderForSession(
        InspectionSessionRecord session,
        string defaultRoot = DefaultRootFolder)
    {
        string productSegment = SanitizePathSegment(session.ProductName, "DefaultProduct");
        string dateSegment = session.StartTime.ToString("yyyy-MM-dd");
        string sessionSegment = SanitizePathSegment(session.SessionCode, session.Id);
        return Path.Combine(defaultRoot, productSegment, dateSegment, sessionSegment);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c;
        }
        return null;
    }
}
