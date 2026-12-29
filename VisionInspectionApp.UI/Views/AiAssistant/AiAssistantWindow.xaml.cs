using System.Windows;
using VisionInspectionApp.UI.ViewModels.AiAssistant;

namespace VisionInspectionApp.UI.Views.AiAssistant;

public partial class AiAssistantWindow : Window
{
    public AiAssistantWindow(AiAssistantViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
