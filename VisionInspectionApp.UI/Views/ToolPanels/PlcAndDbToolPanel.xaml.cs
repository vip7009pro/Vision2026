using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views.ToolPanels;

public partial class PlcAndDbToolPanel : UserControl
{
    public PlcAndDbToolPanel()
    {
        InitializeComponent();
    }

    private void ComboBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => ToolPanelInputHelper.HandleEditableComboBoxPreviewMouseDown(sender, e);
}