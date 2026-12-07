using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels.HMI;

namespace VisionInspectionApp.UI.Views.HMI;

public partial class HmiLeftDockView : UserControl
{
    public HmiLeftDockView()
    {
        InitializeComponent();
    }

    private void LayerItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not HmiManagerViewModel vm) return;
        if (sender is FrameworkElement fe && fe.DataContext is HmiControlViewModel ctrl)
        {
            bool multi = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control ||
                         (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            vm.SelectControl(ctrl, toggleSelection: multi, multiSelect: multi);
        }
    }
}
