using System.Runtime.InteropServices;
using Screen.Core;
using Layout = Screen.Core.VerticalScrollStitcher.Layout;

namespace Screen.Core.Tests;

[TestClass]
public sealed class ScrollSidebarsTests
{
    private const int Width = 337;
    private const int Height = 240;
    private const uint White = 0xFFFFFFFF;
    private const uint Dark = 0xFF222A35;
    private const uint Divider = 0xFF89949A;

    [TestMethod]
    [DataRow(0, 115)]
    [DataRow(81, 0)]
    [DataRow(47, 119)]
    public void FixedPanesStayAtTheTopAndDoNotOverwriteTheScrollingColumn(int left, int right)
    {
        var layout = Example(left, right);
        var sides = ScrollSidebars.Detect(layout, default);
        Assert.AreEqual(new ScrollSidebars.Insets(left, right), sides);
        var image = Canvas(layout.Width, layout.Height, 0xFF123456);
        ScrollSidebars.Apply(layout, image, sides, default);
        for (var y = 0; y < image.Height; y++)
        {
            var output = Row(image, y);
            Assert.IsTrue(output[left..(Width - right)].IndexOfAnyExcept(0xFF123456u) < 0);
            if (y < Height)
            {
                var first = Row(layout.Frames[0], y);
                Assert.IsTrue(first[..left].SequenceEqual(output[..left]));
                Assert.IsTrue(first[(Width - right)..].SequenceEqual(output[(Width - right)..]));
            }
            else
            {
                if (left > 0)
                {
                    Assert.IsTrue(output[..(left - 1)].IndexOfAnyExcept(Dark) < 0);
                    Assert.AreEqual(Divider, output[left - 1]);
                }
                if (right > 0)
                {
                    Assert.AreEqual(Divider, output[Width - right]);
                    Assert.IsTrue(output[(Width - right + 1)..].IndexOfAnyExcept(White) < 0);
                }
            }
        }
    }

    [TestMethod]
    public void SameBackgroundWithScrollbarChangingTimestampAndHoverStillHasOneSidebar()
    {
        const int right = 112;
        var layout = Example(0, right);
        for (var index = 0; index < layout.Frames.Length; index++)
        {
            var frame = layout.Frames[index];
            // A pale, sparse feed on the same white canvas as the sidebar. Its
            // separator is invisible, and its last character is only one pixel wide.
            for (var y = 0; y < Height; y++)
            {
                int absolute = layout.Origins[index] + y;
                var line = Row(frame, y);
                line[..(Width - right + 1)].Fill(White);
                if (absolute % 19 < 3)
                {
                    line[14..(Width - right - 8)].Fill(0xFFEEF0F2);
                    line[Width - right - 1] = Dark;
                }
                line[Width - 1] = y >= index * 27 && y < index * 27 + 30 ? Dark : White;
                if (y is >= 54 and < 66)
                    line[(Width - 38)..(Width - 10)].Fill(index % 2 == 0 ? Dark : 0xFF3894B7);
                if (y is >= 113 and < 116)
                    line[(Width - 73)..(Width - 62 + index)].Fill(0xFF3999D2);
            }
        }
        var sides = ScrollSidebars.Detect(layout, default);
        Assert.AreEqual(new ScrollSidebars.Insets(0, right), sides);
    }

    [TestMethod]
    public void PaneCanStartByScrollingAndThenStickInPlace()
    {
        var layout = Example(0, 101);
        for (var y = 0; y < Height; y++)
            Row(layout.Frames[1], (y + Height - 61) % Height)[^101..].CopyTo(Row(layout.Frames[0], y)[^101..]);
        Assert.AreEqual(new ScrollSidebars.Insets(0, 101), ScrollSidebars.Detect(layout, default));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(42)]
    public void AOneLevelGrayRuleSurvivesAcrossTheWholeDocumentGutter(int gutter)
    {
        const int side = 111;
        var layout = Example(0, side);
        for (var index = 0; index < layout.Frames.Length; index++)
        {
            for (var y = 0; y < Height; y++)
                Row(layout.Frames[index], y)[(Width - side - gutter)..(Width - side)]
                    .Fill(layout.Origins[index] + y == 292 ? 0xFFFEFEFEu : White);
        }
        Assert.AreEqual(new ScrollSidebars.Insets(0, side), ScrollSidebars.Detect(layout, default));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AFooterMustCrossThePaneToTrimItsLastRows(bool wholeWidth)
    {
        var layout = Example(0, 101);
        const int footer = 16;
        Array.Fill(layout.Bands, new VerticalScrollStitcher.FixedBands(0, footer));
        foreach (var frame in layout.Frames)
        {
            for (int y = Height - footer; y < Height; y++)
                Row(frame, y)[..(wholeWidth ? Width : Width - 101)].Fill(0xFF111111u);
        }
        var output = Canvas(Width, layout.Height, 0xFF111111);
        ScrollSidebars.Apply(layout, output, new ScrollSidebars.Insets(0, 101), default);
        Assert.AreEqual(wholeWidth ? White : Dark, Row(output, 232)[Width - 32]);
        Assert.AreEqual(wholeWidth ? 0xFF111111u : White, Row(output, layout.Height - 1)[Width - 32]);
    }

    [TestMethod]
    public void PinnedSmallBadgeAndBlankGutterAreNotASidebar()
    {
        var layout = Example(0, 0);
        foreach (var frame in layout.Frames)
        {
            for (var y = 0; y < Height; y++)
                Row(frame, y)[^53..].Fill(y is >= 159 and < 190 && y % 3 == 0 ? Dark : White);
        }
        Assert.IsTrue(ScrollSidebars.Detect(layout, default).IsEmpty);
    }

    [TestMethod]
    public void DownscaledSidebarAveragesFineLinesAndSkipsMixedBoundaryBlocks()
    {
        var layout = Example(47, 113);
        const int scale = 3;
        var preview = Canvas((Width + 2) / scale, (layout.Height + 2) / scale, Dark);
        Row(layout.Frames[0], 0)[^1] = 0xFF000000;
        ScrollSidebars.Apply(layout, preview, new ScrollSidebars.Insets(47, 113), default, scale);
        Assert.AreEqual(0xFFAAAAAAu, Row(preview, 0)[^1]); // width 337, last block spans one column.
        Assert.AreEqual(Dark, Row(preview, 4)[47 / scale]);
        Assert.AreEqual(Dark, Row(preview, 4)[(Width - 113) / scale]);
        Assert.AreEqual(White, Row(preview, preview.Height - 1)[^1]);
    }

    private static Layout Example(int left, int right)
    {
        int[] origins = [0, 61, 138, 205];
        var frames = origins.Select(offset =>
        {
            var image = Canvas(Width, Height, White);
            for (var y = 0; y < Height; y++)
            {
                var row = Row(image, y);
                for (var x = left; x < Width - right; x++)
                    row[x] = FeedPixel(y + offset, x);
                if (left > 0)
                {
                    row[..left].Fill(Dark);
                    row[left - 1] = Divider;
                    if (y % 31 < 4)
                        row[8..(left - 7)].Fill(White);
                }
                if (right > 0)
                {
                    row[Width - right] = Divider;
                    if (y % 29 < 3)
                        row[(Width - right + 8)..(Width - 8)].Fill(Dark);
                }
            }
            return image;
        }).ToArray();
        return new Layout(frames, origins, [], new VerticalScrollStitcher.FixedBands[3], [150, 216, 288], 4);
    }

    private static uint FeedPixel(int row, int column) => 0xFF000000 | (uint)((row * 89 + column) & 255);

    private static PixelBuffer Canvas(int width, int height, uint color)
    {
        // Include row padding so that neither detection nor rendering can assume a tightly packed surface.
        var stride = 4 * (width + 2);
        var image = new PixelBuffer(new byte[stride * height], width, height, stride);
        MemoryMarshal.Cast<byte, uint>(image.Pixels.AsSpan()).Fill(color);
        return image;
    }

    private static Span<uint> Row(PixelBuffer image, int y) =>
        MemoryMarshal.Cast<byte, uint>(image.Pixels.AsSpan(y * image.Stride, image.Width * 4));
}
