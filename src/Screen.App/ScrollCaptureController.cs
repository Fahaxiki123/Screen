using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Documents;
using Screen.Core;

namespace Screen.App;

internal enum ScrollCaptureFinishAction
{
    Copy,
    Edit,
    Save
}

internal sealed class ScrollCaptureController : IDisposable
{
    private const string ManualHint = "向下滚动 · Enter 复制 · Esc 取消";
    private const string AutomaticHint = "自动滚动中 · 再点暂停 · 到底自动复制";
    private readonly SelectionRegion _selection;
    private readonly JsonSettingsStore _settings;
    private readonly Func<ScrollCaptureFinishAction, PixelBuffer, Task<(ScrollCaptureFinishAction Action, string? Warning)?>> _writeOutput;
    private readonly ScrollCaptureBottomDetector _bottomDetector = new();
    private readonly ScrollCaptureSampler? _sampler;
    private readonly ScrollCapturePacing _pacing = new();
    private ScrollCaptureSequence? _sequence;
    private (ScrollFrameCapture Tail, StitchResult Result, ScrollCaptureFinishAction Action)? _pendingOutput;
    private ScrollCaptureControlWindow? _control;
    private RegionBorderWindow? _border;
    private ScrollCapturePreviewWindow? _preview;
    private LowLevelKeyboardHook? _keyboard;
    private DispatcherTimer? _timer;
    private ScrollCaptureMode _mode = ScrollCaptureMode.Manual;
    private bool _busy;
    private bool _ended;
    private bool _finishing;
    private Task? _captureOperation;
    private Task? _previewOperation;
    private int _previewFrameCount;
    private int? _scrollCenterX;
    private string? _captureStatus;

    public ScrollCaptureController(
        IScreenCaptureService capture,
        SelectionRegion selection,
        JsonSettingsStore settings)
        : this(selection, settings, ScrollCaptureSampler.ForDesktop(selection.Bounds, capture))
    {
    }

    private ScrollCaptureController(SelectionRegion selection, JsonSettingsStore settings, ScrollCaptureSampler sampler)
        : this(selection, settings, new ScrollCaptureSequence(sampler.NextAsync)) => _sampler = sampler;

    internal ScrollCaptureController(
        SelectionRegion selection,
        JsonSettingsStore settings,
        ScrollCaptureSequence sequence,
        Func<ScrollCaptureFinishAction, PixelBuffer, (ScrollCaptureFinishAction Action, string? Warning)?>? writeOutput = null)
    {
        _selection = selection;
        _settings = settings;
        _sequence = sequence;
        _writeOutput = writeOutput is null
            ? WriteOutputAsync
            : (action, image) => Task.FromResult(writeOutput(action, image));
    }

    public event EventHandler? Completed;
    public event EventHandler? Cancelled;

    public async Task StartAsync()
    {
        if (_sequence is not { } sequence)
        {
            return;
        }
        try
        {
            var center = new NativeMethods.NativePoint(
                _selection.Bounds.X + _selection.Bounds.Width / 2,
                _selection.Bounds.Y + _selection.Bounds.Height / 2);
            var keyboardTarget = _selection.TargetWindow?.Handle ?? NativeMethods.WindowFromPoint(center);
            if (keyboardTarget != 0)
            {
                keyboardTarget = NativeMethods.GetAncestor(keyboardTarget, NativeMethods.GaRoot);
            }
            _border = new RegionBorderWindow(_selection.Bounds);
            _border.Show();
            _preview = new ScrollCapturePreviewWindow(_selection.Bounds);
            _preview.Show();
            _control = new ScrollCaptureControlWindow(_selection.Bounds);
            _control.AutomaticChanged += SetAutomatic;
            _control.FinishRequested += async (_, _) => await FinishAsync(ScrollCaptureFinishAction.Copy);
            _control.EditRequested += async (_, _) => await FinishAsync(ScrollCaptureFinishAction.Edit);
            _control.SaveRequested += async (_, _) => await FinishAsync(ScrollCaptureFinishAction.Save);
            _control.RetryRequested += async (_, _) => await RetryOutputAsync();
            _control.CancelRequested += (_, _) => Cancel();
            _control.Closed += (_, _) => Cancel();
            _control.Show();
            _keyboard = new LowLevelKeyboardHook(keyboardTarget);
            _keyboard.EnterPressed += (_, _) => Application.Current.Dispatcher.BeginInvoke(
                new Action(async () =>
                {
                    if (_sequence is not null)
                    {
                        await FinishAsync(ScrollCaptureFinishAction.Copy);
                    }
                }));
            _keyboard.EscapePressed += (_, _) => Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_sequence is not null)
                {
                    Cancel();
                }
            }));

            WindowActivation.Activate(keyboardTarget);

            _timer = new DispatcherTimer { Interval = _pacing.Interval(_mode) };
            _timer.Tick += OnTimerTick;
            _captureOperation = CaptureTickAsync(sequence, automatic: false);
            await _captureOperation;
            if (_ended || _finishing || _sequence is null)
            {
                return;
            }
            _timer.Start();
            _preview?.SetStatus(_mode == ScrollCaptureMode.Automatic ? AutomaticHint : ManualHint);
        }
        catch (OperationCanceledException) when (_ended)
        {
        }
        catch (Exception exception)
        {
            _ended = true;
            Cleanup();
            MessageBox.Show($"无法开始长截图：{exception.Message}", "Flick", MessageBoxButton.OK, MessageBoxImage.Error);
            Cancelled?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetAutomatic(bool enabled)
    {
        if (_ended || _finishing || _sequence is null)
        {
            return;
        }
        _mode = enabled ? ScrollCaptureMode.Automatic : ScrollCaptureMode.Manual;
        _bottomDetector.Reset();
        _pacing.Reset();
        if (_timer is not null)
        {
            _timer.Interval = _pacing.Interval(_mode);
        }
        _control?.SetAutomatic(enabled);
        if (enabled && _selection.TargetWindow is { Handle: not 0 } target)
        {
            WindowActivation.Activate(target.Handle);
        }
        _captureStatus = null;
        _preview?.ShowReference(false);
        _preview?.SetStatus(enabled ? AutomaticHint : ManualHint);
    }

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (_ended || _finishing || _sequence is not { } sequence)
        {
            return;
        }
        if (_busy)
        {
            // Keep the next viewport while the previous one is being matched.
            // A full queue exerts backpressure rather than dropping a middle frame.
            if (_mode == ScrollCaptureMode.Manual)
                _sampler?.TryPrefetch(sequence.CancellationToken);
            return;
        }
        _busy = true;
        try
        {
            // Cover the automatic wheel delay as well as capture with one
            // operation, so completion can drain it before sampling the tail.
            var automatic = _mode == ScrollCaptureMode.Automatic;
            var operation = CaptureTickAsync(sequence, automatic);
            _captureOperation = operation;
            var outcome = await operation;
            if (automatic && !_ended && !_finishing && _sequence is not null && _mode == ScrollCaptureMode.Automatic
                && _bottomDetector.Observe(outcome.Outcome))
            {
                if (sequence.FrameCount > 1)
                {
                    await FinishAsync(ScrollCaptureFinishAction.Copy);
                }
                else
                {
                    SetAutomatic(false);
                    ShowCaptureStatus("未检测到滚动 · 请在正文内手动向下滚动");
                }
            }
        }
        catch (OperationCanceledException) when (_ended)
        {
        }
        catch (Exception exception)
        {
            SetAutomatic(false);
            ShowCaptureStatus($"本次捕获失败，已切回手动模式：{exception.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<ScrollFrameCapture> CaptureTickAsync(ScrollCaptureSequence sequence, bool automatic)
    {
        ScrollFrameCapture outcome;
        if (automatic)
        {
            if (!SendScroll())
            {
                SetAutomatic(false);
                ShowCaptureStatus("无法自动滚动 · 请在正文内手动向下滚动");
                return new ScrollFrameCapture(ScrollFrameOutcome.Unchanged);
            }
            outcome = await ScrollCapturePacing.SampleWheelAsync(
                sequence.CaptureAsync,
                () => !_finishing && _mode == ScrollCaptureMode.Automatic,
                sequence.CancellationToken);
        }
        else
        {
            outcome = await sequence.CaptureAsync();
        }
        ObserveCapture(sequence, outcome);
        // Finish stops the timer and awaits this whole drain before sampling the tail.
        while (!_ended && _sampler?.HasWaitingFrames == true)
        {
            outcome = await sequence.CaptureAsync();
            ObserveCapture(sequence, outcome);
        }
        return outcome;
    }

    private bool SendScroll()
    {
        // Once manual movement has identified a pane, aim at its interior.
        var x = _selection.Bounds.X + (_scrollCenterX ?? _selection.Bounds.Width / 2);
        var y = _selection.Bounds.Y + _selection.Bounds.Height / 2;
        var lParam = (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
        var wheelDelta = unchecked((ushort)(short)-120);
        var wParam = (nuint)((uint)wheelDelta << 16);
        var handle = _selection.TargetWindow is { Handle: not 0 } target
            ? target.Handle
            : NativeMethods.WindowFromPoint(new NativeMethods.NativePoint(x, y));
        return handle != 0 && NativeMethods.PostMessageW(handle, NativeMethods.WmMouseWheel, wParam, lParam);
    }

    private void ObserveCapture(ScrollCaptureSequence sequence, ScrollFrameCapture outcome)
    {
        if (_ended || _finishing)
        {
            return;
        }
        var pause = outcome.Outcome == ScrollFrameOutcome.Rejected && _mode == ScrollCaptureMode.Automatic;
        if (pause)
            SetAutomatic(false);
        _pacing.Observe(outcome.Outcome);
        if (_timer is not null && _timer.Interval != _pacing.Interval(_mode))
            _timer.Interval = _pacing.Interval(_mode);
        if (outcome.Outcome == ScrollFrameOutcome.Rejected)
        {
            // A one-frame repaint while scrolling should not flash a warning.
            if (pause || _pacing.PersistentMismatch || ScrollCapturePacing.ReachedLimit(outcome))
            {
                _preview?.ShowReference(!ScrollCapturePacing.ReachedLimit(outcome));
                ShowCaptureStatus(CaptureFailureMessage(outcome));
            }
        }
        else if (_captureStatus is not null && (outcome.Outcome == ScrollFrameOutcome.Added || _pacing.Realigned))
        {
            _captureStatus = null;
            _preview?.ShowReference(false);
            _preview?.SetStatus(_mode == ScrollCaptureMode.Automatic ? AutomaticHint
                : _pacing.Realigned ? "已重新对齐 · 可继续向下滚动" : ManualHint);
        }
        // A wheel may have added an intermediate frame before its last sample failed.
        if (_previewFrameCount != sequence.FrameCount)
            RequestPreviewUpdate(sequence);
    }

    private void ShowCaptureStatus(string text)
    {
        if (_captureStatus == text || _ended || _finishing)
            return;
        _captureStatus = text;
        _preview?.SetStatus(text);
    }

    private static string CaptureFailureMessage(ScrollFrameCapture outcome) =>
        ScrollCapturePacing.ReachedLimit(outcome)
            ? "已达到大小上限 · 按 Enter 复制已拼接部分"
            : outcome.FailureReason?.Contains("moved upward", StringComparison.OrdinalIgnoreCase) == true
                ? "已保留长图 · 向下滚回图中位置即可继续"
                : "暂未对齐 · 向上滚到图中内容重新出现，再继续向下";

    private void RequestPreviewUpdate(ScrollCaptureSequence sequence)
    {
        if (_ended || _finishing || sequence.FrameCount == 0
            || _previewOperation is { IsCompleted: false })
        {
            return;
        }
        _previewOperation = UpdatePreviewAsync(sequence);
    }

    private async Task UpdatePreviewAsync(ScrollCaptureSequence sequence)
    {
        try
        {
            // New frames coalesce into the next preview update while capture
            // continues matching each accepted viewport.
            while (!_ended && !_finishing && _sequence is not null && _previewFrameCount != sequence.FrameCount)
            {
                var preview = await sequence.UpdatePreviewAsync();
                if (_ended || _finishing || _sequence is null)
                {
                    return;
                }
                _previewFrameCount = preview.FrameCount;
                _scrollCenterX = preview.ScrollCenterX;
                _preview?.Update(preview);
                _control?.BringToFrontNoActivate();
                await Task.Delay(120, sequence.CancellationToken);
            }
        }
        catch (OperationCanceledException) when (_sequence is null)
        {
        }
        catch (Exception exception)
        {
            SimpleLogger.LogError("Scroll capture preview failed", exception);
            if (!_ended && !_finishing)
            {
                _preview?.SetStatus("预览暂未更新 · 已采集的画面仍保留");
            }
        }
    }

    internal async Task FinishAsync(ScrollCaptureFinishAction action)
    {
        if (_ended || _finishing)
        {
            return;
        }
        _finishing = true;
        string? warning;
        try
        {
            if (_sequence is { } sequence)
            {
                _timer?.Stop();
                _preview?.ShowReference(false);
                _preview?.SetStatus("正在采集最后一屏…");
                if (_captureOperation is { IsCompleted: false })
                {
                    await _captureOperation;
                }
                // A previous read exception may have interrupted the regular drain.
                while (!_ended && _sampler?.HasWaitingFrames == true)
                    await sequence.CaptureAsync();
                var tail = await sequence.FlushAsync();
                if (_ended)
                {
                    return;
                }
                // Export only validated content and disclose an omitted tail.
                _preview?.SetStatus("正在拼接原尺寸长截图…");
                var result = await sequence.ComposeAsync();
                if (_ended)
                {
                    return;
                }
                _pendingOutput = (tail, result, action);
                StopAcquisition();
                _control?.ShowOutputActions();
                _preview?.SetStatus("已拼接 · 可复制、保存或编辑");
            }

            if (_pendingOutput is not { } output)
            {
                return;
            }
            _pendingOutput = (output.Tail, output.Result, action);
            var delivery = await _writeOutput(action, output.Result.Image);
            if (_ended)
            {
                return;
            }
            if (delivery is not { } delivered)
            {
                // Cancelling Save As leaves the stitched image ready for another action.
                // Do not capture the dialog, dismiss the session or touch the clipboard.
                _preview?.SetStatus("已取消保存 · 可继续保存、复制或编辑");
                _control?.FocusOutputAction(action);
                return;
            }
            var (deliveredAction, outputWarning) = delivered;
            warning = CompletionWarning(output.Tail, output.Result, deliveredAction);
            if (outputWarning is not null)
            {
                warning = warning is null ? outputWarning : $"{warning} · {outputWarning}";
            }
            _ended = true;
            _pendingOutput = null;
            Cleanup();
        }
        catch (OperationCanceledException) when (_ended)
        {
            return;
        }
        catch (Exception exception)
        {
            SimpleLogger.LogError("Scroll capture completion failed", exception);
            if (_pendingOutput is not null)
            {
                _preview?.SetStatus("输出失败 · 已保留拼接结果");
                if (_control is { } owner)
                {
                    MessageBox.Show(owner, $"长截图输出失败：{exception.Message}\n已保留拼接结果，可重试复制、保存或编辑。\n回到控制条后，Enter 重试，Esc 取消。",
                        "Flick", MessageBoxButton.OK, MessageBoxImage.Error);
                    if (!_ended)
                    {
                        owner.FocusOutputAction(action);
                    }
                }
            }
            else if (!_ended)
            {
                _preview?.SetStatus("本次完成失败，已保留采集画面 · 请重试");
            }
            return;
        }
        finally
        {
            _finishing = false;
            if (!_ended && _sequence is not null)
            {
                _mode = ScrollCaptureMode.Manual;
                _bottomDetector.Reset();
                _pacing.Reset();
                _control?.SetAutomatic(false);
                if (_timer is not null)
                {
                    _timer.Interval = _pacing.Interval(_mode);
                }
                _timer?.Start();
            }
        }
        Completed?.Invoke(this, EventArgs.Empty);
        if (!string.IsNullOrEmpty(warning))
        {
            HintToastWindow.Show(warning);
        }
    }

    internal Task RetryOutputAsync() => _pendingOutput is { } output ? FinishAsync(output.Action) : Task.CompletedTask;

    internal static string? CompletionWarning(
        ScrollFrameCapture tail, StitchResult result, ScrollCaptureFinishAction action)
    {
        if (result.IsComplete && tail.Outcome is not (ScrollFrameOutcome.Rejected or ScrollFrameOutcome.Unstable))
        {
            return null;
        }
        var detail = !result.IsComplete || tail.Outcome == ScrollFrameOutcome.Rejected
            ? "末屏未能对齐，仅包含已可靠拼接的部分"
            : "页面仍有变化，已结束采集，请检查末尾";
        return action == ScrollCaptureFinishAction.Copy ? $"已复制 · {detail}" : detail;
    }

    private async Task<(ScrollCaptureFinishAction Action, string? Warning)?> WriteOutputAsync(
        ScrollCaptureFinishAction action, PixelBuffer image)
    {
        switch (action)
        {
            case ScrollCaptureFinishAction.Edit:
                new LongScreenshotEditorWindow(image, settings: _settings).Show();
                return (action, null);
            case ScrollCaptureFinishAction.Save:
                var path = PickSavePath(_control, _settings);
                if (path is null || _ended)
                    return null;

                _preview?.SetStatus("正在保存长截图…");
                if (_control is not null)
                    _control.IsEnabled = false;
                try
                {
                    return (action, await ScreenshotFile.SavePngAndRememberDirectoryAsync(image, path, _settings, "长截图"));
                }
                finally
                {
                    if (_control is not null)
                        _control.IsEnabled = true;
                }
            default:
                BitmapUtilities.CopyToClipboard(image);
                return (action, null);
        }
    }

    internal static string? PickSavePath(Window? owner, JsonSettingsStore settings) =>
        ScreenshotFile.PickPath(owner, settings, "长截图");

    internal string? SavePngAndRememberDirectory(PixelBuffer image, string path) =>
        ScreenshotFile.SavePngAndRememberDirectory(image, path, _settings, "长截图");

    private void Cancel()
    {
        if (_ended)
        {
            return;
        }
        _ended = true;
        _pendingOutput = null;
        Cleanup();
        Cancelled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Safety net for callers holding the controller: disposing cancels an
    /// active session, which unregisters the global keyboard hook and closes
    /// every helper window. No-op once the session already ended.
    /// </summary>
    public void Dispose() => Cancel();

    private void Cleanup()
    {
        StopAcquisition();
        CloseHelperWindow(ref _control);
        CloseHelperWindow(ref _preview);
    }

    private void StopAcquisition()
    {
        _timer?.Stop();
        _timer = null;
        // The low-level hook swallows Enter/Esc globally while installed, so it
        // must go first, and one failing step must never skip the rest.
        try
        {
            _keyboard?.Dispose();
        }
        catch (Exception)
        {
        }
        _keyboard = null;
        CloseHelperWindow(ref _border);
        var sequence = _sequence;
        _sequence = null;
        sequence?.Cancel();
        _sampler?.Dispose();
    }

    private static void CloseHelperWindow<T>(ref T? window) where T : Window
    {
        try
        {
            window?.Close();
        }
        catch (Exception)
        {
        }
        window = null;
    }

}

internal sealed class ScrollCapturePreviewWindow : Window
{
    private const double CardWidth = 212;
    private static Brush Token(string key) => (Brush)Application.Current.FindResource(key);

    private readonly Image _image;
    private readonly TextBlock _dimensions;
    private ScrollPreviewFrame? _overview;
    private bool _showReference;
    private readonly TextBlock _status;
    private readonly PixelRect _region;
    private nint _handle;

    public ScrollCapturePreviewWindow(PixelRect region)
    {
        _region = region;
        Title = "Flick 长截图预览";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        var shadow = SquircleGlassBorder.FloatingShadowMargin;
        Width = CardWidth + shadow.Left + shadow.Right;
        Height = 142 + shadow.Top + shadow.Bottom;
        AllowsTransparency = true;
        Background = Brushes.Transparent;

        var root = new DockPanel();
        _dimensions = new TextBlock
        {
            Text = "准备长截图…",
            Padding = new Thickness(12, 9, 12, 2),
            FontSize = 13,
            Foreground = Token("Brush.TextPrimary"),
            FontWeight = FontWeights.SemiBold
        };
        Typography.SetNumeralAlignment(_dimensions, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_dimensions, Dock.Top);
        root.Children.Add(_dimensions);
        _status = new TextBlock
        {
            MaxHeight = 50,
            Padding = new Thickness(12, 1, 12, 2),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Token("Brush.TextSecondary")
        };
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(_status);
        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(8)
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        root.Children.Add(_image);
        Content = new SquircleGlassBorder
        {
            CornerRadiusRadius = 13,
            GlassBackground = Token("Brush.AuroraCard"),
            Margin = shadow,
            Child = root
        };

        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            var style = NativeMethods.GetWindowLongPtr(_handle, NativeMethods.GwlExStyle).ToInt64();
            NativeMethods.SetWindowLongPtr(
                _handle,
                NativeMethods.GwlExStyle,
                (nint)(style | NativeMethods.WsExTransparent | NativeMethods.WsExNoActivate));
            NativeMethods.SetWindowDisplayAffinity(_handle, NativeMethods.WdaExcludeFromCapture);
            Reposition();
        };
    }

    public void Update(ScrollPreviewFrame preview)
    {
        _overview = preview;
        UpdateImage();
    }

    public void ShowReference(bool show)
    {
        if (show == _showReference)
            return;
        _showReference = show;
        UpdateImage();
    }

    private void UpdateImage()
    {
        if (_overview is not { } preview)
            return;
        var image = _showReference ? preview.ReferenceImage() : preview.Image;
        _image.Source = image;
        _dimensions.Text = _showReference
            ? "对齐参考 · 已接好的末段"
            : $"长截图 · {preview.Width} × {preview.Height}";
        var shadow = SquircleGlassBorder.FloatingShadowMargin;
        Height = Math.Clamp(72 + CardWidth * image.PixelHeight / Math.Max(1.0, image.PixelWidth), 150, 512) + shadow.Top + shadow.Bottom;
        Reposition();
    }

    public void SetStatus(string text) => _status.Text = text;

    private void Reposition()
    {
        if (_handle == 0)
        {
            return;
        }
        var center = new NativeMethods.NativePoint(_region.X + _region.Width / 2, _region.Y + _region.Height / 2);
        var scale = NativeMethods.GetDpiAtPoint(center) / 96.0;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);
        var shadow = SquircleGlassBorder.FloatingShadowMargin;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(center.X, center.Y)).Bounds;
        var rightX = _region.Right + (int)Math.Round((14 - shadow.Left) * scale);
        var leftX = _region.X - width + (int)Math.Round((shadow.Right - 14) * scale);
        var x = rightX + width <= screen.Right
            ? rightX : leftX >= screen.Left ? leftX : _region.Right - width;
        x = Math.Clamp(x, screen.Left, Math.Max(screen.Left, screen.Right - width));
        var y = Math.Clamp(_region.Y - (int)Math.Round(shadow.Top * scale), screen.Top, Math.Max(screen.Top, screen.Bottom - height));
        NativeMethods.SetWindowPos(
            _handle,
            new nint(-1),
            x,
            y,
            width,
            height,
            NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
    }
}

/// <summary>
/// Floating scroll capture controls: inline status,
/// auto-scroll toggle, and the finish/edit/save/cancel actions. Replaces the
/// previous trio of unrelated white floating windows.
/// </summary>
internal sealed class ScrollCaptureControlWindow : Window
{
    private readonly Button _autoButton;
    private readonly Button _editButton;
    private readonly Button _saveButton;
    private readonly Button _finishButton;
    private readonly TextBlock _autoLabel;
    private bool _enabled;
    private bool _positioned;
    private bool _outputActions;
    private nint _handle;

    public ScrollCaptureControlWindow(PixelRect region)
    {
        Title = "Flick 长截图";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        var shadow = SquircleGlassBorder.FloatingShadowMargin;
        SizeToContent = SizeToContent.WidthAndHeight;
        MinWidth = 254 + shadow.Left + shadow.Right;
        MaxWidth = 574 + shadow.Left + shadow.Right;
        Opacity = 0;

        _autoLabel = new TextBlock
        {
            Text = "自动滚动",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        };
        _autoButton = new Button
        {
            Content = _autoLabel,
            Width = 84,
            Height = 34,
            Background = Brushes.Transparent,
            Foreground = Token("Brush.OverlayIcon"),
            Style = (Style)Application.Current.FindResource("ToolbarIconButtonDarkStyle")
        };
        _autoButton.Click += (_, _) =>
        {
            _enabled = !_enabled;
            ApplyAutomaticVisual();
            AutomaticChanged?.Invoke(_enabled);
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_autoButton);
        row.Children.Add(ControlSeparator());
        _editButton = IconAction("pen", "完成并编辑", () => EditRequested?.Invoke(this, EventArgs.Empty));
        _saveButton = IconAction("save", "完成并保存", () => SaveRequested?.Invoke(this, EventArgs.Empty));
        row.Children.Add(_editButton);
        row.Children.Add(_saveButton);
        row.Children.Add(IconAction(
            "close", "取消长截图",
            () => CancelRequested?.Invoke(this, EventArgs.Empty),
            "Brush.DangerOnDark"));
        _finishButton = IconAction(
            "check", "完成并复制",
            () => FinishRequested?.Invoke(this, EventArgs.Empty));
        _finishButton.SetResourceReference(StyleProperty, "CardPrimaryButtonStyle");
        _finishButton.Width = _finishButton.MinWidth = 34;
        _finishButton.Height = 34;
        _finishButton.Margin = new Thickness(3, 1, 1, 1);
        _finishButton.Padding = new Thickness(0);
        row.Children.Add(_finishButton);

        Content = new SquircleGlassBorder
        {
            Padding = new Thickness(4),
            Margin = shadow,
            Child = row
        };

        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            var style = NativeMethods.GetWindowLongPtr(_handle, NativeMethods.GwlExStyle).ToInt64();
            NativeMethods.SetWindowLongPtr(_handle, NativeMethods.GwlExStyle, (nint)(style | NativeMethods.WsExNoActivate));
            NativeMethods.SetWindowDisplayAffinity(_handle, NativeMethods.WdaExcludeFromCapture);
        };
        // Position once layout has produced a real width (SizeToContent means
        // Width is NaN at SourceInitialized time). Hidden until then so the
        // capsule never flashes at the default location.
        ContentRendered += (_, _) =>
        {
            if (_positioned)
            {
                return;
            }
            _positioned = true;
            var center = new NativeMethods.NativePoint(region.X + region.Width / 2, region.Y + region.Height / 2);
            var scale = NativeMethods.GetDpiAtPoint(center) / 96.0;
            var width = (int)Math.Round(ActualWidth * scale);
            var height = (int)Math.Round(ActualHeight * scale);
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(center.X, center.Y)).Bounds;
            var x = Math.Clamp(region.X + (region.Width - width) / 2, screen.Left, Math.Max(screen.Left, screen.Right - width));
            var y = region.Bottom + (int)Math.Round((8 - shadow.Top) * scale);
            if (y + height > screen.Bottom)
                y = region.Bottom - height + (int)Math.Round((shadow.Bottom - 8) * scale);
            y = Math.Clamp(y, screen.Top, Math.Max(screen.Top, screen.Bottom - height));
            NativeMethods.SetWindowPos(
                _handle,
                new nint(-1),
                x,
                y,
                width,
                height,
                NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
            Opacity = 1;
        };
    }

    private static Brush Token(string key) => (Brush)Application.Current.FindResource(key);

    private static Border ControlSeparator() => new()
    {
        Width = 1,
        Height = 20,
        Background = Token("Brush.OverlayBorder"),
        Margin = new Thickness(6, 0, 5, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button IconAction(string icon, string tooltip, Action action, string? foregroundKey = null)
    {
        var button = new Button
        {
            Content = AppleVectorIcons.Create(icon, 19),
            ToolTip = tooltip
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.SetResourceReference(StyleProperty, "ToolbarIconButtonDarkStyle");
        if (foregroundKey is not null)
        {
            button.Foreground = Token(foregroundKey);
        }
        button.Click += (_, _) => action();
        return button;
    }

    private void ApplyAutomaticVisual()
    {
        _autoLabel.Text = _enabled ? "停止自动" : "自动滚动";
        _autoButton.Background = _enabled ? Token("Brush.AccentSubtleDark") : Brushes.Transparent;
        _autoButton.Foreground = _enabled ? Token("Brush.AccentText") : Token("Brush.OverlayIcon");
    }

    public void SetAutomatic(bool enabled)
    {
        _enabled = enabled;
        ApplyAutomaticVisual();
    }

    public void ShowOutputActions()
    {
        _outputActions = true;
        SetAutomatic(false);
        _autoLabel.Text = "已拼接";
        _autoButton.IsEnabled = false;
        if (_handle != 0)
        {
            var style = NativeMethods.GetWindowLongPtr(_handle, NativeMethods.GwlExStyle).ToInt64();
            NativeMethods.SetWindowLongPtr(_handle, NativeMethods.GwlExStyle, (nint)(style & ~NativeMethods.WsExNoActivate));
            NativeMethods.SetWindowPos(_handle, 0, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder
                | NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);
        }
    }

    public void FocusOutputAction(ScrollCaptureFinishAction action)
    {
        Activate();
        var button = action switch
        {
            ScrollCaptureFinishAction.Edit => _editButton,
            ScrollCaptureFinishAction.Save => _saveButton,
            _ => _finishButton
        };
        button.Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!_outputActions || !IsEnabled)
        {
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.S or Key.C)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                if (e.Key == Key.S)
                    SaveRequested?.Invoke(this, EventArgs.Empty);
                else
                    FinishRequested?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        if (e.Key is not (Key.Enter or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None)
            return;
        e.Handled = true;
        if (e.IsRepeat)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (Keyboard.FocusedElement is Button { IsEnabled: true } focused && IsKeyboardFocusWithin)
        {
            // Tabbing from Save to Copy/Edit must not keep retrying the previous operation.
            focused.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, focused));
        }
        else
        {
            RetryRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void BringToFrontNoActivate()
    {
        if (_handle == 0)
        {
            return;
        }
        NativeMethods.SetWindowPos(
            _handle,
            new nint(-1),
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove
            | NativeMethods.SwpNoSize
            | NativeMethods.SwpNoActivate
            | NativeMethods.SwpShowWindow);
    }

    public event EventHandler? FinishRequested;
    public event EventHandler? EditRequested;
    public event EventHandler? SaveRequested;
    public event EventHandler? RetryRequested;
    public event EventHandler? CancelRequested;
    public event Action<bool>? AutomaticChanged;
}

/// <summary>
/// Full-virtual-screen focus layer shown during scroll capture: dims
/// everything outside the selected region (restoring the capture overlay's
/// mask), draws an accent border around the region, passes all input through
/// to the underlying window, and stays out of the captured frames.
/// </summary>
internal sealed class RegionBorderWindow : Window
{
    public RegionBorderWindow(PixelRect region)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle).ToInt64();
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlExStyle, (nint)(style | NativeMethods.WsExTransparent | NativeMethods.WsExNoActivate));
            NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WdaExcludeFromCapture);
            var dpi = NativeMethods.GetDpiAtPoint(new NativeMethods.NativePoint(
                region.X + region.Width / 2,
                region.Y + region.Height / 2));
            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            // DIP coordinates inside this window; physical placement via
            // SetWindowPos below.
            var dip = 96.0 / dpi;
            var windowWidth = screen.Width * dip;
            var windowHeight = screen.Height * dip;
            Width = windowWidth;
            Height = windowHeight;
            var hole = new Rect(
                (region.X - screen.X) * dip,
                (region.Y - screen.Y) * dip,
                region.Width * dip,
                region.Height * dip);

            var maskGeometry = new GeometryGroup { FillRule = FillRule.EvenOdd };
            maskGeometry.Children.Add(new RectangleGeometry(new Rect(0, 0, windowWidth, windowHeight)));
            maskGeometry.Children.Add(new RectangleGeometry(hole));
            var root = new Grid();
            root.Children.Add(new System.Windows.Shapes.Path
            {
                Data = maskGeometry,
                Fill = (Brush)Application.Current.FindResource("Brush.SelectionMask")
            });
            root.Children.Add(new Border
            {
                BorderBrush = (Brush)Application.Current.FindResource("Brush.Accent"),
                BorderThickness = new Thickness(2),
                Width = hole.Width,
                Height = hole.Height,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(hole.X, hole.Y, 0, 0)
            });
            Content = root;

            NativeMethods.SetWindowPos(
                handle,
                new nint(-1),
                screen.X,
                screen.Y,
                screen.Width,
                screen.Height,
                NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
        };
    }
}
