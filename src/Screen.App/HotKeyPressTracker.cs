namespace Screen.App;

internal readonly record struct HotKeyTarget(int Id, uint Modifiers, uint Key);

/// <summary>One shared press per configured VK, whether delivered by the hook or WM_INPUT.</summary>
internal sealed class HotKeyPressTracker(Func<uint> modifiers, Func<HotKeyTarget, bool> post)
{
    private HotKeyTarget[] _targets = [];
    private readonly Dictionary<uint, Press> _presses = [];

    public void Configure(HotKeyTarget[] targets, Func<uint, bool> isDown)
    {
        _targets = targets;
        foreach (var key in _presses.Keys.ToArray())
        {
            if (!targets.Any(target => target.Key == key))
                _presses.Remove(key);
        }
        foreach (var target in targets)
        {
            // The press used to set a shortcut belongs to the settings editor until key-up.
            if (!_presses.ContainsKey(target.Key))
                _presses.Add(target.Key, new Press { Down = isDown(target.Key) });
        }
    }

    public void Reset() => _presses.Clear();

    public bool Process(uint key, bool released, uint time, bool raw)
    {
        if (!_presses.TryGetValue(key, out var press))
            return false;

        // Sent hook callbacks can overtake queued raw packets. Ignore older events,
        // including a duplicate make delivered after the corresponding break.
        int elapsed = unchecked((int)(time - press.Time));
        if (press.HasTime && (elapsed < 0 || (raw && elapsed == 0 && !press.Down && !released)))
            return false;
        if (press.HasTime && elapsed > 1500)
        {
            // A key-up can be lost across desktop switches. Hardware repeats refresh
            // the timestamp continuously, even after the longest normal repeat delay.
            press.Down = press.Consumed = false;
        }
        press.HasTime = true;
        press.Time = time;
        if (released)
        {
            bool consumed = press.Consumed;
            press.Down = press.Consumed = false;
            return consumed;
        }
        if (press.Down)
            return press.Consumed;

        press.Down = true;
        uint current = modifiers();
        foreach (var target in _targets)
        {
            if (target.Key != key || target.Modifiers != current)
                continue;
            // A fallback press may have reached the foreground app. Its release must
            // reach that app as well, even if the hook has since recovered.
            press.Consumed = post(target) && !raw;
            break;
        }
        return press.Consumed;
    }

    private sealed class Press
    {
        public bool Down;
        public bool Consumed;
        public bool HasTime;
        public uint Time;
    }
}
