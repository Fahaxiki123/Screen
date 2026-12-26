namespace Screen.Core;

/// <summary>Pick one cut inside the verified overlap. Never blend or stretch text.</summary>
internal static class ScrollSeamSelector
{
    public static int Select(PixelBuffer previous, PixelBuffer current, int distance, int top, int overlap)
    {
        var middle = top + overlap / 2;
        if (overlap < 8)
            return middle;

        // Avoid the two exposed viewport edges, even if a transient toolbar or
        // a partially rendered row escaped the fixed-header/footer detector.
        var margin = Math.Max(2, overlap / 4);
        var best = middle;
        var bestScore = double.MaxValue;
        var step = Math.Max(1, current.Width / 96);
        for (var row = top + margin; row < top + overlap - margin; row++)
        {
            var a = (row + distance) * previous.Stride;
            var b = row * current.Stride;
            long difference = 0;
            long texture = 0;
            for (int x = 0; x < current.Width; x += step)
            {
                var p = a + 4 * x;
                var q = b + 4 * x;
                for (var channel = 0; channel < 3; channel++)
                {
                    var before = previous.Pixels[p - previous.Stride + channel];
                    var after = current.Pixels[q + channel];
                    difference += Math.Abs(before - current.Pixels[q - current.Stride + channel])
                        + Math.Abs(previous.Pixels[p + channel] - after);
                    texture += Math.Abs(before - after);
                }
            }
            // Prioritize matching pixels, then a quiet gap between lines. Break
            // ties near the middle so that each viewport contributes its interior.
            var score = 4 * difference + texture + Math.Abs(row - middle) * 0.25;
            if (score < bestScore)
            {
                bestScore = score;
                best = row;
            }
        }
        return best;
    }
}
