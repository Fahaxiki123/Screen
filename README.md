# Flick

> 原项目 `Screen` 全面焕新为 **Flick**，全新浅色磨砂 × 液态玻璃界面与高定品牌图标正式发布。

个人使用的 Windows 截图、贴图、录屏、文字识别与翻译工具，使用 .NET 10 / WPF。

程序、托盘、设置窗与安装器使用统一的 Flick 晴空蓝虚线选区图标；全应用采用浅色磨砂 × 液态玻璃主题、Apple G2 连续曲率卡片与物理弹簧微动效，提供顶部模式条、智能跟随工具栏、翻译卡片、原位覆盖翻译和录屏灵动岛。

## 下载

**[获取最新稳定版](https://github.com/Fahaxiki123/Screen/releases/latest)** · [全部版本](https://github.com/Fahaxiki123/Screen/releases)

**[下载 Flick 2.0.8 · Windows x64 离线安装包（.exe）](https://github.com/Fahaxiki123/Screen/releases/download/v2.0.8/Flick-2.0.8-win-x64-Setup.exe)** · [版本说明](https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.8) · [SHA-256 校验文件](https://github.com/Fahaxiki123/Screen/releases/download/v2.0.8/SHA256SUMS.txt) · [同版本源码](https://github.com/Fahaxiki123/Screen/tree/v2.0.8)

支持 Windows 10 21H2（19044）及更新版本的 Windows 10 / Windows 11 x64。安装包内含 .NET 10 Desktop Runtime、Visual C++ 运行库、本地 PaddleOCR 模型与 FFmpeg，无需管理员权限。已安装 2.0.5 及以上版本的用户可以从托盘菜单或设置页选择「检查更新」。升级保留原有配置和 Windows 凭据管理器中的 API 密钥。

### 2.0.8 主要更新

本次正式版汇总了自 [2.0.5](https://github.com/Fahaxiki123/Screen/releases/tag/v2.0.5) 以来的改进，重点解决快捷键偶发失效、长截图重复拼接、翻译时界面卡顿和录屏偏好丢失。

- **快捷键与启动**　优先模式改用独立输入线程，增加 Windows 原始输入作为备用通道，避免同一次按键重复触发。解锁或唤醒后会刷新注册。选区被其他窗口遮住时，可再按一次原快捷键尝试找回。启动时并行加载设置和界面，截图与 OCR 组件也会分别预载。
- **长截图**　连续滚动时优先采集选区并缓冲中间画面。根据文字和边框等细节对齐，在重叠区内选择接缝。识别到固定侧栏时只保留一次并延展底色。若两屏缺少可辨认的共同内容，预览会显示「对齐参考」，滚回图中位置即可尝试续接。
- **截图与贴图**　按 Ctrl+A 选择完整画面，方向键微调选区或选中的标注，按住 Shift 每次移动 10 像素。复制成功后立即收起选区，PNG 在后台保存。贴图支持 Ctrl+C 复制原图、Ctrl+S 保存、Ctrl+0 恢复原始大小，滚轮围绕指针缩放。
- **文字识别与翻译**　鼠标移到识别或翻译按钮时预热本地模型，预热不会上传图片或文字。裁剪、标注渲染和原位译文排版转到后台。识别失败可直接重试，切换卡片时保留当前选区的原文纠错。
- **录屏与设置**　准备栏即时记住格式、系统声音、麦克风和点击波纹，取消录制后仍保留。GIF 静音，切回 MP4 后恢复原有声音偏好。倒计时可按 Esc 取消，停止采集后立即释放快捷键。录屏快捷键也能从快捷键页修改。
- **保存与恢复**　长截图取消另存为后仍可继续保存、复制或编辑。长图编辑器支持 Ctrl+S 保存、Ctrl+C 复制后继续编辑，超长标注图按原分辨率分块导出。录屏预览在导出过程中关闭会先确认。

部分独占全屏游戏仍可能遮挡选区，遇到这种情况可以试用无边框窗口模式。

## 已实现的功能

- 区域/窗口截图、选区调整、取色和放大镜。
- 矩形、椭圆、线条、箭头、画笔、文字、序号、像素/模糊马赛克，标注新增与修改支持撤销重做。
- 向下自动/手动滚动截图、结果编辑和裁剪。
- 桌面贴图、贴图穿透与恢复。
- 随程序分发的 PaddleOCR 模型、腾讯云 OCR、本地/云端识别策略；OCR 卡片支持手工编辑纠错后直接翻译。
- 翻译服务有两种：默认的免费在线翻译（无需配置），以及可自填地址、模型和 API Key 的 AI 自然翻译。AI 支持第二模型竞速，也可在失败时仅将未完成的部分交给免费在线翻译。
- OCR/翻译等待时在选区内上下往返扫光，翻译可在设置的「识别与翻译」切换浮动卡片与原位覆盖，并在卡片与原位悬浮条间一键互切。
- 原位译文按识别位置覆盖，可对照原文、复制译文、切回卡片查看，并将当前显示画面复制、保存 PNG 或贴图。
- 单显示器或跨显示器区域录屏、暂停恢复、系统声/麦克风、点击效果、MP4 / GIF、录后预览与时长裁切。
- 热键、启动项与保存目录设置。
- 应用内检查更新、SHA-256 完整性校验与静默原地升级。

原位翻译通过局部底色覆盖文字，复杂图片背景可能出现覆盖痕迹，过长译文会缩小字号。单显示器录屏走 DXGI，要求 SDR。跨显示器选区按桌面物理像素采集，显示器布局中的空白区域填黑。当前翻译提供方以上述列表为准，本地 OCR 模型随项目提供。

跨显示器录屏请从录屏快捷键或托盘「录屏」开始，拖出覆盖多个屏幕的选区。

## 环境与获取源码

- x64 Windows 10 21H2（19044）及更新版本的 Windows 10 / Windows 11。项目使用较新的 Windows SDK，最低运行平台声明为 `10.0.19044.0`。
- .NET 10 SDK。
- Git 和 Git LFS，FFmpeg 二进制通过 Git LFS 保存。
- 构建安装包时另需 PowerShell 7 和 NSIS 3.12。

复现 2.0.8 正式版时，请在用于存放项目的父目录中执行以下命令。持续开发可使用 `main` 分支。

```powershell
git lfs install
git clone --branch v2.0.8 --single-branch https://github.com/Fahaxiki123/Screen.git 开发工程
Set-Location 开发工程
git lfs pull
```

`开发工程` 是发布脚本的默认目录约定。已有不同名称的源码目录时，可使用 `./rebuild-and-restart.ps1 -ProductRoot '<源码目录外的产品目录>'` 显式指定发布位置。

`src/Screen.App/ffmpeg/bin/ffmpeg.exe` 应为完整的可执行文件，构建和录屏集成测试均依赖它。OCR 模型位于 `src/Screen.App/Models/Ocr`，安装器所需的 Visual C++ 运行库位于 `tools/installer/runtime/win-x64`。这些依赖及随附的第三方声明应与源码一同保留。

## 构建与验证

在 `开发工程` 目录中执行以下命令。首次还原依赖需要访问 NuGet。

```powershell
dotnet restore Screen.slnx
dotnet build Screen.slnx -c Release --no-restore
dotnet test Screen.slnx -c Release --no-build --no-restore
dotnet format Screen.slnx whitespace --verify-no-changes --no-restore
```

也可运行 `./verify.ps1` 执行上述检查。发布脚本的独立回归检查可通过 `./tools/Test-PublishFlow.ps1` 运行。

`src/Screen.Core` 保存算法和服务，`src/Screen.App` 集成 Windows/WPF。`tests/Screen.Core.Tests` 与 `tests/Screen.App.Tests` 使用离线数据、临时文件及模拟服务，云服务请求由测试替身接管。

## 开发运行

```powershell
dotnet run --project src/Screen.App/Screen.App.csproj -c Release
```

开发运行会使用当前 Windows 用户的 Screen 配置。程序在托盘中常驻，切换开发版与正式版前，应先完成截图或录屏并从托盘退出当前实例。

## 发布与运行

发布脚本沿用以下相对目录布局，`正式版` 和 `安装包` 都位于源码目录的上一层。脚本会按需创建输出目录。

```text
项目父目录/
├─ 开发工程/    # 本仓库
├─ 正式版/      # 自包含发布结果
└─ 安装包/      # 分发安装文件
```

先完成截图或录屏并从托盘退出 Screen，再从 `开发工程` 执行发布命令。

```powershell
./rebuild-and-restart.ps1
```

脚本在 `artifacts/publish` 下的临时目录构建，通过完整性检查后整体替换 `../正式版` 并启动程序。使用 `./rebuild-and-restart.ps1 -NoRestart` 可仅发布。成功后清理临时候选与回滚目录，失败时保留或恢复旧版。若程序仍在运行，脚本会停止更新并提示退出。用户设置和凭据使用独立的用户级存储。

正式版采用 **Windows x64 自包含发布**，自带 .NET Desktop Runtime、OCR 模型、原生库与 FFmpeg。日常使用可启动 `../正式版/Screen.exe`，分发时必须保留完整发布目录，运行环境随重新发布更新。

### 构建安装包

另行准备 NSIS 3.12，在 PowerShell 7 中执行以下命令，并将编译器路径替换为实际位置。

```powershell
./tools/build-installer.ps1 -CompilerPath 'C:\Tools\NSIS\makensis.exe'
```

脚本也会从 `PATH`、常见 NSIS 安装目录及 `artifacts/tooling/nsis-3.12/Bin/makensis.exe` 自动发现编译器。打包使用上一层已有的 `正式版` 目录，应先完成发布与功能检查。构建成功后，`../安装包` 中保留当前版本的 `Flick-<版本>-win-x64-Setup.exe`。

安装器按当前用户安装，可直接使用标准用户权限，包含 .NET、OCR 模型、FFmpeg 和 Visual C++ 运行库。用户作品、个人配置与密钥由各用户自行管理，默认保存目录为使用者自己的图片目录，云服务配置由使用者自行填写。

图标可通过 `powershell.exe -NoProfile -STA -File tools/generate-app-icon.ps1` 重建。构建与发布产生的 `bin`、`obj` 及 `artifacts/publish` 属于本地输出，可通过对应流程重新生成。

## 默认快捷键

| 操作 | 默认值 |
| --- | --- |
| 截图 | Ctrl+Shift+A |
| 录屏 | Ctrl+Shift+R |
| 恢复穿透贴图 | F1 |
| 完成截图 | Enter / Ctrl+C |
| 保存截图 | Ctrl+S |
| 选择完整画面 | Ctrl+A |
| 微调选区或所选标注 | 方向键移动 1 像素，Shift+方向键移动 10 像素 |
| 撤销 / 重做标注 | Ctrl+Z / Ctrl+Y 或 Ctrl+Shift+Z |
| 复制贴图 / 保存贴图 / 恢复大小 | Ctrl+C / Ctrl+S / Ctrl+0 |
| 取消截图 | Esc |

OCR/翻译文本获得焦点时，复制、换行和撤销交给文本框处理。

截图、录屏和恢复贴图均可直接设置 F1–F24。快捷键页可启用「快捷键优先交给 Flick」。只匹配设置好的组合，例如设置 F4 时，按住 Shift、Ctrl 或 Alt 再按 F4 不会触发截图。独占全屏游戏可能遮挡选区，可以试用无边框窗口模式。系统保留的操作和其他应用的键盘钩子仍可能先收到按键。

## 配置和失败恢复

- 设置文件位于 `%LOCALAPPDATA%/Screen/settings.json`。
- 密钥保存在 Windows 凭据管理器，与 settings.json 分开存储。
- 日志位于 `%LOCALAPPDATA%/Screen/logs`。
- 录屏保存失败时，提示会给出恢复素材目录。请保留该目录，直至完成素材恢复。
- 裁切复制会在原录屏目录生成独立 MP4，关闭预览后仍可使用已复制文件。
- 新安装默认使用免费在线翻译。升级后，原先选用腾讯机器翻译或 MyMemory 的设置会自动切回免费在线翻译；原先选用 AI 的用户保留所选服务、模型和密钥。
- AI 失败时，只有打开「AI 失败时使用免费在线翻译」才会将原文交给免费在线翻译；免费服务失败会直接报错，不会再转发给其他翻译商。
- OCR 联网行为以「识别与翻译 → 高级选项」中的策略和说明为准；选区添加任意标注后自动按标注后渲染像素识别，避免被遮挡文字从底层窗口泄漏。

## 验证边界

自动测试覆盖离线 HTTP、临时文件、模拟音频回调、离屏 WPF 控件和 FFmpeg 编解码。不同显卡、声卡、DPI、HDR 及长时间录制仍需实机验收。NAudio 3 旧采集接口存在弃用提示，迁移新接口需要设备录制与回放验证。

项目为个人使用，项目代码保留所有权利。第三方信息见 `src/Screen.App/THIRD-PARTY-NOTICES.txt`，完整随附声明位于 `tools/installer/third-party-notices`。
