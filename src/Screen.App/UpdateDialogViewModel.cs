using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;

namespace Screen.App;

internal sealed class UpdateDialogViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly CompositeFormat CurrentVersionFormat = CompositeFormat.Parse(UpdateStrings.CurrentVersionFormat);
    private static readonly CompositeFormat LatestVersionFormat = CompositeFormat.Parse(UpdateStrings.LatestVersionFormat);
    private static readonly CompositeFormat PublishedAtFormat = CompositeFormat.Parse(UpdateStrings.PublishedAtFormat);
    private static readonly CompositeFormat InstallerSizeFormat = CompositeFormat.Parse(UpdateStrings.InstallerSizeFormat);
    private static readonly CompositeFormat UpdateAvailableFormat = CompositeFormat.Parse(UpdateStrings.StatusUpdateAvailableFormat);
    private static readonly CompositeFormat DownloadingFormat = CompositeFormat.Parse(UpdateStrings.StatusDownloadingFormat);
    private static readonly CompositeFormat DownloadingUnknownFormat = CompositeFormat.Parse(UpdateStrings.StatusDownloadingUnknownFormat);
    private static readonly CompositeFormat SkippedFormat = CompositeFormat.Parse(UpdateStrings.StatusSkippedFormat);

    private readonly IAppUpdateService _updateService;
    private readonly Func<Task<bool>>? _confirmBeforeInstallAsync;
    private readonly Func<Task>? _requestShutdownAsync;
    private readonly bool _relaunchAfterInstall;
    private CancellationTokenSource? _activeOperationCts;
    private AppReleaseInfo? _release;
    private VerifiedUpdatePackage? _verifiedPackage;
    private string _statusText = UpdateStrings.StatusChecking;
    private bool _isError;
    private bool _isSuccess;
    private bool _isChecking;
    private bool _isDownloading;
    private bool _isProgressIndeterminate;
    private double _downloadProgressPercent;
    private bool _hasUpdateAvailable;
    private bool _autoCheckForUpdates;
    private bool _disposed;

    public UpdateDialogViewModel(
        IAppUpdateService updateService,
        AppReleaseInfo? initialRelease = null,
        Func<Task<bool>>? confirmBeforeInstallAsync = null,
        Func<Task>? requestShutdownAsync = null,
        bool relaunchAfterInstall = true)
    {
        _updateService = updateService;
        _confirmBeforeInstallAsync = confirmBeforeInstallAsync;
        _requestShutdownAsync = requestShutdownAsync;
        _relaunchAfterInstall = relaunchAfterInstall;
        _autoCheckForUpdates = updateService.AutoCheckEnabled;

        CurrentVersionText = string.Format(CultureInfo.CurrentCulture, CurrentVersionFormat, updateService.CurrentVersion);
        CheckCommand = new AsyncActionCommand(CheckAsync, () => CanRecheck);
        PrimaryActionCommand = new AsyncActionCommand(ExecutePrimaryActionAsync, () => IsDownloading || CanDownloadAndInstall);
        SkipVersionCommand = new AsyncActionCommand(SkipCurrentVersionAsync, () => CanSkipVersion);
        OpenReleasePageCommand = new SyncActionCommand(OpenReleasePage);

        if (initialRelease is not null)
        {
            ApplyCheckResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, updateService.CurrentVersion, initialRelease));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action<string>? VersionSkipped;

    public event Action<AppReleaseInfo?>? UpdateStateChanged;

    public AsyncActionCommand CheckCommand { get; }

    public AsyncActionCommand PrimaryActionCommand { get; }

    public AsyncActionCommand SkipVersionCommand { get; }

    public SyncActionCommand OpenReleasePageCommand { get; }

    public string CurrentVersionText { get; }

    public AppReleaseInfo? Release
    {
        get => _release;
        private set
        {
            if (SetProperty(ref _release, value))
            {
                OnPropertyChanged(nameof(HasReleaseInfo));
                OnPropertyChanged(nameof(LatestVersionText));
                OnPropertyChanged(nameof(HasLatestVersion));
                OnPropertyChanged(nameof(PublishedAtText));
                OnPropertyChanged(nameof(HasPublishedAt));
                OnPropertyChanged(nameof(InstallerSizeText));
                OnPropertyChanged(nameof(HasInstallerSize));
                OnPropertyChanged(nameof(ReleaseNotesText));
                OnPropertyChanged(nameof(ReleasePageUrl));
                NotifyActionStates();
            }
        }
    }

    public bool HasReleaseInfo => _release is not null;

    public string LatestVersionText => _release is not null
        ? string.Format(CultureInfo.CurrentCulture, LatestVersionFormat, _release.Version)
        : string.Empty;

    public bool HasLatestVersion => _release is not null;

    public string PublishedAtText => _release?.PublishedAtUtc is { } published
        ? string.Format(CultureInfo.CurrentCulture, PublishedAtFormat, published.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
        : string.Empty;

    public bool HasPublishedAt => _release?.PublishedAtUtc is not null;

    public string InstallerSizeText => _release is { InstallerSizeBytes: > 0 }
        ? string.Format(CultureInfo.CurrentCulture, InstallerSizeFormat, FormatBytes(_release.InstallerSizeBytes))
        : string.Empty;

    public bool HasInstallerSize => _release is { InstallerSizeBytes: > 0 };

    public string ReleaseNotesText => string.IsNullOrWhiteSpace(_release?.ReleaseNotes)
        ? UpdateStrings.ReleaseNotesEmpty
        : _release!.ReleaseNotes;

    public string ReleasePageUrl => _release?.HtmlUrl ?? _updateService.ReleasePageUrl;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsError
    {
        get => _isError;
        private set => SetProperty(ref _isError, value);
    }

    public bool IsSuccess
    {
        get => _isSuccess;
        private set => SetProperty(ref _isSuccess, value);
    }

    public bool IsChecking
    {
        get => _isChecking;
        private set
        {
            if (SetProperty(ref _isChecking, value))
            {
                OnPropertyChanged(nameof(ShowProgressBar));
                NotifyActionStates();
            }
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                OnPropertyChanged(nameof(ShowProgressBar));
                NotifyActionStates();
            }
        }
    }

    public bool ShowProgressBar => IsChecking || IsDownloading;

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public bool HasUpdateAvailable
    {
        get => _hasUpdateAvailable;
        private set
        {
            if (SetProperty(ref _hasUpdateAvailable, value))
            {
                NotifyActionStates();
            }
        }
    }

    public bool CanDownloadAndInstall =>
        HasUpdateAvailable && _release is { CanAutoInstall: true } && !IsChecking && !IsDownloading;

    public bool CanSkipVersion => HasUpdateAvailable && _release is not null && !IsChecking && !IsDownloading;

    public bool CanRecheck => !IsChecking && !IsDownloading;

    public string PrimaryActionText =>
        IsDownloading
            ? UpdateStrings.CancelDownload
            : _verifiedPackage is not null && string.Equals(_verifiedPackage.Version, _release?.Version, StringComparison.OrdinalIgnoreCase)
                ? UpdateStrings.InstallDownloaded
                : UpdateStrings.DownloadAndUpdate;

    public bool AutoCheckForUpdates
    {
        get => _autoCheckForUpdates;
        set
        {
            if (SetProperty(ref _autoCheckForUpdates, value))
            {
                _ = PersistAutoCheckAsync(value);
            }
        }
    }

    public Task InitializeAsync() => _release is null ? CheckAsync() : Task.CompletedTask;

    public void CancelActiveOperation()
    {
        try
        {
            _activeOperationCts?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CancelActiveOperation();
        _activeOperationCts?.Dispose();
        _activeOperationCts = null;
    }

    private async Task CheckAsync()
    {
        if (_disposed || IsChecking || IsDownloading)
        {
            return;
        }
        ReplaceOperationCts();
        var token = _activeOperationCts!.Token;
        IsChecking = true;
        IsProgressIndeterminate = true;
        IsError = false;
        IsSuccess = false;
        StatusText = UpdateStrings.StatusChecking;

        try
        {
            var result = await _updateService.CheckForUpdatesAsync(isAutomatic: false, token);
            if (!_disposed)
            {
                ApplyCheckResult(result);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
            {
                IsError = false;
                StatusText = UpdateStrings.StatusCanceled;
            }
        }
        finally
        {
            if (!_disposed)
            {
                IsChecking = false;
                IsProgressIndeterminate = false;
            }
        }
    }

    private void ApplyCheckResult(UpdateCheckResult result)
    {
        Release = result.Release;
        if (_verifiedPackage is not null && !string.Equals(_verifiedPackage.Version, result.Release?.Version, StringComparison.OrdinalIgnoreCase))
        {
            _verifiedPackage = null;
        }

        if (result.Status == UpdateCheckStatus.Failed)
        {
            HasUpdateAvailable = false;
            IsError = true;
            IsSuccess = false;
            StatusText = result.ErrorMessage ?? UpdateStrings.ErrorNetwork;
            return;
        }

        if (result.Status == UpdateCheckStatus.UpToDate)
        {
            HasUpdateAvailable = false;
            IsError = false;
            IsSuccess = true;
            StatusText = result.ErrorMessage ?? UpdateStrings.StatusUpToDate;
            UpdateStateChanged?.Invoke(null);
            return;
        }

        HasUpdateAvailable = true;
        IsError = false;
        IsSuccess = false;
        var release = result.Release!;
        if (!release.HasInstaller)
        {
            StatusText = UpdateStrings.StatusNoInstallerAsset;
        }
        else if (!release.HasChecksumSource)
        {
            StatusText = UpdateStrings.StatusNoChecksum;
        }
        else
        {
            StatusText = string.Format(CultureInfo.CurrentCulture, UpdateAvailableFormat, release.Version);
        }

        UpdateStateChanged?.Invoke(release);
        NotifyActionStates();
    }

    private async Task ExecutePrimaryActionAsync()
    {
        if (IsDownloading)
        {
            CancelActiveOperation();
            return;
        }

        if (_disposed || _release is not { CanAutoInstall: true } release)
        {
            return;
        }

        VerifiedUpdatePackage? package = _verifiedPackage is not null
            && string.Equals(_verifiedPackage.Version, release.Version, StringComparison.OrdinalIgnoreCase)
            && File.Exists(_verifiedPackage.InstallerPath)
            ? _verifiedPackage
            : null;

        if (package is null)
        {
            ReplaceOperationCts();
            var token = _activeOperationCts!.Token;
            IsDownloading = true;
            IsError = false;
            IsSuccess = false;
            DownloadProgressPercent = 0;
            IsProgressIndeterminate = release.InstallerSizeBytes <= 0;
            StatusText = string.Format(CultureInfo.CurrentCulture, DownloadingUnknownFormat, FormatBytes(0));

            var progress = new Progress<UpdateDownloadProgress>(ReportDownloadProgress);
            try
            {
                package = await _updateService.DownloadAndVerifyAsync(release, progress, token);
                _verifiedPackage = package;
            }
            catch (OperationCanceledException)
            {
                if (!_disposed)
                {
                    IsError = false;
                    StatusText = UpdateStrings.StatusCanceled;
                }

                return;
            }
            catch (UpdateVerificationException exception)
            {
                if (!_disposed)
                {
                    IsError = true;
                    StatusText = exception.Message;
                }

                return;
            }
            finally
            {
                if (!_disposed)
                {
                    IsDownloading = false;
                    IsProgressIndeterminate = false;
                    NotifyActionStates();
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        if (_confirmBeforeInstallAsync is not null && !await _confirmBeforeInstallAsync())
        {
            IsError = false;
            IsSuccess = false;
            StatusText = UpdateStrings.ActiveWorkAborted;
            NotifyActionStates();
            return;
        }

        StatusText = UpdateStrings.StatusLaunchingInstaller;
        var launch = _updateService.LaunchInstaller(package, _relaunchAfterInstall);
        if (!launch.Launched)
        {
            IsError = true;
            IsSuccess = false;
            StatusText = launch.ErrorMessage ?? UpdateStrings.ErrorDownloadFailed;
            return;
        }

        if (launch.IsSilentInPlaceUpgrade)
        {
            IsError = false;
            IsSuccess = true;
            StatusText = UpdateStrings.StatusLaunchingInstaller;
            if (_requestShutdownAsync is not null)
            {
                await _requestShutdownAsync();
            }
        }
        else
        {
            IsError = false;
            IsSuccess = true;
            StatusText = UpdateStrings.StatusInteractiveInstaller;
        }
    }

    private void ReportDownloadProgress(UpdateDownloadProgress report)
    {
        if (_disposed || !IsDownloading)
        {
            return;
        }
        if (report.IsVerifying)
        {
            IsProgressIndeterminate = true;
            StatusText = UpdateStrings.StatusVerifying;
            return;
        }

        if (report.Percentage is { } percent && report.TotalBytes is { } total)
        {
            IsProgressIndeterminate = false;
            DownloadProgressPercent = percent;
            StatusText = string.Format(
                CultureInfo.CurrentCulture,
                DownloadingFormat,
                FormatBytes(report.BytesReceived),
                FormatBytes(total),
                percent);
        }
        else
        {
            IsProgressIndeterminate = true;
            StatusText = string.Format(
                CultureInfo.CurrentCulture,
                DownloadingUnknownFormat,
                FormatBytes(report.BytesReceived));
        }
    }

    private async Task SkipCurrentVersionAsync()
    {
        if (_release is not { } release)
        {
            return;
        }
        try
        {
            await _updateService.SetSkippedVersionAsync(release.Version);
            IsError = false;
            IsSuccess = true;
            StatusText = string.Format(CultureInfo.CurrentCulture, SkippedFormat, release.Version);
            VersionSkipped?.Invoke(release.Version);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            IsError = true;
            StatusText = exception.Message;
        }
    }

    private void OpenReleasePage()
    {
        var url = ReleasePageUrl;
        if (!GitHubAppUpdateService.TryValidateTrustedWebUrl(url))
        {
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            IsError = true;
            StatusText = exception.Message;
        }
    }

    private async Task PersistAutoCheckAsync(bool enabled)
    {
        try
        {
            await _updateService.SetAutoCheckEnabledAsync(enabled);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SimpleLogger.LogWarning($"Could not save auto-update preference: {exception.Message}");
        }
    }

    private void ReplaceOperationCts()
    {
        CancelActiveOperation();
        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
    }

    private void NotifyActionStates()
    {
        OnPropertyChanged(nameof(CanDownloadAndInstall));
        OnPropertyChanged(nameof(CanSkipVersion));
        OnPropertyChanged(nameof(CanRecheck));
        OnPropertyChanged(nameof(PrimaryActionText));
        CheckCommand.NotifyCanExecuteChanged();
        PrimaryActionCommand.NotifyCanExecuteChanged();
        SkipVersionCommand.NotifyCanExecuteChanged();
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        }
        if (bytes < 1024 * 1024)
        {
            return $"{(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB";
        }
        return $"{(bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture)} MB";
    }
}

internal sealed class AsyncActionCommand(Func<Task> executeAsync, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _ = ExecuteAsync();

    public Task ExecuteAsync() => CanExecute(null) ? executeAsync() : Task.CompletedTask;

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class SyncActionCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(null))
        {
            execute();
        }
    }

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
