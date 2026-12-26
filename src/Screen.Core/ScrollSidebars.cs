using System.Numerics;
using System.Runtime.InteropServices;
using Layout = Screen.Core.VerticalScrollStitcher.Layout;

namespace Screen.Core;

/// <summary>Find stationary panes beside a vertical scroller, independent of the page's layout.</summary>
internal static class ScrollSidebars
{
    internal readonly record struct Insets(int Left, int Right)
    {
        public bool IsEmpty => Left == 0 && Right == 0;
    }

    private struct Evidence
    {
        public uint FixedRows;
        public int MovingEdges;
        public int Changed;
    }

    private struct Column
    {
        public uint FixedRows;
        public int MovingPairs;
        public int FixedPairs;
        public int FixedTail;
        public int ChangedPairs;

        public readonly bool IsMoving => MovingPairs > 0 && FixedTail < 2;
        public readonly bool HasChanges => IsMoving || ChangedPairs > FixedPairs && FixedTail < 2;
    }

    public static Insets Detect(Layout layout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var width = layout.Width;
        var pairs = layout.Frames.Length - 1;
        if (pairs < 1 || width < 40 || layout.FrameHeight < 48)
            return default;

        // Every column participates, including 1px rules. Bound the cost of repeated
        // preview updates by sampling a few pairs across the sequence, including its tail.
        var columns = new Column[width];
        var evidence = new Evidence[width];
        var samples = Math.Min(pairs, 6);
        for (var sample = 0; sample < samples; sample++)
        {
            var index = samples == 1 ? 0 : sample * (pairs - 1) / (samples - 1);
            var band = layout.Bands[index];
            var top = band.Header;
            var bottom = layout.FrameHeight - band.Footer;
            var delta = layout.Origins[index + 1] - layout.Origins[index];
            if (delta <= 0 || bottom - top <= delta)
                continue;

            Array.Clear(evidence);
            var first = layout.Frames[index];
            var next = layout.Frames[index + 1];
            var stride = Math.Max(1, (bottom - top) / 192);
            var gap = Math.Max(1, stride / 2);
            for (var start = top; start + gap < bottom; start += stride)
            {
                if (((start - top) / stride & 31) == 0)
                    token.ThrowIfCancellationRequested();
                // Jitter within the row group so a regular grid cannot consistently miss thin text.
                var y = Math.Min(bottom - gap - 1, start + ((start - top) / stride * 17 + sample * 7) % stride);
                var a = Row(first, y);
                var originalBelow = Row(first, y + gap);
                var b = Row(next, y);
                var below = Row(next, y + gap);
                var inOverlap = y + gap + delta < bottom;
                var shifted = inOverlap ? Row(first, y + delta) : default;
                var shiftedBelow = inOverlap ? Row(first, y + delta + gap) : default;
                // At the lower edge verify the inverse displacement. Unchanged text
                // outside the overlap alone is not evidence: regularly spaced rows
                // in a document often share exactly the same prefixes.
                var reverse = !inOverlap && y - delta >= top;
                if (reverse)
                {
                    shifted = Row(next, y - delta);
                    shiftedBelow = Row(next, y + gap - delta);
                }
                uint bit = 1u << ((y - top) * 32 / (bottom - top));
                for (var x = 0; x < width; x++)
                {
                    bool same = Similar(a[x], b[x]);
                    if (!same)
                        evidence[x].Changed++;
                    // White-to-white equality says nothing about a pane. Require a vertical
                    // feature, and compare it both at rest and at the measured scroll offset.
                    if (Similar(b[x], below[x]))
                        continue;
                    if (!inOverlap && !reverse)
                        continue;
                    bool moved = reverse
                        ? Similar(shifted[x], a[x]) && Similar(shiftedBelow[x], originalBelow[x])
                        : Similar(shifted[x], b[x]) && Similar(shiftedBelow[x], below[x]);
                    if (same && !moved && Similar(originalBelow[x], below[x]))
                        evidence[x].FixedRows |= bit;
                    else if (!same && moved)
                        evidence[x].MovingEdges++;
                }
            }

            for (var x = 0; x < width; x++)
            {
                ref var column = ref columns[x];
                var vote = evidence[x];
                var detail = BitOperations.PopCount(vote.FixedRows);
                if (vote.Changed > 1)
                    column.ChangedPairs++;
                if (vote.MovingEdges > 0 && vote.MovingEdges * 2 >= detail)
                {
                    column.MovingPairs++;
                    column.FixedTail = 0;
                }
                else if (detail > 0)
                {
                    column.FixedRows |= vote.FixedRows;
                    column.FixedPairs++;
                    column.FixedTail++;
                }
                else if (vote.Changed > 1)
                {
                    column.FixedTail = 0;
                }
            }
        }

        // Require independent evidence of the moving pane before excluding either edge.
        if (columns.Count(column => column.IsMoving) < 6)
            return default;
        int left = MeasureEdge(layout, columns, fromLeft: true, token);
        int right = MeasureEdge(layout, columns, fromLeft: false, token);
        return width - left - right >= 24 ? new Insets(left, right) : default;
    }

    private static int MeasureEdge(Layout layout, Column[] columns, bool fromLeft, CancellationToken token)
    {
        Column At(int index) => columns[fromLeft ? index : columns.Length - 1 - index];
        int count = 0, support = 0, lastAnchor = -1;
        uint rows = 0;
        while (count < columns.Length)
        {
            var column = At(count);
            // A scrollbar, clock or hover highlight can change inside a pinned pane.
            // Look for a cluster that agrees with the document's actual displacement.
            if (column.IsMoving)
            {
                int moving = 0;
                for (int i = count; i < Math.Min(count + 8, columns.Length); i++)
                    if (At(i).IsMoving)
                        moving++;
                if (moving >= 3)
                    break;
            }
            if (column.FixedRows != 0 && !column.HasChanges)
            {
                support++;
                rows |= column.FixedRows;
                lastAnchor = count;
            }
            count++;
        }
        // Include stable gutters and dividers. A single change may be the moment
        // when a pane reaches the top and stops scrolling.
        for (var i = lastAnchor + 1; i < count; i++)
        {
            if (At(i).IsMoving || At(i).ChangedPairs > 1)
            {
                count = i;
                break;
            }
        }
        // A little floating button, a thin scrollbar, or a blank margin must never
        // erase a strip of the document. Look for detail across both dimensions.
        var span = 32 - BitOperations.LeadingZeroCount(rows) - BitOperations.TrailingZeroCount(rows);
        if (count < 18 || support < Math.Max(8, count / 16)
            || BitOperations.PopCount(rows) < 3 || span < 9)
            return 0;

        // Recheck the boundary at full resolution, including faint 1px rules that
        // can fall between the sampled rows. Ignore alpha differences from capture.
        var edgeLimit = Math.Min(count - 1, lastAnchor + 1);
        for (int i = count - 1; i >= edgeLimit; i--)
        {
            var x = fromLeft ? i : columns.Length - 1 - i;
            if (HasFineDetail(layout, x, token))
                count = i;
        }
        return count;
    }

    private static bool HasFineDetail(Layout layout, int x, CancellationToken token)
    {
        int changedPairs = 0;
        var samples = Math.Min(24, layout.Bands.Length);
        for (var sample = 0; sample < samples; sample++)
        {
            token.ThrowIfCancellationRequested();
            int i = samples == 1 ? 0 : sample * (layout.Bands.Length - 1) / (samples - 1);
            var band = layout.Bands[i];
            int top = band.Header, bottom = layout.FrameHeight - band.Footer;
            int changes = 0;
            for (var y = top; y < bottom; y++)
            {
                if (((Row(layout.Frames[i], y)[x] ^ Row(layout.Frames[i + 1], y)[x]) & 0xFFFFFF) != 0)
                    changes++;
            }
            if (changes > 0 && (++changedPairs >= 2 || changes * 4 <= bottom - top || layout.Bands.Length == 1))
                return true;
        }
        return false;
    }

    private static bool Similar(uint a, uint b) => a == b
        || Math.Abs((int)(a & 255) - (int)(b & 255)) <= 3
        && Math.Abs((int)(a >> 8 & 255) - (int)(b >> 8 & 255)) <= 3
        && Math.Abs((int)(a >> 16 & 255) - (int)(b >> 16 & 255)) <= 3;

    private static ReadOnlySpan<uint> Row(PixelBuffer image, int y) =>
        MemoryMarshal.Cast<byte, uint>(image.Pixels.AsSpan(y * image.Stride, image.Width * 4));

    /// <summary>Restore each side pane once, then extend its background without repeating its contents.</summary>
    public static void Apply(Layout layout, PixelBuffer image, Insets insets, CancellationToken token, int scale = 1)
    {
        token.ThrowIfCancellationRequested();
        if (insets.IsEmpty)
            return;
        // Never overwrite preview blocks containing even one pixel of scrolling content.
        ApplyEdge(layout, image, 0, insets.Left / scale, scale, token);
        ApplyEdge(layout, image, (layout.Width - insets.Right + scale - 1) / scale, image.Width, scale, token);
    }

    private static void ApplyEdge(Layout layout, PixelBuffer image, int left, int right, int scale, CancellationToken token)
    {
        if (right <= left)
            return;
        var first = layout.Frames[0];
        var footer = layout.Bands.Min(b => b.Footer);
        if (footer > 0)
        {
            // The feed alone may have a fixed bottom bar. Only preserve a
            // footer in the sidebar if the divider actually crosses this pane.
            var before = Row(first, first.Height - footer - 1);
            var after = Row(first, first.Height - footer);
            int changed = 0;
            for (int x = left; x < right; x++)
                if (!Similar(before[x * scale], after[x * scale]))
                    changed++;
            if (changed * 2 < right - left)
                footer = 0;
        }
        var firstBottom = first.Height - footer;
        var end = footer == 0 ? image.Height : (layout.Height - footer) / scale;
        var topRows = (firstBottom + scale - 1) / scale;
        var extension = new uint[right - left];
        int commonVotes = 0;
        uint common = Row(first, firstBottom - 1)[left * scale];
        for (var x = left; x < right; x++)
        {
            // Majority color per column preserves thin vertical separators on dark and light themes.
            var sourceX = Math.Min(first.Width - 1, x * scale + scale / 2);
            int votes = 0, count = 0;
            uint color = 0;
            for (var y = layout.FirstHeader; y < firstBottom; y += Math.Max(1, firstBottom / 83))
            {
                var candidate = Row(first, y)[sourceX];
                if (votes == 0)
                    color = candidate;
                votes += color == candidate ? 1 : -1;
                count++;
            }
            // Don't pull noisy columns in photographs or avatars into vertical
            // streaks. Use the pane's common background for inconclusive votes.
            if (votes * 5 >= count)
            {
                extension[x - left] = color;
                if (commonVotes == 0)
                    common = color;
                commonVotes += color == common ? 1 : -1;
            }
        }
        extension.AsSpan().Replace(0u, common);
        for (var y = 0; y < end; y++)
        {
            if ((y & 31) == 0)
                token.ThrowIfCancellationRequested();
            var output = MemoryMarshal.Cast<byte, uint>(image.Pixels.AsSpan(y * image.Stride + left * 4, (right - left) * 4));
            if (y >= topRows)
            {
                extension.CopyTo(output);
            }
            else if (scale == 1)
            {
                Row(first, y)[left..right].CopyTo(output);
            }
            else
            {
                // Match the preview's box filtering, including incomplete edge blocks.
                var bottom = Math.Min(firstBottom, (y + 1) * scale);
                for (var x = left; x < right; x++)
                {
                    int from = x * scale, to = Math.Min(first.Width, from + scale);
                    long b = 0, g = 0, r = 0;
                    for (var line = y * scale; line < bottom; line++)
                    {
                        foreach (var color in Row(first, line)[from..to])
                        {
                            b += color & 255;
                            g += color >> 8 & 255;
                            r += color >> 16 & 255;
                        }
                    }
                    var n = (bottom - y * scale) * (to - from);
                    output[x - left] = 0xFF000000u | (uint)(r / n) << 16 | (uint)(g / n) << 8 | (uint)(b / n);
                }
            }
        }
    }
}
