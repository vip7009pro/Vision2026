using System.Windows.Controls;
using VisionInspectionApp.UI.ViewModels.HMI;

namespace VisionInspectionApp.UI.Views.HMI;

public partial class HmiBottomDrawerView : UserControl
{
    public HmiBottomDrawerView()
    {
        InitializeComponent();
    }

    private void TagsDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not HmiManagerViewModel vm) return;
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is HmiControlViewModel ctrl && !ctrl.IsSelected)
        {
            vm.SelectControl(ctrl);
        }
    }
}
