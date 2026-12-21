using System.IO;
using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Security;

namespace DriveCopy.App.ViewModels;

public sealed class OAuthSetupViewModel : ViewModelBase
{
    private readonly IDialogService _dialogService;
    private string _clientId = string.Empty;
    private string _clientSecret = string.Empty;
    private string? _validationError;

    public OAuthSetupViewModel(IDialogService dialogService, OAuthClientConfig? existing = null)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        if (existing is not null)
        {
            _clientId = existing.ClientId;
            _clientSecret = existing.ClientSecret;
        }

        ImportJsonCommand = new AsyncRelayCommand(ImportJsonAsync);
        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public string ClientId
    {
        get => _clientId;
        set => SetProperty(ref _clientId, value);
    }

    public string ClientSecret
    {
        get => _clientSecret;
        set => SetProperty(ref _clientSecret, value);
    }

    public string? ValidationError
    {
        get => _validationError;
        private set => SetProperty(ref _validationError, value);
    }

    public OAuthClientConfig? ResultConfig { get; private set; }

    public ICommand ImportJsonCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }

    public event Action<bool>? RequestClose;

    private async Task ImportJsonAsync()
    {
        ValidationError = null;
        var path = _dialogService.SelectOpenFile(UiStrings.OAuthJsonFilter);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(true);
            var parsed = OAuthClientConfigValidator.ParseFromGoogleDesktopJson(json);
            ClientId = parsed.ClientId;
            ClientSecret = parsed.ClientSecret;
        }
        catch (Exception ex)
        {
            ValidationError = SecretRedactor.RedactException(ex);
        }
    }

    private void Save()
    {
        ValidationError = null;
        try
        {
            ResultConfig = OAuthClientConfigValidator.Validate(ClientId, ClientSecret);
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            ValidationError = SecretRedactor.RedactException(ex);
        }
    }
}
