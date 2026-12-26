using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Screen.App;

internal sealed class HotKeyWindow : IDisposable
{
    private const uint VkF12 = 0x7B;
    internal const int WmPriorityHotKey = 0x8001;
    private readonly HwndSource _source;
    private readonly Binding[] _bindings;
    private PriorityHotKeyInput? _input;
    private bool _preferScreen;

    public HotKeyWindow()
    {
        var parameters = new HwndSourceParameters("Screen.HotKey")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = (int)(NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate)
        };
        _source = new HwndSource(parameters);
        _bindings =
        [
            CreateBinding(0x5343, () => CaptureRequested?.Invoke(this, EventArgs.Empty)),
            CreateBinding(0x5350, () => ClickThroughRecoveryRequested?.Invoke(this, EventArgs.Empty)),
            CreateBinding(0x5352, () => RecordRequested?.Invoke(this, EventArgs.Empty))
        ];
        _source.AddHook(WndProc);
    }

    public event EventHandler? CaptureRequested;
    public event EventHandler? ClickThroughRecoveryRequested;
    public event EventHandler? RecordRequested;

    public Func<Key, ModifierKeys, bool>? TryCaptureInEditor { get; set; }

    public int LastNativeError { get; private set; }

    public bool RegisterCaptureHotKey(string hotKey) => Register(_bindings[0], hotKey, force: false);
    public bool RegisterClickThroughRecoveryHotKey(string hotKey) => Register(_bindings[1], hotKey, force: false);
    public bool RegisterRecordHotKey(string hotKey) => Register(_bindings[2], hotKey, force: false);

    internal bool RegisterCaptureHotKey(string hotKey, bool force) => Register(_bindings[0], hotKey, force);
    internal bool RegisterClickThroughRecoveryHotKey(string hotKey, bool force) => Register(_bindings[1], hotKey, force);
    internal bool RegisterRecordHotKey(string hotKey, bool force) => Register(_bindings[2], hotKey, force);

    /// <summary>
    /// Reinstalls the low-level keyboard hook when priority mode or F12 is active,
    /// recovering cleanly if Windows silently unhooked it after a CPU spike or lock/unlock.
    /// </summary>
    public bool RefreshHookIfNeeded()
    {
        if (!_preferScreen && !_bindings.Any(binding => binding.Chord?.Key == VkF12))
        {
            return true;
        }

        return EnsureHook(refresh: true);
    }

    public bool TrySetPriority(bool preferScreen)
    {
        if (_preferScreen == preferScreen)
        {
            return !preferScreen || EnsureHook();
        }
        if (preferScreen)
        {
            if (!EnsureHook())
            {
                return false;
            }
            _preferScreen = true;
            foreach (var binding in _bindings)
            {
                binding.Native.Dispose();
            }
            UpdateHookBindings();
            return true;
        }

        _preferScreen = false;
        foreach (var binding in _bindings)
        {
            if (binding.Chord is { } chord && chord.Key != VkF12)
            {
                binding.Native.TryRegister(chord.Modifiers | NativeMethods.ModNoRepeat, chord.Key);
            }
        }
        UpdateHookBindings();
        return true;
    }

    private bool Register(Binding binding, string text, bool force)
    {
        LastNativeError = 0;
        if (!TryParseHotKey(text, out var modifiers, out var key))
        {
            return false;
        }
        var chord = new Chord(modifiers, (uint)KeyInterop.VirtualKeyFromKey(key));
        if (chord.Key == 0 || _bindings.Any(other => other != binding && other.Chord == chord))
        {
            return false;
        }
        if (UsesHook(chord))
        {
            if (!EnsureHook())
            {
                return false;
            }
            binding.Native.Dispose();
        }
        else if (!binding.Native.TryRegister(modifiers | NativeMethods.ModNoRepeat, chord.Key, force))
        {
            LastNativeError = Marshal.GetLastWin32Error();
            return false;
        }
        binding.Chord = chord;
        UpdateHookBindings();
        return true;
    }

    // RegisterHotKey reserves F12 for the debugger even when it is absent.
    private bool UsesHook(Chord chord) => _preferScreen || chord.Key == VkF12;

    private bool EnsureHook(bool refresh = false)
    {
        if (_input is not null && !refresh)
        {
            return true;
        }
        _input ??= new PriorityHotKeyInput(_source.Handle);
        LastNativeError = _input.Install();
        if (LastNativeError != 0)
        {
            _input.Dispose();
            _input = null;
            // Let AppHost fall back to RegisterHotKey while retrying priority mode.
            _preferScreen = false;
            return false;
        }
        if (refresh)
        {
            UpdateHookBindings();
        }
        return true;
    }

    private void UpdateHookBindings()
    {
        if (_input is null)
        {
            return;
        }
        var targets = new List<HotKeyTarget>(_bindings.Length);
        foreach (var binding in _bindings)
        {
            if (binding.Chord is { } chord && UsesHook(chord))
            {
                targets.Add(new HotKeyTarget(binding.Id, chord.Modifiers, chord.Key));
            }
        }
        if (targets.Count == 0 && !_preferScreen)
        {
            _input.Dispose();
            _input = null;
            return;
        }
        _input.Configure(targets.ToArray());
    }

    private Binding CreateBinding(int id, Action action) => new(id, action, new HotKeyRegistration(
        id,
        id + 1,
        (registrationId, modifiers, key) => NativeMethods.RegisterHotKey(_source.Handle, registrationId, modifiers, key),
        registrationId => NativeMethods.UnregisterHotKey(_source.Handle, registrationId)));

    public static bool TryParseHotKey(string text, out uint modifiers, out Key key)
    {
        modifiers = 0;
        key = Key.None;
        if (!Screen.Core.HotKeyGrammar.TryParse(text, out var descriptor, allowUnmodifiedFunctionKey: true)
            || !Enum.TryParse(descriptor.KeyName, true, out key)
            || !Enum.IsDefined(key)
            || key == Key.None)
        {
            return false;
        }
        modifiers = (uint)descriptor.Modifiers;
        return true;
    }

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is not (NativeMethods.WmHotKey or WmPriorityHotKey))
        {
            return 0;
        }
        foreach (var binding in _bindings)
        {
            if (binding.Chord is not { } chord)
                continue;
            // Reject an old queued press after a settings change, even if only the modifiers changed.
            bool matches = ((uint)lParam & ~NativeMethods.ModNoRepeat) == ((chord.Key << 16) | chord.Modifiers)
                && (message == NativeMethods.WmHotKey
                    ? binding.Native.IsActiveId(wParam.ToInt32())
                    : binding.Id == wParam.ToInt32() && UsesHook(chord));
            if (!matches)
                continue;

            // Windows can consume a registered combination before the focused keycap gets KeyDown.
            handled = true;
            if (TryCaptureInEditor?.Invoke(KeyInterop.KeyFromVirtualKey((int)chord.Key), (ModifierKeys)chord.Modifiers) != true)
                binding.Action();
            break;
        }
        return 0;
    }

    public void Dispose()
    {
        _input?.Dispose();
        _input = null;
        foreach (var binding in _bindings)
        {
            binding.Native.Dispose();
        }
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    private readonly record struct Chord(uint Modifiers, uint Key);

    private sealed class Binding(int id, Action action, HotKeyRegistration native)
    {
        public int Id { get; } = id;
        public Action Action { get; } = action;
        public HotKeyRegistration Native { get; } = native;
        public Chord? Chord { get; set; }
    }
}
