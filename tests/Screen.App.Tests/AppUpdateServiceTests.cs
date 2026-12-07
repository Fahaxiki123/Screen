using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Screen.Core;

namespace Screen.App.Tests;

[TestClass]
public sealed class AppUpdateServiceTests
{
    [TestMethod]
    public void ParseReleaseJsonExtractsStableVersionPreferredAssetAndChecksum()
    {
        var hash = new string('a', 64);
        var json = $$"""
        {
          "tag_name": "v2.0.5",
          "name": "Flick 2.0.5",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-12-08T10:00:00Z",
          "html_url": "https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5",
          "body": "- 重塑托盘菜单视觉与磁吸动效\n- 新增应用内自动检查更新",
          "assets": [
            {
              "name": "Flick-Setup.exe",
              "size": 100,
              "browser_download_url": "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-Setup.exe"
            },
            {
              "name": "Flick-2.0.5-win-x64-Setup.exe",
              "size": 256,
              "digest": "sha256:{{hash}}",
              "browser_download_url": "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe"
            },
            {
              "name": "SHA256SUMS.txt",
              "size": 96,
              "browser_download_url": "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/SHA256SUMS.txt"
            }
          ]
        }
        """;

        var info = GitHubAppUpdateService.ParseReleaseJson(json);

        Assert.IsNotNull(info);
        Assert.AreEqual("2.0.5", info.Version);
        Assert.AreEqual("Flick-2.0.5-win-x64-Setup.exe", info.InstallerName);
        Assert.AreEqual(256L, info.InstallerSizeBytes);
        var expectedHash = hash.ToUpperInvariant();
        var actualHash = info.ExpectedSha256;
        Assert.AreEqual(expectedHash, actualHash);
        Assert.AreEqual("https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/SHA256SUMS.txt", info.ChecksumDownloadUrl);
        Assert.IsTrue(info.CanAutoInstall);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void ParseReleaseJsonRejectsDraftAndPrerelease(bool draft, bool prerelease)
    {
        var json = $$"""
        {
          "tag_name": "v2.0.5",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": []
        }
        """;

        Assert.IsNull(GitHubAppUpdateService.ParseReleaseJson(json));
    }

    [TestMethod]
    public async Task CheckForUpdatesFallsBackToWebLatestRedirectWhenApiIsRateLimitedAsync()
    {
        using var fixture = new UpdateTestFixture();
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == GitHubAppUpdateService.LatestReleaseApiUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (url == GitHubAppUpdateService.ReleasesHomeUrl + "/latest")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var service = fixture.CreateService(currentVersion: "2.0.4", handler: handler);
        var result = await service.CheckForUpdatesAsync();

        Assert.AreEqual(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.IsNotNull(result.Release);
        Assert.AreEqual("2.0.5", result.Release.Version);
        Assert.AreEqual("Flick-2.0.5-win-x64-Setup.exe", result.Release.InstallerName);
        Assert.AreEqual("https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/SHA256SUMS.txt", result.Release.ChecksumDownloadUrl);
        Assert.IsTrue(result.Release.CanAutoInstall);
    }

    [TestMethod]
    public async Task CheckForUpdatesRespects24HourAutoCheckThrottleAndSkippedVersionAsync()
    {
        using var fixture = new UpdateTestFixture();
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        using var service = fixture.CreateService(currentVersion: "2.0.4", handler: new StubHandler(_ =>
            JsonResponse("""{"tag_name":"v2.0.4","draft":false,"prerelease":false,"assets":[]}""")));

        Assert.IsTrue(service.ShouldCheckAutomatically(now));
        var result = await service.CheckForUpdatesAsync(isAutomatic: true);
        Assert.AreEqual(UpdateCheckStatus.UpToDate, result.Status);
        Assert.IsFalse(service.ShouldCheckAutomatically(DateTimeOffset.UtcNow.AddHours(2)));
        Assert.IsTrue(service.ShouldCheckAutomatically(DateTimeOffset.UtcNow.AddHours(25)));

        await service.SetAutoCheckEnabledAsync(false);
        Assert.IsFalse(service.ShouldCheckAutomatically(DateTimeOffset.UtcNow.AddDays(10)));

        await service.SetSkippedVersionAsync("2.0.5");
        Assert.IsTrue(service.IsVersionSkipped("v2.0.5"));
        Assert.IsFalse(service.IsVersionSkipped("2.0.6"));

        var reloaded = new JsonSettingsStore(fixture.SettingsPath).Load();
        Assert.IsFalse(reloaded.AutoCheckForUpdates);
        Assert.AreEqual("2.0.5", reloaded.SkippedUpdateVersion);
        Assert.IsNotNull(reloaded.LastUpdateCheckUtc);
    }

    [TestMethod]
    public async Task DownloadAndVerifyFollowsTrustedRedirectVerifiesSha256AndCachesPackageAsync()
    {
        using var fixture = new UpdateTestFixture();
        var payload = Encoding.UTF8.GetBytes("flick-installer-payload-bytes-2.0.5");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload));
        var downloadHits = 0;

        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe")
            {
                downloadHits++;
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/files/Flick-2.0.5-win-x64-Setup.exe");
                return redirect;
            }

            if (url == "https://release-assets.githubusercontent.com/files/Flick-2.0.5-win-x64-Setup.exe")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
            }

            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{expectedHash.ToLowerInvariant()}  Flick-2.0.5-win-x64-Setup.exe\n")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var service = fixture.CreateService(currentVersion: "2.0.4", handler: handler);
        var release = new AppReleaseInfo(
            Version: "2.0.5",
            TagName: "v2.0.5",
            Title: "Flick 2.0.5",
            ReleaseNotes: "Notes",
            HtmlUrl: "https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5",
            PublishedAtUtc: DateTimeOffset.UtcNow,
            InstallerName: "Flick-2.0.5-win-x64-Setup.exe",
            InstallerDownloadUrl: "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe",
            InstallerSizeBytes: payload.Length,
            ExpectedSha256: expectedHash,
            ChecksumDownloadUrl: "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/SHA256SUMS.txt");

        var first = await service.DownloadAndVerifyAsync(release);
        Assert.AreEqual("2.0.5", first.Version);
        Assert.AreEqual(expectedHash, first.Sha256);
        Assert.IsTrue(File.Exists(first.InstallerPath));
        Assert.AreEqual(1, downloadHits);

        // 第二次调用直接复用已通过 SHA-256 校验的本地缓存安装包。
        var second = await service.DownloadAndVerifyAsync(release);
        Assert.AreEqual(first.InstallerPath, second.InstallerPath);
        Assert.AreEqual(1, downloadHits);
    }

    [TestMethod]
    public async Task DownloadAndVerifyDeletesTempFileWhenHashMismatchesOrRedirectIsUntrustedAsync()
    {
        using var fixture = new UpdateTestFixture();
        var payload = Encoding.UTF8.GetBytes("corrupted-bytes");
        var wrongHash = new string('0', 64);

        var mismatchHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        using var mismatchService = fixture.CreateService(currentVersion: "2.0.4", handler: mismatchHandler);
        var mismatchRelease = new AppReleaseInfo(
            "2.0.5", "v2.0.5", "Flick 2.0.5", "", "https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5",
            null, "Flick-2.0.5-win-x64-Setup.exe",
            "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe",
            payload.Length, wrongHash, null);

        var error = await Assert.ThrowsExactlyAsync<UpdateVerificationException>(() =>
            mismatchService.DownloadAndVerifyAsync(mismatchRelease));
        Assert.AreEqual(UpdateStrings.ErrorHashMismatch, error.Message);
        Assert.AreEqual(0, Directory.GetFiles(Path.Combine(fixture.UpdatesRoot, "2.0.5")).Length);

        var untrustedRedirectHandler = new StubHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://untrusted.example.invalid/Flick-Setup.exe");
            return redirect;
        });
        using var redirectService = fixture.CreateService(currentVersion: "2.0.4", handler: untrustedRedirectHandler);
        var redirectError = await Assert.ThrowsExactlyAsync<UpdateVerificationException>(() =>
            redirectService.DownloadAndVerifyAsync(mismatchRelease));
        Assert.AreEqual(UpdateStrings.ErrorUnsafeHost, redirectError.Message);
    }

    [TestMethod]
    public void CleanupStaleDownloadsRemovesCurrentAndOlderVersionsOnly()
    {
        using var fixture = new UpdateTestFixture();
        var oldDir = Path.Combine(fixture.UpdatesRoot, "2.0.3");
        var currentDir = Path.Combine(fixture.UpdatesRoot, "2.0.4");
        var newerDir = Path.Combine(fixture.UpdatesRoot, "2.0.5");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(newerDir);
        File.WriteAllText(Path.Combine(oldDir, "Flick-Setup.exe"), "old");
        File.WriteAllText(Path.Combine(currentDir, "Flick-Setup.exe"), "cur");
        File.WriteAllText(Path.Combine(newerDir, "Flick-Setup.exe"), "new");

        using var service = fixture.CreateService(currentVersion: "2.0.4", handler: new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        service.CleanupStaleDownloads();

        Assert.IsFalse(Directory.Exists(oldDir));
        Assert.IsFalse(Directory.Exists(currentDir));
        Assert.IsTrue(Directory.Exists(newerDir));
    }

    [TestMethod]
    public void InstalledCopyDetectionMatchesNormalizedInstallLocation()
    {
        using var fixture = new UpdateTestFixture();
        var installDir = Path.Combine(fixture.Root, "Programs", "Screen");
        using var matching = fixture.CreateService("2.0.4", new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            installedLocation: installDir + Path.DirectorySeparatorChar, currentBaseDirectory: installDir);
        using var different = fixture.CreateService("2.0.4", new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            installedLocation: installDir, currentBaseDirectory: Path.Combine(fixture.Root, "DevBuild"));

        Assert.IsTrue(matching.IsCurrentProcessInstalledCopy());
        Assert.IsFalse(different.IsCurrentProcessInstalledCopy());
    }

    [TestMethod]
    public async Task DialogViewModelDownloadsVerifiesHandlesActiveRecordingAbortAndLaunchesWithoutRedownloadAsync()
    {
        using var fixture = new UpdateTestFixture();
        var fakeInstallerPath = Path.Combine(fixture.Root, "Flick-2.0.5-win-x64-Setup.exe");
        await File.WriteAllTextAsync(fakeInstallerPath, "verified");
        var release = new AppReleaseInfo(
            "2.0.5", "v2.0.5", "Flick 2.0.5", "更新说明",
            "https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5",
            DateTimeOffset.UtcNow, "Flick-2.0.5-win-x64-Setup.exe",
            "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe",
            1024, new string('b', 64), null);
        var fakeService = new FakeUpdateService(release, fakeInstallerPath);
        var allowInstall = false;
        var shutdownRequested = false;

        using var vm = new UpdateDialogViewModel(
            fakeService,
            confirmBeforeInstallAsync: () => Task.FromResult(allowInstall),
            requestShutdownAsync: () =>
            {
                shutdownRequested = true;
                return Task.CompletedTask;
            },
            relaunchAfterInstall: true);

        await vm.InitializeAsync();
        Assert.IsTrue(vm.HasUpdateAvailable);
        Assert.IsTrue(vm.CanDownloadAndInstall);

        // 首次点击下载并校验，若当前正在录屏则安全中止自动退出，保留已校验安装包。
        await vm.PrimaryActionCommand.ExecuteAsync();
        Assert.AreEqual(1, fakeService.DownloadCalls);
        Assert.AreEqual(0, fakeService.LaunchCalls);
        Assert.IsFalse(shutdownRequested);
        Assert.AreEqual(UpdateStrings.ActiveWorkAborted, vm.StatusText);
        Assert.AreEqual(UpdateStrings.InstallDownloaded, vm.PrimaryActionText);

        // 录屏结束后再次点击直接复用已校验安装包，启动升级并请求退出。
        allowInstall = true;
        await vm.PrimaryActionCommand.ExecuteAsync();
        Assert.AreEqual(1, fakeService.DownloadCalls);
        Assert.AreEqual(1, fakeService.LaunchCalls);
        Assert.IsTrue(shutdownRequested);
    }

    [STATestMethod]
    public void UpdateDialogOpensWithReleaseInfoAndRendersCleanly()
    {
        EnsureThemeResources();
        var release = new AppReleaseInfo(
            "2.0.5",
            "v2.0.5",
            "Flick 2.0.5",
            "- 托盘右键菜单升级为极速磁吸悬停、移除焦点蓝边与脏阴影\n- 新增应用内自动检查更新与 SHA-256 静默原地升级",
            "https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5",
            new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.FromHours(8)),
            "Flick-2.0.5-win-x64-Setup.exe",
            "https://github.com/Fahaxiki123/Screen/releases/download/v2.0.5/Flick-2.0.5-win-x64-Setup.exe",
            68 * 1024 * 1024,
            new string('a', 64),
            null);
        var fakeService = new FakeUpdateService(release, "unused");
        var vm = new UpdateDialogViewModel(fakeService, initialRelease: release);
        var dialog = new UpdateDialog(vm)
        {
            Left = -30000,
            Top = -30000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        try
        {
            dialog.Show();
            PumpDispatcher(dialog, 80);
            Assert.AreEqual(UpdateStrings.DialogTitle, dialog.Title);

            var snapshotDir = Environment.GetEnvironmentVariable("FLICK_QA_SNAPSHOT_DIR");
            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                CaptureWindow(dialog, Path.Combine(snapshotDir, "update_dialog.png"));
            }
        }
        finally
        {
            dialog.Close();
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void PumpDispatcher(Window window, int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }

    private static void CaptureWindow(Window window, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    private static void EnsureThemeResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (!app.Resources.Contains("AppleSwitchStyle"))
        {
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri("/Screen;component/Themes/Tokens.xaml", UriKind.Relative)));
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri("/Screen;component/Themes/GraphiteControls.xaml", UriKind.Relative)));
        }
        if (!app.Resources.Contains("ThemeFocusVisualStyle"))
        {
            app.Resources["ThemeFocusVisualStyle"] = new Style(typeof(System.Windows.Controls.Control));
        }
        if (!app.Resources.Contains("CardPrimaryButtonStyle"))
        {
            app.Resources["CardPrimaryButtonStyle"] = new Style(typeof(System.Windows.Controls.Button));
        }
    }

    private sealed class UpdateTestFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Screen.App.Tests", "Updates-" + Guid.NewGuid().ToString("N"));
        public string SettingsPath => Path.Combine(Root, "settings.json");
        public string UpdatesRoot => Path.Combine(Root, "Updates");
        public JsonSettingsStore Store { get; }

        public UpdateTestFixture()
        {
            Directory.CreateDirectory(Root);
            Store = new JsonSettingsStore(SettingsPath);
        }

        public GitHubAppUpdateService CreateService(
            string currentVersion,
            HttpMessageHandler handler,
            string? installedLocation = null,
            string? currentBaseDirectory = null) =>
            new(Store, handler, currentVersion, UpdatesRoot, () => installedLocation, currentBaseDirectory ?? Root);

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeUpdateService(AppReleaseInfo release, string installerPath) : IAppUpdateService
    {
        public event Action<bool>? AutoCheckEnabledChanged;
        public int DownloadCalls { get; private set; }
        public int LaunchCalls { get; private set; }
        public string CurrentVersion => "2.0.4";
        public string ReleasePageUrl => release.HtmlUrl;
        public bool AutoCheckEnabled { get; private set; } = true;
        public bool ShouldCheckAutomatically(DateTimeOffset nowUtc) => true;

        public Task SetAutoCheckEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            AutoCheckEnabled = enabled;
            AutoCheckEnabledChanged?.Invoke(enabled);
            return Task.CompletedTask;
        }

        public Task SetSkippedVersionAsync(string? version, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsVersionSkipped(string version) => false;

        public Task<UpdateCheckResult> CheckForUpdatesAsync(bool isAutomatic = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, release));

        public Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(AppReleaseInfo info, IProgress<UpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            progress?.Report(new UpdateDownloadProgress(512, 1024));
            progress?.Report(new UpdateDownloadProgress(1024, 1024, IsVerifying: true));
            return Task.FromResult(new VerifiedUpdatePackage(info.Version, installerPath, info.ExpectedSha256!));
        }

        public UpdateLaunchResult LaunchInstaller(VerifiedUpdatePackage package, bool relaunchAfterInstall)
        {
            LaunchCalls++;
            return new UpdateLaunchResult(true, IsSilentInPlaceUpgrade: true);
        }

        public void CleanupStaleDownloads() { }
    }
}
