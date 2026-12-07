using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;

namespace Screen.App;

internal sealed class TrayMenuWindow : Window
{
    private static readonly SolidColorBrush MenuSurfaceBrush = CreateFrozenBrush(0xF8, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush MenuOutlineBrush = CreateFrozenBrush(0x18, 0x0F, 0x17, 0x2A);
    private static readonly SolidColorBrush DividerBrush = CreateFrozenBrush(0x11, 0x0F, 0x17, 0x2A);
    private static readonly SolidColorBrush LabelBrush = CreateFrozenBrush(0xFF, 0x1D, 0x1D, 0x1F);
    private static readonly SolidColorBrush IconMutedBrush = CreateFrozenBrush(0xFF, 0x52, 0x5C, 0x6B);
    private static readonly SolidColorBrush ShortcutBrush = CreateFrozenBrush(0xFF, 0x8A, 0x94, 0xA6);
    private static readonly SolidColorBrush DangerActiveBrush = CreateFrozenBrush(0xFF, 0xD9, 0x2D, 0x20);
    private static readonly SolidColorBrush BadgeBackgroundBrush = CreateFrozenBrush(0x1C, 0x00, 0x7A, 0xFF);
    private static readonly SolidColorBrush BadgeForegroundBrush = CreateFrozenBrush(0xFF, 0x00, 0x7A, 0xFF);

    private readonly StackPanel _items = new();
    private readonly List<MenuEntry> _entries = [];
    private readonly TrayMenuHoverTrack _hover;
    private readonly SquircleGlassBorder _glass;
    private MenuEntry? _activeEntry;
    private bool _committed;

    public TrayMenuWindow()
    {
        Title = "Flick";
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FocusVisualStyle = null;
        FontFamily = TryFindResource("Font.UI") as FontFamily ?? new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        KeyboardNavigation.SetTabNavigation(_items, KeyboardNavigationMode.Cycle);

        _hover = new TrayMenuHoverTrack(_items, radius: 6.5);
        _glass = new SquircleGlassBorder
        {
            CornerRadiusRadius = 11,
            ShowRim = false,
            OutlineBrush = MenuOutlineBrush,
            OutlineThickness = 1,
            GlassBackground = MenuSurfaceBrush,
            ShadowLevel = 2,
            CacheShadows = true,
            Margin = SquircleGlassBorder.FloatingShadowMargin,
            Padding = new Thickness(5),
            Child = _hover
        };
        Content = _glass;

        _items.MouseLeave += (_, _) =>
        {
            if (!_committed)
            {
                if (Keyboard.FocusedElement is Button)
                {
                    Keyboard.Focus(this);
                }
                SetActiveEntry(null);
            }
        };
        Deactivated += (_, _) =>
        {
            if (IsVisible && !_committed)
            {
                Close();
            }
        };
        Closed += (_, _) => _hover.Dispose();
        PreviewKeyDown += OnMenuKey;
    }

    internal TrayMenuHoverTrack HoverTrack => _hover;

    internal SquircleGlassBorder MenuChrome => _glass;

    public void AddItem(string label, string shortcut, string glyph, Func<Task> action, bool capturesDesktop = false, bool isDanger = false, string? badge = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = AppleVectorIcons.Create(glyph, 15);
        icon.Margin = new Thickness(0, 0, 9, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        TextElement.SetForeground(icon, IconMutedBrush);
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 13,
            Foreground = LabelBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelText, 1);
        row.Children.Add(labelText);

        if (!string.IsNullOrWhiteSpace(badge))
        {
            var badgeBorder = new Border
            {
                Background = BadgeBackgroundBrush,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badge,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BadgeForegroundBrush,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(badgeBorder, 2);
            row.Children.Add(badgeBorder);
        }
        else if (!string.IsNullOrEmpty(shortcut))
        {
            var gesture = new TextBlock
            {
                Text = shortcut,
                Margin = new Thickness(14, 0, 0, 0),
                FontSize = 12,
                Foreground = ShortcutBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(gesture, 2);
            row.Children.Add(gesture);
        }

        var button = new Button
        {
            Height = 32,
            MinWidth = 222,
            Content = row,
            FocusVisualStyle = null
        };
        if (TryFindResource("TrayMenuItemStyle") is Style itemStyle)
        {
            button.Style = itemStyle;
        }
        else
        {
            button.Padding = new Thickness(10, 0, 10, 0);
            button.Background = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.Cursor = Cursors.Hand;
        }
        button.FocusVisualStyle = null;
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAcceleratorKey(button, shortcut);

        var entry = new MenuEntry(button, icon, labelText, isDanger);
        button.MouseEnter += (_, _) =>
        {
            if (!_committed)
            {
                SetActiveEntry(entry);
            }
        };
        button.GotKeyboardFocus += (_, _) =>
        {
            if (!_committed)
            {
                SetActiveEntry(entry);
            }
        };

        void Press() => button.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.72, TimeSpan.FromMilliseconds(90))
        {
            AutoReverse = true,
            FillBehavior = FillBehavior.Stop
        });
        button.PreviewMouseLeftButtonDown += (_, _) => Press();
        button.PreviewKeyDown += (_, e) =>
        {
            if (!e.IsRepeat && e.Key is Key.Space or Key.Enter)
            {
                Press();
            }
        };
        button.Click += async (_, _) =>
        {
            if (_committed)
            {
                return;
            }
            _committed = true;
            Close();
            try
            {
                // A capture launched from a menu item should see the desktop after dismissal.
                // A global hotkey can capture the menu while it is still on screen.
                if (capturesDesktop)
                {
                    NativeMethods.DwmFlush();
                }
                await action();
            }
            catch (Exception exception)
            {
                SimpleLogger.LogError($"Tray action '{label}' failed", exception);
                MessageBox.Show($"“{label}”执行失败：{exception.Message}", "Flick", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };

        _entries.Add(entry);
        _items.Children.Add(button);
    }

    public void AddSeparator()
    {
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(8, 4, 8, 4),
            Background = DividerBrush
        };
        _items.Children.Add(divider);
    }

    public void OpenAt(NativeMethods.NativePoint anchor)
    {
        var area = Forms.Screen.FromPoint(new System.Drawing.Point(anchor.X, anchor.Y)).WorkingArea;
        var dpiScale = NativeMethods.GetDpiAtPoint(anchor) / 96d;
        _glass.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = (int)Math.Ceiling(_glass.DesiredSize.Width * dpiScale);
        var height = (int)Math.Ceiling(_glass.DesiredSize.Height * dpiScale);
        var margin = _glass.Margin;
        int x = anchor.X - (int)Math.Round(margin.Left * dpiScale);
        int y = anchor.Y - (int)Math.Round(margin.Top * dpiScale);
        if (x + width > area.Right)
        {
            x = anchor.X - width + (int)Math.Round(margin.Right * dpiScale);
        }
        if (y + height > area.Bottom)
        {
            y = anchor.Y - height + (int)Math.Round(margin.Bottom * dpiScale);
        }
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - height));
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            NativeMethods.SetWindowPos(handle, new nint(-1), x, y, width, height, NativeMethods.SwpNoActivate);
        };
        Show();
        Activate();
        Focus();
    }

    internal void HighlightItem(int index, bool instant = false)
    {
        if (index < 0 || index >= _entries.Count)
        {
            SetActiveEntry(null, instant);
            return;
        }
        SetActiveEntry(_entries[index], instant);
    }

    private void SetActiveEntry(MenuEntry? entry, bool instant = false)
    {
        if (_activeEntry == entry && !instant)
        {
            return;
        }

        if (_activeEntry is { } previous)
        {
            ApplyEntryVisualState(previous, active: false);
        }

        _activeEntry = entry;
        if (entry is not null)
        {
            ApplyEntryVisualState(entry, active: true);
            _hover.Select(entry.Button, entry.IsDanger, instant);
        }
        else
        {
            _hover.Select(null, isDanger: false, instant);
        }
    }

    private static void ApplyEntryVisualState(MenuEntry entry, bool active)
    {
        if (entry.IsDanger && active)
        {
            TextElement.SetForeground(entry.Icon, DangerActiveBrush);
            entry.Label.Foreground = DangerActiveBrush;
        }
        else
        {
            TextElement.SetForeground(entry.Icon, active ? LabelBrush : IconMutedBrush);
            entry.Label.Foreground = LabelBrush;
        }
    }

    private void OnMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Enter or Key.Space && _activeEntry is { } active && Keyboard.FocusedElement != active.Button)
        {
            active.Button.Focus();
            active.Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
            return;
        }

        if (_entries.Count == 0 || e.Key is not (Key.Down or Key.Up or Key.Home or Key.End))
        {
            return;
        }

        int selected = _activeEntry is { } current ? _entries.IndexOf(current) : -1;
        int next = e.Key switch
        {
            Key.Home => 0,
            Key.End => _entries.Count - 1,
            Key.Up => selected <= 0 ? _entries.Count - 1 : selected - 1,
            _ => (selected + 1) % _entries.Count
        };
        _entries[next].Button.Focus();
        e.Handled = true;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed record MenuEntry(Button Button, Viewbox Icon, TextBlock Label, bool IsDanger);
}
