using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace VisionInspectionApp.VisionEngine;

public sealed record OcrModelPreset(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    string? FallbackUrl,
    string? FallbackDictUrl,
    string? Sha256,
    string ApproxSizeText,
    string Description,
    bool IsRecommended = false);

public static class OcrModelCatalog
{
    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    private static readonly string[] AutoDiscoverPriority =
    {
        "en_PP-OCRv5_rec_mobile.onnx",
        "en_PP-OCRv4_rec_mobile.onnx",
        "en_PP-OCRv3_rec_infer.onnx",
        "latin_PP-OCRv5_rec_mobile.onnx",
        "ch_PP-OCRv5_rec_mobile.onnx",
        "crnn_rec.onnx"
    };

    public static IReadOnlyList<OcrModelPreset> Presets { get; } = new[]
    {
        new OcrModelPreset(
            Id: "en_ppocr_v5_mobile",
            DisplayName: "PP-OCRv5 English Mobile (Khuyên dùng)",
            FileName: "en_PP-OCRv5_rec_mobile.onnx",
            DownloadUrl: "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/en_PP-OCRv5_rec_mobile.onnx",
            FallbackUrl: "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/english/rec.onnx",
            FallbackDictUrl: "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/english/dict.txt",
            Sha256: "c3461add59bb4323ecba96a492ab75e06dda42467c9e3d0c18db5d1d21924be8",
            ApproxSizeText: "~7.8 MB",
            Description: "Mới nhất, chính xác cao cho chữ in công nghiệp, số serial, ngày tháng, ký hiệu và nền tối. Tích hợp sẵn từ điển trong file ONNX.",
            IsRecommended: true),

        new OcrModelPreset(
            Id: "en_ppocr_v4_mobile",
            DisplayName: "PP-OCRv4 English Mobile (Nhẹ, ASCII 95 ký tự)",
            FileName: "en_PP-OCRv4_rec_mobile.onnx",
            DownloadUrl: "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/rec/en_PP-OCRv4_rec_mobile.onnx",
            FallbackUrl: "https://huggingface.co/deepghs/paddleocr/resolve/main/rec/en_PP-OCRv4_rec/model.onnx",
            FallbackDictUrl: "https://huggingface.co/deepghs/paddleocr/resolve/main/rec/en_PP-OCRv4_rec/dict.txt",
            Sha256: "e8770c967605983d1570cdf5352041dfb68fa0c21664f49f47b155abd3e0e318",
            ApproxSizeText: "~7.7 MB",
            Description: "Rất nhẹ và nhanh, chuyên biệt 95 ký tự ASCII (A-Z, a-z, 0-9, dấu câu cơ bản).",
            IsRecommended: false),

        new OcrModelPreset(
            Id: "latin_ppocr_v5_mobile",
            DisplayName: "PP-OCRv5 Latin Mobile (Hỗ trợ Tiếng Việt)",
            FileName: "latin_PP-OCRv5_rec_mobile.onnx",
            DownloadUrl: "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/latin_PP-OCRv5_rec_mobile.onnx",
            FallbackUrl: "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/latin/rec.onnx",
            FallbackDictUrl: "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/latin/dict.txt",
            Sha256: "b20bd37c168a570f583afbc8cd7925603890efbcdc000a59e22c269d160b5f5a",
            ApproxSizeText: "~7.9 MB",
            Description: "Hỗ trợ chữ Latin có dấu, tiếng Việt và nhiều ngôn ngữ châu Âu.",
            IsRecommended: false),

        new OcrModelPreset(
            Id: "ch_ppocr_v5_mobile",
            DisplayName: "PP-OCRv5 Trung + Anh + Số Mobile",
            FileName: "ch_PP-OCRv5_rec_mobile.onnx",
            DownloadUrl: "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
            FallbackUrl: null,
            FallbackDictUrl: null,
            Sha256: "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5",
            ApproxSizeText: "~16 MB",
            Description: "Hỗ trợ đồng thời tiếng Trung (Giản/Phồn), tiếng Anh và chữ số trên tem nhãn song ngữ.",
            IsRecommended: false)
    };

    public static string GetDefaultModelsDirectory()
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "ocr");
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
            string candidate = Path.Combine(dir.FullName, "models", "ocr");
            if (seen.Add(candidate) && Directory.Exists(candidate))
                yield return candidate;
        }
    }

    public static bool IsUnsupportedNonRecFileName(string pathOrName)
    {
        string lowerName = Path.GetFileName(pathOrName).ToLowerInvariant();
        return lowerName.Contains("doc_ori")
            || lowerName.Contains("_cls_")
            || lowerName.Contains("textline_ori")
            || lowerName.Contains("_det_")
            || lowerName.EndsWith("_det.onnx", StringComparison.Ordinal)
            || string.Equals(lowerName, "det.onnx", StringComparison.Ordinal)
            || lowerName.Contains("uvdoc");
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

        // Auto-discover default best recognition model when path is empty
        foreach (var dir in GetCandidateModelDirectories())
        {
            if (!Directory.Exists(dir)) continue;

            foreach (var preferred in AutoDiscoverPriority)
            {
                string candidate = Path.Combine(dir, preferred);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }

            var anyRec = Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly)
                .Where(f => !IsUnsupportedNonRecFileName(f))
                .OrderByDescending(f => Path.GetFileName(f).Contains("rec", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => Path.GetFileName(f).Contains("v5", StringComparison.OrdinalIgnoreCase))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (anyRec != null)
                return Path.GetFullPath(anyRec);
        }

        return null;
    }

    public static string DescribeActiveModelStatus(string? configuredPath)
    {
        var resolved = ResolveModelPath(configuredPath, out bool explicitMissing);
        if (resolved == null)
        {
            if (explicitMissing)
                return $"Không tìm thấy file: {Path.GetFileName(configuredPath)} (sẽ fallback Non-AI)";
            return "Chưa có model AI trong models/ocr/ (bấm 'Tải Model AI')";
        }

        try
        {
            var fi = new FileInfo(resolved);
            double mb = fi.Length / (1024.0 * 1024.0);
            if (IsUnsupportedNonRecFileName(resolved))
                return $"⚠ File không phải model OCR rec: {fi.Name}";
            return $"Sẵn sàng: {fi.Name} ({mb:F1} MB)";
        }
        catch
        {
            return $"Sẵn sàng: {Path.GetFileName(resolved)}";
        }
    }

    public static async Task<string> DownloadModelAsync(
        OcrModelPreset preset,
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
            progress?.Report($"Đang tải {preset.FileName} từ ModelScope...");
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
            progress?.Report($"Nguồn chính lỗi ({primaryEx.Message}), đang thử nguồn dự phòng HuggingFace...");

            await DownloadFileToPathAsync(preset.FallbackUrl!, partPath, progress, ct).ConfigureAwait(false);
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(partPath, destPath);

            if (!string.IsNullOrWhiteSpace(preset.FallbackDictUrl))
            {
                string dictPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(preset.FileName) + ".dict.txt");
                string dictPart = dictPath + ".part";
                try
                {
                    progress?.Report("Đang tải từ điển ký tự...");
                    await DownloadFileToPathAsync(preset.FallbackDictUrl!, dictPart, progress, ct).ConfigureAwait(false);
                    if (File.Exists(dictPath)) File.Delete(dictPath);
                    File.Move(dictPart, dictPath);
                }
                catch
                {
                    TryDeleteFile(dictPart);
                }
            }

            progress?.Report($"Hoàn tất tải {preset.FileName} (từ dự phòng)!");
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
                int pct = (int)Math.Clamp(totalRead * 100L / totalBytes.Value, 0, 100);
                if (pct != lastPercent && (pct % 5 == 0 || pct == 100))
                {
                    lastPercent = pct;
                    progress?.Report($"Đang tải... {pct}% ({totalRead / (1024.0 * 1024.0):F1}/{totalBytes.Value / (1024.0 * 1024.0):F1} MB)");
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
        catch { }
    }
}
