using System.Collections;
using System.Collections.Generic;
using System.Text.Json;

namespace VisionInspectionApp.Models.Tools;

/// <summary>
/// Hợp đồng mô tả chuẩn cho một Vision Tool trong toàn hệ thống.
/// Mọi thao tác quản lý vòng đời definition (lấy collection, xóa, đổi tên, sao chép,
/// dọn orphan, snapshot Undo/Redo) đều đi qua một điểm sự thật duy nhất này
/// thay vì nhân bản switch/if-else ở nhiều ViewModel/Service.
/// </summary>
public interface IVisionToolDescriptor
{
    /// <summary>Tên loại tool chuẩn (VD: "BlobDetection", "ObjectCounting", "DBNode").</summary>
    string ToolType { get; }

    /// <summary>Các bí danh tương thích ngược hoặc lỗi chính tả cũ (VD: "ObjectCouting", "OutputImage").</summary>
    IReadOnlyList<string> Aliases { get; }

    /// <summary>Tên hiển thị thân thiện.</summary>
    string DisplayName { get; }

    /// <summary>Nhóm chức năng ("Source", "Preprocess", "Alignment", "Geometry", "Measurement", "Inspection", "Identification", "Logic", "Output", "PLC", "Database").</summary>
    string Category { get; }

    /// <summary>True nếu tool có danh sách definition trên VisionConfig.</summary>
    bool SupportsConfigCollection { get; }

    IList? GetCollection(VisionConfig config);

    string? GetDefinitionName(object definition);

    void SetDefinitionName(object definition, string newName);

    bool RenameDefinition(VisionConfig config, string oldName, string newName);

    bool RemoveDefinition(VisionConfig config, string refName);

    bool CloneDefinition(VisionConfig config, string oldName, string newName, JsonSerializerOptions options);

    int PruneOrphans(VisionConfig config, HashSet<string> validRefNames);

    object? CaptureSnapshot(VisionConfig config, string refName);

    bool RestoreSnapshot(VisionConfig config, object snapshot, string refName);
}
