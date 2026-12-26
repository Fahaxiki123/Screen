using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Screen.Core;

namespace Screen.App.Tests;

[TestClass]
public sealed class RecordingInteractionTests
{
    [STATestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CountdownSettlesOnlyOnceEvenWhenEscAndTimerRace(bool cancelFirst)
    {
        // Never display the window or install a live global hook.
        var countdown = new RecordingCountdownWindow(new PixelRect(0, 0, 640, 480));
        if (cancelFirst)
            countdown.Cancel();
        countdown.Finish();
        countdown.Cancel();
        Assert.IsTrue(countdown.Completion.IsCompletedSuccessfully);
        Assert.AreEqual(!cancelFirst, countdown.Completion.GetAwaiter().GetResult());
    }

    [STATestMethod]
    [DataRow(RecordingExportFormat.Mp4, "MP4")]
    [DataRow(RecordingExportFormat.Gif, "GIF")]
    public void StopDisablesBothRecordingButtonsDuringFinalization(RecordingExportFormat format, string label)
    {
        var control = new RecordingControlWindow(format: format);
        try
        {
            var glass = (SquircleGlassBorder)control.Content;
            var buttons = ((StackPanel)glass.Child!).Children.OfType<Button>().ToArray();
            Assert.AreEqual(2, buttons.Length);
            control.ShowSaving(format);
            Assert.IsTrue(buttons.All(button => !button.IsEnabled));
            Assert.AreEqual(Visibility.Collapsed, buttons[0].Visibility);
            Assert.AreEqual($"正在保存 {label}…", buttons[1].Content);
        }
        finally
        {
            control.Close();
        }
    }

    [TestMethod]
    public void ClosingChecksAllPendingOutputsAndDoesNotCancelByDefault()
    {
        var actions = new RecordingPreviewActions();
        Assert.IsTrue(actions.CanClose(() => throw new AssertFailedException()));
        Assert.IsTrue(actions.TryBegin(RecordingPreviewAction.Save));
        Assert.IsTrue(actions.TryBegin(RecordingPreviewAction.Copy));
        Assert.IsFalse(actions.TryBegin(RecordingPreviewAction.Copy));
        actions.End(RecordingPreviewAction.Copy);
        Assert.IsFalse(actions.CanClose(() => false));
        Assert.IsTrue(actions.IsBusy);
        Assert.IsTrue(actions.CanClose(() => true));
        actions.End(RecordingPreviewAction.Save);
        Assert.IsTrue(actions.CanClose(() => throw new AssertFailedException()));
    }

    [STATestMethod]
    public void PreviewShortcutsRespectTextFocusModifiersAndAutoRepeat()
    {
        var button = new Button();
        var editor = new TextBox();
        Assert.AreEqual(RecordingPreviewAction.Copy,
            RecordingPreviewActions.Shortcut(Key.C, ModifierKeys.Control, false, button));
        Assert.AreEqual(RecordingPreviewAction.Save,
            RecordingPreviewActions.Shortcut(Key.S, ModifierKeys.Control, false, button));
        foreach (var key in new[] { Key.C, Key.S })
        {
            Assert.AreEqual(RecordingPreviewAction.None,
                RecordingPreviewActions.Shortcut(key, ModifierKeys.Control, false, editor));
            Assert.AreEqual(RecordingPreviewAction.None,
                RecordingPreviewActions.Shortcut(key, ModifierKeys.Control | ModifierKeys.Shift, false, button));
            Assert.AreEqual(RecordingPreviewAction.None,
                RecordingPreviewActions.Shortcut(key, ModifierKeys.Control, true, button));
        }
    }
}
