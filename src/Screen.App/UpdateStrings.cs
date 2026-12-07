namespace Screen.App;

internal static class UpdateStrings
{
    public const string TrayMenuCheckForUpdates = "检查更新";
    public const string DialogTitle = "Flick · 检查更新";
    public const string CurrentVersionFormat = "当前版本：v{0}";
    public const string LatestVersionFormat = "最新版本：v{0}";
    public const string PublishedAtFormat = "发布时间：{0}";
    public const string InstallerSizeFormat = "安装包大小：{0}";
    public const string ReleaseNotesLabel = "更新说明";
    public const string ReleaseNotesEmpty = "此版本未提供额外更新说明，可前往 GitHub 查看完整发布记录。";
    public const string StatusChecking = "正在连接 GitHub Releases 检查正式版本…";
    public const string StatusUpToDate = "当前已是最新正式版本，无需更新。";
    public const string StatusUpdateAvailableFormat = "发现新正式版本 v{0}，下载并校验 SHA-256 后可自动原地升级（保留你的设置、快捷键与凭据）。";
    public const string StatusNoInstallerAsset = "已发现新版本，但该发布页未附带 Windows x64 安装包，请前往 GitHub 手动查看。";
    public const string StatusNoChecksum = "已发现新版本，但该发布页未提供 SHA-256 校验值；为确保安全暂不自动静默安装，请前往 GitHub 手动下载。";
    public const string StatusDownloadingFormat = "正在下载安装包：{0} / {1}（{2}%）";
    public const string StatusDownloadingUnknownFormat = "正在下载安装包：{0}";
    public const string StatusVerifying = "正在校验安装包 SHA-256 完整性…";
    public const string StatusLaunchingInstaller = "校验通过，正在退出当前 Flick 并启动静默升级…";
    public const string StatusInteractiveInstaller = "校验通过，已启动新版安装向导（当前运行路径与已注册安装目录不同，请按向导确认安装位置）。";
    public const string StatusCanceled = "已取消下载，你可以稍后重试。";
    public const string StatusSkippedFormat = "已忽略 v{0} 的自动提示，仍可随时通过“检查更新”手动安装。";
    public const string AutoCheckLabel = "启动时自动静默检查更新";
    public const string AutoCheckDescription = "每 24 小时检查一次，断网静默跳过，不上传任何本地数据";
    public const string DownloadAndUpdate = "下载并更新";
    public const string InstallDownloaded = "立即安装更新";
    public const string CancelDownload = "取消下载";
    public const string Recheck = "重新检查";
    public const string OpenReleasePage = "在 GitHub 查看";
    public const string SkipVersion = "忽略此版本";
    public const string Close = "关闭";
    public const string ErrorNetwork = "无法连接 GitHub 检查更新，请检查网络或代理设置后重试。";
    public const string ErrorRateLimited = "GitHub API 访问频率暂时受限，请稍后再试或直接前往 GitHub 查看。";
    public const string ErrorNoRelease = "当前仓库尚未发布正式版本。";
    public const string ErrorInvalidMetadata = "无法解析 GitHub 发布元数据，请前往 GitHub 查看。";
    public const string ErrorDownloadFailed = "下载安装包失败，请检查网络连接后重试。";
    public const string ErrorHashMismatch = "安装包 SHA-256 校验未通过，已删除临时文件并取消安装。";
    public const string ErrorUnsafeHost = "下载重定向指向了非受信任域名，已中止更新。";
    public const string ErrorLaunchFailedFormat = "无法启动升级安装程序：{0}";
    public const string ActiveWorkAborted = "当前有正在进行的录屏或操作，已取消自动退出。完成后可再次点击“立即安装更新”（无需重新下载）。";
    public const string TrayBalloonTitleFormat = "发现 Flick 新版本 v{0}";
    public const string TrayBalloonBody = "点击此通知，或右键托盘图标选择“检查更新”即可下载并原地升级。";
}
