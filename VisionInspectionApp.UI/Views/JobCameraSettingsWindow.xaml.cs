using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views;

public partial class JobCameraSettingsWindow : Window
{
    public JobCameraSettingsWindow(JobCameraSettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        viewModel.RequestClose = () =>
        {
            Dispatcher.Invoke(() =>
            {
                try { DialogResult = true; } catch { }
                Close();
            });
        };

        Closed += (s, e) =>
        {
            viewModel.Dispose();
        };
    }

    private void OnFitViewClicked(object sender, RoutedEventArgs e)
    {
        JobCameraImageViewer?.ResetView();
    }

    private void OnRoiTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }
}
