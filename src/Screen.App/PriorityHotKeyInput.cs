using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Screen.App;

/// <summary>
/// The low-level hook's owner must pump messages even while the UI is busy building
/// an overlay or loading OCR. Keep both keyboard paths on one independent thread.
/// Only matched shortcuts cross to the UI, via PostMessage (never a synchronous call).
/// </summary>
internal sealed partial class PriorityHotKeyInput : IDisposable
{
    private const int WmInput = 0x00FF;
    private const uint RidevInputSink = 0x100;
    private const uint RidevRemove = 1;
    private readonly NativeMethods.KeyboardHookProc _callback;
    private readonly HotKeyPressTracker _presses;
    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private HwndSource? _sink;
    private nint _hook;
    private bool _rawRegistered;

    public PriorityHotKeyInput(nint targetWindow)
    {
        _callback = HookCallback;
        _presses = new HotKeyPressTracker(CurrentModifiers, target => NativeMethods.PostMessageW(
            targetWindow, HotKeyWindow.WmPriorityHotKey, (nuint)target.Id, (nint)((target.Key << 16) | target.Modifiers)));

        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        { Name = "Flick hotkeys", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public int Install() => _dispatcher.Invoke(() =>
    {
        // Construct the optional sink before installing the hook so its initialization
        // cannot delay the first low-level callback.
        try
        {
            RegisterRawKeyboard();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            SimpleLogger.LogWarning($"Shortcut input window unavailable ({error.NativeErrorCode}); using keyboard hook.");
        }
        // Install the replacement before releasing the old hook, avoiding a gap on resume.
        var hook = NativeMethods.SetWindowsHookExW(
            NativeMethods.WhKeyboardLl, _callback, NativeMethods.GetModuleHandle(null), 0);
        if (hook == 0)
            return Marshal.GetLastWin32Error();
        if (_hook != 0)
            NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = hook;
        _presses.Reset();
        return 0;
    });

    private void RegisterRawKeyboard()
    {
        if (_sink is null)
        {
            _sink = new HwndSource(new HwndSourceParameters("Flick.HotKeyInput")
            {
                ParentWindow = new nint(-3), // HWND_MESSAGE
                WindowStyle = 0,
                Width = 0,
                Height = 0
            });
            _sink.AddHook(RawInputCallback);
        }
        if (RegisterKeyboard(_sink.Handle, RidevInputSink))
            _rawRegistered = true;
        else
            SimpleLogger.LogWarning($"Shortcut raw input unavailable (win32 error: {Marshal.GetLastWin32Error()}); using keyboard hook.");
    }

    public void Configure(HotKeyTarget[] targets) =>
        _dispatcher.Invoke(() => _presses.Configure(targets, key => NativeMethods.GetAsyncKeyState((int)key) < 0));

    private nint HookCallback(int code, nint wParam, nint lParam)
    {
        const int injected = 0x10;
        if (code >= 0 && (Marshal.ReadInt32(lParam, 8) & injected) == 0)
        {
            int message = wParam.ToInt32();
            bool released = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;
            if ((released || message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
                && _presses.Process((uint)Marshal.ReadInt32(lParam), released, (uint)Marshal.ReadInt32(lParam, 12), raw: false))
                return 1;
        }
        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    private nint RawInputCallback(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmInput)
        {
            const uint ridInput = 0x10000003;
            const uint rimTypeKeyboard = 1;
            const ushort riKeyBreak = 1;
            uint size = (uint)Marshal.SizeOf<RawKeyboardInput>();
            if (GetRawInputData(lParam, ridInput, out var input, ref size, (uint)Marshal.SizeOf<RawInputHeader>()) == size
                && input.Header.Type == rimTypeKeyboard)
            {
                _presses.Process(input.VirtualKey, (input.Flags & riKeyBreak) != 0, GetMessageTime(), raw: true);
            }
        }
        // Leave WM_INPUT unhandled for DefWindowProc cleanup.
        return 0;
    }

    private static uint CurrentModifiers()
    {
        static bool Down(int key) => NativeMethods.GetAsyncKeyState(key) < 0;
        return (Down(0x11) ? NativeMethods.ModControl : 0)
             | (Down(0x10) ? NativeMethods.ModShift : 0)
             | (Down(0x12) ? NativeMethods.ModAlt : 0)
             | (Down(0x5B) || Down(0x5C) ? NativeMethods.ModWin : 0);
    }

    public void Dispose()
    {
        _dispatcher.Invoke(() =>
        {
            if (_hook != 0)
                NativeMethods.UnhookWindowsHookEx(_hook);
            if (_rawRegistered)
                RegisterKeyboard(0, RidevRemove);
            _sink?.Dispose();
            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        });
        _thread.Join();
        GC.KeepAlive(_callback);
    }

    private static bool RegisterKeyboard(nint hwnd, uint flags)
    {
        var device = new RawInputDevice { UsagePage = 1, Usage = 6, Flags = flags, Target = hwnd };
        return RegisterRawInputDevices(in device, 1, (uint)Marshal.SizeOf<RawInputDevice>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type, Size;
        public nint Device, WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboardInput
    {
        public RawInputHeader Header;
        public ushort MakeCode, Flags, Reserved, VirtualKey;
        public uint Message, ExtraInformation;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterRawInputDevices(in RawInputDevice device, uint count, uint size);

    [LibraryImport("user32.dll")]
    private static partial uint GetRawInputData(nint handle, uint command, out RawKeyboardInput input, ref uint size, uint headerSize);

    [LibraryImport("user32.dll")]
    private static partial uint GetMessageTime();
}
