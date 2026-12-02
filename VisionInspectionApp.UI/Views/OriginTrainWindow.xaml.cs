using System.Windows;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views
{
    public partial class OriginTrainWindow : Window
    {
        public OriginTrainViewModel? ViewModel => DataContext as OriginTrainViewModel;

        public OriginTrainWindow(OriginTrainViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            Closed += (_, _) => viewModel.Dispose();

            if (viewModel != null)
            {
                viewModel.RequestCloseDialog += () =>
                {
                    try { DialogResult = true; } catch { }
                    Close();
                };
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            try { DialogResult = false; } catch { }
            Close();
        }

        private void OnFitViewClicked(object sender, RoutedEventArgs e)
        {
            OriginImageViewer?.ResetView();
        }

        private void ChkAutoCompensateOtherTools_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is null)
            {
                return;
            }

            bool newState = ViewModel.HandleAutoCompensateUserClick();
            if (sender is System.Windows.Controls.CheckBox chk && chk.IsChecked != newState)
            {
                chk.IsChecked = newState;
            }
        }
    }
}
