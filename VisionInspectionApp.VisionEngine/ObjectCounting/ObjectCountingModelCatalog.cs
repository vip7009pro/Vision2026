using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.VisionEngine;

public sealed record ObjectCountingModelPreset(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    string? FallbackUrl,
    string? Sha256,
    string ApproxSizeText,
    string Description,
    bool IsRecommended = false);

public static class ObjectCountingModelCatalog
{
    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    private static readonly string[] AutoDiscoverPriority =
    {
        "mnv3s_feat_fp16.onnx",
        "dinov2_small_int8.onnx"
    };

    public static IReadOnlyList<ObjectCountingModelPreset> Presets { get; } = new[]
    {
        new ObjectCountingModelPreset(
            Id: "mobilenetv3_small_features",
            DisplayName: "MobileNetV3-Small Features (Khuyên dùng, Siêu nhanh)",
            FileName: "mnv3s_feat_fp16.onnx",
            DownloadUrl: "https://huggingface.co/t9749/mobilenetv3-small-features-onnx/resolve/main/mnv3s_feat_fp16.onnx",
            FallbackUrl: null,
            Sha256: "6808afe3c911792569f84cd40e958ab2d2e4f2c87cbd0bbefd0315a410c2ea8e",
            ApproxSizeText: "~3.1 MB",
            Description: "Rất nhẹ (~3 MB), trích xuất vector đặc trưng 1024 chiều tối ưu Cosine Similarity, tốc độ cao trên CPU.",
            IsRecommended: true),

        new ObjectCountingModelPreset(
            Id: "dinov2_small_int8",
            DisplayName: "DINOv2-Small INT8 (Chính xác rất cao)",
            FileName: "dinov2_small_int8.onnx",
            DownloadUrl: "https://huggingface.co/onnx-community/dinov2-small/resolve/main/onnx/model_quantized.onnx",
            FallbackUrl: "https://huggingface.co/Xenova/dinov2-small/resolve/main/onnx/model_quantized.onnx",
            Sha256: null,
            ApproxSizeText: "~24.4 MB",
            Description: "Vision Transformer tự giám sát (CLS + Patch tokens), phân biệt xuất sắc chi tiết phức tạp & thay đổi ánh sáng mạnh.",
            IsRecommended: false)
    };

    public static string GetDefaultModelsDirectory()
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "object_counting");
    }

    public static IEnumerable<string> GetCandidateModelDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultDir = GetDefaultModelsDirectory();
        if (seen.Add(defaultDir))
            yield return defaultDir;

        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        for (int i = 0; i < 6 && dir?.Parent != null; i++)
        {
            dir = dir.Parent;
            string candidate = Path.Combine(dir.FullName, "models", "object_counting");
            if (seen.Add(candidate) && Directory.Exists(candidate))
                yield return candidate;
        }
    }

    public static string? ResolveModelPath(string? configuredPath, out bool wasExplicitAndMissing)
    {
        wasExplicitAndMissing = false;

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim();

            if (File.Exists(trimmed))
                return Path.GetFullPath(trimmed);

            string relBase = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, trimmed);
            if (File.Exists(relBase))
                return Path.GetFullPath(relBase);

            string fileName = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                foreach (var dir in GetCandidateModelDirectories())
                {
                    string candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }

            wasExplicitAndMissing = true;
            return null;
        }

        foreach (var dir in GetCandidateModelDirectories())
        {
            if (!Directory.Exists(dir)) continue;

            foreach (var preferred in AutoDiscoverPriority)
            {
                string candidate = Path.Combine(dir, preferred);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }

            var anyOnnx = Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (anyOnnx != null)
                return Path.GetFullPath(anyOnnx);
        }

        return null;
    }

    public static string DescribeActiveModelStatus(string? configuredPath)
    {
        var resolved = ResolveModelPath(configuredPath, out bool explicitMissing);
        if (resolved == null)
        {
            if (explicitMissing)
                return $"Không tìm thấy file: {Path.GetFileName(configuredPath)} (sẽ fallback Hybrid Gradient+NCC)";
            return "Chưa có model AI trong models/object_counting/ (bấm 'Tải Model AI')";
        }

        try
        {
            var fi = new FileInfo(resolved);
            double mb = fi.Length / (1024.0 * 1024.0);
            return $"Sẵn sàng: {fi.Name} ({mb:F1} MB)";
        }
        catch
        {
            return $"Sẵn sàng: {Path.GetFileName(resolved)}";
        }
    }

    public static async Task<string> DownloadModelAsync(
        ObjectCountingModelPreset preset,
        string? targetDirectory = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (preset == null) throw new ArgumentNullException(nameof(preset));

        string dir = string.IsNullOrWhiteSpace(targetDirectory)
            ? GetDefaultModelsDirectory()
            : targetDirectory;
        Directory.CreateDirectory(dir);

        string destPath = Path.Combine(dir, preset.FileName);
        string partPath = destPath + ".part";

        try
        {
            progress?.Report($"Đang tải {preset.FileName} ({preset.ApproxSizeText})...");
            await DownloadFileToPathAsync(preset.DownloadUrl, partPath, progress, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(preset.Sha256))
            {
                progress?.Report("Đang kiểm tra SHA256...");
                string actualHash = ComputeSha256Hex(partPath);
                if (!string.Equals(actualHash, preset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA256 không khớp ({actualHash[..Math.Min(12, actualHash.Length)]}...).");
                }
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(partPath, destPath);
            progress?.Report($"Hoàn tất tải {preset.FileName}!");
            return destPath;
        }
        catch (Exception primaryEx) when (!string.IsNullOrWhiteSpace(preset.FallbackUrl) && !ct.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            progress?.Report($"Nguồn chính lỗi ({primaryEx.Message}), đang thử nguồn dự phòng...");

            await DownloadFileToPathAsync(preset.FallbackUrl!, partPath, progress, ct).ConfigureAwait(false);
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(partPath, destPath);
            progress?.Report($"Hoàn tất tải {preset.FileName} (nguồn dự phòng)!");
            return destPath;
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private static async Task DownloadFileToPathAsync(
        string url,
        string filePath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("VisionInspectionApp/1.0");
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        byte[] buffer = new byte[81920];
        long totalRead = 0;
        int lastPercent = -1;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            totalRead += read;

            if (totalBytes.HasValue && totalBytes.Value > 0)
            {
                int percent = (int)(totalRead * 100 / totalBytes.Value);
                if (percent != lastPercent && (percent % 10 == 0 || percent == 100))
                {
                    lastPercent = percent;
                    progress?.Report($"Đang tải {percent}% ({totalRead / 1048576.0:F1}/{totalBytes.Value / 1048576.0:F1} MB)");
                }
            }
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
