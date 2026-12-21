using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views.ToolPanels;

public partial class GeometryCreationAndImageOpsPanel : UserControl
{
    public GeometryCreationAndImageOpsPanel()
    {
        InitializeComponent();
    }

    private void ComboBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => ToolPanelInputHelper.HandleEditableComboBoxPreviewMouseDown(sender, e);
}