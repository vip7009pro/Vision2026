using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VisionInspectionApp.UI.Controls;

public partial class MarkdownTextView : UserControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownTextView),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.Register(
        nameof(BaseFontSize),
        typeof(double),
        typeof(MarkdownTextView),
        new PropertyMetadata(11.5, OnContentPropertyChanged));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public double BaseFontSize
    {
        get => (double)GetValue(BaseFontSizeProperty);
        set => SetValue(BaseFontSizeProperty, value);
    }

    public MarkdownTextView()
    {
        InitializeComponent();
        Loaded += (_, _) => RebuildDocument();

        var dpd = DependencyPropertyDescriptor.FromProperty(ForegroundProperty, typeof(MarkdownTextView));
        dpd?.AddValueChanged(this, (_, _) => RebuildDocument());
    }

    private static void OnContentPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownTextView view)
        {
            view.RebuildDocument();
        }
    }

    private void RebuildDocument()
    {
        if (InnerRichTextBox == null) return;
        var palette = MarkdownThemePalette.FromBrush(Foreground);
        InnerRichTextBox.Document = MarkdownFlowDocumentBuilder.Build(Markdown, palette, BaseFontSize);
    }

    private void InnerRichTextBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = sender
        };
        if (Parent is UIElement parent)
        {
            parent.RaiseEvent(forwarded);
        }
        else
        {
            RaiseEvent(forwarded);
        }
    }
}
