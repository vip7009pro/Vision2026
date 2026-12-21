using System;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Tools;

/// <summary>
/// Hợp đồng ánh xạ một Vision Tool sang panel giao diện thuộc tính (Property Panel) trong Tool Editor.
/// Cho phép kiểm chứng tự động rằng mọi tool đều có panel cấu hình và tách biệt XAML theo từng nhóm tool.
/// </summary>
public interface IToolPropertyPanel
{
    string ToolType { get; }
    string Title { get; }
    string VisibilityPropertyName { get; }
    Type PanelViewType { get; }
    Func<ToolEditorViewModel, bool> IsSelected { get; }
}

public sealed class ToolPropertyPanelDescriptor : IToolPropertyPanel
{
    public string ToolType { get; }
    public string Title { get; }
    public string VisibilityPropertyName { get; }
    public Type PanelViewType { get; }
    public Func<ToolEditorViewModel, bool> IsSelected { get; }

    public ToolPropertyPanelDescriptor(
        string toolType,
        string title,
        string visibilityPropertyName,
        Type panelViewType,
        Func<ToolEditorViewModel, bool> isSelected)
    {
        ToolType = toolType;
        Title = title;
        VisibilityPropertyName = visibilityPropertyName;
        PanelViewType = panelViewType;
        IsSelected = isSelected;
    }
}
