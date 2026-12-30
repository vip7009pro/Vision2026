using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VisionInspectionApp.UI.HMI;
using VisionInspectionApp.UI.Services;
using VisionInspectionApp.UI.ViewModels;

namespace VisionInspectionApp.UI.Views;

public partial class ToolEditorView : UserControl
{
    private bool _isWiring;
    private ToolGraphNodeViewModel? _wireFrom;
    private string _wireFromPort = "Out";
    private Point _wireCurrent;

    private bool _isCanvasPanning;
    private Point _panStartMouse;
    private double _panStartH;
    private double _panStartV;
    private ToolEditorViewModel? _subscribedVm;

    private Dictionary<ToolGraphNodeViewModel, Point>? _multiDragStart;
    private Point _dragStartMouseLogical;
    private const double GridSnapSize = 10.0;

    /// <summary>
    /// PERFORMANCE PHASE 4: Toạ độ neo (X0/X1/X2 và Y0/Y1/Y2) của các node KHÔNG được chọn,
    /// tính MỘT LẦN lúc bắt đầu kéo. Trước đây UpdateSmartSnapLines() tạo mảng mới cho từng node
    /// ở MỖI frame kéo chuột (LINQ Where().ToList() + new double[3] × 2 vòng lặp) gây GC pressure.
    /// </summary>
    private (double X0, double X1, double X2, double Y0, double Y1, double Y2)[]? _snapOtherAnchors;


    private bool _isRangeSelecting;
    private Point _rangeSelectStart;

    public ToolEditorView()
    {
        InitializeComponent();

        AddHandler(Thumb.MouseLeftButtonDownEvent, new MouseButtonEventHandler(AnyNode_MouseLeftButtonDown), true);

        PreviewMouseDown += ToolEditorView_PreviewMouseDown;
        PreviewKeyDown += ToolEditorView_PreviewKeyDown;
        PreviewKeyUp += ToolEditorView_PreviewKeyUp;

        CanvasScrollViewer.PreviewMouseDown += CanvasScrollViewer_PreviewMouseDown;
        CanvasScrollViewer.PreviewMouseMove += CanvasScrollViewer_PreviewMouseMove;
        CanvasScrollViewer.PreviewMouseUp += CanvasScrollViewer_PreviewMouseUp;
        CanvasScrollViewer.LostMouseCapture += CanvasScrollViewer_LostMouseCapture;

        EditorCanvas.PreviewMouseLeftButtonDown += EditorCanvas_PreviewMouseLeftButtonDown;
        EditorCanvas.PreviewMouseLeftButtonUp += EditorCanvas_PreviewMouseLeftButtonUp;

        DataContextChanged += ToolEditorView_DataContextChanged;
        Loaded += (s, e) =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, AutoFitAndCenterGraph);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (DataContext is ToolEditorViewModel vm)
                {
                    ApplyColumnLayout(vm);
                }
            });
        };
    }

    private void JobIntParamTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            e.Handled = true;
            return;
        }
        foreach (char c in e.Text)
        {
            if (!char.IsDigit(c))
            {
                e.Handled = true;
                return;
            }
        }
    }

    private void JobIntParamTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            if (ReferenceEquals(tb, TxtJobStopEa) && string.IsNullOrWhiteSpace(tb.Text))
            {
                tb.Text = "0";
            }
            var be = BindingOperations.GetBindingExpression(tb, TextBox.TextProperty);
            be?.UpdateSource();
        }
    }

    private void JobStopEaTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && string.IsNullOrWhiteSpace(tb.Text))
        {
            tb.Text = "0";
            var be = BindingOperations.GetBindingExpression(tb, TextBox.TextProperty);
            be?.UpdateSource();
        }
    }

    private void ToolEditorView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is ToolEditorViewModel stopEaVm && stopEaVm.IsStopEaPopupVisible)
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
            {
                if (stopEaVm.ConfirmStopEaReachedCommand.CanExecute(null))
                {
                    stopEaVm.ConfirmStopEaReachedCommand.Execute(null);
                }
            }
            e.Handled = true;
            return;
        }

        if (!e.Handled && DataContext is ToolEditorViewModel hmiVm)
        {
            Key actualKey = HmiShortcutHelper.ResolveActualKey(e);
            ModifierKeys mods = HmiShortcutHelper.NormalizeModifiers(Keyboard.Modifiers);
            if (hmiVm.TryHandleHmiShortcutKeyDown(actualKey, mods, e.IsRepeat, Keyboard.FocusedElement as DependencyObject))
            {
                e.Handled = true;
                return;
            }
        }

        // Phím tắt Ctrl + Home: Fit View tất cả các ảnh Preview về mặc định
        if (!e.Handled &&
            HmiShortcutHelper.NormalizeModifiers(e.KeyboardDevice.Modifiers) == ModifierKeys.Control &&
            HmiShortcutHelper.ResolveActualKey(e) == Key.Home &&
            !HmiShortcutHelper.IsTextInputFocused(Keyboard.FocusedElement as DependencyObject) &&
            DataContext is ToolEditorViewModel fitPreviewVm)
        {
            if (!e.IsRepeat)
            {
                fitPreviewVm.FitAllImagePreviews();
            }
            e.Handled = true;
            return;
        }

        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control &&
            e.Key == Key.A &&
            Keyboard.FocusedElement is not TextBoxBase &&
            Keyboard.FocusedElement is not ComboBox { IsEditable: true } &&
            DataContext is ToolEditorViewModel selectionVm)
        {
            selectionVm.SelectAllNodes();
            e.Handled = true;
            return;
        }

        // Phím tắt Ctrl + R: Đổi hướng quét Vertical/Horizontal cho Caliper & EdgePairDetect
        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control &&
            e.Key == Key.R &&
            Keyboard.FocusedElement is not TextBoxBase &&
            Keyboard.FocusedElement is not ComboBox { IsEditable: true } &&
            DataContext is ToolEditorViewModel orientVm)
        {
            orientVm.ToggleToolOrientation();
            e.Handled = true;
            return;
        }

        // Phím tắt Ctrl + F4: Đóng Job đang mở
        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key == Key.F4)
        {
            if (Window.GetWindow(this)?.DataContext is MainWindowViewModel mainVm && mainVm.CloseJobCommand.CanExecute(null))
            {
                mainVm.CloseJobCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (DataContext is ToolEditorViewModel closeVm)
            {
                closeVm.CloseJob();
                e.Handled = true;
                return;
            }
        }

        if (e.KeyboardDevice.Modifiers == ModifierKeys.Control &&
            Keyboard.FocusedElement is not TextBoxBase &&
            Keyboard.FocusedElement is not ComboBox { IsEditable: true } &&
            TryGetToolTypeFromShortcut(e.Key, out var toolType) &&
            DataContext is ToolEditorViewModel vm)
        {
            var position = GraphCanvas.IsMouseOver
                ? GetCanvasLogicalPosition(Mouse.GetPosition(EditorCanvas))
                : new Point(0, 0);
            position.X = Math.Round(position.X / GridSnapSize) * GridSnapSize;
            position.Y = Math.Round(position.Y / GridSnapSize) * GridSnapSize;
            vm.AddNode(toolType, position);
            vm.IsDirty = true;
            EditorCanvas.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && e.OriginalSource is TextBox tb && !tb.AcceptsReturn)
        {
            var be = BindingOperations.GetBindingExpression(tb, TextBox.TextProperty);
            be?.UpdateSource();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void ToolEditorView_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!e.Handled && DataContext is ToolEditorViewModel hmiVm)
        {
            Key actualKey = HmiShortcutHelper.ResolveActualKey(e);
            if (hmiVm.TryHandleHmiShortcutKeyUp(actualKey))
            {
                e.Handled = true;
            }
        }
    }

    private static bool TryGetToolTypeFromShortcut(Key key, out string toolType)
    {
        toolType = key switch
        {
            Key.D1 or Key.NumPad1 => "Preprocess",
            Key.D2 or Key.NumPad2 => "Caliper",
            Key.D3 or Key.NumPad3 => "SegmentLineDistance",
            Key.D4 or Key.NumPad4 => "CodeDetection",
            Key.D5 or Key.NumPad5 => "BlobDetection",
            Key.D6 or Key.NumPad6 => "SurfaceCompare",
            Key.D7 or Key.NumPad7 => "ColorDiff",
            Key.D8 or Key.NumPad8 => "Origin",
            Key.D9 or Key.NumPad9 => "EdgePairDetect",
            Key.D0 or Key.NumPad0 => "ImageSource",
            _ => string.Empty
        };

        return toolType.Length > 0;
    }

    private void ToolEditorView_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox focusedTb)
        {
            var clickedSource = e.OriginalSource as DependencyObject;
            if (clickedSource == null || !IsElementOrDescendant(clickedSource, focusedTb))
            {
                var be = BindingOperations.GetBindingExpression(focusedTb, TextBox.TextProperty);
                be?.UpdateSource();
                Keyboard.ClearFocus();
            }
        }
        else if (Keyboard.FocusedElement is TextBoxBase focusedTbb)
        {
            var clickedSource = e.OriginalSource as DependencyObject;
            if (clickedSource == null || !IsElementOrDescendant(clickedSource, focusedTbb))
            {
                var be = BindingOperations.GetBindingExpression(focusedTbb, TextBox.TextProperty);
                be?.UpdateSource();
                Keyboard.ClearFocus();
            }
        }
    }

    internal static DependencyObject? GetSafeParent(DependencyObject? current)
    {
        if (current is null)
        {
            return null;
        }

        if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(current);
            if (visualParent != null)
            {
                return visualParent;
            }
        }
        else if (current is ContentElement contentElement)
        {
            var contentParent = ContentOperations.GetParent(contentElement);
            if (contentParent != null)
            {
                return contentParent;
            }
        }

        return LogicalTreeHelper.GetParent(current);
    }

    private static bool IsElementOrDescendant(DependencyObject child, DependencyObject parent)
    {
        DependencyObject? current = child;
        while (current != null)
        {
            if (ReferenceEquals(current, parent)) return true;
            current = GetSafeParent(current);
        }
        return false;
    }

    /// <summary>
    /// Kiểm tra xem điểm click có nằm trong vùng các nấc queue (16 nấc / 20 nấc) hoặc nút bấm con (vd: ✕ Live) hay không.
    /// Click vào nấc hoặc nút con sẽ KHÔNG kích hoạt đảo chiều hiển thị 2 thanh queue.
    /// </summary>
    internal bool IsClickExcludedFromQueueBlockToggle(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current != null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            if (ReferenceEquals(current, RecentPartsSlotsContainer) ||
                ReferenceEquals(current, InspectionQueueSlotsContainer))
            {
                return true;
            }

            if (ReferenceEquals(current, RecentPartsQueueBlock) ||
                ReferenceEquals(current, InspectionQueueBlock))
            {
                return false;
            }

            current = GetSafeParent(current);
        }

        return false;
    }

    private void QueueBlock_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (IsClickExcludedFromQueueBlockToggle(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (DataContext is ToolEditorViewModel vm && vm.ToggleQueueDirectionCommand.CanExecute(null))
        {
            vm.ToggleQueueDirectionCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ComboBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ComboBox cb && cb.IsEditable && !cb.IsDropDownOpen)
        {
            var source = e.OriginalSource as DependencyObject;
            if (source is TextBox || source is TextBlock || source?.GetType().Name.Contains("Text") == true)
            {
                cb.IsDropDownOpen = true;
            }
        }
    }

    private void ToolEditorView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedVm != null)
        {
            _subscribedVm.RequestAutoFitGraph -= OnRequestAutoFitGraph;
            _subscribedVm.RequestAutoFitImagePreview -= OnRequestAutoFitImagePreview;
            _subscribedVm.RequestAutoFitRecentSlotPreview -= OnRequestAutoFitRecentSlotPreview;
            _subscribedVm.RequestShowRecentSlotDetailsWindow -= OnRequestShowRecentSlotDetailsWindow;
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (e.NewValue is ToolEditorViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.RequestAutoFitGraph += OnRequestAutoFitGraph;
            _subscribedVm.RequestAutoFitImagePreview += OnRequestAutoFitImagePreview;
            _subscribedVm.RequestAutoFitRecentSlotPreview += OnRequestAutoFitRecentSlotPreview;
            _subscribedVm.RequestShowRecentSlotDetailsWindow += OnRequestShowRecentSlotDetailsWindow;
            _subscribedVm.PropertyChanged += OnViewModelPropertyChanged;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, AutoFitAndCenterGraph);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                ApplyColumnLayout(vm);
                ApplyDebugRowLayout(vm);
            });
        }
    }

    // Sau khi "Quay lại Live": ảnh live có thể được dựng bất đồng bộ (đến trễ vài chục ms),
    // nên ngoài lần fit ngay lập tức, còn fit thêm MỘT lần khi ảnh preview mới thực sự được gán.
    private DateTime _fitOnNextPreviewImageUntil = DateTime.MinValue;
    private DateTime _fitOnNextRecentSlotPreviewUntil = DateTime.MinValue;

    private void OnRequestAutoFitImagePreview()
    {
        _fitOnNextPreviewImageUntil = DateTime.UtcNow.AddSeconds(2);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            PreviewImageViewer?.ResetView();
            MultiCameraPreviewGrid?.ResetAllTileViews();
        });
    }

    private void OnRequestAutoFitRecentSlotPreview()
    {
        _fitOnNextRecentSlotPreviewUntil = DateTime.UtcNow.AddSeconds(2);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            RecentSlotPreviewViewer?.ResetView();
            RecentSlotMultiCameraPreviewGrid?.ResetAllTileViews();
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolEditorViewModel.SelectedNodePreviewImage)
            && _fitOnNextPreviewImageUntil != DateTime.MinValue)
        {
            bool inWindow = DateTime.UtcNow <= _fitOnNextPreviewImageUntil;
            if (!inWindow)
            {
                _fitOnNextPreviewImageUntil = DateTime.MinValue;
            }
            else if (_subscribedVm?.SelectedNodePreviewImage != null)
            {
                _fitOnNextPreviewImageUntil = DateTime.MinValue;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PreviewImageViewer?.ResetView());
            }
        }
        if (e.PropertyName == nameof(ToolEditorViewModel.RecentSlotPreviewImage)
            && _fitOnNextRecentSlotPreviewUntil != DateTime.MinValue)
        {
            bool inWindow = DateTime.UtcNow <= _fitOnNextRecentSlotPreviewUntil;
            if (!inWindow)
            {
                _fitOnNextRecentSlotPreviewUntil = DateTime.MinValue;
            }
            else if (_subscribedVm?.RecentSlotPreviewImage != null)
            {
                _fitOnNextRecentSlotPreviewUntil = DateTime.MinValue;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RecentSlotPreviewViewer?.ResetView());
            }
        }
        if (e.PropertyName is nameof(ToolEditorViewModel.IsToolboxColumnVisible)
            or nameof(ToolEditorViewModel.IsCanvasColumnVisible)
            or nameof(ToolEditorViewModel.IsDebugColumnVisible)
            or nameof(ToolEditorViewModel.IsRunningContinuous))
        {
            if (DataContext is ToolEditorViewModel vm)
            {
                ApplyColumnLayout(vm);
                if (e.PropertyName == nameof(ToolEditorViewModel.IsRunningContinuous))
                {
                    ApplyDebugRowLayout(vm);
                }
            }
        }
    }

    // ==================== TỰ ĐỘNG CO GIÃN CÁC CỘT (FULL WIDTH RESIZE) ====================
    private double _savedToolboxStar = 340.0;
    private double _savedCanvasStar = 450.0;
    private double _savedPreviewStar = 650.0;
    private double _savedDebugStar = 450.0;

    private void MainSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        NormalizeColumnWidthsToStar();
    }

    private void DebugRowSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm || !vm.IsRunningContinuous) return;
        ApplyDebugRowLayout(vm);
    }

    private void ApplyDebugRowLayout(ToolEditorViewModel vm)
    {
        if (RowDebugResults == null || RowDebugSlotPreview == null) return;
        if (vm.IsRunningContinuous)
        {
            vm.DebugResultsRowHeight = new GridLength(0);
            vm.DebugSlotPreviewRowHeight = new GridLength(1.0, GridUnitType.Star);
        }
        else
        {
            vm.DebugResultsRowHeight = new GridLength(1.0, GridUnitType.Star);
            vm.DebugSlotPreviewRowHeight = new GridLength(0);
        }
    }

    private void NormalizeColumnWidthsToStar()
    {
        if (DataContext is not ToolEditorViewModel vm) return;

        // Lưu kích thước thực tế sau khi người dùng kéo splitter (chỉ khi không ở chế độ chạy liên tục 50/50)
        if (!vm.IsRunningContinuous)
        {
            if (vm.IsToolboxColumnVisible && ColToolbox.ActualWidth > 30)
                _savedToolboxStar = ColToolbox.ActualWidth;

            if (vm.IsCanvasColumnVisible && ColCanvas.ActualWidth > 30)
                _savedCanvasStar = ColCanvas.ActualWidth;

            if (ColPreview.ActualWidth > 30)
                _savedPreviewStar = ColPreview.ActualWidth;

            if (vm.IsDebugColumnVisible && ColDebug.ActualWidth > 30)
                _savedDebugStar = ColDebug.ActualWidth;
        }

        // Ép lại các cột đang hiển thị thành Star tương ứng với kích thước vừa kéo
        // loại bỏ hoàn toàn các giá trị Pixel cục bộ do GridSplitter gán vào DependencyProperty Width
        ApplyColumnLayout(vm);
    }

    private void ApplyColumnLayout(ToolEditorViewModel vm)
    {
        // 0. Khi chạy liên tục: Tự động ẩn Cột 1 (Toolbox) & Cột 2 (Canvas), chỉ hiển thị Cột 3 (Preview) & Cột 4 (Debug) tỷ lệ 50/50
        if (vm.IsRunningContinuous && !vm.IsToolboxColumnVisible && !vm.IsCanvasColumnVisible && vm.IsDebugColumnVisible)
        {
            // Cột Toolbox (Cột 0 & Splitter Cột 1)
            ColToolbox.MinWidth = 0;
            ColToolbox.Width = new GridLength(0);
            ColToolboxSplitter.Width = new GridLength(0);
            if (SplitterToolbox != null) SplitterToolbox.Visibility = Visibility.Collapsed;

            // Cột Canvas (Cột 2 & Splitter Cột 3)
            ColCanvas.MinWidth = 0;
            ColCanvas.Width = new GridLength(0);
            ColCanvasSplitter.Width = new GridLength(0);
            if (SplitterCanvas != null) SplitterCanvas.Visibility = Visibility.Collapsed;

            // Cột Preview (Cột 4) và Cột Debug (Cột 6) tỷ lệ 50/50
            ColPreview.MinWidth = 250;
            ColPreview.Width = new GridLength(1.0, GridUnitType.Star);

            ColDebug.MinWidth = 220;
            ColDebug.Width = new GridLength(1.0, GridUnitType.Star);
            ColDebugSplitter.Width = new GridLength(4);
            if (SplitterDebug != null) SplitterDebug.Visibility = Visibility.Visible;
            return;
        }

        // 1. Cột Toolbox (Cột 0 & Splitter Cột 1)
        if (vm.IsToolboxColumnVisible)
        {
            ColToolbox.MinWidth = 220;
            ColToolbox.Width = new GridLength(Math.Max(100, _savedToolboxStar), GridUnitType.Star);
            ColToolboxSplitter.Width = new GridLength(4);
            if (SplitterToolbox != null) SplitterToolbox.Visibility = Visibility.Visible;
        }
        else
        {
            if (ColToolbox.ActualWidth > 30) _savedToolboxStar = ColToolbox.ActualWidth;
            ColToolbox.MinWidth = 0;
            ColToolbox.Width = new GridLength(0);
            ColToolboxSplitter.Width = new GridLength(0);
            if (SplitterToolbox != null) SplitterToolbox.Visibility = Visibility.Collapsed;
        }

        // 2. Cột Canvas (Cột 2 & Splitter Cột 3)
        if (vm.IsCanvasColumnVisible)
        {
            ColCanvas.MinWidth = 200;
            ColCanvas.Width = new GridLength(Math.Max(100, _savedCanvasStar), GridUnitType.Star);
            ColCanvasSplitter.Width = new GridLength(4);
            if (SplitterCanvas != null) SplitterCanvas.Visibility = Visibility.Visible;
        }
        else
        {
            if (ColCanvas.ActualWidth > 30) _savedCanvasStar = ColCanvas.ActualWidth;
            ColCanvas.MinWidth = 0;
            ColCanvas.Width = new GridLength(0);
            ColCanvasSplitter.Width = new GridLength(0);
            if (SplitterCanvas != null) SplitterCanvas.Visibility = Visibility.Collapsed;
        }

        // 3. Cột Preview (Cột 4 - Luôn hiển thị)
        ColPreview.MinWidth = 250;
        ColPreview.Width = new GridLength(Math.Max(100, _savedPreviewStar), GridUnitType.Star);

        // 4. Cột Debug (Cột 6 & Splitter Cột 5)
        if (vm.IsDebugColumnVisible)
        {
            ColDebug.MinWidth = 220;
            ColDebug.Width = new GridLength(Math.Max(100, _savedDebugStar), GridUnitType.Star);
            ColDebugSplitter.Width = new GridLength(4);
            if (SplitterDebug != null) SplitterDebug.Visibility = Visibility.Visible;
        }
        else
        {
            if (ColDebug.ActualWidth > 30) _savedDebugStar = ColDebug.ActualWidth;
            ColDebug.MinWidth = 0;
            ColDebug.Width = new GridLength(0);
            ColDebugSplitter.Width = new GridLength(0);
            if (SplitterDebug != null) SplitterDebug.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRequestAutoFitGraph()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, AutoFitAndCenterGraph);
    }

    private void Edge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (sender is not FrameworkElement fe)
        {
            return;
        }

        if (fe.DataContext is not ToolGraphEdgeViewModel edge)
        {
            return;
        }

        vm.SelectEdge(edge);
        EditorCanvas.Focus();
        e.Handled = true;
    }

    private void AnyNode_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        var d = e.OriginalSource as DependencyObject;
        while (d is not null)
        {
            if (d is Thumb t && t.DataContext is ToolGraphNodeViewModel n)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
                {
                    vm.ToggleNodeSelection(n);
                }
                else if (!n.IsSelected)
                {
                    vm.SelectedNode = n;
                }

                EditorCanvas.Focus();
                e.Handled = true;
                return;
            }

            d = GetSafeParent(d);
        }
    }

    private void EditorCanvas_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isWiring || _isCanvasPanning)
        {
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        // Only start range selection when clicking on empty canvas (not on node/edge/port).
        if (IsMouseOverInteractiveElement(e.GetPosition(EditorCanvas)))
        {
            return;
        }

        // If holding Ctrl or Shift on empty canvas, start box range selection
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
        {
            _isRangeSelecting = true;
            _rangeSelectStart = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));

            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            {
                vm.ClearNodeSelection();
                vm.SelectedNode = null;
            }

            UpdateSelectionRect(_rangeSelectStart, _rangeSelectStart);
            SelectionRect.Visibility = Visibility.Visible;
            EditorCanvas.CaptureMouse();
            EditorCanvas.Focus();
            e.Handled = true;
        }
    }

    private void EditorCanvas_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isRangeSelecting)
        {
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            _isRangeSelecting = false;
            SelectionRect.Visibility = Visibility.Collapsed;
            EditorCanvas.ReleaseMouseCapture();
            return;
        }

        var end = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));
        var rect = MakeRect(_rangeSelectStart, end);

        foreach (var n in vm.Nodes)
        {
            var nb = new Rect(n.X, n.Y, ToolGraphNodeViewModel.DefaultNodeWidth, n.NodeHeight);
            if (rect.IntersectsWith(nb))
            {
                if (!n.IsSelected)
                {
                    vm.ToggleNodeSelection(n);
                }
            }
        }

        _isRangeSelecting = false;
        SelectionRect.Visibility = Visibility.Collapsed;
        EditorCanvas.ReleaseMouseCapture();
        e.Handled = true;
    }

    private System.Windows.Point _dragStartPoint;

    private void ToolboxList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
    }

    private void ToolboxList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var diff = _dragStartPoint - e.GetPosition(null);
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var d = e.OriginalSource as DependencyObject;
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ScrollBar) return;
            d = GetSafeParent(d);
        }

        if (sender is not ListBox lb)
        {
            return;
        }

        string? type = lb.SelectedItem switch
        {
            string s => s,
            ToolboxItemModel item => item.Name,
            _ => lb.SelectedItem?.ToString()
        };

        if (string.IsNullOrWhiteSpace(type))
        {
            return;
        }

        DragDrop.DoDragDrop(lb, new DataObject(DataFormats.StringFormat, type), DragDropEffects.Copy);
    }

    private void EditorCanvas_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (!e.Data.GetDataPresent(DataFormats.StringFormat))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.StringFormat) is not string type || string.IsNullOrWhiteSpace(type))
        {
            return;
        }

        var pos = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));
        pos.X = Math.Round(pos.X / GridSnapSize) * GridSnapSize;
        pos.Y = Math.Round(pos.Y / GridSnapSize) * GridSnapSize;
        vm.AddNode(type, pos);
        vm.IsDirty = true;
    }

    private void NodeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb t || t.DataContext is not ToolGraphNodeViewModel n)
        {
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (!n.IsSelected)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                vm.ToggleNodeSelection(n);
            }
            else
            {
                vm.SelectedNode = n;
            }
        }

        _dragStartMouseLogical = GetCanvasLogicalPosition(Mouse.GetPosition(EditorCanvas));
        _multiDragStart = vm.SelectedNodes.ToDictionary(x => x, x => new Point(x.X, x.Y));

        // PERFORMANCE PHASE 4: precompute anchors của các node không được chọn (1 lần cho cả thao tác kéo).
        _snapOtherAnchors = vm.Nodes
            .Where(x => !x.IsSelected)
            .Select(x =>
            {
                var h = x.NodeHeight > 0 ? x.NodeHeight : 100.0;
                return (x.X, x.X + NodeStandardWidth / 2.0, x.X + NodeStandardWidth,
                        x.Y, x.Y + h / 2.0, x.Y + h);
            })
            .ToArray();
    }

    private void NodeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb t || t.DataContext is not ToolGraphNodeViewModel n)
        {
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (_multiDragStart is null)
        {
            _multiDragStart = vm.SelectedNodes.ToDictionary(x => x, x => new Point(x.X, x.Y));
            _dragStartMouseLogical = GetCanvasLogicalPosition(Mouse.GetPosition(EditorCanvas));
        }

        var currentMouseLogical = GetCanvasLogicalPosition(Mouse.GetPosition(EditorCanvas));
        double totalDx = currentMouseLogical.X - _dragStartMouseLogical.X;
        double totalDy = currentMouseLogical.Y - _dragStartMouseLogical.Y;

        if (!_multiDragStart.TryGetValue(n, out var primaryStartPos))
        {
            primaryStartPos = new Point(n.X, n.Y);
        }

        double rawPrimaryX = primaryStartPos.X + totalDx;
        double rawPrimaryY = primaryStartPos.Y + totalDy;

        UpdateSmartSnapLines(vm, n, rawPrimaryX, rawPrimaryY, out double snappedPrimaryX, out double snappedPrimaryY);

        double deltaX = snappedPrimaryX - primaryStartPos.X;
        double deltaY = snappedPrimaryY - primaryStartPos.Y;

        foreach (var (node, startPos) in _multiDragStart)
        {
            node.X = Math.Round((startPos.X + deltaX) / GridSnapSize) * GridSnapSize;
            node.Y = Math.Round((startPos.Y + deltaY) / GridSnapSize) * GridSnapSize;
        }
    }

    private const double SmartSnapTolerance = 7.0;
    private const double NodeStandardWidth = ToolGraphNodeViewModel.DefaultNodeWidth;

    private void UpdateSmartSnapLines(ToolEditorViewModel vm, ToolGraphNodeViewModel primaryNode, double rawPrimaryX, double rawPrimaryY, out double snappedPrimaryX, out double snappedPrimaryY)
    {
        snappedPrimaryX = Math.Round(rawPrimaryX / GridSnapSize) * GridSnapSize;
        snappedPrimaryY = Math.Round(rawPrimaryY / GridSnapSize) * GridSnapSize;

        // PERFORMANCE PHASE 4: dùng anchors đã precompute từ DragStarted (không LINQ/mảng mỗi frame).
        var others = _snapOtherAnchors;
        if (others is null || others.Length == 0)
        {
            HideSnapLines();
            return;
        }

        double primaryH = primaryNode.NodeHeight > 0 ? primaryNode.NodeHeight : 100.0;

        // 3 điểm neo của node đang kéo (X) và (Y) — tính bằng biến cục bộ, không cấp phát mảng.
        double pX0 = rawPrimaryX;
        double pX1 = rawPrimaryX + NodeStandardWidth / 2.0;
        double pX2 = rawPrimaryX + NodeStandardWidth;

        double pY0 = rawPrimaryY;
        double pY1 = rawPrimaryY + primaryH / 2.0;
        double pY2 = rawPrimaryY + primaryH;

        const double offsetX0 = 0.0;
        const double offsetX1 = NodeStandardWidth / 2.0;
        const double offsetX2 = NodeStandardWidth;
        const double offsetY0 = 0.0;
        double offsetY1 = primaryH / 2.0;
        double offsetY2 = primaryH;

        double bestDx = SmartSnapTolerance + 1.0;
        double? vSnapLineX = null;
        double vMinY = double.MaxValue;
        double vMaxY = double.MinValue;
        double? vSnapXVal = null;

        double bestDy = SmartSnapTolerance + 1.0;
        double? hSnapLineY = null;
        double hMinX = double.MaxValue;
        double hMaxX = double.MinValue;
        double? hSnapYVal = null;

        // Local functions: không cấp phát mảng/tuple, giữ nguyên thứ tự duyệt của bản gốc
        // để kết quả snap (kể cả khi hòa khoảng cách) không thay đổi.
        void ConsiderX(double otherX, double primaryVal, double primaryOffset, double otherTop, double otherBottom)
        {
            double diff = Math.Abs(primaryVal - otherX);
            if (diff >= bestDx)
            {
                return;
            }

            bestDx = diff;
            vSnapLineX = otherX;
            vSnapXVal = otherX - primaryOffset;

            double otherH = otherBottom - otherTop;
            vMinY = Math.Min(vMinY, Math.Min(rawPrimaryY, otherTop) - 30.0);
            vMaxY = Math.Max(vMaxY, Math.Max(rawPrimaryY + primaryH, otherTop + otherH) + 30.0);
        }

        void ConsiderY(double otherY, double primaryVal, double primaryOffset, double otherLeft, double otherRight)
        {
            double diff = Math.Abs(primaryVal - otherY);
            if (diff >= bestDy)
            {
                return;
            }

            bestDy = diff;
            hSnapLineY = otherY;
            hSnapYVal = otherY - primaryOffset;

            double otherW = otherRight - otherLeft;
            hMinX = Math.Min(hMinX, Math.Min(rawPrimaryX, otherLeft) - 30.0);
            hMaxX = Math.Max(hMaxX, Math.Max(rawPrimaryX + NodeStandardWidth, otherLeft + otherW) + 30.0);
        }

        foreach (var other in others)
        {
            // Trục dọc (snap X): primary 0 -> 1 -> 2, mỗi primary so với X0, X1, X2 của node kia.
            ConsiderX(other.X0, pX0, offsetX0, other.Y0, other.Y2);
            ConsiderX(other.X1, pX0, offsetX0, other.Y0, other.Y2);
            ConsiderX(other.X2, pX0, offsetX0, other.Y0, other.Y2);
            ConsiderX(other.X0, pX1, offsetX1, other.Y0, other.Y2);
            ConsiderX(other.X1, pX1, offsetX1, other.Y0, other.Y2);
            ConsiderX(other.X2, pX1, offsetX1, other.Y0, other.Y2);
            ConsiderX(other.X0, pX2, offsetX2, other.Y0, other.Y2);
            ConsiderX(other.X1, pX2, offsetX2, other.Y0, other.Y2);
            ConsiderX(other.X2, pX2, offsetX2, other.Y0, other.Y2);

            // Trục ngang (snap Y): primary 0 -> 1 -> 2, mỗi primary so với Y0, Y1, Y2 của node kia.
            ConsiderY(other.Y0, pY0, offsetY0, other.X0, other.X2);
            ConsiderY(other.Y1, pY0, offsetY0, other.X0, other.X2);
            ConsiderY(other.Y2, pY0, offsetY0, other.X0, other.X2);
            ConsiderY(other.Y0, pY1, offsetY1, other.X0, other.X2);
            ConsiderY(other.Y1, pY1, offsetY1, other.X0, other.X2);
            ConsiderY(other.Y2, pY1, offsetY1, other.X0, other.X2);
            ConsiderY(other.Y0, pY2, offsetY2, other.X0, other.X2);
            ConsiderY(other.Y1, pY2, offsetY2, other.X0, other.X2);
            ConsiderY(other.Y2, pY2, offsetY2, other.X0, other.X2);
        }

        if (bestDx <= SmartSnapTolerance && vSnapXVal.HasValue)
        {
            snappedPrimaryX = vSnapXVal.Value;
        }
        else
        {
            vSnapLineX = null;
        }

        if (bestDy <= SmartSnapTolerance && hSnapYVal.HasValue)
        {
            snappedPrimaryY = hSnapYVal.Value;
        }
        else
        {
            hSnapLineY = null;
        }

        if (vSnapLineX.HasValue || hSnapLineY.HasValue)
        {
            var group = new GeometryGroup();
            if (vSnapLineX.HasValue)
            {
                group.Children.Add(new LineGeometry(new Point(vSnapLineX.Value, vMinY), new Point(vSnapLineX.Value, vMaxY)));
            }
            if (hSnapLineY.HasValue)
            {
                group.Children.Add(new LineGeometry(new Point(hMinX, hSnapLineY.Value), new Point(hMaxX, hSnapLineY.Value)));
            }
            group.Freeze();

            SnapLinesPath.Data = group;
            SnapLinesPath.Visibility = Visibility.Visible;
        }
        else
        {
            HideSnapLines();
        }
    }

    private void HideSnapLines()
    {
        SnapLinesPath.Visibility = Visibility.Collapsed;
        SnapLinesPath.Data = null;
    }

    private void NodeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        HideSnapLines();
        _snapOtherAnchors = null;
        if (DataContext is ToolEditorViewModel vm && _multiDragStart is not null && _multiDragStart.Count > 0)
        {
            // Ensure final positions are perfectly snapped to grid
            foreach (var node in vm.SelectedNodes)
            {
                node.X = Math.Round(node.X / GridSnapSize) * GridSnapSize;
                node.Y = Math.Round(node.Y / GridSnapSize) * GridSnapSize;
            }

            var startPositions = _multiDragStart;
            var endPositions = startPositions.Keys.ToDictionary(x => x, x => new Point(x.X, x.Y));
            bool hasMoved = startPositions.Any(kv => Math.Abs(kv.Value.X - endPositions[kv.Key].X) > 0.1 || Math.Abs(kv.Value.Y - endPositions[kv.Key].Y) > 0.1);
            if (hasMoved)
            {
                vm.UndoManager.Execute(new UndoRedoManager.DelegateAction(
                    doAction: () =>
                    {
                        foreach (var (node, pos) in endPositions)
                        {
                            node.X = pos.X;
                            node.Y = pos.Y;
                        }
                        vm.NotifyCanvasNodesMoved();
                    },
                    undoAction: () =>
                    {
                        foreach (var (node, pos) in startPositions)
                        {
                            node.X = pos.X;
                            node.Y = pos.Y;
                        }
                        vm.NotifyCanvasNodesMoved();
                    }
                ));
            }
        }
        _multiDragStart = null;
    }

    private void NodeThumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (sender is not Thumb t)
        {
            return;
        }

        if (t.DataContext is ToolGraphNodeViewModel n)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                vm.ToggleNodeSelection(n);
            }
            else if (!n.IsSelected)
            {
                vm.SelectedNode = n;
            }
            e.Handled = true;
        }
    }

    private void CanvasScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm || CanvasScrollViewer is null)
        {
            return;
        }

        var isMiddle = e.ChangedButton == MouseButton.Middle;
        var isLeftOnBg = e.ChangedButton == MouseButton.Left &&
                         !IsMouseOverInteractiveElement(e.GetPosition(EditorCanvas)) &&
                         (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;

        if (isMiddle || isLeftOnBg)
        {
            _isCanvasPanning = true;
            _panStartMouse = e.GetPosition(this);
            _panStartH = CanvasScrollViewer.HorizontalOffset;
            _panStartV = CanvasScrollViewer.VerticalOffset;
            CanvasScrollViewer.CaptureMouse();
            e.Handled = true;
        }
    }

    private void CanvasScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isCanvasPanning || CanvasScrollViewer is null)
        {
            if (_isRangeSelecting)
            {
                var cur = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));
                UpdateSelectionRect(_rangeSelectStart, cur);
                e.Handled = true;
            }
            return;
        }

        var curMouse = e.GetPosition(this);
        var dx = curMouse.X - _panStartMouse.X;
        var dy = curMouse.Y - _panStartMouse.Y;

        CanvasScrollViewer.ScrollToHorizontalOffset(_panStartH - dx);
        CanvasScrollViewer.ScrollToVerticalOffset(_panStartV - dy);
        e.Handled = true;
    }

    private void CanvasScrollViewer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isCanvasPanning)
        {
            StopCanvasPan();
            e.Handled = true;
        }
    }

    private void CanvasScrollViewer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        StopCanvasPan();
    }

    private void StopCanvasPan()
    {
        _isCanvasPanning = false;
        if (CanvasScrollViewer != null && CanvasScrollViewer.IsMouseCaptured)
        {
            CanvasScrollViewer.ReleaseMouseCapture();
        }
    }

    private void OutPort_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (sender is not FrameworkElement fe)
        {
            return;
        }

        // The ellipse DataContext is NodePortViewModel (from ItemsControl).
        if (fe.DataContext is not NodePortViewModel port)
        {
            return;
        }

        var n = port.Node;

        if (e.ClickCount == 2)
        {
            vm.ShowPortValueDialog(n, port.Name);
            e.Handled = true;
            return;
        }

        vm.SelectedNode = n;

        _isWiring = true;
        _wireFrom = n;
        _wireFromPort = port.Name;
        _wireCurrent = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));

        WirePreviewPath.Visibility = Visibility.Visible;
        UpdateWirePreview(GetOutPortPosition(n, _wireFromPort), _wireCurrent);

        EditorCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void EditorCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isWiring || _wireFrom is null)
        {
            return;
        }

        _wireCurrent = GetCanvasLogicalPosition(e.GetPosition(EditorCanvas));
        UpdateWirePreview(GetOutPortPosition(_wireFrom, _wireFromPort), _wireCurrent);
    }

    private void EditorCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isWiring)
        {
            if (DataContext is ToolEditorViewModel vm0)
            {
                // Click on empty canvas clears edge selection.
                vm0.SelectedEdge = null;
            }
            EditorCanvas.Focus();
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            CancelWiring();
            return;
        }

        var hit = FindHitInPort(e.GetPosition(EditorCanvas));
        if (hit is not null && _wireFrom is not null)
        {
            var (node, portName) = hit.Value;
            vm.CreateEdge(_wireFrom, node, fromPort: _wireFromPort, toPort: portName);
        }

        CancelWiring();
        e.Handled = true;
    }

    private void EditorCanvas_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (DataContext is ToolEditorViewModel vmEsc)
            {
                vmEsc.ClearNodeSelection();
                vmEsc.SelectedNode = null;
                vmEsc.SelectedEdge = null;
            }
            SelectionRect.Visibility = Visibility.Collapsed;
            _isRangeSelecting = false;
            EditorCanvas.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Delete)
        {
            return;
        }

        if (DataContext is not ToolEditorViewModel vm)
        {
            return;
        }

        if (vm.SelectedEdge is not null)
        {
            if (vm.DeleteSelectedEdgeCommand.CanExecute(null))
            {
                vm.DeleteSelectedEdgeCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (vm.SelectedNode is not null)
        {
            if (vm.DeleteSelectedNodeCommand.CanExecute(null))
            {
                vm.DeleteSelectedNodeCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void CancelWiring()
    {
        _isWiring = false;
        _wireFrom = null;
        WirePreviewPath.Data = null;
        WirePreviewPath.Visibility = Visibility.Collapsed;
        EditorCanvas.ReleaseMouseCapture();
    }

    private (ToolGraphNodeViewModel Node, string PortName)? FindHitInPort(Point canvasPoint)
    {
        // When mouse is captured by canvas, the port control won't receive MouseUp.
        // We solve it by hit-testing the visual tree under the cursor.
        var result = VisualTreeHelper.HitTest(EditorCanvas, canvasPoint);
        var d = result?.VisualHit as DependencyObject;

        while (d is not null)
        {
            if (d is FrameworkElement fe)
            {
                if (fe.Tag is string tag && tag.StartsWith("InPort:", StringComparison.OrdinalIgnoreCase))
                {
                    var portName = tag.Substring("InPort:".Length);
                    if (fe.DataContext is NodePortViewModel p)
                    {
                        return (p.Node, portName);
                    }
                }
            }

            d = GetSafeParent(d);
        }

        return null;
    }

    private void EditorCanvas_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is not ToolEditorViewModel vm || CanvasScrollViewer is null)
        {
            return;
        }

        var oldZoom = vm.CanvasZoom;
        var zoomFactor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        var newZoom = Math.Clamp(oldZoom * zoomFactor, 0.1, 4.0);
        if (Math.Abs(newZoom - oldZoom) < 0.0000001)
        {
            return;
        }

        var mouseInViewport = e.GetPosition(CanvasScrollViewer);

        var contentX = (CanvasScrollViewer.HorizontalOffset + mouseInViewport.X) / oldZoom;
        var contentY = (CanvasScrollViewer.VerticalOffset + mouseInViewport.Y) / oldZoom;

        vm.CanvasZoom = newZoom;
        // Bỏ UpdateLayout() đồng bộ trên EditorCanvas 10.000x10.000 để tránh block UI thread;
        // điều hướng ScrollViewer trực tiếp và để WPF xử lý layout trên Render pass tự nhiên.
        CanvasScrollViewer.ScrollToHorizontalOffset(contentX * newZoom - mouseInViewport.X);
        CanvasScrollViewer.ScrollToVerticalOffset(contentY * newZoom - mouseInViewport.Y);

        e.Handled = true;
    }

    private Point GetCanvasLogicalPosition(Point pEditorCanvas)
    {
        return new Point(pEditorCanvas.X - 3000.0, pEditorCanvas.Y - 3000.0);
    }

    private bool IsMouseOverInteractiveElement(Point canvasPoint)
    {
        if (EditorCanvas == null) return false;
        var result = VisualTreeHelper.HitTest(EditorCanvas, canvasPoint);
        var d = result?.VisualHit as DependencyObject;

        while (d is not null && d != EditorCanvas)
        {
            if (d is Thumb || d is System.Windows.Shapes.Path || d is System.Windows.Shapes.Ellipse)
            {
                return true;
            }

            d = GetSafeParent(d);
        }

        return false;
    }

    private static Rect MakeRect(Point a, Point b)
    {
        var x1 = Math.Min(a.X, b.X);
        var y1 = Math.Min(a.Y, b.Y);
        var x2 = Math.Max(a.X, b.X);
        var y2 = Math.Max(a.Y, b.Y);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }

    private void UpdateSelectionRect(Point a, Point b)
    {
        var r = MakeRect(a, b);
        Canvas.SetLeft(SelectionRect, r.X);
        Canvas.SetTop(SelectionRect, r.Y);
        SelectionRect.Width = r.Width;
        SelectionRect.Height = r.Height;
    }

    private static Point GetOutPortPosition(ToolGraphNodeViewModel node, string portName)
    {
        node.EnsurePortsInitialized();
        var cy = node.GetOutPortCenterY(portName);
        return new Point(node.X + ToolGraphNodeViewModel.DefaultNodeWidth + ToolGraphNodeViewModel.PortAnchorOverhang, node.Y + cy);
    }

    private void UpdateWirePreview(Point p1, Point p2)
    {
        var fig = new PathFigure { StartPoint = p1, IsClosed = false, IsFilled = false };
        double dx = Math.Abs(p2.X - p1.X);
        double dy = Math.Abs(p2.Y - p1.Y);
        double dist = Math.Sqrt(dx * dx + dy * dy);
        double smoothness = Math.Max(20.0, Math.Min(dist * 0.4, 120.0));

        Point cp1, cp2;
        if (Math.Abs(p2.Y - p1.Y) > Math.Abs(p2.X - p1.X) * 0.8)
        {
            double sign = p2.Y >= p1.Y ? 1.0 : -1.0;
            cp1 = new Point(p1.X, p1.Y + smoothness * sign);
            cp2 = new Point(p2.X, p2.Y - smoothness * sign);
        }
        else
        {
            double sign = p2.X >= p1.X ? 1.0 : -1.0;
            cp1 = new Point(p1.X + smoothness * sign, p1.Y);
            cp2 = new Point(p2.X - smoothness * sign, p2.Y);
        }

        fig.Segments.Add(new BezierSegment(cp1, cp2, p2, true));
        WirePreviewPath.Data = new PathGeometry(new[] { fig });
    }

    public void AutoFitAndCenterGraph()
    {
        StopCanvasPan();

        if (DataContext is not ToolEditorViewModel vm || vm.Nodes.Count == 0 || CanvasScrollViewer == null)
        {
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var n in vm.Nodes)
        {
            if (n.X < minX) minX = n.X;
            if (n.Y < minY) minY = n.Y;
            if (n.X + ToolGraphNodeViewModel.DefaultNodeWidth > maxX) maxX = n.X + ToolGraphNodeViewModel.DefaultNodeWidth;
            double nh = n.NodeHeight > 0 ? n.NodeHeight : 80.0;
            if (n.Y + nh > maxY) maxY = n.Y + nh;
        }

        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        const double padding = 80.0;
        const double baseOffset = 3000.0;

        double contentW = (maxX - minX) + padding * 2.0;
        double contentH = (maxY - minY) + padding * 2.0;

        double viewW = CanvasScrollViewer.ActualWidth > 0 ? CanvasScrollViewer.ActualWidth : 800.0;
        double viewH = CanvasScrollViewer.ActualHeight > 0 ? CanvasScrollViewer.ActualHeight : 600.0;

        double scaleX = viewW / contentW;
        double scaleY = viewH / contentH;
        double fitZoom = Math.Min(scaleX, scaleY);
        fitZoom = Math.Clamp(fitZoom, 0.3, 1.5);

        vm.CanvasZoom = fitZoom;

        double graphCenterX = (baseOffset + (minX + maxX) / 2.0) * fitZoom;
        double graphCenterY = (baseOffset + (minY + maxY) / 2.0) * fitZoom;

        CanvasScrollViewer.ScrollToHorizontalOffset(Math.Max(0, graphCenterX - viewW / 2.0));
        CanvasScrollViewer.ScrollToVerticalOffset(Math.Max(0, graphCenterY - viewH / 2.0));
    }

    private void BtnFitView_Click(object sender, RoutedEventArgs e)
    {
        AutoFitAndCenterGraph();
    }

    private void BtnFitImagePreview_Click(object sender, RoutedEventArgs e)
    {
        PreviewImageViewer?.ResetView();
        MultiCameraPreviewGrid?.ResetAllTileViews();
    }

    private RecentSlotDetailWindow? _recentSlotDetailWindow;

    private void OnRequestShowRecentSlotDetailsWindow()
    {
        if (_subscribedVm == null) return;

        if (_recentSlotDetailWindow != null && (_recentSlotDetailWindow.IsVisible || _recentSlotDetailWindow.IsLoaded))
        {
            if (_recentSlotDetailWindow.WindowState == WindowState.Minimized)
            {
                _recentSlotDetailWindow.WindowState = WindowState.Normal;
            }
            _recentSlotDetailWindow.Activate();
            return;
        }

        var win = new RecentSlotDetailWindow(
            _subscribedVm.RecentSlotDetails,
            () => _subscribedVm?.OpenRecentPartImageFolder());

        var parentWin = Window.GetWindow(this);
        if (parentWin != null && parentWin != win && parentWin.IsLoaded)
        {
            win.Owner = parentWin;
        }

        _recentSlotDetailWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_recentSlotDetailWindow, win))
            {
                _recentSlotDetailWindow = null;
            }
        };
        win.Show();
    }

    private void BtnFitRecentSlotPreview_Click(object sender, RoutedEventArgs e)
    {
        RecentSlotPreviewViewer?.ResetView();
        RecentSlotMultiCameraPreviewGrid?.ResetAllTileViews();
    }

    private void BtnGlobalPreprocess_Click(object sender, RoutedEventArgs e)
    {
        var parentWin = Window.GetWindow(this);
        var window = new GlobalPreprocessWindow
        {
            DataContext = this.DataContext
        };
        if (parentWin != null && parentWin != window && parentWin.IsLoaded)
        {
            window.Owner = parentWin;
        }
        if (DataContext is ToolEditorViewModel vm && !vm.IsRunningFolderFlow)
        {
            vm.SchedulePreprocessPreviewUpdate();
        }
        window.Show();
    }

    private void BtnCaliperRoi_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm)
        {
            vm.SelectCaliperRoi();
        }
    }

    private void BtnCaliperSearchRoi_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm)
        {
            vm.SelectCaliperRoi();
        }
    }

    private void BtnCaliperStripRoi_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm)
        {
            vm.SelectCaliperRoi();
        }
    }

    private void TimingBreakdownScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv && sv.ScrollableWidth > 0)
        {
            // Cuộn ngang mượt theo hướng lăn chuột: lăn xuống (Delta < 0) cuộn sang phải, lăn lên (Delta > 0) cuộn sang trái
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private void SurfaceCompareDebugImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm && sender is FrameworkElement fe && fe.Tag is string kind)
        {
            vm.OpenSurfaceCompareDebugPopup(kind);
            e.Handled = true;
        }
    }

    private void ContourCompareDebugImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ToolEditorViewModel vm && sender is FrameworkElement fe && fe.Tag is string kind)
        {
            vm.OpenContourCompareDebugPopup(kind);
            e.Handled = true;
        }
    }
}
