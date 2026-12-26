using System.Runtime.InteropServices;
using Screen.Core;

namespace Screen.App;

/// <summary>
/// The dispatcher owns the queue. A single screen read may overlap a seam comparison,
/// but two reads never share the same GDI surface concurrently.
/// </summary>
internal sealed class ScrollCaptureSampler : IDisposable
{
    private const int QueueBudget = 24 * 1024 * 1024;
    private readonly Func<CancellationToken, Task<PixelBuffer>> _read;
    private readonly Action? _release;
    private readonly Queue<Task<PixelBuffer>> _waiting = new();
    private readonly int _capacity;
    private Task<PixelBuffer>? _latest;
    private bool _disposed;

    internal ScrollCaptureSampler(PixelRect bounds, Func<CancellationToken, Task<PixelBuffer>> read, Action? release = null)
    {
        _read = read;
        _release = release;
        _capacity = (int)Math.Clamp(QueueBudget / Math.Max(1L, (long)bounds.Width * bounds.Height * 4), 0, 3);
    }

    public bool HasWaitingFrames => _waiting.Count > 0;

    public bool TryPrefetch(CancellationToken token)
    {
        if (_disposed || token.IsCancellationRequested || _waiting.Count >= _capacity || _latest is { IsCompleted: false })
            return false;

        _waiting.Enqueue(_latest = _read(token));
        return true;
    }

    public Task<PixelBuffer> NextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_waiting.TryDequeue(out var queued))
            return queued;
        if (_latest is { IsCompleted: false })
            throw new InvalidOperationException("A region read is already in progress.");
        return _latest = _read(token);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var pending in _waiting)
        {
            if (pending.IsFaulted)
                _ = pending.Exception;
        }
        _waiting.Clear();
        if (_latest is { IsCompleted: false } active)
        {
            // Cancellation cannot interrupt a native CopyFromScreen. Release only when
            // it returns, without blocking Escape or tearing down the active bitmap.
            _ = active.ContinueWith(completed =>
            {
                _ = completed.Exception;
                _release?.Invoke();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            _release?.Invoke();
        }
        _latest = null;
    }

    public static ScrollCaptureSampler ForDesktop(PixelRect bounds, IScreenCaptureService fallback)
    {
        DesktopRegionCapture? surface = null;
        PixelBuffer? previous = null;
        byte[]? scratch = null;
        var useFallback = false;
        var center = new PixelPoint(bounds.X + bounds.Width / 2.0, bounds.Y + bounds.Height / 2.0);

        Task<PixelBuffer> Read(CancellationToken token) => Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!useFallback)
            {
                try
                {
                    // Physical pixels, including a monitor with a negative origin. The
                    // helper windows already opt out of capture via display affinity.
                    surface ??= new DesktopRegionCapture(bounds, DesktopRegionCapture.GetMonitorBounds());
                    var stride = checked(bounds.Width * 4);
                    scratch ??= GC.AllocateUninitializedArray<byte>(checked(stride * bounds.Height));
                    surface.ReadInto(scratch);
                    token.ThrowIfCancellationRequested();
                    if (previous is not null && scratch.AsSpan().SequenceEqual(previous.Pixels))
                        return previous;

                    var image = new PixelBuffer(scratch, bounds.Width, bounds.Height, stride);
                    if (!CaptureFrameQuality.IsSuspiciouslyBlack(image))
                    {
                        scratch = null; // Accepted frames are immutable and owned by the stitcher.
                        return previous = image;
                    }
                }
                catch (Exception exception) when (exception is ExternalException or InvalidOperationException or ArgumentException)
                {
                    SimpleLogger.LogWarning($"Region capture unavailable, switching to monitor capture: {exception.Message}");
                    useFallback = true;
                }
            }
            token.ThrowIfCancellationRequested();
            var frame = await fallback.CaptureAtAsync(center, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return frame.Crop(bounds);
        }, token);

        return new ScrollCaptureSampler(bounds, Read, () =>
        {
            surface?.Dispose();
            previous = null;
            scratch = null;
        });
    }
}
