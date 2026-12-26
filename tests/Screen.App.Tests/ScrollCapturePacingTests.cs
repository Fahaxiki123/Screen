using Microsoft.VisualStudio.TestTools.UnitTesting;
using Screen.Core;

namespace Screen.App.Tests;

[TestClass]
public sealed class ScrollCapturePacingTests
{
    [TestMethod]
    public async Task ManualReadAheadKeepsTheIntermediateViewportsInOrderAndBoundsMemory()
    {
        const int width = 192;
        const int step = 130;
        var viewport = new PixelRect(0, 0, width, 240);
        var bytes = new byte[width * (viewport.Height + step * 3) * 4];
        new Random(831).NextBytes(bytes);
        for (int i = 3; i < bytes.Length; i += 4)
            bytes[i] = 255;
        var document = new PixelBuffer(bytes, width, viewport.Height + step * 3, width * 4);
        int calls = 0;
        using var sampler = new ScrollCaptureSampler(viewport, _ => Task.FromResult(
            document.Crop(viewport with { Y = step * calls++ })));
        var sequence = new ScrollCaptureSequence(sampler.NextAsync);
        await sequence.CaptureAsync();
        Assert.IsTrue(sampler.TryPrefetch(default));
        Assert.IsTrue(sampler.TryPrefetch(default));
        Assert.IsTrue(sampler.TryPrefetch(default));
        Assert.IsFalse(sampler.TryPrefetch(default));
        while (sampler.HasWaitingFrames)
            Assert.AreEqual(ScrollFrameOutcome.Added, (await sequence.CaptureAsync()).Outcome);
        Assert.AreEqual(4, calls);
        CollectionAssert.AreEqual(document.Pixels, (await sequence.ComposeAsync()).Image.Pixels);

        using var huge = new ScrollCaptureSampler(new PixelRect(0, 0, 3840, 2160), _ => throw new AssertFailedException());
        Assert.IsFalse(huge.TryPrefetch(default), "Skip read-ahead when one frame alone exceeds the queue budget.");
    }

    [TestMethod]
    public async Task StoppingDuringANativeReadWaitsToReleaseItsSurfaceWithoutBlockingTheCaller()
    {
        var read = new TaskCompletionSource<PixelBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampler = new ScrollCaptureSampler(new PixelRect(10, 20, 1, 1), _ => read.Task, () => released.SetResult());
        Assert.IsTrue(sampler.TryPrefetch(default));
        Assert.IsFalse(sampler.TryPrefetch(default), "Two native readers must never overlap.");
        sampler.Dispose();
        Assert.IsFalse(released.Task.IsCompleted);
        Assert.IsFalse(sampler.TryPrefetch(default));
        read.SetResult(new PixelBuffer(new byte[4], 1, 1, 4));
        await released.Task.WaitAsync(TimeSpan.FromSeconds(3));
        sampler.Dispose();
    }

    [TestMethod]
    public async Task AutomaticWheelRecoversAfterRepaintAndNeverCountsItsSettledFrameAsBottom()
    {
        var samples = new Queue<ScrollFrameOutcome>(
            [ScrollFrameOutcome.Rejected, ScrollFrameOutcome.Rejected, ScrollFrameOutcome.Added, ScrollFrameOutcome.Added, ScrollFrameOutcome.Unchanged]);
        Task<ScrollFrameCapture> Capture() => Task.FromResult(new ScrollFrameCapture(samples.Dequeue()));
        Task<ScrollFrameCapture> Step() => ScrollCapturePacing.SampleWheelAsync(
            Capture, () => true, default, (_, _) => Task.CompletedTask);
        Assert.AreEqual(ScrollFrameOutcome.Added, (await Step()).Outcome);
        Assert.AreEqual(2, samples.Count);
        Assert.AreEqual(ScrollFrameOutcome.Added, (await Step()).Outcome);
        Assert.IsEmpty(samples);
    }

    [TestMethod]
    [DataRow("Unreliable overlap", 4)]
    [DataRow("The long screenshot input-frame memory limit was reached.", 1)]
    public async Task FailedAutomaticStepReturnsToManualAfterBoundedRetries(string reason, int expectedSamples)
    {
        int samples = 0;
        var outcome = await ScrollCapturePacing.SampleWheelAsync(() =>
        {
            samples++;
            return Task.FromResult(new ScrollFrameCapture(ScrollFrameOutcome.Rejected, reason));
        }, () => true, default, (_, _) => Task.CompletedTask);
        Assert.AreEqual(expectedSamples, samples);
        Assert.AreEqual(ScrollFrameOutcome.Rejected, outcome.Outcome);
        Assert.AreEqual(reason, outcome.FailureReason);
    }

    [TestMethod]
    public void IdleCaptureSlowsDownAndReturningToTheLastAcceptedFrameClearsTheWarning()
    {
        var pacing = new ScrollCapturePacing();
        var active = pacing.Interval(ScrollCaptureMode.Manual);
        for (var i = 0; i < 20; ++i)
            pacing.Observe(ScrollFrameOutcome.Unchanged);
        Assert.IsTrue(pacing.Interval(ScrollCaptureMode.Manual) > active);
        pacing.Observe(ScrollFrameOutcome.Rejected);
        Assert.IsFalse(pacing.PersistentMismatch);
        pacing.Observe(ScrollFrameOutcome.Rejected);
        Assert.IsTrue(pacing.PersistentMismatch);
        pacing.Observe(ScrollFrameOutcome.Unchanged);
        Assert.IsTrue(pacing.Realigned);
        Assert.IsFalse(pacing.PersistentMismatch);
        pacing.Observe(ScrollFrameOutcome.Added);
        Assert.AreEqual(active, pacing.Interval(ScrollCaptureMode.Manual));
        Assert.IsFalse(pacing.Realigned);
    }
}
