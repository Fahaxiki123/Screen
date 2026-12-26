using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Screen.App;

internal enum RecordingPreviewAction { None, Save, Copy }

/// <summary>The preview can save and copy concurrently. Only completed outputs survive closing.</summary>
internal sealed class RecordingPreviewActions
{
    private readonly HashSet<RecordingPreviewAction> _pending = [];

    public bool TryBegin(RecordingPreviewAction action) => _pending.Add(action);
    public void End(RecordingPreviewAction action) => _pending.Remove(action);
    public bool IsBusy => _pending.Count != 0;
    public bool CanClose(Func<bool> confirmCancellation) => !IsBusy || confirmCancellation();

    public static RecordingPreviewAction Shortcut(Key key, ModifierKeys modifiers, bool repeat, DependencyObject? focus)
    {
        if (repeat || modifiers != ModifierKeys.Control || CaptureKeyboardRouting.PreserveTextInput(key, focus))
            return RecordingPreviewAction.None;
        return key switch
        {
            Key.S => RecordingPreviewAction.Save,
            Key.C => RecordingPreviewAction.Copy,
            _ => RecordingPreviewAction.None
        };
    }
}

/// <summary>Shared recording chrome tokens, with frozen fallbacks for standalone control previews.</summary>
internal static class RecordingTheme
{
    internal static Brush Brush(string key, string fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush resource)
        {
            return resource;
        }

        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));
        brush.Freeze();
        return brush;
    }
}
