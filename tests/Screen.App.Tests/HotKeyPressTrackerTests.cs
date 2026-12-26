using Microsoft.VisualStudio.TestTools.UnitTesting;
using Screen.App;

namespace Screen.App.Tests;

[TestClass]
public sealed class HotKeyPressTrackerTests
{
    private const uint F4 = 0x73;
    private const uint R = 0x52;
    private static readonly HotKeyTarget Capture = new(1, 0, F4);
    private static readonly HotKeyTarget Record = new(2, NativeMethods.ModControl | NativeMethods.ModShift, R);

    [TestMethod]
    public void RawInputWorksWithoutHookAndDoesNotSwallowTheRelease()
    {
        var fired = new List<HotKeyTarget>();
        var tracker = new HotKeyPressTracker(() => 0, target => { fired.Add(target); return true; });
        tracker.Configure([Capture], _ => false);
        Assert.IsFalse(tracker.Process(F4, false, 10, raw: true));
        Assert.IsFalse(tracker.Process(F4, false, 11, raw: false));
        Assert.IsFalse(tracker.Process(F4, true, 30, raw: false));
        Assert.IsFalse(tracker.Process(F4, false, 40, raw: true));
        CollectionAssert.AreEqual(new[] { Capture, Capture }, fired);
    }

    [TestMethod]
    public void HookAndQueuedRawInputDoNotDoubleFireOrLoseAQuickSecondPress()
    {
        int count = 0;
        var tracker = new HotKeyPressTracker(() => 0, _ => ++count > 0);
        tracker.Configure([Capture], _ => false);
        Assert.IsTrue(tracker.Process(F4, false, 1, raw: false));
        tracker.Process(F4, false, 1, raw: true);
        Assert.IsTrue(tracker.Process(F4, false, 900, raw: false));
        Assert.IsTrue(tracker.Process(F4, false, 1800, raw: false));
        Assert.IsTrue(tracker.Process(F4, true, 1810, raw: false));
        tracker.Process(F4, false, 1800, raw: true);
        Assert.AreEqual(1, count);
        Assert.IsTrue(tracker.Process(F4, false, 1820, raw: false));
        tracker.Process(F4, true, 1810, raw: true);
        Assert.IsTrue(tracker.Process(F4, false, 1840, raw: false));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public void MovementKeysAreIgnoredAndAltF4IsNeverAPlainScreenshot()
    {
        uint modifiers = 0;
        int queries = 0;
        var fired = new List<HotKeyTarget>();
        var tracker = new HotKeyPressTracker(() => { queries++; return modifiers; }, target => { fired.Add(target); return true; });
        tracker.Configure([Capture, Record], _ => false);
        foreach (char key in "WASD")
            Assert.IsFalse(tracker.Process(key, false, 1, raw: false));
        Assert.AreEqual(0, queries);
        Assert.IsTrue(tracker.Process(F4, false, 5, raw: false));
        tracker.Process(F4, true, 6, raw: false);
        modifiers = NativeMethods.ModAlt;
        Assert.IsFalse(tracker.Process(F4, false, 50, raw: false));
        modifiers = 0;
        Assert.IsFalse(tracker.Process(F4, false, 51, raw: false));
        modifiers = Record.Modifiers;
        Assert.IsTrue(tracker.Process(R, false, 52, raw: false));
        CollectionAssert.AreEqual(new[] { Capture, Record }, fired);
    }

    [TestMethod]
    public void RebindingHeldKeysDoesNotTriggerUntilReleaseAndLostBreaksRecover()
    {
        int count = 0;
        var tracker = new HotKeyPressTracker(() => 0, _ => ++count > 0);
        tracker.Configure([Capture], _ => true);
        Assert.IsFalse(tracker.Process(F4, false, 5, raw: false));
        Assert.IsFalse(tracker.Process(F4, true, 6, raw: true));
        Assert.IsTrue(tracker.Process(F4, false, 10, raw: false));
        Assert.IsTrue(tracker.Process(F4, false, 2010, raw: false));
        tracker.Configure([Record], _ => false);
        Assert.IsFalse(tracker.Process(F4, false, 2020, raw: false));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public void PostFailureNeverConsumesInput()
    {
        var tracker = new HotKeyPressTracker(() => 0, _ => false);
        tracker.Configure([Capture], _ => false);
        Assert.IsFalse(tracker.Process(F4, false, uint.MaxValue - 10, raw: false));
        Assert.IsFalse(tracker.Process(F4, true, 5, raw: false));
    }
}
