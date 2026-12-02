using System;
using System.Windows;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views;

/// <summary>
/// Cửa sổ hiển thị bảng kết quả kiểm tra chi tiết của con hàng đang được chọn trên thanh 20 nấc.
/// </summary>
public partial class RecentSlotDetailWindow : Window
{
    private readonly Action? _openImageAction;

    public RecentSlotDetailWindow(RecentSlotDetailViewModel viewModel, Action? openImageAction = null)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openImageAction = openImageAction;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void BtnOpenImage_Click(object sender, RoutedEventArgs e)
    {
        _openImageAction?.Invoke();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
