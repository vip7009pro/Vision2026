using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VisionInspectionApp.UI.ViewModels.HMI;

namespace VisionInspectionApp.UI.Views.HMI;

public partial class HmiControlView : UserControl
{
    private (double OldX, double OldY, double OldW, double OldH) _resizeStartRect;
    private Point _resizeStartCanvasPoint;
    private Canvas? _parentCanvas;
    private bool _isRunModePointerPressed;

    public HmiControlView()
    {
        InitializeComponent();
    }

    private async void RootContainer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not HmiControlViewModel vm || !vm.IsRunMode || e.ChangedButton != MouseButton.Left)
            return;

        if (vm.Model.Type is VisionInspectionApp.Models.HmiControlType.Button or VisionInspectionApp.Models.HmiControlType.Switch)
        {
            _isRunModePointerPressed = true;
            e.Handled = true;
            if (vm.Model.ButtonBehavior == VisionInspectionApp.Models.HmiButtonBehavior.Momentary)
            {
                RootContainer.CaptureMouse();
            }
        }

        try
        {
            await vm.HandleUserInteractionAsync();
        }
        catch
        {
        }
    }

    private async void RootContainer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !_isRunModePointerPressed)
            return;

        _isRunModePointerPressed = false;
        if (RootContainer.IsMouseCaptured)
        {
            RootContainer.ReleaseMouseCapture();
        }
        e.Handled = true;

        if (DataContext is HmiControlViewModel vm)
        {
            try
            {
                await vm.HandleMouseUpAsync();
            }
            catch
            {
            }
        }
    }

    private async void RootContainer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isRunModePointerPressed)
            return;

        _isRunModePointerPressed = false;
        if (DataContext is HmiControlViewModel vm)
        {
            try
            {
                await vm.HandlePointerCaptureLostAsync();
            }
            catch
            {
            }
        }
    }

    private void ResizeThumb_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is HmiControlViewModel vm && vm.ShowSelectionHandles)
        {
            e.Handled = true;
            if (sender is Thumb thumb)
            {
                thumb.CaptureMouse();
            }
        }
    }

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (DataContext is not HmiControlViewModel vm || !vm.ShowSelectionHandles) return;
        _resizeStartRect = (vm.Model.X, vm.Model.Y, vm.Model.Width, vm.Model.Height);
        _parentCanvas = FindParentCanvas();
        if (_parentCanvas != null)
        {
            _resizeStartCanvasPoint = Mouse.GetPosition(_parentCanvas);
        }
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (DataContext is not HmiControlViewModel vm || !vm.ShowSelectionHandles) return;
        if (sender is not Thumb thumb || thumb.Tag is not string corner) return;

        var managerVm = FindManagerViewModel();
        if (managerVm == null) return;

        double dx = e.HorizontalChange;
        double dy = e.VerticalChange;
        if (_parentCanvas != null)
        {
            Point current = Mouse.GetPosition(_parentCanvas);
            dx = current.X - _resizeStartCanvasPoint.X;
            dy = current.Y - _resizeStartCanvasPoint.Y;
        }

        double x = _resizeStartRect.OldX;
        double y = _resizeStartRect.OldY;
        double w = _resizeStartRect.OldW;
        double h = _resizeStartRect.OldH;

        const double minW = 40;
        const double minH = 36;

        switch (corner)
        {
            case "TopLeft":
                w = System.Math.Max(minW, _resizeStartRect.OldW - dx);
                h = System.Math.Max(minH, _resizeStartRect.OldH - dy);
                x = (_resizeStartRect.OldX + _resizeStartRect.OldW) - w;
                y = (_resizeStartRect.OldY + _resizeStartRect.OldH) - h;
                break;
            case "TopRight":
                w = System.Math.Max(minW, _resizeStartRect.OldW + dx);
                h = System.Math.Max(minH, _resizeStartRect.OldH - dy);
                y = (_resizeStartRect.OldY + _resizeStartRect.OldH) - h;
                break;
            case "BottomLeft":
                w = System.Math.Max(minW, _resizeStartRect.OldW - dx);
                h = System.Math.Max(minH, _resizeStartRect.OldH + dy);
                x = (_resizeStartRect.OldX + _resizeStartRect.OldW) - w;
                break;
            case "BottomRight":
                w = System.Math.Max(minW, _resizeStartRect.OldW + dx);
                h = System.Math.Max(minH, _resizeStartRect.OldH + dy);
                break;
        }

        managerVm.ApplyControlResize(vm, x, y, w, h);
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Thumb thumb && thumb.IsMouseCaptured)
        {
            thumb.ReleaseMouseCapture();
        }

        if (DataContext is not HmiControlViewModel vm || !vm.ShowSelectionHandles) return;
        var managerVm = FindManagerViewModel();
        managerVm?.CommitControlGeometryUndoAction(new[]
        {
            (vm, _resizeStartRect.OldX, _resizeStartRect.OldY, _resizeStartRect.OldW, _resizeStartRect.OldH)
        });
    }

    private Canvas? FindParentCanvas()
    {
        DependencyObject? current = this;
        while (current != null)
        {
            if (current is Canvas canvas && canvas.Name == "HmiCanvas")
            {
                return canvas;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private HmiManagerViewModel? FindManagerViewModel()
    {
        DependencyObject? current = this;
        while (current != null)
        {
            if (current is FrameworkElement fe && fe.DataContext is HmiManagerViewModel managerVm)
            {
                return managerVm;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return Window.GetWindow(this)?.DataContext as HmiManagerViewModel;
    }
}
