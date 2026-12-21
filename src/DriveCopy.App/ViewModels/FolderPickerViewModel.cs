using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;

namespace DriveCopy.App.ViewModels;

public sealed record FolderNavigationItem(string Id, string Name);

public sealed class FolderPickerViewModel : ViewModelBase
{
    private readonly IGoogleDriveClient _client;
    private readonly AccountRole _role;
    private readonly IDialogService? _dialogService;
    private readonly Dispatcher? _uiDispatcher;
    private readonly DriveFolderResolver _resolver = new();
    private readonly Lock _closeLock = new();
    private readonly string? _initialFolderId;

    private Stack<FolderNavigationItem> _breadcrumb = new();
    private FolderNavigationItem _currentFolder = new("root", CoreStrings.MyDriveRootName);
    private string? _rootFolderId;
    private CancellationTokenSource? _dialogCloseCts = new();
    private bool _isClosed;
    private long _loadVersion;
    private bool _hasLoadedCurrentFolder;
    private DriveFileMetadata? _selectedChildFolder;
    private string _statusText = string.Empty;
    private bool _isLoading;
    private bool _hasError;
    private bool _isAtRoot = true;
    private string _newFolderName = string.Empty;

    public FolderPickerViewModel(IGoogleDriveClient client)
        : this(client, AccountRole.Destination, null, null)
    {
    }

    public FolderPickerViewModel(
        IGoogleDriveClient client,
        AccountRole role,
        IDialogService? dialogService = null,
        Dispatcher? uiDispatcher = null,
        string? initialFolderId = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _role = role;
        _dialogService = dialogService;
        _uiDispatcher = UiDispatcherHelper.ResolveUiDispatcher(uiDispatcher);
        _initialFolderId = string.IsNullOrWhiteSpace(initialFolderId) ? null : initialFolderId.Trim();

        LoadCurrentCommand = new AsyncRelayCommand(
            () => LoadFolderCoreAsync(
                _currentFolder.Id,
                CloneStack(_breadcrumb),
                selectFolderId: SelectedChildFolder?.Id,
                preserveStatus: false),
            () => !_isClosed && !IsLoading);
        RefreshCommand = LoadCurrentCommand;
        OpenChildCommand = new AsyncRelayCommand(
            OpenChildAsync,
            param => !_isClosed && !IsLoading && ResolveTargetChild(param) is not null);
        GoUpCommand = new AsyncRelayCommand(
            GoUpAsync,
            () => !_isClosed && !IsLoading && _breadcrumb.Count > 0 && !IsAtRoot);
        SelectCurrentCommand = new AsyncRelayCommand(
            SelectFolderAsync,
            () => !_isClosed && !IsLoading && _hasLoadedCurrentFolder && !(_role == AccountRole.Source && IsAtRoot));
        CreateFolderCommand = new AsyncRelayCommand(
            CreateFolderAsync,
            () => !_isClosed && IsDestinationMode && !IsLoading && _hasLoadedCurrentFolder);
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public ObservableCollection<DriveFileMetadata> ChildFolders { get; } = [];

    public string WindowTitle =>
        _role == AccountRole.Source ? UiStrings.FolderPickerTitleSource : UiStrings.FolderPickerTitleDestination;

    public bool IsDestinationMode => _role == AccountRole.Destination;

    public string CurrentPathDisplay =>
        string.Join(" / ", _breadcrumb.Reverse().Select(b => b.Name).Append(_currentFolder.Name));

    public DriveFileMetadata? SelectedChildFolder
    {
        get => _selectedChildFolder;
        set
        {
            if (SetProperty(ref _selectedChildFolder, value))
            {
                ((AsyncRelayCommand)OpenChildCommand).RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool IsAtRoot
    {
        get => _isAtRoot;
        private set
        {
            if (SetProperty(ref _isAtRoot, value))
            {
                RaiseNavigationCommandStates();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsNotLoading));
                RaiseNavigationCommandStates();
            }
        }
    }

    public bool IsNotLoading => !IsLoading;

    public string NewFolderName
    {
        get => _newFolderName;
        set => SetProperty(ref _newFolderName, value);
    }

    public ResolvedFolderInfo? SelectedResolvedFolder { get; private set; }

    public ICommand LoadCurrentCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand OpenChildCommand { get; }
    public ICommand GoUpCommand { get; }
    public ICommand SelectCurrentCommand { get; }
    public ICommand CreateFolderCommand { get; }
    public ICommand CancelCommand { get; }

    public event Action<bool>? RequestClose;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_initialFolderId) ||
            string.Equals(_initialFolderId, "root", StringComparison.OrdinalIgnoreCase))
        {
            await LoadFolderCoreAsync("root", new Stack<FolderNavigationItem>(), selectFolderId: null, preserveStatus: false)
                .ConfigureAwait(false);
            return;
        }

        if (!TryGetActiveToken(out var ct))
        {
            return;
        }

        try
        {
            var rootMeta = await _client.GetFileMetadataAsync("root", ct).ConfigureAwait(false);
            _rootFolderId = rootMeta.Id;

            if (string.Equals(_initialFolderId, _rootFolderId, StringComparison.Ordinal))
            {
                await LoadFolderCoreAsync("root", new Stack<FolderNavigationItem>(), selectFolderId: null, preserveStatus: false)
                    .ConfigureAwait(false);
                return;
            }

            var targetMeta = await _client.GetFileMetadataAsync(_initialFolderId, ct).ConfigureAwait(false);
            if (!targetMeta.IsFolder || string.Equals(targetMeta.Id, _rootFolderId, StringComparison.Ordinal))
            {
                await LoadFolderCoreAsync("root", new Stack<FolderNavigationItem>(), selectFolderId: null, preserveStatus: false)
                    .ConfigureAwait(false);
                return;
            }

            var ancestorsTopDown = new List<FolderNavigationItem>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { targetMeta.Id };
            var current = targetMeta;
            var reachedRoot = false;

            for (var depth = 0; depth < 32; depth++)
            {
                if (current.Parents is null || current.Parents.Count == 0)
                {
                    break;
                }

                var parentId = current.Parents[0];
                if (string.IsNullOrWhiteSpace(parentId) || !visited.Add(parentId))
                {
                    break;
                }

                if (string.Equals(parentId, _rootFolderId, StringComparison.Ordinal) ||
                    string.Equals(parentId, "root", StringComparison.OrdinalIgnoreCase))
                {
                    ancestorsTopDown.Add(new FolderNavigationItem(_rootFolderId, CoreStrings.MyDriveRootName));
                    reachedRoot = true;
                    break;
                }

                try
                {
                    var parentMeta = await _client.GetFileMetadataAsync(parentId, ct).ConfigureAwait(false);
                    if (string.Equals(parentMeta.Id, _rootFolderId, StringComparison.Ordinal))
                    {
                        ancestorsTopDown.Add(new FolderNavigationItem(_rootFolderId, CoreStrings.MyDriveRootName));
                        reachedRoot = true;
                        break;
                    }

                    var pName = string.IsNullOrWhiteSpace(parentMeta.Name) ? parentMeta.Id : parentMeta.Name;
                    ancestorsTopDown.Add(new FolderNavigationItem(parentMeta.Id, pName));
                    current = parentMeta;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Stop walking cleanly on inaccessible intermediate parent
                    break;
                }
            }

            if (!reachedRoot)
            {
                ancestorsTopDown.Add(new FolderNavigationItem(_rootFolderId, CoreStrings.MyDriveRootName));
            }

            ancestorsTopDown.Reverse();
            var breadcrumb = new Stack<FolderNavigationItem>();
            foreach (var ancestor in ancestorsTopDown)
            {
                breadcrumb.Push(ancestor);
            }

            var loaded = await LoadFolderCoreAsync(targetMeta.Id, breadcrumb, selectFolderId: null, preserveStatus: false)
                .ConfigureAwait(false);
            if (!loaded && !_isClosed && !ct.IsCancellationRequested)
            {
                await LoadFolderCoreAsync("root", new Stack<FolderNavigationItem>(), selectFolderId: null, preserveStatus: false)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
        }
        catch
        {
            if (!_isClosed && !ct.IsCancellationRequested)
            {
                await LoadFolderCoreAsync("root", new Stack<FolderNavigationItem>(), selectFolderId: null, preserveStatus: false)
                    .ConfigureAwait(false);
            }
        }
    }

    public void NotifyDialogClosed()
    {
        CancellationTokenSource? ctsToDispose;
        lock (_closeLock)
        {
            if (_isClosed)
            {
                return;
            }

            _isClosed = true;
            Interlocked.Increment(ref _loadVersion);
            ctsToDispose = _dialogCloseCts;
            _dialogCloseCts = null;
        }

        if (ctsToDispose is not null)
        {
            try
            {
                ctsToDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            ctsToDispose.Dispose();
        }
    }

    private DriveFileMetadata? ResolveTargetChild(object? parameter) =>
        parameter as DriveFileMetadata ?? SelectedChildFolder;

    private async Task<bool> LoadFolderCoreAsync(
        string folderId,
        Stack<FolderNavigationItem> pendingBreadcrumb,
        string? selectFolderId,
        bool preserveStatus)
    {
        if (!TryGetActiveToken(out var ct))
        {
            return false;
        }

        var version = Interlocked.Increment(ref _loadVersion);

        await RunOnUiAsync(() =>
        {
            if (_isClosed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
            {
                return;
            }

            IsLoading = true;
            HasError = false;
            if (!preserveStatus)
            {
                StatusText = UiStrings.FolderPickerLoading;
            }
        }).ConfigureAwait(false);

        try
        {
            ct.ThrowIfCancellationRequested();

            var meta = await _client.GetFileMetadataAsync(folderId, ct).ConfigureAwait(false);
            var isRootRequest = string.Equals(folderId, "root", StringComparison.OrdinalIgnoreCase)
                || (_rootFolderId is not null && string.Equals(meta.Id, _rootFolderId, StringComparison.Ordinal));
            if (string.Equals(folderId, "root", StringComparison.OrdinalIgnoreCase) && _rootFolderId is null)
            {
                _rootFolderId = meta.Id;
                isRootRequest = true;
            }

            var displayName = isRootRequest
                ? CoreStrings.MyDriveRootName
                : (string.IsNullOrWhiteSpace(meta.Name) ? meta.Id : meta.Name);
            var nextFolder = new FolderNavigationItem(meta.Id, displayName);

            var escapedId = EscapeQueryValue(meta.Id);
            var query = $"'{escapedId}' in parents and mimeType = '{DriveFileMetadata.FolderMimeType}' and trashed = false";
            string? pageToken = null;
            var all = new List<DriveFileMetadata>();

            do
            {
                ct.ThrowIfCancellationRequested();
                var page = await _client
                    .ListFilesPageAsync(query, pageToken, DriveTreeScanner.MaxDrivePageSize, cancellationToken: ct)
                    .ConfigureAwait(false);
                all.AddRange(page.Files.Where(f => f.IsFolder));
                pageToken = page.NextPageToken;
            }
            while (!string.IsNullOrEmpty(pageToken));

            var sorted = all
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .ToList();

            var committed = false;
            await RunOnUiAsync(() =>
            {
                if (_isClosed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                {
                    return;
                }

                _breadcrumb = pendingBreadcrumb;
                _currentFolder = nextFolder;
                _hasLoadedCurrentFolder = true;
                HasError = false;
                IsAtRoot = isRootRequest || _breadcrumb.Count == 0;

                ChildFolders.Clear();
                foreach (var folder in sorted)
                {
                    ChildFolders.Add(folder);
                }

                SelectedChildFolder = !string.IsNullOrEmpty(selectFolderId)
                    ? ChildFolders.FirstOrDefault(f => string.Equals(f.Id, selectFolderId, StringComparison.Ordinal))
                    : null;

                OnPropertyChanged(nameof(CurrentPathDisplay));

                if (!preserveStatus)
                {
                    StatusText = IsAtRoot
                        ? (_role == AccountRole.Source ? UiStrings.FolderPickerSourceRootHint : UiStrings.FolderPickerDestRootHint)
                        : (ChildFolders.Count == 0 ? UiStrings.FolderPickerEmptyLeafHint : string.Empty);
                }

                committed = true;
            }).ConfigureAwait(false);

            return committed;
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested || version != Volatile.Read(ref _loadVersion))
        {
            return false;
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (_isClosed || version != Volatile.Read(ref _loadVersion) || ct.IsCancellationRequested)
                {
                    return;
                }

                HasError = true;
                StatusText = UiStrings.Format(UiStrings.FolderPickerLoadErrorFormat, SecretRedactor.RedactException(ex));
            }).ConfigureAwait(false);

            return false;
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_isClosed && version == Volatile.Read(ref _loadVersion))
                {
                    IsLoading = false;
                    RaiseNavigationCommandStates();
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task OpenChildAsync(object? parameter)
    {
        var target = ResolveTargetChild(parameter);
        if (target is null || _isClosed || IsLoading)
        {
            return;
        }

        var pendingBreadcrumb = CloneStack(_breadcrumb);
        pendingBreadcrumb.Push(_currentFolder);
        await LoadFolderCoreAsync(target.Id, pendingBreadcrumb, selectFolderId: null, preserveStatus: false)
            .ConfigureAwait(false);
    }

    private async Task GoUpAsync()
    {
        if (_breadcrumb.Count == 0 || IsAtRoot || _isClosed || IsLoading)
        {
            return;
        }

        var pendingBreadcrumb = CloneStack(_breadcrumb);
        var parent = pendingBreadcrumb.Pop();
        await LoadFolderCoreAsync(parent.Id, pendingBreadcrumb, selectFolderId: null, preserveStatus: false)
            .ConfigureAwait(false);
    }

    private async Task SelectFolderAsync()
    {
        if (!_hasLoadedCurrentFolder || _isClosed)
        {
            return;
        }

        if (_role == AccountRole.Source && IsAtRoot)
        {
            await RunOnUiAsync(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                HasError = true;
                StatusText = UiStrings.ErrorSourceCannotSelectRoot;
            }).ConfigureAwait(false);
            return;
        }

        if (!TryGetActiveToken(out var ct))
        {
            return;
        }

        var targetId = _currentFolder.Id;
        var capturedName = _currentFolder.Name;
        var capturedPath = CurrentPathDisplay;

        await RunOnUiAsync(() =>
        {
            if (_isClosed)
            {
                return;
            }

            IsLoading = true;
            HasError = false;
        }).ConfigureAwait(false);

        try
        {
            var resolved = await _resolver.ResolveFolderAsync(_client, targetId, ct).ConfigureAwait(false);
            var finalResolved = resolved with
            {
                Name = capturedName,
                FullPath = capturedPath
            };

            await RunOnUiAsync(() =>
            {
                if (_isClosed || ct.IsCancellationRequested)
                {
                    return;
                }

                SelectedResolvedFolder = finalResolved;
                RequestClose?.Invoke(true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (_isClosed || ct.IsCancellationRequested)
                {
                    return;
                }

                HasError = true;
                StatusText = UiStrings.Format(UiStrings.FolderPickerLoadErrorFormat, SecretRedactor.RedactException(ex));
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_isClosed)
                {
                    IsLoading = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task CreateFolderAsync()
    {
        if (_role != AccountRole.Destination || !_hasLoadedCurrentFolder || _isClosed)
        {
            return;
        }

        var trimmedName = (NewFolderName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            await RunOnUiAsync(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                HasError = true;
                StatusText = UiStrings.ErrorNewFolderNameEmpty;
            }).ConfigureAwait(false);
            return;
        }

        if (!TryGetActiveToken(out var ct))
        {
            return;
        }

        var parentId = _currentFolder.Id;
        var existingInView = ChildFolders.FirstOrDefault(
            f => string.Equals(f.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

        if (existingInView is not null)
        {
            var warningText = UiStrings.Format(UiStrings.WarningDuplicateFolderExistsFormat, trimmedName);
            await RunOnUiAsync(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                SelectedChildFolder = existingInView;
                HasError = true;
                StatusText = warningText;
                _dialogService?.ShowWarning(warningText);
            }).ConfigureAwait(false);
            return;
        }

        await RunOnUiAsync(() =>
        {
            if (_isClosed)
            {
                return;
            }

            IsLoading = true;
            HasError = false;
            StatusText = UiStrings.FolderPickerCreatingFolder;
        }).ConfigureAwait(false);

        try
        {
            var escapedParent = EscapeQueryValue(parentId);
            var dupQuery = $"'{escapedParent}' in parents and mimeType = '{DriveFileMetadata.FolderMimeType}' and trashed = false";
            string? pageToken = null;
            DriveFileMetadata? existingRemote = null;

            do
            {
                ct.ThrowIfCancellationRequested();
                var page = await _client
                    .ListFilesPageAsync(dupQuery, pageToken, DriveTreeScanner.MaxDrivePageSize, cancellationToken: ct)
                    .ConfigureAwait(false);
                existingRemote = page.Files.FirstOrDefault(
                    f => f.IsFolder && string.Equals(f.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
                if (existingRemote is not null)
                {
                    break;
                }

                pageToken = page.NextPageToken;
            }
            while (!string.IsNullOrEmpty(pageToken));

            if (existingRemote is not null)
            {
                var warningText = UiStrings.Format(UiStrings.WarningDuplicateFolderExistsFormat, trimmedName);
                await RunOnUiAsync(() =>
                {
                    if (_isClosed)
                    {
                        return;
                    }

                    IsLoading = false;
                }).ConfigureAwait(false);

                await LoadFolderCoreAsync(parentId, CloneStack(_breadcrumb), selectFolderId: existingRemote.Id, preserveStatus: true)
                    .ConfigureAwait(false);

                await RunOnUiAsync(() =>
                {
                    if (_isClosed || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    HasError = true;
                    StatusText = warningText;
                    _dialogService?.ShowWarning(warningText);
                }).ConfigureAwait(false);
                return;
            }

            var created = await _client.CreateFolderAsync(trimmedName, parentId, cancellationToken: ct).ConfigureAwait(false);

            await RunOnUiAsync(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                NewFolderName = string.Empty;
                IsLoading = false;
            }).ConfigureAwait(false);

            var reloaded = await LoadFolderCoreAsync(parentId, CloneStack(_breadcrumb), selectFolderId: created.Id, preserveStatus: true)
                .ConfigureAwait(false);

            if (reloaded)
            {
                await RunOnUiAsync(() =>
                {
                    if (_isClosed || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    HasError = false;
                    StatusText = UiStrings.Format(UiStrings.FolderPickerCreatedSuccessFormat, created.Name);
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (_isClosed || ct.IsCancellationRequested)
                {
                    return;
                }

                HasError = true;
                StatusText = UiStrings.Format(UiStrings.FolderPickerLoadErrorFormat, SecretRedactor.RedactException(ex));
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_isClosed)
                {
                    IsLoading = false;
                    RaiseNavigationCommandStates();
                }
            }).ConfigureAwait(false);
        }
    }

    private bool TryGetActiveToken(out CancellationToken token)
    {
        lock (_closeLock)
        {
            if (_isClosed || _dialogCloseCts is null)
            {
                token = new CancellationToken(canceled: true);
                return false;
            }

            token = _dialogCloseCts.Token;
            return true;
        }
    }

    private Task RunOnUiAsync(Action action) =>
        UiDispatcherHelper.InvokeOnUiAsync(_uiDispatcher, action);

    private void RaiseNavigationCommandStates()
    {
        ((AsyncRelayCommand)LoadCurrentCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)OpenChildCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)GoUpCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)SelectCurrentCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)CreateFolderCommand).RaiseCanExecuteChanged();
    }

    private static Stack<FolderNavigationItem> CloneStack(Stack<FolderNavigationItem> source) =>
        new(source.Reverse());

    private static string EscapeQueryValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
}
