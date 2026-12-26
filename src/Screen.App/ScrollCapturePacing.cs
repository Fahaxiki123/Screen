using Screen.Core;

namespace Screen.App;

internal sealed class ScrollCapturePacing
{
    private int _quietSamples;
    private int _mismatches;
    public bool PersistentMismatch => _mismatches >= 2;
    public bool Realigned { get; private set; }

    public TimeSpan Interval(ScrollCaptureMode mode) =>
        TimeSpan.FromMilliseconds(mode == ScrollCaptureMode.Automatic ? 360 : _quietSamples >= 14 ? 72 : 32);

    public void Reset()
    {
        _quietSamples = 0;
        _mismatches = 0;
        Realigned = false;
    }

    public void Observe(ScrollFrameOutcome outcome)
    {
        _quietSamples = outcome is ScrollFrameOutcome.Unchanged or ScrollFrameOutcome.Rejected
            ? Math.Min(14, _quietSamples + 1) : 0;
        Realigned = _mismatches > 0 && outcome is (ScrollFrameOutcome.Unchanged or ScrollFrameOutcome.Added);
        _mismatches = outcome == ScrollFrameOutcome.Rejected ? Math.Min(2, _mismatches + 1) : 0;
    }

    internal static bool ReachedLimit(ScrollFrameCapture outcome) =>
        outcome.FailureReason?.Contains("memory limit", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Sample during smooth motion and again after settling. A transient redraw gets
    /// two more chances without sending another wheel. Only a whole unchanged wheel
    /// counts towards the bottom detector.
    /// </summary>
    public static async Task<ScrollFrameCapture> SampleWheelAsync(
        Func<Task<ScrollFrameCapture>> sample,
        Func<bool> keepSampling,
        CancellationToken token,
        Func<int, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        bool advanced = false;
        int[] intervals = [70, 115, 125, 170];
        var outcome = new ScrollFrameCapture(ScrollFrameOutcome.Unchanged);
        for (var index = 0; index < intervals.Length; index++)
        {
            await delay(intervals[index], token);
            token.ThrowIfCancellationRequested();
            if (!keepSampling())
                break;
            outcome = await sample();
            advanced |= outcome.Outcome == ScrollFrameOutcome.Added;
            if (ReachedLimit(outcome) || !keepSampling() || index > 0 && outcome.Outcome != ScrollFrameOutcome.Rejected)
                break;
        }
        return advanced && outcome.Outcome == ScrollFrameOutcome.Unchanged
            ? new ScrollFrameCapture(ScrollFrameOutcome.Added) : outcome;
    }
}
