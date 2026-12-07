using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Screen.App.Tests;

[TestClass]
public sealed class TrayMenuWindowTests
{
    [TestMethod]
    public void HoverMotionSnapsOnFirstEntryGlidesQuicklyAndBlendsDangerTint()
    {
        var motion = new TrayMenuHoverMotion();
        var topItem = new Rect(0, 0, 222, 32);
        var bottomItem = new Rect(0, 108, 222, 32);

        // 首次进入直接落位并淡入，不从顶部空滑过来。
        motion.HoverAt(bottomItem, isDanger: false);
        Assert.AreEqual(bottomItem.Y, motion.Bounds.Y, 0.0001);
        Assert.AreEqual(0d, motion.DangerMix, 0.0001);
        for (int i = 0; i < 15; i++)
        {
            motion.Advance(1.0 / 60.0);
        }
        Assert.IsTrue(motion.Opacity > 0.99);

        // 在菜单项间切换时无拉伸变形、极速磁吸收敛（< 180ms 内收敛，明显快于旧版 380/36 慢拖尾）。
        motion.HoverAt(topItem, isDanger: false);
        Assert.IsFalse(motion.Advance(1.0 / 60.0));
        Assert.IsTrue(motion.Bounds.Y < bottomItem.Y && motion.Bounds.Y > topItem.Y);

        // 100ms 时应已完成 85% 以上行程，无明显粘滞拖尾。
        for (int i = 0; i < 5; i++)
        {
            motion.Advance(1.0 / 60.0);
        }
        Assert.IsTrue(motion.Bounds.Y < topItem.Y + 15.0, $"Expected fast convergence after 100ms, actual Y={motion.Bounds.Y:F2}");

        bool settled = false;
        for (int i = 0; i < 60 && !settled; i++)
        {
            settled = motion.Advance(1.0 / 60.0);
        }
        Assert.IsTrue(settled);
        Assert.AreEqual(topItem, motion.Bounds);

        // 滑到危险项（退出）时，底色混合值平滑过渡到 1。
        motion.HoverAt(bottomItem, isDanger: true);
        motion.Advance(1.0 / 60.0);
        Assert.IsTrue(motion.DangerMix > 0.2 && motion.DangerMix < 1.0);
        for (int i = 0; i < 60; i++)
        {
            motion.Advance(1.0 / 60.0);
        }
        Assert.AreEqual(1d, motion.DangerMix, 0.0001);

        // 离开菜单后平滑淡出归零。
        motion.Hide();
        for (int i = 0; i < 40; i++)
        {
            motion.Advance(1.0 / 60.0);
        }
        Assert.AreEqual(0d, motion.Opacity, 0.0001);
    }

    [TestMethod]
    public void HoverMotionIsConsistentAcross60HzAnd240HzRefreshRates()
    {
        var start = new Rect(0, 0, 222, 32);
        var target = new Rect(0, 72, 222, 32);
        var low = new TrayMenuHoverMotion();
        var high = new TrayMenuHoverMotion();
        low.SnapTo(start);
        high.SnapTo(start);
        low.HoverAt(target, isDanger: true);
        high.HoverAt(target, isDanger: true);

        for (int tick = 0; tick < 12; tick++)
        {
            low.Advance(1.0 / 60.0);
            for (int sub = 0; sub < 4; sub++)
            {
                high.Advance(1.0 / 240.0);
            }
            Assert.AreEqual(low.Bounds.Y, high.Bounds.Y, 0.000001);
            Assert.AreEqual(low.DangerMix, high.DangerMix, 0.000001);
        }
    }

    [STATestMethod]
    public void TrayMenuHasNoFocusRingNoPillShadowAndAlignedContent()
    {
        EnsureThemeResources();
        var menu = new TrayMenuWindow
        {
            Left = -30000,
            Top = -30000,
            ShowActivated = false
        };
        menu.AddItem("截图", "F4", "rect", () => Task.CompletedTask, capturesDesktop: true);
        menu.AddItem("录屏", "F3", "video", () => Task.CompletedTask, capturesDesktop: true);
        menu.AddSeparator();
        menu.AddItem("解除全部贴图穿透", "F1", "cursor", () => Task.CompletedTask);
        menu.AddItem("关闭全部贴图", "", "pin", () => Task.CompletedTask);
        menu.AddSeparator();
        menu.AddItem("设置", "", "settings", () => Task.CompletedTask);
        menu.AddItem(UpdateStrings.TrayMenuCheckForUpdates, "", "update", () => Task.CompletedTask, badge: "v2.0.5");
        menu.AddItem("退出", "", "close", () => Task.CompletedTask, isDanger: true);

        try
        {
            menu.Show();
            PumpDispatcher(menu, 60);

            Assert.IsTrue(menu.UseLayoutRounding);
            Assert.AreEqual(TextFormattingMode.Display, TextOptions.GetTextFormattingMode(menu));
            Assert.IsNull(menu.FocusVisualStyle);
            Assert.AreEqual(0, menu.HoverTrack.Pill.ShadowLevel, "Hover pill must have no DropShadowEffect.");
            Assert.IsTrue(menu.MenuChrome.CacheShadows);

            var buttons = FindVisualChildren<Button>(menu).ToList();
            Assert.AreEqual(7, buttons.Count);
            foreach (var button in buttons)
            {
                Assert.IsNull(button.FocusVisualStyle, "Tray menu buttons must never show the blue FocusVisualStyle ring.");
                Assert.AreEqual(32d, button.Height);
                var grid = (Grid)button.Content;
                foreach (FrameworkElement child in grid.Children)
                {
                    Assert.AreEqual(VerticalAlignment.Center, child.VerticalAlignment);
                }
            }

            // 高亮普通项：无蓝框、悬停条落在目标项上且无阴影。
            menu.HighlightItem(2, instant: true);
            PumpDispatcher(menu, 30);
            Assert.AreEqual(Visibility.Visible, menu.HoverTrack.Pill.Visibility);
            Assert.AreEqual(1d, menu.HoverTrack.Pill.Opacity, 0.001);
            Assert.AreEqual(0d, menu.HoverTrack.Motion.DangerMix, 0.001);

            var snapshotDir = Environment.GetEnvironmentVariable("FLICK_QA_SNAPSHOT_DIR");
            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                CaptureWindow(menu, Path.Combine(snapshotDir, "tray_menu_normal.png"));
            }

            // 高亮危险项（退出）：文字与图标转为危险红，悬停条混合值切为 1。
            menu.HighlightItem(6, instant: true);
            PumpDispatcher(menu, 30);
            Assert.AreEqual(1d, menu.HoverTrack.Motion.DangerMix, 0.001);
            var exitRow = (Grid)buttons[6].Content;
            var exitIcon = exitRow.Children.OfType<Viewbox>().Single();
            var exitLabel = exitRow.Children.OfType<TextBlock>().Single();
            Assert.AreEqual(Color.FromRgb(0xD9, 0x2D, 0x20), ((SolidColorBrush)TextElement.GetForeground(exitIcon)).Color);
            Assert.AreEqual(Color.FromRgb(0xD9, 0x2D, 0x20), ((SolidColorBrush)exitLabel.Foreground).Color);

            if (!string.IsNullOrWhiteSpace(snapshotDir))
            {
                CaptureWindow(menu, Path.Combine(snapshotDir, "tray_menu_danger.png"));
            }
        }
        finally
        {
            menu.Close();
        }
    }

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

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                yield return typed;
            }
            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static void EnsureThemeResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (!app.Resources.Contains("Brush.TextPrimary"))
        {
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri("/Screen;component/Themes/Tokens.xaml", UriKind.Relative)));
        }
        if (!app.Resources.Contains("TrayMenuItemStyle"))
        {
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            border.SetValue(Border.PaddingProperty, new Thickness(10, 0, 10, 0));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;

            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            app.Resources["TrayMenuItemStyle"] = style;
        }
    }
}
