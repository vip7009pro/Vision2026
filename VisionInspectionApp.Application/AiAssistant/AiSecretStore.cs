using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Kho lưu trữ khóa bí mật cục bộ (API Key của AI Provider &amp; Bearer Token cho MCP).
/// Mã hóa từng giá trị bằng Windows DPAPI (CurrentUser) và lưu riêng tại %AppData%\Vision2026\ai_assistant_secrets.json.
/// TUYỆT ĐỐI không ghi plaintext xuống global_settings.json hay configs/system.
/// </summary>
public sealed class AiSecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Vision2026.AiAssistant.DPAPI.v1");
    private readonly string _filePath;
    private readonly object _lock = new();
    private Dictionary<string, string>? _cache;

    public AiSecretStore(string? customFilePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(customFilePath)
            ? AppStoragePaths.AiAssistantSecretsFilePath
            : customFilePath;
    }

    public string FilePath => _filePath;

    public string? GetSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        lock (_lock)
        {
            var map = LoadMapLocked();
            if (!map.TryGetValue(key, out var cipher) || string.IsNullOrWhiteSpace(cipher))
                return null;

            return UnprotectValue(cipher);
        }
    }

    public void SetSecret(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (_lock)
        {
            var map = LoadMapLocked();
            if (string.IsNullOrWhiteSpace(value))
            {
                map.Remove(key);
            }
            else
            {
                map[key] = ProtectValue(value.Trim());
            }

            SaveMapLocked(map);
        }
    }

    public bool HasSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (_lock)
        {
            var map = LoadMapLocked();
            return map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val);
        }
    }

    public void DeleteSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (_lock)
        {
            var map = LoadMapLocked();
            if (map.Remove(key))
            {
                SaveMapLocked(map);
            }
        }
    }

    public static string ProviderKey(string providerId) => $"provider:{providerId.Trim().ToLowerInvariant()}";
    public const string McpAuthTokenKey = "mcp:auth_token";

    private Dictionary<string, string> LoadMapLocked()
    {
        if (_cache != null) return _cache;

        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (loaded != null)
                {
                    _cache = new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
                    return _cache;
                }
            }
        }
        catch
        {
            // File hỏng hoặc không đọc được => tạo mới khi ghi.
        }

        _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return _cache;
    }

    private void SaveMapLocked(Dictionary<string, string> map)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_filePath, json, Encoding.UTF8);
    }

    private static string ProtectValue(string plainText)
    {
        var raw = Encoding.UTF8.GetBytes(plainText);
        if (OperatingSystem.IsWindows())
        {
            var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
            return "dpapi:" + Convert.ToBase64String(encrypted);
        }

        throw new PlatformNotSupportedException("AiSecretStore DPAPI encryption requires Windows.");
    }

    private static string? UnprotectValue(string stored)
    {
        try
        {
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("AiSecretStore DPAPI decryption requires Windows.");

                var encrypted = Convert.FromBase64String(stored["dpapi:".Length..]);
                var decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(decrypted);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }
}
