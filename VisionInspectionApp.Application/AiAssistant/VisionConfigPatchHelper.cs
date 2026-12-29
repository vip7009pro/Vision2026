using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionInspectionApp.Models;
using VisionInspectionApp.Models.Tools;

namespace VisionInspectionApp.Application.AiAssistant;

/// <summary>
/// Tự động trích xuất schema và thực hiện deep-merge patch an toàn lên bất kỳ Vision Tool definition nào
/// thông qua reflection trực tiếp trên VisionToolRegistry.Default.
/// </summary>
public static class VisionConfigPatchHelper
{
    public static JsonSerializerOptions SerializerOptions { get; } = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        opts.Converters.Add(new JsonStringEnumConverter());
        return opts;
    }

    private static readonly HashSet<string> BlockedPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password", "ApiKey", "Token", "Secret", "ConnectionString"
    };

    public static Type? ResolveDefinitionType(string? toolType)
    {
        if (string.IsNullOrWhiteSpace(toolType)) return null;
        if (!VisionToolRegistry.Default.TryGet(toolType, out var desc)) return null;

        var descType = desc.GetType();
        if (descType.IsGenericType)
        {
            var defGen = descType.GetGenericTypeDefinition();
            if (defGen == typeof(ListBackedVisionToolDescriptor<>) ||
                defGen == typeof(SingletonVisionToolDescriptor<>))
            {
                return descType.GetGenericArguments()[0];
            }
        }

        return null;
    }

    public static object? FindDefinition(VisionConfig? config, string? toolType, string? refName)
    {
        if (config == null || string.IsNullOrWhiteSpace(toolType)) return null;

        if (VisionToolRegistry.Default.IsSameToolType(toolType, "Origin"))
        {
            if (string.IsNullOrWhiteSpace(refName) ||
                string.Equals(refName, config.Origin.Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(refName, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                return config.Origin;
            }
            return config.Origins?.FirstOrDefault(x => string.Equals(x.Name, refName, StringComparison.OrdinalIgnoreCase));
        }

        var collection = VisionToolRegistry.Default.GetCollection(config, toolType);
        if (collection == null || string.IsNullOrWhiteSpace(refName)) return null;

        foreach (var item in collection)
        {
            if (item == null) continue;
            var name = VisionToolRegistry.Default.GetDefinitionName(toolType, item);
            if (string.Equals(name, refName, StringComparison.OrdinalIgnoreCase))
                return item;
        }

        return null;
    }

    public static string BuildToolSchemaJson(string toolType)
    {
        if (!VisionToolRegistry.Default.TryGet(toolType, out var desc))
        {
            return JsonSerializer.Serialize(new
            {
                error = $"Không tìm thấy toolType '{toolType}'. Gọi list_available_tools để xem danh sách hợp lệ."
            }, SerializerOptions);
        }

        var defType = ResolveDefinitionType(desc.ToolType);
        if (defType == null)
        {
            return JsonSerializer.Serialize(new
            {
                toolType = desc.ToolType,
                displayName = desc.DisplayName,
                category = desc.Category,
                aliases = desc.Aliases,
                properties = new { }
            }, SerializerOptions);
        }

        object? defaultInstance = null;
        try { defaultInstance = Activator.CreateInstance(defType); } catch { }

        var props = DescribeObjectProperties(defType, defaultInstance, depth: 0);
        return JsonSerializer.Serialize(new
        {
            toolType = desc.ToolType,
            displayName = desc.DisplayName,
            category = desc.Category,
            aliases = desc.Aliases,
            modelType = defType.Name,
            properties = props
        }, SerializerOptions);
    }

    private static Dictionary<string, object?> DescribeObjectProperties(Type type, object? sample, int depth)
    {
        var dict = new Dictionary<string, object?>();
        if (depth > 2) return dict;

        foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!p.CanRead || !p.CanWrite) continue;
            if (p.GetIndexParameters().Length > 0) continue;
            if (BlockedPropertyNames.Contains(p.Name)) continue;

            var camel = ToCamelCase(p.Name);
            var propType = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            object? val = null;
            if (sample != null)
            {
                try { val = p.GetValue(sample); } catch { }
            }

            if (propType.IsEnum)
            {
                dict[camel] = new
                {
                    type = "enum",
                    enumName = propType.Name,
                    values = Enum.GetNames(propType),
                    @default = val?.ToString()
                };
            }
            else if (IsSimpleType(propType))
            {
                dict[camel] = new
                {
                    type = GetFriendlyTypeName(propType),
                    @default = val
                };
            }
            else if (typeof(IList).IsAssignableFrom(propType))
            {
                var elemType = propType.IsGenericType ? propType.GetGenericArguments()[0] : typeof(object);
                dict[camel] = new
                {
                    type = "array",
                    itemType = elemType.Name,
                    itemProperties = (!IsSimpleType(elemType) && elemType != typeof(object) && depth < 1)
                        ? DescribeObjectProperties(elemType, TryCreateInstance(elemType), depth + 1)
                        : null
                };
            }
            else if (propType.IsClass && propType != typeof(object))
            {
                var nestedSample = val ?? TryCreateInstance(propType);
                dict[camel] = new
                {
                    type = "object",
                    model = propType.Name,
                    properties = DescribeObjectProperties(propType, nestedSample, depth + 1)
                };
            }
        }

        return dict;
    }

    public static void ApplyPatch(
        object target,
        JsonElement patch,
        out List<string> appliedPaths,
        out List<string> warnings)
    {
        appliedPaths = new List<string>();
        warnings = new List<string>();

        if (target == null || patch.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("Patch phải là JSON object.");
            return;
        }

        ApplyPatchRecursive(target, patch, string.Empty, appliedPaths, warnings);
    }

    private static void ApplyPatchRecursive(
        object target,
        JsonElement patch,
        string prefix,
        List<string> appliedPaths,
        List<string> warnings)
    {
        var type = target.GetType();
        var props = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

        foreach (var jp in patch.EnumerateObject())
        {
            var path = string.IsNullOrEmpty(prefix) ? jp.Name : $"{prefix}.{jp.Name}";
            if (!props.TryGetValue(jp.Name, out var prop))
            {
                warnings.Add($"Bỏ qua thuộc tính không tồn tại: '{path}'.");
                continue;
            }

            if (BlockedPropertyNames.Contains(prop.Name))
            {
                warnings.Add($"Bỏ qua thuộc tính nhạy cảm: '{path}'.");
                continue;
            }

            if (!prop.CanWrite)
            {
                warnings.Add($"Bỏ qua thuộc tính chỉ đọc: '{path}'.");
                continue;
            }

            var rawTargetType = prop.PropertyType;
            var underlying = Nullable.GetUnderlyingType(rawTargetType) ?? rawTargetType;

            try
            {
                if (jp.Value.ValueKind == JsonValueKind.Null)
                {
                    if (!rawTargetType.IsValueType || Nullable.GetUnderlyingType(rawTargetType) != null)
                    {
                        prop.SetValue(target, null);
                        appliedPaths.Add(path);
                    }
                    continue;
                }

                // Deep-merge nested class objects
                if (jp.Value.ValueKind == JsonValueKind.Object &&
                    underlying.IsClass &&
                    underlying != typeof(string) &&
                    !typeof(IDictionary).IsAssignableFrom(underlying) &&
                    !typeof(IList).IsAssignableFrom(underlying))
                {
                    var existing = prop.GetValue(target);
                    if (existing == null)
                    {
                        existing = TryCreateInstance(underlying);
                        if (existing != null) prop.SetValue(target, existing);
                    }

                    if (existing != null)
                    {
                        ApplyPatchRecursive(existing, jp.Value, path, appliedPaths, warnings);
                        continue;
                    }
                }

                var converted = ConvertJsonElement(jp.Value, rawTargetType, underlying);
                prop.SetValue(target, converted);
                appliedPaths.Add(path);
            }
            catch (Exception ex)
            {
                warnings.Add($"Không thể gán '{path}': {ex.Message}");
            }
        }
    }

    private static object? ConvertJsonElement(JsonElement el, Type rawTargetType, Type underlying)
    {
        if (underlying.IsEnum)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    if (Enum.TryParse(underlying, s, ignoreCase: true, out var enumVal))
                        return enumVal;
                    if (int.TryParse(s, out var enumInt))
                        return Enum.ToObject(underlying, enumInt);
                }
            }
            else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num))
            {
                return Enum.ToObject(underlying, num);
            }

            throw new FormatException($"Giá trị enum không hợp lệ cho {underlying.Name}: {el.GetRawText()}");
        }

        if (underlying == typeof(string))
            return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();

        if (underlying == typeof(bool))
            return el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(el.GetString(), out var b) => b,
                JsonValueKind.Number when el.TryGetInt32(out var i) => i != 0,
                _ => throw new FormatException($"Giá trị bool không hợp lệ: {el.GetRawText()}")
            };

        if (underlying == typeof(int))
            return el.ValueKind == JsonValueKind.Number
                ? (int)Math.Round(el.GetDouble())
                : int.Parse(el.GetString() ?? "0");

        if (underlying == typeof(long))
            return el.ValueKind == JsonValueKind.Number
                ? (long)Math.Round(el.GetDouble())
                : long.Parse(el.GetString() ?? "0");

        if (underlying == typeof(double))
            return el.ValueKind == JsonValueKind.Number
                ? el.GetDouble()
                : double.Parse(el.GetString() ?? "0", System.Globalization.CultureInfo.InvariantCulture);

        if (underlying == typeof(float))
            return el.ValueKind == JsonValueKind.Number
                ? (float)el.GetDouble()
                : float.Parse(el.GetString() ?? "0", System.Globalization.CultureInfo.InvariantCulture);

        return JsonSerializer.Deserialize(el.GetRawText(), rawTargetType, SerializerOptions);
    }

    private static bool IsSimpleType(Type t) =>
        t.IsPrimitive || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(Guid);

    private static string GetFriendlyTypeName(Type t)
    {
        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte)) return "integer";
        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal)) return "number";
        if (t == typeof(bool)) return "boolean";
        if (t == typeof(string)) return "string";
        return t.Name;
    }

    private static string ToCamelCase(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToLowerInvariant(s[0]) + s[1..];

    private static object? TryCreateInstance(Type t)
    {
        try { return Activator.CreateInstance(t); } catch { return null; }
    }
}
