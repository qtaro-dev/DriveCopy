using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;

namespace DriveCopy.App.ViewModels;

public enum MessageDialogSeverity
{
    Info,
    Warning,
    Error
}

public sealed class MessageDialogViewModel : ViewModelBase
{
    public MessageDialogViewModel(string title, string message, MessageDialogSeverity severity)
    {
        Title = title;
        Message = message;
        Severity = severity;
        BadgeText = severity switch
        {
            MessageDialogSeverity.Error => UiStrings.MessageBadgeError,
            MessageDialogSeverity.Warning => UiStrings.MessageBadgeWarning,
            _ => UiStrings.MessageBadgeInfo
        };
        OkCommand = new RelayCommand(() => RequestClose?.Invoke());
    }

    public string Title { get; }
    public string Message { get; }
    public MessageDialogSeverity Severity { get; }
    public string BadgeText { get; }
    public ICommand OkCommand { get; }

    public event Action? RequestClose;
}
