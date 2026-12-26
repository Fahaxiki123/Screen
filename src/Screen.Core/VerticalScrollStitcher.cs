namespace Screen.Core;

public sealed class VerticalScrollStitcher : IScrollStitcher
{
    private const int MaximumFixedBand = 600;
    private const int MaximumHeight = 100_000;
    private const long MaximumOutputBytes = 512L * 1024 * 1024;
    private const long MaximumInputBytes = 512L * 1024 * 1024;
    private const long MaximumWorkingBytes = 768L * 1024 * 1024;
    private const double MaximumStationaryError = 18.0;
    private const int OverlayTileSize = 8;
    private const int HorizontalSamples = 96;

    public StitchResult Stitch(IReadOnlyList<PixelBuffer> frames, CancellationToken cancellationToken = default)
    {
        if (frames.Count == 0)
        {
            throw new ArgumentException("At least one frame is required.", nameof(frames));
        }

        var width = frames[0].Width;
        var height = frames[0].Height;
        if (frames.Any(frame => frame.Width != width || frame.Height != height || frame.Stride < width * 4))
        {
            throw new ArgumentException("All frames must have the same BGRA dimensions.", nameof(frames));
        }

        var session = new Session();
        session.AddFirstFrame(frames[0], cancellationToken);
        string? failureReason = null;
        for (var index = 1; index < frames.Count; index++)
        {
            (_, failureReason) = session.TryAppend(frames[index], cancellationToken);
            if (failureReason is not null)
            {
                break;
            }
        }
        return Compose(session.Snapshot(), cancellationToken, failureReason);
    }

    internal readonly record struct FixedBands(int Header, int Footer);

    internal sealed record Layout(
        PixelBuffer[] Frames, int[] Origins, StitchSeam[] Seams, FixedBands[] Bands, int[] Cuts, int AcceptedCount)
    {
        public int Width => Frames[0].Width;
        public int FrameHeight => Frames[0].Height;
        public int Height => checked(Origins[^1] + FrameHeight);
        public int FirstHeader => Bands.Length == 0 ? 0 : Bands[0].Header;
        public int LastFooter => Bands.Length == 0 ? 0 : Bands[^1].Footer;
        public int OutputStart(int index) => index == 0 ? 0 : Cuts[index - 1];
        public int OutputEnd(int index) => index == Cuts.Length ? Height : Cuts[index];

        // Each join trims its incoming header and outgoing footer. Applying a
        // later, larger header to already placed viewports can leave uncovered rows.
        public int ContentTop(int index) => index == 0
            ? 0
            : Math.Max(Bands[index - 1].Header, FirstHeader - Origins[index]);

        public int ContentBottom(int index) => index == Frames.Length - 1
            ? FrameHeight
            : FrameHeight - Bands[index].Footer;
    }

    /// <summary>Matches each new viewport once. One writer admits frames while preview can take snapshots.</summary>
    internal sealed class Session(bool compact = false)
    {
        private readonly object _gate = new();
        private readonly List<PixelBuffer> _frames = [];
        private readonly List<int> _origins = [];
        private readonly List<StitchSeam> _seams = [];
        private readonly List<FixedBands> _bands = [];
        private readonly List<int> _cuts = [];
        private int _acceptedCount;
        private byte[]? _previousSamples;
        private long _inputBytes;

        public int Count
        {
            get { lock (_gate) return _acceptedCount; }
        }

        public PixelBuffer? LastFrame
        {
            get { lock (_gate) return _frames.Count == 0 ? null : _frames[^1]; }
        }

        public Layout Snapshot()
        {
            lock (_gate)
            {
                return new Layout(_frames.ToArray(), _origins.ToArray(), _seams.ToArray(), _bands.ToArray(),
                    _cuts.ToArray(), _acceptedCount);
            }
        }

        public (bool Added, string? FailureReason) TryAppend(PixelBuffer current, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var height = current.Height;
            var width = current.Width;
            var nextInputBytes = checked(_inputBytes + (long)current.Stride * height);
            if (_frames.Count == 0)
            {
                if (nextInputBytes > MaximumInputBytes)
                {
                    return (false, "The long screenshot input-frame memory limit was reached.");
                }
                if (ExceedsOutputLimit(width, height, nextInputBytes))
                {
                    return (false, "The long screenshot memory limit was reached.");
                }
                AddFirstFrame(current, cancellationToken);
                return (true, null);
            }

            var previous = _frames[^1];
            var index = _frames.Count;
            if (width != previous.Width || height != previous.Height || current.Stride < width * 4)
            {
                throw new ArgumentException("All frames must have the same BGRA dimensions.", nameof(current));
            }
            var currentSamples = SampleRows(current);
            var previousSamples = _previousSamples!;
            var sampleWidth = Math.Min(width, HorizontalSamples);
            var (stationaryError, hasStationaryAgreement, localAnimation) = CompareStationary(previousSamples, currentSamples, sampleWidth);
            if (localAnimation)
                return (false, null);
            if (stationaryError == 0)
            {
                return HasVerticalDetail(previousSamples, sampleWidth)
                    ? (false, null)
                    : (false, $"Frame {index + 1} could not be joined reliably (too little vertical detail).");
            }

            var fixedHeader = DetectFixedBand(previous, current, fromTop: true);
            var fixedFooter = DetectFixedBand(previous, current, fromTop: false);
            if (fixedHeader + fixedFooter > height / 2)
            {
                fixedHeader = 0;
                fixedFooter = 0;
            }

            var match = ScrollMotionMatcher.Find(previousSamples, currentSamples, sampleWidth,
                height, fixedHeader, fixedFooter, cancellationToken);
            if (match.Distance == 0 && !hasStationaryAgreement && width > sampleWidth)
            {
                // If few strokes remain in the overlap, the normal grid can miss the thin
                // corners of an image frame. Capture bright/dark extrema only on failure.
                var detail = HorizontalSamples * 2;
                match = ScrollMotionMatcher.Find(SampleExtrema(previous, cancellationToken), SampleExtrema(current, cancellationToken),
                    detail, height, fixedHeader, fixedFooter, cancellationToken);
            }
            var replaceTail = false;
            if (compact && index >= 2 && match.Distance == 0 && !hasStationaryAgreement)
            {
                // A transient repaint in the newest viewport can spoil both its outgoing
                // edge and the proposed seam. Realign directly to the preceding anchor
                // only when that pair has a strong match beyond our verified end.
                var anchor = _frames[^2];
                var priorStep = _origins[^1] - _origins[^2];
                var header = Math.Max(_bands[^1].Header, fixedHeader);
                var footer = Math.Max(_bands[^1].Footer, fixedFooter);
                var body = height - header - footer;
                if (priorStep < body / 2)
                {
                    var retry = ScrollMotionMatcher.Find(SampleRows(anchor), currentSamples, sampleWidth,
                        height, header, footer, cancellationToken);
                    if (retry.Distance > priorStep && retry.Distance <= body * 2 / 3 && retry.Error <= 3)
                    {
                        match = retry with { Distance = retry.Distance - priorStep };
                        fixedHeader = header;
                        fixedFooter = footer;
                        replaceTail = true;
                    }
                }
            }
            if (match.Distance == 0)
            {
                // A blinking cursor or hover repaint has no shared moving edges. A changed
                // page without a verified overlap must stay out of the output.
                return hasStationaryAgreement && stationaryError <= MaximumStationaryError
                    ? (false, null)
                    : (false, $"Frame {index + 1} could not be joined reliably (insufficient moving detail).");
            }
            if (match.Distance < 0)
            {
                return (false, $"Frame {index + 1} moved upward; scroll capture only accepts downward movement.");
            }
            var scrollDistance = match.Distance;
            var origin = checked(_origins[^1] + scrollDistance);
            // A smooth wheel gesture can produce dozens of nearby viewports. Validate
            // each step against its immediate predecessor, but replace the tail while
            // the incoming viewport still substantially overlaps the preceding anchor.
            // Never mutate a published frame: previews may still be reading it.
            if (compact && index >= 2)
            {
                var header = Math.Max(_bands[^1].Header, fixedHeader);
                var footer = Math.Max(_bands[^1].Footer, fixedFooter);
                var combined = origin - _origins[^2];
                if (replaceTail || combined <= (height - header - footer) * 2 / 5)
                {
                    replaceTail = true;
                    nextInputBytes -= (long)previous.Stride * height;
                    fixedHeader = header;
                    fixedFooter = footer;
                    index--;
                }
            }
            if (nextInputBytes > MaximumInputBytes)
            {
                return (false, "The long screenshot input-frame memory limit was reached.");
            }

            var outputHeight = checked(origin + height);
            if (ExceedsOutputLimit(width, outputHeight, nextInputBytes))
            {
                return (false, "The long screenshot memory limit was reached.");
            }

            var delta = origin - _origins[index - 1];
            var overlap = height - fixedHeader - fixedFooter - delta;
            var cut = origin + ScrollSeamSelector.Select(_frames[index - 1], current, delta, fixedHeader, overlap);
            if (index > 1)
            {
                cut = Math.Max(cut, _cuts[index - 2]);
            }
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (replaceTail)
                {
                    _frames.RemoveAt(index);
                    _origins.RemoveAt(index);
                    _bands.RemoveAt(index - 1);
                    _seams.RemoveAt(index - 1);
                    _cuts.RemoveAt(index - 1);
                }
                _frames.Add(current);
                _origins.Add(origin);
                _seams.Add(new StitchSeam(_acceptedCount, fixedHeader, overlap, match.Error, origin));
                _acceptedCount++;
                _bands.Add(new FixedBands(fixedHeader, fixedFooter));
                _cuts.Add(cut);
                _inputBytes = nextInputBytes;
                _previousSamples = currentSamples;
            }
            return (true, null);
        }

        internal void AddFirstFrame(PixelBuffer frame, CancellationToken cancellationToken)
        {
            var samples = SampleRows(frame);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _frames.Add(frame);
                _origins.Add(0);
                _acceptedCount = 1;
                _inputBytes = checked((long)frame.Stride * frame.Height);
                _previousSamples = samples;
            }
        }

        private static bool ExceedsOutputLimit(int width, int height, long inputBytes)
        {
            var outputBytes = checked((long)width * height * 4);
            return height > MaximumHeight || outputBytes > MaximumOutputBytes || inputBytes + outputBytes > MaximumWorkingBytes;
        }
    }

    internal static StitchResult Compose(Layout layout, CancellationToken cancellationToken, string? failureReason = null)
    {
        if (layout.Frames.Length == 0)
        {
            throw new ArgumentException("At least one frame is required.", nameof(layout));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var sidebars = ScrollSidebars.Detect(layout, cancellationToken);
        var overlays = layout.Frames.Length < 2
            ? Array.Empty<PixelRect>()
            : DetectStableOverlays(layout, sidebars, cancellationToken);
        var image = BuildResult(layout, overlays, cancellationToken);
        ScrollSidebars.Apply(layout, image, sidebars, cancellationToken);
        return new StitchResult(image, layout.Seams, failureReason is null, failureReason);
    }

    private static PixelBuffer BuildResult(
        Layout layout,
        IReadOnlyList<PixelRect> overlays,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frames = layout.Frames;
        var origins = layout.Origins;
        var width = layout.Width;
        var frameHeight = layout.FrameHeight;
        var height = layout.Height;
        var stride = checked(width * 4);
        var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        // Each output row belongs to exactly one viewport. Restore small floating
        // widgets from another frame only where the covered pixels are available.
        for (var frameIndex = 0; frameIndex < frames.Length; frameIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = frames[frameIndex];
            for (var row = layout.OutputStart(frameIndex); row < layout.OutputEnd(frameIndex); row++)
            {
                var y = row - origins[frameIndex];
                var targetRow = row * stride;
                CopySpan(frame.Pixels, y * frame.Stride, pixels, targetRow, 0, width);
                if (overlays.Count == 0 || (frameIndex == 0 && y < layout.FirstHeader)
                    || (frameIndex == frames.Length - 1 && y >= frameHeight - layout.LastFooter))
                {
                    continue;
                }
                foreach (var rect in overlays)
                {
                    if (y < rect.Y || y >= rect.Bottom)
                        continue;
                    var alternate = AlternateFrame(rect, row, frameIndex, layout, overlays);
                    if (alternate >= 0)
                    {
                        var other = frames[alternate];
                        CopySpan(other.Pixels, (row - origins[alternate]) * other.Stride, pixels, targetRow, rect.X, rect.Right);
                    }
                }
            }
        }

        foreach (var overlay in overlays)
        {
            var useFirstFrame = overlay.Y + overlay.Height / 2 < frameHeight / 3;
            var sourceIndex = useFirstFrame ? 0 : frames.Length - 1;
            var top = useFirstFrame ? layout.FirstHeader : layout.ContentTop(sourceIndex);
            var bottom = useFirstFrame ? layout.ContentBottom(sourceIndex) : frameHeight - layout.LastFooter;
            var edgeBody = new PixelRect(0, top, width, bottom - top);
            CopyRectangle(frames[sourceIndex], overlay.Intersect(edgeBody), pixels, stride, origins[sourceIndex]);
        }

        return new PixelBuffer(pixels, width, height, stride);
    }

    private static int AlternateFrame(
        PixelRect rectangle,
        int outputY,
        int excludedFrame,
        Layout layout,
        IReadOnlyList<PixelRect> overlays)
    {
        for (var index = 0; index < layout.Frames.Length; index++)
        {
            if (index == excludedFrame)
            {
                continue;
            }
            var sourceY = outputY - layout.Origins[index];
            if (sourceY < layout.ContentTop(index) || sourceY >= layout.ContentBottom(index))
            {
                continue;
            }
            var coveredByAnotherOverlay = overlays.Any(overlay =>
                sourceY >= overlay.Y && sourceY < overlay.Bottom
                && rectangle.X < overlay.Right && rectangle.Right > overlay.X);
            if (!coveredByAnotherOverlay)
            {
                return index;
            }
        }
        return -1;
    }

    private static void CopySpan(byte[] source, int sourceRow, byte[] target, int targetRow, int startX, int endX)
    {
        if (endX <= startX)
        {
            return;
        }
        source.AsSpan(sourceRow + startX * 4, (endX - startX) * 4)
            .CopyTo(target.AsSpan(targetRow + startX * 4, (endX - startX) * 4));
    }

    private static void CopyRectangle(PixelBuffer source, PixelRect rectangle, byte[] target, int targetStride, int originY)
    {
        var clipped = rectangle.Intersect(new PixelRect(0, 0, source.Width, source.Height));
        if (clipped.IsEmpty)
        {
            return;
        }
        var rowBytes = clipped.Width * 4;
        for (var row = 0; row < clipped.Height; row++)
        {
            source.Pixels.AsSpan((clipped.Y + row) * source.Stride + clipped.X * 4, rowBytes)
                .CopyTo(target.AsSpan((originY + clipped.Y + row) * targetStride + clipped.X * 4, rowBytes));
        }
    }

    private static int DetectFixedBand(PixelBuffer previous, PixelBuffer current, bool fromTop)
    {
        var limit = Math.Min(Math.Min(previous.Height, current.Height) / 3, MaximumFixedBand);
        var matchingRows = 0;
        for (var offset = 0; offset < limit; offset++)
        {
            var row = fromTop ? offset : previous.Height - 1 - offset;
            if (CompareRows(previous, row, current, row) > 5.0)
            {
                break;
            }
            matchingRows = offset + 1;
        }
        if (matchingRows < 16)
        {
            return 0;
        }

        matchingRows = Math.Min(matchingRows, previous.Height - 1);
        var boundary = fromTop ? matchingRows : previous.Height - matchingRows;
        var inside = fromTop ? Math.Max(0, boundary - 1) : Math.Min(previous.Height - 1, boundary);
        var outside = fromTop ? Math.Min(previous.Height - 1, boundary) : Math.Max(0, boundary - 1);
        // A text line may begin beside the band in only one viewport. Looking
        // only at the first frame mistakes its blank margin for a missing edge
        // and includes the entire fixed toolbar in the scrolling comparison.
        return Math.Max(CompareRows(previous, inside, previous, outside),
                CompareRows(current, inside, current, outside)) >= 2.0
            ? matchingRows
            : 0;
    }

    private static (double Error, bool HasAgreement, bool LocalAnimation) CompareStationary(
        byte[] previous, byte[] current, int width)
    {
        long difference = 0;
        var changedSamples = 0;
        int first = previous.Length, last = 0, left = width, right = 0;
        for (var index = 0; index < previous.Length; index++)
        {
            var delta = Math.Abs(previous[index] - current[index]);
            difference += delta;
            if (delta > 2)
            {
                changedSamples++;
                first = Math.Min(first, index);
                last = index;
                if (right - left < width / 5)
                {
                    int x = index % width;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
            }
        }

        // A moving badge can change a small part of an otherwise stationary
        // viewport. A low average alone could also hide a whole new pale page.
        var local = last / width - first / width <= previous.Length / width / 3;
        var smallPatch = changedSamples > 0 && right - left < width / 5
            && last / width - first / width < previous.Length / width / 5;
        return (difference / (double)previous.Length, local && changedSamples <= previous.Length / 8, smallPatch);
    }

    private static bool HasVerticalDetail(byte[] samples, int width)
    {
        var firstRow = samples.AsSpan(0, width);
        for (var offset = width; offset < samples.Length; offset += width)
        {
            if (!firstRow.SequenceEqual(samples.AsSpan(offset, width)))
            {
                return true;
            }
        }
        return false;
    }

    private static byte[] SampleRows(PixelBuffer frame)
    {
        var sampleWidth = Math.Min(frame.Width, HorizontalSamples);
        var samples = new byte[checked(sampleWidth * frame.Height)];
        for (var y = 0; y < frame.Height; y++)
        {
            for (var column = 0; column < sampleWidth; column++)
            {
                var start = column * frame.Width / sampleWidth;
                var end = (column + 1) * frame.Width / sampleWidth;
                // Vary the position within each column without depending on
                // the row, so thin vertical strokes cannot all fall between
                // regularly spaced samples and shifted rows remain comparable.
                var x = start + (column * 13 + 7) % (end - start);
                var offset = y * frame.Stride + x * 4;
                samples[y * sampleWidth + column] = (byte)((frame.Pixels[offset] * 29
                    + frame.Pixels[offset + 1] * 150 + frame.Pixels[offset + 2] * 77) >> 8);
            }
        }
        return samples;
    }

    private static byte[] SampleExtrema(PixelBuffer frame, CancellationToken token)
    {
        var samples = new byte[checked(HorizontalSamples * 2 * frame.Height)];
        for (var y = 0; y < frame.Height; y++)
        {
            if ((y & 63) == 0)
                token.ThrowIfCancellationRequested();
            var row = frame.Pixels.AsSpan(frame.Stride * y, frame.Width * 4);
            int p = 0;
            for (var group = 0; group < HorizontalSamples; group++)
            {
                int min = 255, max = 0;
                var end = (group + 1) * frame.Width / HorizontalSamples * 4;
                for (; p < end; p += 4)
                {
                    var value = (row[p] * 29 + row[p + 1] * 150 + row[p + 2] * 77) >> 8;
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }
                var index = (y * HorizontalSamples + group) * 2;
                samples[index] = (byte)min;
                samples[index + 1] = (byte)max;
            }
        }
        return samples;
    }

    private static double CompareRows(PixelBuffer first, int firstRow, PixelBuffer second, int secondRow)
    {
        const int horizontalSamples = 96;
        var step = Math.Max(1, first.Width / horizontalSamples);
        long sum = 0;
        var count = 0;
        var aRow = firstRow * first.Stride;
        var bRow = secondRow * second.Stride;
        for (var x = 0; x < first.Width; x += step)
        {
            var a = aRow + x * 4;
            var b = bRow + x * 4;
            var grayA = (first.Pixels[a] * 29 + first.Pixels[a + 1] * 150 + first.Pixels[a + 2] * 77) >> 8;
            var grayB = (second.Pixels[b] * 29 + second.Pixels[b + 1] * 150 + second.Pixels[b + 2] * 77) >> 8;
            sum += Math.Abs(grayA - grayB);
            count++;
        }
        return sum / (double)Math.Max(1, count);
    }

    private static PixelRect[] DetectStableOverlays(
        Layout layout,
        ScrollSidebars.Insets sidebars,
        CancellationToken cancellationToken)
    {
        var frames = layout.Frames;
        var origins = layout.Origins;
        var width = layout.Width;
        var height = layout.FrameHeight;
        var fixedHeader = layout.Bands.Min(band => band.Header);
        var fixedFooter = layout.Bands.Min(band => band.Footer);
        var columns = (width + OverlayTileSize - 1) / OverlayTileSize;
        var rows = (height + OverlayTileSize - 1) / OverlayTileSize;
        var seeds = new bool[columns, rows];

        for (var tileY = 0; tileY < rows; tileY++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var y = tileY * OverlayTileSize;
            if (y < fixedHeader || y >= height - fixedFooter)
            {
                continue;
            }
            for (var tileX = 0; tileX < columns; tileX++)
            {
                var x = tileX * OverlayTileSize;
                var tileWidth = Math.Min(OverlayTileSize, width - x);
                if (x < sidebars.Left || x + tileWidth > width - sidebars.Right)
                {
                    continue;
                }
                var tileHeight = Math.Min(OverlayTileSize, height - y);
                double sameError = 0;
                double movedError = 0;
                var comparisons = 0;
                for (var index = 1; index < frames.Length; index++)
                {
                    var delta = origins[index] - origins[index - 1];
                    var band = layout.Bands[index - 1];
                    if (y < band.Header || y + delta + tileHeight > height - band.Footer)
                    {
                        continue;
                    }
                    sameError += CompareTile(frames[index - 1], x, y, frames[index], x, y, tileWidth, tileHeight);
                    movedError += CompareTile(frames[index - 1], x, y + delta, frames[index], x, y, tileWidth, tileHeight);
                    comparisons++;
                }
                if (comparisons == 0)
                {
                    continue;
                }
                sameError /= comparisons;
                movedError /= comparisons;
                var texture = TileTexture(frames[0], x, y, tileWidth, tileHeight);
                seeds[tileX, tileY] = sameError <= 2.5
                    && movedError >= Math.Max(7.0, sameError + 4.0)
                    && texture >= 2.0;
            }
        }

        var expanded = Dilate(seeds, columns, rows, radius: 1);
        return FindOverlayRectangles(seeds, expanded, columns, rows, width, height, fixedHeader, fixedFooter);
    }

    private static double CompareTile(
        PixelBuffer first, int firstX, int firstY,
        PixelBuffer second, int secondX, int secondY,
        int width, int height)
    {
        long difference = 0;
        var count = 0;
        var step = Math.Max(1, Math.Min(width, height) / 4);
        for (var y = 0; y < height; y += step)
        {
            for (var x = 0; x < width; x += step)
            {
                var a = (firstY + y) * first.Stride + (firstX + x) * 4;
                var b = (secondY + y) * second.Stride + (secondX + x) * 4;
                difference += Math.Abs(first.Pixels[a] - second.Pixels[b]);
                difference += Math.Abs(first.Pixels[a + 1] - second.Pixels[b + 1]);
                difference += Math.Abs(first.Pixels[a + 2] - second.Pixels[b + 2]);
                count += 3;
            }
        }
        return difference / (double)Math.Max(1, count);
    }

    private static double TileTexture(PixelBuffer frame, int x, int y, int width, int height)
    {
        var minimum = 255;
        var maximum = 0;
        for (var row = 0; row < height; row += 2)
        {
            for (var column = 0; column < width; column += 2)
            {
                var offset = (y + row) * frame.Stride + (x + column) * 4;
                var gray = (frame.Pixels[offset] * 29 + frame.Pixels[offset + 1] * 150 + frame.Pixels[offset + 2] * 77) >> 8;
                minimum = Math.Min(minimum, gray);
                maximum = Math.Max(maximum, gray);
            }
        }
        return maximum - minimum;
    }

    private static bool[,] Dilate(bool[,] source, int columns, int rows, int radius)
    {
        var result = new bool[columns, rows];
        for (var x = 0; x < columns; x++)
        {
            for (var y = 0; y < rows; y++)
            {
                if (!source[x, y])
                {
                    continue;
                }
                for (var dx = -radius; dx <= radius; dx++)
                {
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        var targetX = x + dx;
                        var targetY = y + dy;
                        if (targetX >= 0 && targetX < columns && targetY >= 0 && targetY < rows)
                        {
                            result[targetX, targetY] = true;
                        }
                    }
                }
            }
        }
        return result;
    }

    private static PixelRect[] FindOverlayRectangles(
        bool[,] seeds,
        bool[,] expanded,
        int columns,
        int rows,
        int width,
        int height,
        int fixedHeader,
        int fixedFooter)
    {
        var visited = new bool[columns, rows];
        var rectangles = new List<PixelRect>();
        var directions = new[] { (-1, 0), (1, 0), (0, -1), (0, 1) };
        for (var startX = 0; startX < columns; startX++)
        {
            for (var startY = 0; startY < rows; startY++)
            {
                if (!expanded[startX, startY] || visited[startX, startY])
                {
                    continue;
                }
                var queue = new Queue<(int X, int Y)>();
                queue.Enqueue((startX, startY));
                visited[startX, startY] = true;
                var minX = startX;
                var maxX = startX;
                var minY = startY;
                var maxY = startY;
                var seedCount = 0;
                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    seedCount += seeds[current.X, current.Y] ? 1 : 0;
                    minX = Math.Min(minX, current.X);
                    maxX = Math.Max(maxX, current.X);
                    minY = Math.Min(minY, current.Y);
                    maxY = Math.Max(maxY, current.Y);
                    foreach (var (dx, dy) in directions)
                    {
                        var nextX = current.X + dx;
                        var nextY = current.Y + dy;
                        if (nextX >= 0 && nextX < columns && nextY >= 0 && nextY < rows
                            && expanded[nextX, nextY] && !visited[nextX, nextY])
                        {
                            visited[nextX, nextY] = true;
                            queue.Enqueue((nextX, nextY));
                        }
                    }
                }
                if (seedCount < 2)
                {
                    continue;
                }
                var x = Math.Max(0, minX * OverlayTileSize - OverlayTileSize);
                var y = Math.Max(fixedHeader, minY * OverlayTileSize - OverlayTileSize);
                var right = Math.Min(width, (maxX + 1) * OverlayTileSize + OverlayTileSize);
                var bottom = Math.Min(height - fixedFooter, (maxY + 1) * OverlayTileSize + OverlayTileSize);
                var rectangle = new PixelRect(x, y, right - x, bottom - y);
                if (!rectangle.IsEmpty && checked((long)rectangle.Width * rectangle.Height) <= checked((long)width * height / 3))
                {
                    rectangles.Add(rectangle);
                }
            }
        }
        return rectangles.ToArray();
    }
}
