using System.Numerics;

namespace Screen.Core;

/// <summary>
/// Locate a common vertical translation from text strokes and other horizontal edges.
/// Stationary features and flat backgrounds neither vote nor increase confidence.
/// </summary>
internal static class ScrollMotionMatcher
{
    private const int GroupWidth = 8;
    private const int MinimumOverlap = 18;
    private const int CandidateCount = 16;

    private readonly record struct Edge(uint Key, ushort Signs, ushort Changed);
    private readonly record struct Candidate(int Distance, double Score, double Agreement);
    internal readonly record struct Match(int Distance, double Error);

    internal static Match Find(
        byte[] before, byte[] after, int width, int height, int header, int footer, CancellationToken token)
    {
        var rows = height - header - footer;
        if (rows <= MinimumOverlap)
            return default;

        // Each code describes eight adjacent columns at a single row boundary.
        // Store relative contrast so a light hover tint doesn't change the displacement.
        var groups = (width + GroupWidth - 1) / GroupWidth;
        var oldEdges = new Edge[groups * rows];
        var newEdges = new Edge[groups * rows];
        var votes = new int[rows * 2];
        var heads = new Dictionary<uint, int>(rows);
        var links = new int[rows];
        for (var group = 0; group < groups; group++)
        {
            token.ThrowIfCancellationRequested();
            heads.Clear();
            int x = group * GroupWidth, count = Math.Min(GroupWidth, width - x);
            int start = group * rows;
            for (var y = 1; y < rows; y++)
            {
                int offset = (header + y) * width + x;
                uint a = 0, b = 0, oldSigns = 0, newSigns = 0, changed = 0;
                for (var i = 0; i < count; i++)
                {
                    var p = offset + i;
                    int da = before[p] - before[p - width], db = after[p] - after[p - width];
                    if (Math.Abs(da) >= 3)
                    {
                        a |= Code(da) << (i * 4);
                        oldSigns |= 1u << (da > 0 ? i : i + 8);
                    }
                    if (Math.Abs(db) >= 3)
                    {
                        b |= Code(db) << (i * 4);
                        newSigns |= 1u << (db > 0 ? i : i + 8);
                    }
                    if (Math.Abs(da - db) >= 3)
                        changed |= 0x101u << i;
                }
                oldEdges[start + y] = new Edge(a, (ushort)oldSigns, (ushort)changed);
                newEdges[start + y] = new Edge(b, (ushort)newSigns, (ushort)changed);
                if (a == 0)
                    continue;
                heads.TryGetValue(a, out links[y]);
                heads[a] = y;
            }

            // A short chain bounds the cost of repeated dividers and list icons.
            // The same lookup collects upward and downward hypotheses at pixel resolution.
            for (var y = 1; y < rows; y++)
            {
                var edge = newEdges[start + y];
                if (edge.Key == 0 || !heads.TryGetValue(edge.Key, out var oldY))
                    continue;
                for (var n = 0; oldY != 0 && n < 12; n++, oldY = links[oldY])
                {
                    var distance = oldY - y;
                    if (distance == 0 || Math.Abs(distance) > rows - MinimumOverlap)
                        continue;
                    var active = edge.Signs & (edge.Changed | oldEdges[start + oldY].Changed);
                    if (active != 0)
                        votes[rows + distance] += BitOperations.PopCount((uint)active);
                }
            }
        }

        Candidate best = default, next = default;
        for (var attempt = 0; attempt < CandidateCount; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var slot = 0;
            for (var i = 1; i < votes.Length; i++)
                if (votes[i] > votes[slot])
                    slot = i;
            if (votes[slot] == 0)
                break;
            votes[slot] = 0;
            var candidate = Validate(oldEdges, newEdges, groups, rows, slot - rows);
            if (candidate.Score > best.Score)
            {
                next = best;
                best = candidate;
            }
            else if (candidate.Score > next.Score)
                next = candidate;
        }
        // Perfect periodic matches at unequal distances are still ambiguous. Never append a
        // second copy of a repeated card merely because one candidate covers more whitespace.
        if (best.Score <= 0 || next.Score >= best.Score * 0.90)
            return default;
        return new Match(best.Distance, 100 * (1 - best.Agreement));
    }

    private static uint Code(int gradient) =>
        (gradient < 0 ? 8u : 0u) | (uint)BitOperations.Log2((uint)Math.Abs(gradient));

    private static Candidate Validate(Edge[] before, Edge[] after, int groups, int rows, int distance)
    {
        int overlap = rows - Math.Abs(distance);
        int support = 0, exact = 0, missed = 0;
        int first = rows, last = 0;
        int leftOutliers = 0, rightOutliers = 0, supportedGroups = 0;
        for (var group = 0; group < groups; group++)
        {
            var initialSupport = support;
            var initialMisses = missed;
            var a = group * rows + Math.Max(0, distance);
            var b = a - distance;
            for (var top = 1; top < overlap; top += 16)
            {
                int good = 0, oldCount = 0, newCount = 0, precise = 0;
                int bottom = Math.Min(overlap, top + 16);
                for (var y = top; y < bottom; y++)
                {
                    var left = before[a + y];
                    var right = after[b + y];
                    var moving = left.Changed | right.Changed;
                    if (moving == 0)
                        continue;
                    var oldMask = (uint)(left.Signs & moving);
                    var newMask = (uint)(right.Signs & moving);
                    oldCount += BitOperations.PopCount(oldMask);
                    newCount += BitOperations.PopCount(newMask);
                    var shared = BitOperations.PopCount(oldMask & newMask);
                    if (shared == 0)
                        continue;
                    good += shared;
                    if (left.Key == right.Key)
                        precise += shared;
                    first = Math.Min(first, y);
                    last = Math.Max(last, y);
                }
                // A newly loaded image can have more edges than all surrounding text
                // combined. Limit its penalty locally without allowing blank tiles to vote.
                support += Math.Min(40, good);
                exact += Math.Min(40, precise);
                missed += Math.Min(oldCount == 0 || newCount == 0 ? 8 : 40, Math.Max(oldCount, newCount) - good);
            }
            // A sidebar may scroll by a different distance before it becomes sticky.
            // Ignore disagreements outside a well-supported moving span, never holes inside it.
            var mass = support - initialSupport;
            var misses = missed - initialMisses;
            if (mass >= 8 && mass >= misses * 2)
            {
                supportedGroups++;
                rightOutliers = 0;
            }
            else if (misses > 2 * mass)
            {
                if (supportedGroups == 0)
                    leftOutliers += misses;
                else
                    rightOutliers += misses;
            }
        }
        if (supportedGroups >= Math.Max(2, groups / 4))
            missed -= leftOutliers + rightOutliers;
        if (support < 8 || last <= first || (last - first < 4 && support < 32))
            return default;
        var agreement = support / (double)(support + missed);
        var precision = exact / (double)support;
        // Small remnants need particularly strong corroboration. For ordinary overlaps
        // require both a matching edge field and some matching contrast fingerprints.
        if (agreement < (overlap < 48 ? 0.90 : 0.82) || precision < 0.15)
            return default;
        var score = Math.Sqrt(support) * Math.Pow(agreement, 7) * precision * Math.Sqrt(last - first + 16);
        return new Candidate(distance, score, agreement);
    }
}
