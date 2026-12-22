using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisionInspectionApp.UI.Controls;

namespace VisionInspectionApp.UI.Views.ToolPanels;

public partial class MultiCameraPreviewGridControl : UserControl
{
    public static readonly DependencyProperty TilesSourceProperty = DependencyProperty.Register(
        nameof(TilesSource),
        typeof(IEnumerable),
        typeof(MultiCameraPreviewGridControl),
        new PropertyMetadata(null));

    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns),
        typeof(int),
        typeof(MultiCameraPreviewGridControl),
        new PropertyMetadata(2));

    public static readonly DependencyProperty FocusTileCommandProperty = DependencyProperty.Register(
        nameof(FocusTileCommand),
        typeof(ICommand),
        typeof(MultiCameraPreviewGridControl),
        new PropertyMetadata(null));

    public IEnumerable? TilesSource
    {
        get => (IEnumerable?)GetValue(TilesSourceProperty);
        set => SetValue(TilesSourceProperty, value);
    }

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public ICommand? FocusTileCommand
    {
        get => (ICommand?)GetValue(FocusTileCommandProperty);
        set => SetValue(FocusTileCommandProperty, value);
    }

    public MultiCameraPreviewGridControl()
    {
        InitializeComponent();
    }

    public void ResetAllTileViews()
    {
        ResetViewersRecursive(this);
    }

    private void BtnFitSingleTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject dep)
        {
            return;
        }

        // Tìm Border ô chứa cả header lẫn ImageViewerControl rồi gọi ResetView() trên viewer trong ô đó.
        var parent = VisualTreeHelper.GetParent(dep);
        while (parent != null && parent is not Border)
        {
            parent = VisualTreeHelper.GetParent(parent);
        }

        if (parent != null)
        {
            ResetViewersRecursive(parent);
        }
    }

    private static void ResetViewersRecursive(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ImageViewerControl viewer)
            {
                viewer.ResetView();
            }
            else
            {
                ResetViewersRecursive(child);
            }
        }
    }
}
