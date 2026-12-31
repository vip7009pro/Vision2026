using System.ComponentModel;
using System.Windows;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views;

public partial class RollDefectMapWindow : Window
{
    private readonly RollDefectMapViewModel _viewModel;

    public RollDefectMapWindow(RollDefectMapViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RollDefectMapViewModel.SelectedDefect) &&
            _viewModel.SelectedDefect != null &&
            DefectDataGrid.Items.Contains(_viewModel.SelectedDefect))
        {
            DefectDataGrid.ScrollIntoView(_viewModel.SelectedDefect);
        }
    }
}
