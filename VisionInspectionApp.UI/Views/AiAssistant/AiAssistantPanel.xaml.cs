using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionInspectionApp.UI.ViewModels.AiAssistant;

namespace VisionInspectionApp.UI.Views.AiAssistant;

public partial class AiAssistantPanel : UserControl
{
    private AiAssistantViewModel? _vm;
    private bool _syncingPassword;

    public AiAssistantPanel()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.RequestScrollToBottom -= ScrollToBottom;
            _vm.PropertyChanged -= Vm_PropertyChanged;
        }

        _vm = e.NewValue as AiAssistantViewModel;
        if (_vm != null)
        {
            _vm.RequestScrollToBottom += ScrollToBottom;
            _vm.PropertyChanged += Vm_PropertyChanged;
            SyncPasswordBoxFromVm();
        }
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiAssistantViewModel.ProviderApiKeyInput))
        {
            SyncPasswordBoxFromVm();
        }
    }

    private void SyncPasswordBoxFromVm()
    {
        if (_vm == null || _syncingPassword) return;
        _syncingPassword = true;
        try
        {
            if (PwdAiApiKey.Password != (_vm.ProviderApiKeyInput ?? string.Empty))
            {
                PwdAiApiKey.Password = _vm.ProviderApiKeyInput ?? string.Empty;
            }
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void PwdAiApiKey_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm == null || _syncingPassword) return;
        _syncingPassword = true;
        try
        {
            _vm.ProviderApiKeyInput = PwdAiApiKey.Password;
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void ScrollToBottom()
    {
        Dispatcher.BeginInvoke(() => ChatScrollViewer.ScrollToEnd());
    }

    private void TxtAiChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            if (_vm != null && _vm.SendMessageCommand.CanExecute(null))
            {
                _vm.SendMessageCommand.Execute(null);
            }
            e.Handled = true;
        }
    }
}
