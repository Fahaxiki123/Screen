using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Screen.Core;

namespace Screen.App;

internal enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

internal sealed record AppReleaseInfo(
    string Version,
    string TagName,
    string Title,
    string ReleaseNotes,
    string HtmlUrl,
    DateTimeOffset? PublishedAtUtc,
    string? InstallerName,
    string? InstallerDownloadUrl,
    long InstallerSizeBytes,
    string? ExpectedSha256,
    string? ChecksumDownloadUrl)
{
    public bool HasInstaller => !string.IsNullOrWhiteSpace(InstallerDownloadUrl) && !string.IsNullOrWhiteSpace(InstallerName);
    public bool HasChecksumSource => !string.IsNullOrWhiteSpace(ExpectedSha256) || !string.IsNullOrWhiteSpace(ChecksumDownloadUrl);
    public bool CanAutoInstall => HasInstaller && HasChecksumSource;
}

internal sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    AppReleaseInfo? Release = null,
    string? ErrorMessage = null);

internal readonly record struct UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    bool IsVerifying = false)
{
    public int? Percentage => TotalBytes is > 0
        ? (int)Math.Clamp(BytesReceived * 100L / TotalBytes.Value, 0, 100)
        : null;
}

internal sealed record VerifiedUpdatePackage(
    string Version,
    string InstallerPath,
    string Sha256);

internal sealed record UpdateLaunchResult(
    bool Launched,
    bool IsSilentInPlaceUpgrade,
    string? ErrorMessage = null);

internal sealed class UpdateVerificationException(string message) : Exception(message);

internal interface IAppUpdateService
{
    event Action<bool>? AutoCheckEnabledChanged;
    string CurrentVersion { get; }
    string ReleasePageUrl { get; }
    bool AutoCheckEnabled { get; }
    bool ShouldCheckAutomatically(DateTimeOffset nowUtc);
    Task SetAutoCheckEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    Task SetSkippedVersionAsync(string? version, CancellationToken cancellationToken = default);
    bool IsVersionSkipped(string version);
    Task<UpdateCheckResult> CheckForUpdatesAsync(bool isAutomatic = false, CancellationToken cancellationToken = default);
    Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(
        AppReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
    UpdateLaunchResult LaunchInstaller(VerifiedUpdatePackage package, bool relaunchAfterInstall);
    void CleanupStaleDownloads();
}

/// <summary>
/// 检查 GitHub Releases 上的 Flick 正式版本，使用 HTTPS 域名白名单与流式 SHA-256 校验下载安装包，
/// 并在已安装副本上调用 NSIS 安装包执行静默原地升级。
/// </summary>
internal sealed class GitHubAppUpdateService : IAppUpdateService, IDisposable
{
    internal const string RepositoryOwnerAndName = "Fahaxiki123/Screen";
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos/" + RepositoryOwnerAndName + "/releases/latest";
    internal const string ReleasesHomeUrl = "https://github.com/" + RepositoryOwnerAndName + "/releases";
    internal static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Screen.Desktop.x64";
    private const int MaximumRedirects = 5;
    private const long MaximumMetadataBytes = 2L * 1024 * 1024;
    private const long MaximumChecksumBytes = 8L * 1024;
    private const long MaximumInstallerBytes = 1024L * 1024 * 1024;

    private static readonly CompositeFormat LaunchFailedMessageFormat =
        CompositeFormat.Parse(UpdateStrings.ErrorLaunchFailedFormat);

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private readonly JsonSettingsStore _settingsStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _updatesRoot;
    private readonly Func<string?> _installedLocationProvider;
    private readonly string _currentBaseDirectory;
    private readonly Version _parsedCurrentVersion;
    private bool _cachedAutoCheck = true;
    private DateTimeOffset? _cachedLastCheckUtc;
    private string? _cachedSkippedVersion;

    public GitHubAppUpdateService(
        JsonSettingsStore settingsStore,
        HttpMessageHandler? messageHandler = null,
        string? currentVersion = null,
        string? updatesRoot = null,
        Func<string?>? installedLocationProvider = null,
        string? currentBaseDirectory = null,
        AppSettings? initialSettings = null)
    {
        _settingsStore = settingsStore;
        CurrentVersion = NormalizeDisplayVersion(currentVersion ?? ReadAssemblyVersion());
        _parsedCurrentVersion = TryParseSemanticVersion(CurrentVersion, out var parsed) ? parsed : new Version(0, 0, 0);
        _updatesRoot = Path.GetFullPath(updatesRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Screen",
            "Updates"));
        _installedLocationProvider = installedLocationProvider ?? ReadInstalledLocationFromRegistry;
        _currentBaseDirectory = NormalizeDirectoryPath(currentBaseDirectory ?? AppContext.BaseDirectory);

        RefreshCachedPreferences(initialSettings);

        if (messageHandler is not null)
        {
            _httpClient = new HttpClient(messageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                UseProxy = true
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(30);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flick", CurrentVersion));
    }

    public event Action<bool>? AutoCheckEnabledChanged;

    public string CurrentVersion { get; }

    public string ReleasePageUrl => ReleasesHomeUrl;

    public bool AutoCheckEnabled
    {
        get
        {
            RefreshCachedPreferences();
            return _cachedAutoCheck;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public bool ShouldCheckAutomatically(DateTimeOffset nowUtc)
    {
        RefreshCachedPreferences();
        if (!_cachedAutoCheck)
        {
            return false;
        }

        return _cachedLastCheckUtc is not { } last
            || nowUtc - last >= AutoCheckInterval;
    }

    public Task SetAutoCheckEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cachedAutoCheck = enabled;
        _settingsStore.Update(latest => latest.AutoCheckForUpdates = enabled);
        AutoCheckEnabledChanged?.Invoke(enabled);
        return Task.CompletedTask;
    }

    public Task SetSkippedVersionAsync(string? version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = string.IsNullOrWhiteSpace(version) ? null : NormalizeDisplayVersion(version);
        _cachedSkippedVersion = normalized;
        _settingsStore.Update(latest => latest.SkippedUpdateVersion = normalized);
        return Task.CompletedTask;
    }

    public bool IsVersionSkipped(string version)
    {
        RefreshCachedPreferences();
        return !string.IsNullOrWhiteSpace(_cachedSkippedVersion)
            && string.Equals(_cachedSkippedVersion, NormalizeDisplayVersion(version), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool isAutomatic = false, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(isAutomatic ? 12 : 20));
        try
        {
            using var response = await SendGetFollowingTrustedRedirectsAsync(
                new Uri(LatestReleaseApiUrl),
                accept: "application/vnd.github+json",
                includeGitHubApiVersion: true,
                timeout.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                TryRecordCheckTimestamp();
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, ErrorMessage: UpdateStrings.ErrorNoRelease);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var fallback = await TryCheckViaWebReleaseRedirectAsync(timeout.Token).ConfigureAwait(false);
                if (fallback is not null)
                {
                    return fallback;
                }

                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: UpdateStrings.ErrorRateLimited);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: UpdateStrings.ErrorNetwork);
            }

            var json = await ReadBoundedTextAsync(response.Content, MaximumMetadataBytes, timeout.Token).ConfigureAwait(false);
            var release = ParseReleaseJson(json);
            if (release is null)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: UpdateStrings.ErrorInvalidMetadata);
            }

            TryRecordCheckTimestamp();
            if (TryParseSemanticVersion(release.Version, out var remoteVersion) && remoteVersion > _parsedCurrentVersion)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, release);
            }

            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, release);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: UpdateStrings.ErrorNetwork);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UpdateVerificationException exception)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: exception.Message);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or FormatException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, ErrorMessage: UpdateStrings.ErrorNetwork);
        }
    }

    public async Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(
        AppReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!release.HasInstaller || !TryParseSemanticVersion(release.Version, out _))
        {
            throw new UpdateVerificationException(UpdateStrings.StatusNoInstallerAsset);
        }

        var expectedHash = await ResolveExpectedSha256Async(release, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            throw new UpdateVerificationException(UpdateStrings.StatusNoChecksum);
        }

        var safeFileName = SanitizeInstallerFileName(release.InstallerName!);
        var versionFolder = Path.Combine(_updatesRoot, release.Version);
        EnsureSafeDirectory(versionFolder);
        var finalPath = Path.Combine(versionFolder, safeFileName);
        var tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".download";

        // 仅在磁盘上已有文件的 SHA-256 重新校验通过时复用缓存包。
        if (File.Exists(finalPath) && !IsReparsePoint(finalPath))
        {
            progress?.Report(new UpdateDownloadProgress(release.InstallerSizeBytes, release.InstallerSizeBytes, IsVerifying: true));
            var existingHash = await ComputeFileSha256Async(finalPath, cancellationToken).ConfigureAwait(false);
            if (HashesEqual(existingHash, expectedHash))
            {
                return new VerifiedUpdatePackage(release.Version, finalPath, expectedHash);
            }

            TryDeleteFile(finalPath);
        }

        if (!TryValidateTrustedDownloadUri(release.InstallerDownloadUrl!, out var downloadUri))
        {
            throw new UpdateVerificationException(UpdateStrings.ErrorUnsafeHost);
        }

        try
        {
            using var response = await SendGetFollowingTrustedRedirectsAsync(
                downloadUri,
                accept: "application/octet-stream",
                includeGitHubApiVersion: false,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
            }

            var contentLength = response.Content.Headers.ContentLength
                ?? (release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null);
            if (contentLength is > MaximumInstallerBytes)
            {
                throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
            }

            string computedHash;
            long totalRead = 0;
            using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                var lastReportTick = Environment.TickCount64;
                progress?.Report(new UpdateDownloadProgress(0, contentLength));

                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalRead += read;
                    if (totalRead > MaximumInstallerBytes)
                    {
                        throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
                    }

                    hasher.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    var now = Environment.TickCount64;
                    if (now - lastReportTick >= 80 || (contentLength is > 0 && totalRead >= contentLength.Value))
                    {
                        lastReportTick = now;
                        progress?.Report(new UpdateDownloadProgress(totalRead, contentLength));
                    }
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(new UpdateDownloadProgress(totalRead, contentLength, IsVerifying: true));
                computedHash = Convert.ToHexString(hasher.GetHashAndReset());
            }

            if (totalRead <= 0
                || (release.InstallerSizeBytes > 0 && totalRead != release.InstallerSizeBytes)
                || !HashesEqual(computedHash, expectedHash))
            {
                TryDeleteFile(tempPath);
                throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return new VerifiedUpdatePackage(release.Version, finalPath, expectedHash);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (UpdateVerificationException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempPath);
            throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
        }
    }

    public UpdateLaunchResult LaunchInstaller(VerifiedUpdatePackage package, bool relaunchAfterInstall)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!File.Exists(package.InstallerPath) || IsReparsePoint(package.InstallerPath))
        {
            return new UpdateLaunchResult(false, false, UpdateStrings.ErrorDownloadFailed);
        }

        var isInstalled = IsCurrentProcessInstalledCopy();
        try
        {
            if (isInstalled)
            {
                var startInfo = new ProcessStartInfo(package.InstallerPath)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(package.InstallerPath) ?? _updatesRoot
                };
                startInfo.ArgumentList.Add("/S");
                startInfo.ArgumentList.Add($"/WAITPID={Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}");
                startInfo.ArgumentList.Add(relaunchAfterInstall ? "/RELAUNCH=1" : "/RELAUNCH=0");
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    return new UpdateLaunchResult(false, true, string.Format(CultureInfo.CurrentCulture, LaunchFailedMessageFormat, "无法启动安装进程。"));
                }

                return new UpdateLaunchResult(true, IsSilentInPlaceUpgrade: true);
            }
            else
            {
                var startInfo = new ProcessStartInfo(package.InstallerPath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(package.InstallerPath) ?? _updatesRoot
                };
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    return new UpdateLaunchResult(false, false, string.Format(CultureInfo.CurrentCulture, LaunchFailedMessageFormat, "无法启动安装进程。"));
                }

                return new UpdateLaunchResult(true, IsSilentInPlaceUpgrade: false);
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new UpdateLaunchResult(
                false,
                isInstalled,
                string.Format(CultureInfo.CurrentCulture, LaunchFailedMessageFormat, exception.Message));
        }
    }

    public void CleanupStaleDownloads()
    {
        try
        {
            if (!Directory.Exists(_updatesRoot) || IsReparsePoint(_updatesRoot))
            {
                return;
            }

            foreach (var directory in Directory.GetDirectories(_updatesRoot))
            {
                if (IsReparsePoint(directory))
                {
                    continue;
                }

                var folderName = Path.GetFileName(directory);
                if (TryParseSemanticVersion(folderName, out var folderVersion) && folderVersion <= _parsedCurrentVersion)
                {
                    Directory.Delete(directory, recursive: true);
                    continue;
                }

                foreach (var partial in Directory.GetFiles(directory, "*.download"))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(partial) > TimeSpan.FromHours(24))
                    {
                        TryDeleteFile(partial);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SimpleLogger.LogWarning($"Could not clean stale update files: {exception.Message}");
        }
    }

    internal bool IsCurrentProcessInstalledCopy()
    {
        var installed = _installedLocationProvider();
        if (string.IsNullOrWhiteSpace(installed))
        {
            return false;
        }

        return string.Equals(
            NormalizeDirectoryPath(installed),
            _currentBaseDirectory,
            StringComparison.OrdinalIgnoreCase);
    }

    internal static AppReleaseInfo? ParseReleaseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (GetBoolean(root, "draft") || GetBoolean(root, "prerelease"))
        {
            return null;
        }

        var tagName = GetString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(tagName) || !TryParseSemanticVersion(tagName, out var parsedVersion))
        {
            return null;
        }

        var normalizedVersion = FormatSemanticVersion(parsedVersion);
        var title = GetString(root, "name");
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Flick " + normalizedVersion;
        }
        var notes = GetString(root, "body") ?? string.Empty;
        var htmlUrl = GetString(root, "html_url");
        if (string.IsNullOrWhiteSpace(htmlUrl) || !TryValidateTrustedWebUrl(htmlUrl))
        {
            htmlUrl = ReleasesHomeUrl + "/tag/" + Uri.EscapeDataString(tagName);
        }

        DateTimeOffset? publishedAt = null;
        if (GetString(root, "published_at") is { } publishedRaw
            && DateTimeOffset.TryParse(publishedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
        {
            publishedAt = dt;
        }

        string? installerName = null;
        string? installerUrl = null;
        long installerSize = 0;
        string? digestSha256 = null;
        string? checksumUrl = null;

        if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            var expectedFlickName = $"Flick-{normalizedVersion}-win-x64-Setup.exe";
            var expectedLegacyName = $"Screen-{normalizedVersion}-win-x64-Setup.exe";
            var assets = assetsElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item => new ReleaseAssetCandidate(
                    GetString(item, "name") ?? string.Empty,
                    GetString(item, "browser_download_url") ?? string.Empty,
                    GetInt64(item, "size"),
                    ParseSha256Digest(GetString(item, "digest"))))
                .Where(item => !string.IsNullOrWhiteSpace(item.Name) && TryValidateTrustedDownloadUri(item.DownloadUrl, out _))
                .ToArray();

            var chosen = assets.FirstOrDefault(asset => string.Equals(asset.Name, expectedFlickName, StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(asset => string.Equals(asset.Name, "Flick-Setup.exe", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(asset => string.Equals(asset.Name, expectedLegacyName, StringComparison.OrdinalIgnoreCase))
                ?? (assets.Where(asset => asset.Name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase)).ToArray() is [var single] ? single : null);

            if (chosen is not null)
            {
                installerName = chosen.Name;
                installerUrl = chosen.DownloadUrl;
                installerSize = chosen.Size;
                digestSha256 = chosen.DigestSha256;

                var companion = assets.FirstOrDefault(asset =>
                    string.Equals(asset.Name, chosen.Name + ".sha256", StringComparison.OrdinalIgnoreCase))
                    ?? assets.FirstOrDefault(asset =>
                        string.Equals(asset.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
                checksumUrl = companion?.DownloadUrl;
            }
        }

        return new AppReleaseInfo(
            normalizedVersion,
            tagName,
            title,
            notes.Trim(),
            htmlUrl,
            publishedAt,
            installerName,
            installerUrl,
            installerSize,
            digestSha256,
            checksumUrl);
    }

    internal static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var span = raw.Trim().AsSpan();
        if (span.Length > 0 && span[0] is 'v' or 'V')
        {
            span = span[1..];
        }

        var suffixIndex = span.IndexOfAny('+', '-');
        if (suffixIndex >= 0)
        {
            span = span[..suffixIndex];
        }

        var parts = span.ToString().Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var build = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out build))
        {
            return false;
        }

        version = new Version(major, minor, build);
        return true;
    }

    internal static string? ParseSha256ChecksumText(string text, string installerFileName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string? bareFallback = null;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || !IsSha256Hex(tokens[0]))
            {
                continue;
            }
            if (tokens.Length == 1 && lines.Length == 1)
            {
                bareFallback = tokens[0].ToUpperInvariant();
                continue;
            }

            if (tokens.Length >= 2)
            {
                var candidateName = tokens[^1].TrimStart('*');
                if (string.Equals(Path.GetFileName(candidateName), installerFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return tokens[0].ToUpperInvariant();
                }
            }
        }

        return bareFallback;
    }

    internal static bool TryValidateTrustedDownloadUri(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || parsed.Port != 443
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !AllowedDownloadHosts.Contains(parsed.Host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool TryValidateTrustedWebUrl(string? url) =>
        TryValidateTrustedDownloadUri(url, out var uri)
        && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);

    private void RefreshCachedPreferences(AppSettings? initialSettings = null)
    {
        try
        {
            var settings = initialSettings ?? _settingsStore.Load();
            _cachedAutoCheck = settings.AutoCheckForUpdates;
            _cachedLastCheckUtc = settings.LastUpdateCheckUtc;
            _cachedSkippedVersion = string.IsNullOrWhiteSpace(settings.SkippedUpdateVersion)
                ? null
                : NormalizeDisplayVersion(settings.SkippedUpdateVersion);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SimpleLogger.LogWarning($"Could not read update preferences: {exception.Message}");
        }
    }

    private async Task<UpdateCheckResult?> TryCheckViaWebReleaseRedirectAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var headRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(ReleasesHomeUrl + "/latest"));
            headRequest.Headers.Accept.ParseAdd("text/html");
            using var redirectResponse = await _httpClient.SendAsync(
                headRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            var status = (int)redirectResponse.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308) || redirectResponse.Headers.Location is not { } location)
            {
                return null;
            }

            var targetUri = location.IsAbsoluteUri ? location : new Uri(new Uri(ReleasesHomeUrl + "/latest"), location);
            if (!TryValidateTrustedWebUrl(targetUri.AbsoluteUri))
            {
                return null;
            }

            const string tagPrefix = "/releases/tag/";
            var path = targetUri.AbsolutePath;
            var tagIndex = path.IndexOf(tagPrefix, StringComparison.OrdinalIgnoreCase);
            if (tagIndex < 0)
            {
                return null;
            }

            var tagName = Uri.UnescapeDataString(path[(tagIndex + tagPrefix.Length)..].Trim('/'));
            if (!TryParseSemanticVersion(tagName, out var remoteVersion))
            {
                return null;
            }

            var normalizedVersion = FormatSemanticVersion(remoteVersion);
            var defaultInstallerName = $"Flick-{normalizedVersion}-win-x64-Setup.exe";
            var downloadBase = $"{ReleasesHomeUrl}/download/{Uri.EscapeDataString(tagName)}/";
            var release = new AppReleaseInfo(
                normalizedVersion,
                tagName,
                "Flick " + normalizedVersion,
                string.Empty,
                targetUri.AbsoluteUri,
                null,
                defaultInstallerName,
                downloadBase + defaultInstallerName,
                0,
                null,
                downloadBase + "SHA256SUMS.txt");

            TryRecordCheckTimestamp();
            return remoteVersion > _parsedCurrentVersion
                ? new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, release)
                : new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, release);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or FormatException or UpdateVerificationException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> ResolveExpectedSha256Async(AppReleaseInfo release, CancellationToken cancellationToken)
    {
        var digestHash = IsSha256Hex(release.ExpectedSha256) ? release.ExpectedSha256!.ToUpperInvariant() : null;
        string? companionHash = null;

        if (!string.IsNullOrWhiteSpace(release.ChecksumDownloadUrl)
            && TryValidateTrustedDownloadUri(release.ChecksumDownloadUrl, out var checksumUri))
        {
            using var response = await SendGetFollowingTrustedRedirectsAsync(
                checksumUri,
                accept: "text/plain, application/octet-stream",
                includeGitHubApiVersion: false,
                cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var text = await ReadBoundedTextAsync(response.Content, MaximumChecksumBytes, cancellationToken).ConfigureAwait(false);
                companionHash = ParseSha256ChecksumText(text, release.InstallerName!);
            }
        }

        if (digestHash is not null && companionHash is not null && !HashesEqual(digestHash, companionHash))
        {
            throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);
        }

        return digestHash ?? companionHash;
    }

    private async Task<HttpResponseMessage> SendGetFollowingTrustedRedirectsAsync(
        Uri initialUri,
        string accept,
        bool includeGitHubApiVersion,
        CancellationToken cancellationToken)
    {
        var current = initialUri;
        for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
        {
            if (!TryValidateTrustedDownloadUri(current.AbsoluteUri, out current))
            {
                throw new UpdateVerificationException(UpdateStrings.ErrorUnsafeHost);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.ParseAdd(accept);
            if (includeGitHubApiVersion && string.Equals(current.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null)
                {
                    throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            return response;
        }

        throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
    }

    private void TryRecordCheckTimestamp()
    {
        var now = DateTimeOffset.UtcNow;
        _cachedLastCheckUtc = now;
        try
        {
            _settingsStore.Update(latest => latest.LastUpdateCheckUtc = now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SimpleLogger.LogWarning($"Could not record update check timestamp: {exception.Message}");
        }
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } length && length > maxBytes)
        {
            throw new UpdateVerificationException(UpdateStrings.ErrorInvalidMetadata);
        }

        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new UpdateVerificationException(UpdateStrings.ErrorInvalidMetadata);
            }

            memory.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static bool HashesEqual(string leftHex, string rightHex)
    {
        if (!IsSha256Hex(leftHex) || !IsSha256Hex(rightHex))
        {
            return false;
        }

        var leftBytes = Convert.FromHexString(leftHex);
        var rightBytes = Convert.FromHexString(rightHex);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = digest[prefix.Length..].Trim();
        return IsSha256Hex(hex) ? hex.ToUpperInvariant() : null;
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static string SanitizeInstallerFileName(string name)
    {
        var fileName = Path.GetFileName(name.Trim());
        if (string.IsNullOrWhiteSpace(fileName)
            || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Contains("..", StringComparison.Ordinal))
        {
            throw new UpdateVerificationException(UpdateStrings.StatusNoInstallerAsset);
        }

        return fileName;
    }

    private static void EnsureSafeDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        for (var current = Path.GetFullPath(directory); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) && IsReparsePoint(current))
            {
                throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
            }
        }
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? ReadInstalledLocationFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegistrySubKey);
            return key?.GetValue("InstallLocation") as string;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string ReadAssemblyVersion()
    {
        var assembly = typeof(App).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
    }

    private static string NormalizeDisplayVersion(string raw) =>
        TryParseSemanticVersion(raw, out var parsed) ? FormatSemanticVersion(parsed) : raw.Trim().TrimStart('v', 'V');

    private static string FormatSemanticVersion(Version version) =>
        $"{version.Major.ToString(CultureInfo.InvariantCulture)}.{version.Minor.ToString(CultureInfo.InvariantCulture)}.{Math.Max(0, version.Build).ToString(CultureInfo.InvariantCulture)}";

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool GetBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long GetInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;

    private sealed record ReleaseAssetCandidate(string Name, string DownloadUrl, long Size, string? DigestSha256);
}
