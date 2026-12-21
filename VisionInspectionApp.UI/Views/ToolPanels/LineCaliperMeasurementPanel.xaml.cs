using System.Windows;
using System.Windows.Controls;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views.ToolPanels;

public partial class LineCaliperMeasurementPanel : UserControl
{
    public LineCaliperMeasurementPanel()
    {
        InitializeComponent();
    }
    private void BtnCaliperRoi_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm)
        {
            vm.SelectCaliperRoi();
        }
    }
}