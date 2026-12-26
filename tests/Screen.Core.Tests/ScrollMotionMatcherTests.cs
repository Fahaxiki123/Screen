using Screen.Core;

namespace Screen.Core.Tests;

[TestClass]
public sealed class ScrollMotionMatcherTests
{
    [TestMethod]
    [DataRow(3)]
    [DataRow(9)]
    [DataRow(157)]
    [DataRow(442)]
    public void TextMotionWinsOverAFixedSidebarAndHoverTint(int distance)
    {
        const int width = 640, height = 640, split = 320;
        var feed = Feed(width, height + distance);
        var first = feed.Crop(new PixelRect(0, 0, width, height));
        var second = feed.Crop(new PixelRect(0, distance, width, height));
        for (var y = 0; y < height; y++)
        {
            int start = y * first.Stride + (y < 46 ? 0 : split * 4);
            int end = (y + 1) * first.Stride;
            first.Pixels.AsSpan(start, end - start).CopyTo(second.Pixels.AsSpan(start));
        }
        // The pointer has crossed a post and changed the background of its entire body.
        for (var y = 59; y < 120; y++)
            for (var x = 0; x < split; x++)
                if (second.Pixels[y * second.Stride + x * 4] == 255)
                    Paint(second, x, y, 244);

        AssertDisplacement(first, second, distance);
    }

    [TestMethod]
    public void SmallTexturedOverlapCanProveALargeJump()
    {
        const int height = 424, distance = 395;
        var feed = Feed(384, height + distance);
        AssertDisplacement(feed.Crop(new PixelRect(0, 0, feed.Width, height)),
            feed.Crop(new PixelRect(0, distance, feed.Width, height)), distance);
    }

    [TestMethod]
    public void UnrelatedSparsePagesDoNotJoinThroughMatchingWhiteSpace()
    {
        var left = Blank(384, 480);
        var right = Blank(384, 480);
        for (var y = 12; y < 413; y += 69)
            for (var x = 10; x < 98; x++)
            {
                Paint(left, x, y, 25);
                Paint(right, x + 158, y + 7, 35);
            }
        var result = new VerticalScrollStitcher().Stitch([left, right]);
        Assert.IsFalse(result.IsComplete);
        Assert.HasCount(0, result.Seams);
        CollectionAssert.AreEqual(left.Pixels, result.Image.Pixels);
    }

    [TestMethod]
    public void EqualPeriodicOffsetsAreRejectedInsteadOfGuessingHowManyRowsPassed()
    {
        var stripes = Blank(320, 700);
        for (var y = 1; y < stripes.Height; y += 20)
            for (var x = 20; x < 290; x++)
                Paint(stripes, x, y, 50);
        var result = new VerticalScrollStitcher().Stitch([
            stripes.Crop(new PixelRect(0, 0, 320, 640)),
            stripes.Crop(new PixelRect(0, 29, 320, 640))]);
        Assert.HasCount(0, result.Seams);
        Assert.IsFalse(result.IsComplete);
    }

    [TestMethod]
    public void ThinFrameCornersBetweenSamplesCanProveAnOtherwiseBlankOverlap()
    {
        const int height = 400, distance = 160, width = 960;
        var feed = Feed(width, height + distance);
        Array.Fill(feed.Pixels, (byte)255, feed.Stride * distance, feed.Stride * (height - distance));
        for (var y = 0; y < 10; y++)
        {
            // Both strokes lie outside the coarse x samples.
            Paint(feed, 112, distance + 9 + y, (byte)(250 - 7 * y));
            Paint(feed, 840, distance + 9 + y, (byte)(250 - 7 * y));
        }
        AssertDisplacement(feed.Crop(new PixelRect(0, 0, width, height)),
            feed.Crop(new PixelRect(0, distance, width, height)), distance);
    }

    [TestMethod]
    public void AMovingIndicatorInOneCornerDoesNotScrollTheWholePage()
    {
        var first = Blank(480, 420);
        var second = Blank(480, 420);
        for (var y = 240; y < 270; y++)
            for (var x = 415; x < 459; x++)
            {
                var shade = (byte)((x * y) % 197);
                Paint(first, x, y, shade);
                Paint(second, x, y - 16, shade);
            }
        var result = new VerticalScrollStitcher().Stitch([first, second]);
        Assert.IsTrue(result.IsComplete);
        Assert.HasCount(0, result.Seams);
        CollectionAssert.AreEqual(first.Pixels, result.Image.Pixels);
    }

    [TestMethod]
    public void LazyImageRepaintDoesNotDisplaceTheSurroundingText()
    {
        const int height = 640, distance = 99, width = 480;
        var feed = Feed(width, height + distance);
        var first = feed.Crop(new PixelRect(0, 0, width, height));
        var second = feed.Crop(new PixelRect(0, distance, width, height));
        var random = new Random(53);
        for (var y = 220; y < 360; y++)
            for (var x = 119; x < 339; x++)
            {
                Paint(first, x, y + distance, 246);
                Paint(second, x, y, (byte)random.Next(250));
            }
        AssertDisplacement(first, second, distance);
    }

    private static void AssertDisplacement(PixelBuffer first, PixelBuffer second, int distance)
    {
        var session = new VerticalScrollStitcher.Session();
        session.AddFirstFrame(first, default);
        var (accepted, reason) = session.TryAppend(second, default);
        Assert.IsTrue(accepted, reason);
        Assert.AreEqual(distance, session.Snapshot().Origins[1]);
    }

    private static PixelBuffer Blank(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        return new PixelBuffer(pixels, width, height, width * 4);
    }

    private static PixelBuffer Feed(int width, int height)
    {
        var feed = Blank(width, height);
        var random = new Random(724);
        for (var row = 3; row + 10 < height; row += 24)
            for (var x = 0; x < width; x += 48)
                for (var i = 0; i < 32 && x + i < width; i++)
                    Paint(feed, x + i, row + random.Next(10), (byte)random.Next(20, 198));
        return feed;
    }

    private static void Paint(PixelBuffer image, int x, int y, byte value)
    {
        var offset = image.Stride * y + x * 4;
        image.Pixels.AsSpan(offset, 3).Fill(value);
    }
}
