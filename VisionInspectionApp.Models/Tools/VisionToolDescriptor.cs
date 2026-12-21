using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VisionInspectionApp.Models.Tools;

public sealed class ListBackedVisionToolDescriptor<TDef> : IVisionToolDescriptor where TDef : class
{
    private readonly Func<VisionConfig, List<TDef>?> _getList;
    private readonly Action<VisionConfig, List<TDef>>? _setList;
    private readonly Func<TDef, string> _getName;
    private readonly Action<TDef, string> _setName;

    public string ToolType { get; }
    public IReadOnlyList<string> Aliases { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public bool SupportsConfigCollection => true;

    public ListBackedVisionToolDescriptor(
        string toolType,
        string displayName,
        string category,
        Func<VisionConfig, List<TDef>?> getList,
        Action<VisionConfig, List<TDef>>? setList,
        Func<TDef, string> getName,
        Action<TDef, string> setName,
        params string[] aliases)
    {
        ToolType = toolType;
        DisplayName = displayName;
        Category = category;
        _getList = getList;
        _setList = setList;
        _getName = getName;
        _setName = setName;
        Aliases = aliases ?? Array.Empty<string>();
    }

    private List<TDef>? EnsureList(VisionConfig config, bool createIfNull)
    {
        var list = _getList(config);
        if (list is null && createIfNull && _setList is not null)
        {
            list = new List<TDef>();
            _setList(config, list);
        }
        return list;
    }

    public IList? GetCollection(VisionConfig config) => EnsureList(config, createIfNull: false);

    public string? GetDefinitionName(object definition) =>
        definition is TDef typed ? _getName(typed) : null;

    public void SetDefinitionName(object definition, string newName)
    {
        if (definition is TDef typed)
        {
            _setName(typed, newName);
        }
    }

    public bool RenameDefinition(VisionConfig config, string oldName, string newName)
    {
        var list = EnsureList(config, createIfNull: false);
        if (list is null || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
            return false;

        var def = list.FirstOrDefault(x => string.Equals(_getName(x), oldName, StringComparison.OrdinalIgnoreCase));
        if (def is null) return false;

        _setName(def, newName);
        return true;
    }

    public bool RemoveDefinition(VisionConfig config, string refName)
    {
        var list = EnsureList(config, createIfNull: false);
        if (list is null || string.IsNullOrWhiteSpace(refName))
            return false;

        return list.RemoveAll(x => string.Equals(_getName(x), refName, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public bool CloneDefinition(VisionConfig config, string oldName, string newName, JsonSerializerOptions options)
    {
        var list = EnsureList(config, createIfNull: false);
        if (list is null || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
            return false;

        var def = list.FirstOrDefault(x => string.Equals(_getName(x), oldName, StringComparison.OrdinalIgnoreCase));
        if (def is null) return false;

        var json = JsonSerializer.Serialize(def, options);
        var clone = JsonSerializer.Deserialize<TDef>(json, options);
        if (clone is null) return false;

        _setName(clone, newName);
        list.Add(clone);
        return true;
    }

    public int PruneOrphans(VisionConfig config, HashSet<string> validRefNames)
    {
        var list = EnsureList(config, createIfNull: false);
        if (list is null) return 0;

        return list.RemoveAll(x => !validRefNames.Contains(_getName(x)));
    }

    public object? CaptureSnapshot(VisionConfig config, string refName)
    {
        var list = EnsureList(config, createIfNull: false);
        if (list is null || string.IsNullOrWhiteSpace(refName))
            return null;

        var def = list.FirstOrDefault(x => string.Equals(_getName(x), refName, StringComparison.OrdinalIgnoreCase));
        if (def is null) return null;

        var json = JsonSerializer.Serialize(def);
        return JsonSerializer.Deserialize<TDef>(json);
    }

    public bool RestoreSnapshot(VisionConfig config, object snapshot, string refName)
    {
        if (snapshot is not TDef typed) return false;

        var list = EnsureList(config, createIfNull: true);
        if (list is null) return false;

        if (!list.Any(x => string.Equals(_getName(x), refName, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(typed);
            return true;
        }
        return false;
    }
}

public sealed class SingletonVisionToolDescriptor<TDef> : IVisionToolDescriptor where TDef : class
{
    private readonly Func<VisionConfig, TDef?> _getInstance;
    private readonly Func<TDef, string> _getName;
    private readonly Action<TDef, string> _setName;

    public string ToolType { get; }
    public IReadOnlyList<string> Aliases { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public bool SupportsConfigCollection => false;

    public SingletonVisionToolDescriptor(
        string toolType,
        string displayName,
        string category,
        Func<VisionConfig, TDef?> getInstance,
        Func<TDef, string> getName,
        Action<TDef, string> setName,
        params string[] aliases)
    {
        ToolType = toolType;
        DisplayName = displayName;
        Category = category;
        _getInstance = getInstance;
        _getName = getName;
        _setName = setName;
        Aliases = aliases ?? Array.Empty<string>();
    }

    public IList? GetCollection(VisionConfig config) => null;

    public string? GetDefinitionName(object definition) =>
        definition is TDef typed ? _getName(typed) : null;

    public void SetDefinitionName(object definition, string newName)
    {
        if (definition is TDef typed) _setName(typed, newName);
    }

    public bool RenameDefinition(VisionConfig config, string oldName, string newName)
    {
        var inst = _getInstance(config);
        if (inst is null || string.IsNullOrWhiteSpace(newName)) return false;
        _setName(inst, newName);
        return true;
    }

    public bool RemoveDefinition(VisionConfig config, string refName) => false;

    public bool CloneDefinition(VisionConfig config, string oldName, string newName, JsonSerializerOptions options) => false;

    public int PruneOrphans(VisionConfig config, HashSet<string> validRefNames) => 0;

    public object? CaptureSnapshot(VisionConfig config, string refName) => null;

    public bool RestoreSnapshot(VisionConfig config, object snapshot, string refName) => false;
}

public sealed class StatelessVisionToolDescriptor : IVisionToolDescriptor
{
    public string ToolType { get; }
    public IReadOnlyList<string> Aliases { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public bool SupportsConfigCollection => false;

    public StatelessVisionToolDescriptor(
        string toolType,
        string displayName,
        string category,
        params string[] aliases)
    {
        ToolType = toolType;
        DisplayName = displayName;
        Category = category;
        Aliases = aliases ?? Array.Empty<string>();
    }

    public IList? GetCollection(VisionConfig config) => null;
    public string? GetDefinitionName(object definition) => null;
    public void SetDefinitionName(object definition, string newName) { }
    public bool RenameDefinition(VisionConfig config, string oldName, string newName) => false;
    public bool RemoveDefinition(VisionConfig config, string refName) => false;
    public bool CloneDefinition(VisionConfig config, string oldName, string newName, JsonSerializerOptions options) => false;
    public int PruneOrphans(VisionConfig config, HashSet<string> validRefNames) => 0;
    public object? CaptureSnapshot(VisionConfig config, string refName) => null;
    public bool RestoreSnapshot(VisionConfig config, object snapshot, string refName) => false;
}
