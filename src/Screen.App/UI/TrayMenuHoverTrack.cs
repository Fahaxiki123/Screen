using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Screen.App;

/// <summary>
/// 托盘菜单专属的极速磁吸悬停轨道：无投影、无拉伸变形、支持首次进入直接落位淡入与危险项红晕平滑过渡。
/// </summary>
internal sealed class TrayMenuHoverTrack : Grid, IDisposable
{
    private static readonly Color NeutralHoverColor = Color.FromArgb(0x11, 0x0F, 0x17, 0x2A);
    private static readonly Color DangerHoverColor = Color.FromArgb(0x17, 0xFF, 0x3B, 0x30);

    private readonly SquircleGlassBorder _pill;
    private readonly SolidColorBrush _pillBrush;
    private readonly TranslateTransform _translate = new();
    private readonly TrayMenuHoverMotion _motion = new();

    private FrameworkElement? _activeItem;
    private bool _activeDanger;
    private bool _pendingInstant;
    private bool _animating;
    private TimeSpan? _lastFrame;
    private long _lastUpdate;

    public TrayMenuHoverTrack(Panel items, double radius = 6.5)
    {
        _pillBrush = new SolidColorBrush(NeutralHoverColor);
        _pill = new SquircleGlassBorder
        {
            CornerRadiusRadius = radius,
            ShowRim = false,
            ShadowLevel = 0,
            GlassBackground = _pillBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Opacity = 0,
            Visibility = Visibility.Hidden,
            RenderTransform = _translate
        };

        var layer = new Canvas { IsHitTestVisible = false };
        layer.Children.Add(_pill);
        Children.Add(layer);
        Children.Add(items);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal SquircleGlassBorder Pill => _pill;

    internal TrayMenuHoverMotion Motion => _motion;

    public void Select(FrameworkElement? target, bool isDanger = false, bool instant = false)
    {
        _activeItem = target;
        _activeDanger = isDanger;

        if (target is null)
        {
            _pendingInstant = false;
            _motion.Hide();
            if (_motion.Opacity > 0.002)
            {
                EnsureAnimating();
            }
            else
            {
                ApplyVisuals();
                StopAnimation();
            }
            return;
        }

        if (!TryGetBounds(target, out var bounds))
        {
            _pendingInstant |= instant;
            return;
        }

        _pendingInstant = false;
        if (instant)
        {
            _motion.SnapTo(bounds, isDanger);
            ApplyVisuals();
            StopAnimation();
            return;
        }

        _motion.HoverAt(bounds, isDanger);
        ApplyVisuals();
        EnsureAnimating();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        LayoutUpdated += OnLayoutUpdated;
        SyncLayout();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        StopAnimation();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => SyncLayout();

    private void SyncLayout()
    {
        if (!IsVisible || _activeItem is null || !TryGetBounds(_activeItem, out var bounds))
        {
            return;
        }

        if (_pendingInstant)
        {
            _pendingInstant = false;
            _motion.SnapTo(bounds, _activeDanger);
            ApplyVisuals();
            StopAnimation();
            return;
        }

        if (_motion.SyncBounds(bounds, _activeDanger))
        {
            ApplyVisuals();
            if (_motion.TargetOpacity > 0.001 && _motion.Opacity < 0.999)
            {
                EnsureAnimating();
            }
        }
    }

    private bool TryGetBounds(FrameworkElement target, out Rect bounds)
    {
        if (!IsVisible || !target.IsVisible || target.ActualWidth <= 0 || target.ActualHeight <= 0 ||
            !IsArrangeValid || !target.IsArrangeValid || !IsAncestorOf(target))
        {
            bounds = Rect.Empty;
            return false;
        }

        var origin = target.TransformToAncestor(this).Transform(new Point(0, 0));
        bounds = new Rect(origin.X, origin.Y, target.ActualWidth, target.ActualHeight);
        return true;
    }

    private void EnsureAnimating()
    {
        if (!_animating)
        {
            _animating = true;
            _lastUpdate = Stopwatch.GetTimestamp();
            _lastFrame = null;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var frameTime = ((RenderingEventArgs)e).RenderingTime;
        if (frameTime == _lastFrame)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastUpdate, now).TotalSeconds;
        _lastUpdate = now;
        _lastFrame = frameTime;

        bool settled = _motion.Advance(elapsed);
        ApplyVisuals();
        if (settled)
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        if (_animating)
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
        }
        _lastFrame = null;
    }

    private void ApplyVisuals()
    {
        var bounds = _motion.Bounds;
        if (_motion.Opacity > 0.002 && bounds.Width > 0 && bounds.Height > 0)
        {
            _pill.Visibility = Visibility.Visible;
            _pill.Opacity = _motion.Opacity;
            if (double.IsNaN(_pill.Width) || Math.Abs(_pill.Width - bounds.Width) > 0.05)
            {
                _pill.Width = bounds.Width;
            }
            if (double.IsNaN(_pill.Height) || Math.Abs(_pill.Height - bounds.Height) > 0.05)
            {
                _pill.Height = bounds.Height;
            }
            _translate.X = bounds.X;
            _translate.Y = bounds.Y;
            _pillBrush.Color = LerpColor(NeutralHoverColor, DangerHoverColor, _motion.DangerMix);
        }
        else
        {
            _pill.Visibility = Visibility.Hidden;
            _pill.Opacity = 0;
        }
    }

    public void Dispose()
    {
        LayoutUpdated -= OnLayoutUpdated;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        StopAnimation();
    }

    private static Color LerpColor(Color from, Color to, double t)
    {
        double clamped = Math.Clamp(t, 0, 1);
        byte Lerp(byte a, byte b) => (byte)Math.Round(a + (b - a) * clamped);
        return Color.FromArgb(Lerp(from.A, to.A), Lerp(from.R, to.R), Lerp(from.G, to.G), Lerp(from.B, to.B));
    }
}

/// <summary>
/// 帧率无关的托盘菜单悬停物理内核（支持 60Hz–300Hz 显示器精确一致响应）。
/// </summary>
internal sealed class TrayMenuHoverMotion
{
    private const double Omega = 36.0;
    private const double FadeRate = 32.0;
    private const double DangerTintRate = 28.0;

    private double _y;
    private double _targetY;
    private double _velocityY;
    private double _targetDangerMix;

    public Rect Bounds { get; private set; }

    public double Opacity { get; private set; }

    public double TargetOpacity { get; private set; }

    public double DangerMix { get; private set; }

    public void SnapTo(Rect bounds, bool isDanger = false)
    {
        _y = _targetY = bounds.Y;
        _velocityY = 0;
        Bounds = bounds;
        Opacity = TargetOpacity = 1;
        DangerMix = _targetDangerMix = isDanger ? 1 : 0;
    }

    public void HoverAt(Rect bounds, bool isDanger = false)
    {
        if (Opacity < 0.08)
        {
            _y = _targetY = bounds.Y;
            _velocityY = 0;
            Bounds = bounds;
            DangerMix = isDanger ? 1 : 0;
        }
        else
        {
            _targetY = bounds.Y;
            Bounds = new Rect(bounds.X, _y, bounds.Width, bounds.Height);
        }

        TargetOpacity = 1;
        _targetDangerMix = isDanger ? 1 : 0;
    }

    public void Hide()
    {
        TargetOpacity = 0;
    }

    public bool SyncBounds(Rect bounds, bool isDanger)
    {
        if (Bounds.IsEmpty || (Opacity < 0.01 && TargetOpacity < 0.01))
        {
            HoverAt(bounds, isDanger);
            return true;
        }

        if (Math.Abs(Bounds.X - bounds.X) < 0.05 &&
            Math.Abs(_targetY - bounds.Y) < 0.05 &&
            Math.Abs(Bounds.Width - bounds.Width) < 0.05 &&
            Math.Abs(Bounds.Height - bounds.Height) < 0.05)
        {
            return false;
        }

        if (Math.Abs(_y - _targetY) < 0.12 && Math.Abs(_velocityY) < 0.5)
        {
            _y = _targetY = bounds.Y;
            _velocityY = 0;
        }
        else
        {
            _targetY = bounds.Y;
        }

        Bounds = new Rect(bounds.X, _y, bounds.Width, bounds.Height);
        return true;
    }

    public bool Advance(double elapsed)
    {
        if (!(elapsed > 0))
        {
            return false;
        }

        if (elapsed >= 2.0)
        {
            _y = _targetY;
            _velocityY = 0;
            Opacity = TargetOpacity;
            DangerMix = _targetDangerMix;
            Bounds = new Rect(Bounds.X, _y, Bounds.Width, Bounds.Height);
            return true;
        }

        // 临界阻尼弹簧的解析闭式解：任意刷新率（60Hz–300Hz）在相同墙钟时间下结果严格一致，且无过冲。
        double displacement = _y - _targetY;
        double decay = Math.Exp(-Omega * elapsed);
        double slope = _velocityY + Omega * displacement;
        _y = _targetY + decay * (displacement + slope * elapsed);
        _velocityY = decay * (_velocityY - Omega * slope * elapsed);
        Opacity = StepExp(Opacity, TargetOpacity, FadeRate, elapsed);
        DangerMix = StepExp(DangerMix, _targetDangerMix, DangerTintRate, elapsed);

        bool settled =
            Math.Abs(_y - _targetY) < 0.08 &&
            Math.Abs(_velocityY) < 0.5 &&
            Math.Abs(Opacity - TargetOpacity) < 0.003 &&
            Math.Abs(DangerMix - _targetDangerMix) < 0.003;
        if (settled)
        {
            _y = _targetY;
            _velocityY = 0;
            Opacity = TargetOpacity;
            DangerMix = _targetDangerMix;
        }

        Bounds = new Rect(Bounds.X, _y, Bounds.Width, Bounds.Height);
        return settled;
    }

    private static double StepExp(double current, double target, double rate, double dt)
    {
        double alpha = 1.0 - Math.Exp(-rate * dt);
        return current + (target - current) * alpha;
    }
}
