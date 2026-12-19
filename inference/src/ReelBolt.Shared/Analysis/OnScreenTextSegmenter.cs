namespace ReelBolt.Shared.Analysis;

/// <summary>
/// The measured settings of the text change pass. Each one has a reason; each is held by a synthetic clip in the tests.
/// </summary>
public static class OnScreenTextTuning
{
    /// <summary>The long side of the decoded picture. At this size a 40 px caption line of a 1080p film is still about 13 px tall with strokes of 1 to 3 px.</summary>
    public const int LongSide = 640;

    /// <summary>The rate the coarse pass looks at the film. 4 per second sees text that stays at least 0.5 s and costs a quarter of a frame per frame of film.</summary>
    public const double SampleFps = 4;

    /// <summary>A stroke pixel is this much brighter or darker than both pixels at a small distance on each side: text must stand out from what is behind it (about a fifth of the range).</summary>
    public const int StrokeContrast = 48;

    /// <summary>How far to look for the pixels beside a stroke. 2 sees strokes of 1 to 3 px, 3 sees strokes of 3 to 5 px.</summary>
    public static readonly IReadOnlyList<int> StrokeReach = [2, 3];

    /// <summary>The side of the block the stroke density is counted in. About one letter at the decoded size.</summary>
    public const int BlockPx = 16;

    /// <summary>Under this share of stable stroke pixels a block is plain picture; above the maximum it is a solid pattern or noise, not letters.</summary>
    public const double BlockMinDensity = 0.05;

    public const double BlockMaxDensity = 0.55;

    /// <summary>Fewer blocks than this is a speck, not a word.</summary>
    public const int MinComponentBlocks = 4;

    /// <summary>Blocks that are this many blocks apart on a row still belong together: the gaps between letters and words.</summary>
    public const int CloseBlocks = 2;

    /// <summary>
    /// Two readings of the same place are the same text when this share of the pixels of either is in both. The same text scores
    /// near 0.9 (codec noise moves a few edge pixels); other words in the same place score about 0.2.
    /// </summary>
    public const double SameTextScore = 0.5;

    /// <summary>A text and a track are in the same place when at least this share of the smaller box overlaps.</summary>
    public const double SameBoxOverlap = 0.5;

    /// <summary>At full frame rate a frame shows the text when this share of its reference strokes is found there.</summary>
    public const double PresentScore = 0.7;

    /// <summary>A text must be stable on this many samples to count: a stroke seen on one sample only is not stable.</summary>
    public const int MinSamples = 2;

    public static int StepFrames(double fps) => fps > 0 && double.IsFinite(fps) ? Math.Max(1, (int)Math.Round(fps / SampleFps)) : 1;

    public static double MinSegmentSec(double fps, int step) => 2.0 * step / Math.Max(fps, 1e-9);

    public static (int Width, int Height) DecodedSize(int sourceWidth, int sourceHeight)
    {
        double scale = Math.Min(1.0, LongSide / (double)Math.Max(sourceWidth, sourceHeight));
        return (Math.Max(2, (int)Math.Round(sourceWidth * scale / 2) * 2), Math.Max(2, (int)Math.Round(sourceHeight * scale / 2) * 2));
    }
}

/// <summary>The pixels of a text, in the coordinates of the decoded picture.</summary>
public sealed class TextStrokeSet(int x, int y, int width, int height, bool[] data)
{
    public int X { get; } = x;

    public int Y { get; } = y;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public bool[] Data { get; } = data;
}

/// <summary>A text that stayed in one place with the same words over consecutive samples.</summary>
public sealed record TextTrack(int StartSample, int EndSample, int X, int Y, int Width, int Height, TextStrokeSet FirstStrokes, TextStrokeSet LastStrokes)
{
    public int RepresentativeSample => (StartSample + EndSample) / 2;
}

/// <summary>
/// Finds where text-like content appears, changes and disappears, with no model. It looks for stroke pixels (thin, high contrast
/// against both sides), keeps the ones that stay put between neighbouring samples (text is steady while the picture behind it moves),
/// groups the blocks that are dense in them into texts, and follows each text from sample to sample; a text whose strokes stop
/// matching in the same place is a new segment.
/// </summary>
public sealed class OnScreenTextTracker(int width, int height)
{
    private readonly List<bool[]> _strokes = [];
    private readonly List<OpenTrack> _open = [];
    private readonly List<TextTrack> _done = [];
    private int _finalised;

    private sealed class OpenTrack(int startSample, TextCandidate first)
    {
        public int StartSample { get; } = startSample;

        public int EndSample { get; set; } = startSample;

        public TextCandidate First { get; } = first;

        public TextCandidate Last { get; set; } = first;

        public int X0 { get; set; } = first.X;

        public int Y0 { get; set; } = first.Y;

        public int X1 { get; set; } = first.X + first.Width;

        public int Y1 { get; set; } = first.Y + first.Height;
    }

    private sealed record TextCandidate(int X, int Y, int Width, int Height, TextStrokeSet Strokes);

    public int Samples { get; private set; }

    public void Push(byte[] gray)
    {
        if (gray.Length != width * height)
            throw new ArgumentException("The frame is not the decoded size.", nameof(gray));
        _strokes.Add(OnScreenTextStrokes.Map(gray, width, height, 0, 0, width, height));
        Samples++;
        if (_strokes.Count >= 2)
            Finalise(Samples - 2);
        TrimOld();
    }

    public IReadOnlyList<TextTrack> Finish()
    {
        if (Samples >= 1 && _finalised < Samples)
            Finalise(Samples - 1);
        foreach (OpenTrack open in _open.ToList())
            Close(open);
        _open.Clear();
        return _done.OrderBy(t => t.StartSample).ThenBy(t => t.Y).ThenBy(t => t.X).ToList();
    }

    private void TrimOld()
    {
        int keepFrom = Samples - 3;
        for (int i = 0; i < keepFrom; i++)
            _strokes[i] = [];
    }

    private void Finalise(int sample)
    {
        bool[] current = _strokes[sample];
        bool[]? previous = sample > 0 ? _strokes[sample - 1] : null;
        bool[]? next = sample + 1 < Samples ? _strokes[sample + 1] : null;
        bool[] stable = OnScreenTextStrokes.Stable(current, previous, next, width, height);
        List<TextCandidate> found = Candidates(stable);
        Link(sample, found);
        _finalised = sample + 1;
    }

    private List<TextCandidate> Candidates(bool[] stable)
    {
        int block = OnScreenTextTuning.BlockPx;
        int gw = (width + block - 1) / block;
        int gh = (height + block - 1) / block;
        int[] counts = new int[gw * gh];
        for (int y = 0; y < height; y++)
        {
            int row = y / block * gw;
            int offset = y * width;
            for (int x = 0; x < width; x++)
            {
                if (stable[offset + x])
                    counts[row + x / block]++;
            }
        }

        bool[] dense = new bool[gw * gh];
        for (int by = 0; by < gh; by++)
        {
            int blockHeight = Math.Min(block, height - by * block);
            for (int bx = 0; bx < gw; bx++)
            {
                int blockWidth = Math.Min(block, width - bx * block);
                double density = counts[by * gw + bx] / (double)(blockWidth * blockHeight);
                dense[by * gw + bx] = density >= OnScreenTextTuning.BlockMinDensity && density <= OnScreenTextTuning.BlockMaxDensity;
            }
        }

        bool[] joined = (bool[])dense.Clone();
        for (int by = 0; by < gh; by++)
        {
            int last = -1;
            for (int bx = 0; bx < gw; bx++)
            {
                if (!dense[by * gw + bx])
                    continue;
                if (last >= 0 && bx - last - 1 <= OnScreenTextTuning.CloseBlocks)
                {
                    for (int fill = last + 1; fill < bx; fill++)
                        joined[by * gw + fill] = true;
                }

                last = bx;
            }
        }

        List<TextCandidate> found = [];
        bool[] seen = new bool[gw * gh];
        for (int start = 0; start < joined.Length; start++)
        {
            if (!joined[start] || seen[start])
                continue;
            List<int> cells = [];
            Stack<int> pending = new();
            pending.Push(start);
            seen[start] = true;
            while (pending.Count > 0)
            {
                int cell = pending.Pop();
                cells.Add(cell);
                int cx = cell % gw;
                int cy = cell / gw;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cx + dx;
                        int ny = cy + dy;
                        if (nx < 0 || ny < 0 || nx >= gw || ny >= gh)
                            continue;
                        int neighbour = ny * gw + nx;
                        if (joined[neighbour] && !seen[neighbour])
                        {
                            seen[neighbour] = true;
                            pending.Push(neighbour);
                        }
                    }
                }
            }

            if (cells.Count(c => dense[c]) < OnScreenTextTuning.MinComponentBlocks)
                continue;
            if (Describe(cells, gw, stable) is { } candidate)
                found.Add(candidate);
        }

        return found;
    }

    private TextCandidate? Describe(List<int> cells, int gw, bool[] stable)
    {
        int block = OnScreenTextTuning.BlockPx;
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        foreach (int cell in cells)
        {
            int bx = cell % gw * block;
            int by = cell / gw * block;
            int ex = Math.Min(width, bx + block);
            int ey = Math.Min(height, by + block);
            for (int y = by; y < ey; y++)
            {
                for (int x = bx; x < ex; x++)
                {
                    if (!stable[y * width + x])
                        continue;
                    x0 = Math.Min(x0, x);
                    y0 = Math.Min(y0, y);
                    x1 = Math.Max(x1, x);
                    y1 = Math.Max(y1, y);
                }
            }
        }

        if (x1 < 0)
            return null;
        int w = x1 - x0 + 1;
        int h = y1 - y0 + 1;
        bool[] data = new bool[w * h];
        foreach (int cell in cells)
        {
            int bx = cell % gw * block;
            int by = cell / gw * block;
            int ex = Math.Min(width, bx + block);
            int ey = Math.Min(height, by + block);
            for (int y = Math.Max(by, y0); y < Math.Min(ey, y1 + 1); y++)
            {
                for (int x = Math.Max(bx, x0); x < Math.Min(ex, x1 + 1); x++)
                    data[(y - y0) * w + (x - x0)] = stable[y * width + x];
            }
        }

        return new TextCandidate(x0, y0, w, h, new TextStrokeSet(x0, y0, w, h, data));
    }

    private void Link(int sample, List<TextCandidate> found)
    {
        List<(double Score, OpenTrack Track, TextCandidate Candidate)> pairs = [];
        foreach (OpenTrack track in _open)
        {
            foreach (TextCandidate candidate in found)
            {
                if (SameBox(track, candidate))
                    pairs.Add((OnScreenTextStrokes.Similarity(track.Last.Strokes, candidate.Strokes), track, candidate));
            }
        }

        HashSet<OpenTrack> claimedTracks = [];
        HashSet<TextCandidate> claimedCandidates = [];
        foreach ((double score, OpenTrack track, TextCandidate candidate) in pairs.OrderByDescending(p => p.Score))
        {
            if (score < OnScreenTextTuning.SameTextScore || claimedTracks.Contains(track) || claimedCandidates.Contains(candidate))
                continue;
            claimedTracks.Add(track);
            claimedCandidates.Add(candidate);
            track.EndSample = sample;
            track.Last = candidate;
            track.X0 = Math.Min(track.X0, candidate.X);
            track.Y0 = Math.Min(track.Y0, candidate.Y);
            track.X1 = Math.Max(track.X1, candidate.X + candidate.Width);
            track.Y1 = Math.Max(track.Y1, candidate.Y + candidate.Height);
        }

        foreach (OpenTrack track in _open.Where(t => !claimedTracks.Contains(t)).ToList())
        {
            Close(track);
            _open.Remove(track);
        }

        foreach (TextCandidate candidate in found.Where(c => !claimedCandidates.Contains(c)))
            _open.Add(new OpenTrack(sample, candidate));
    }

    private static bool SameBox(OpenTrack track, TextCandidate candidate)
    {
        int w = Math.Min(track.X1, candidate.X + candidate.Width) - Math.Max(track.X0, candidate.X);
        int h = Math.Min(track.Y1, candidate.Y + candidate.Height) - Math.Max(track.Y0, candidate.Y);
        if (w <= 0 || h <= 0)
            return false;
        double smaller = Math.Min((track.X1 - track.X0) * (double)(track.Y1 - track.Y0), candidate.Width * (double)candidate.Height);
        return w * (double)h / smaller >= OnScreenTextTuning.SameBoxOverlap;
    }

    private void Close(OpenTrack track)
    {
        if (track.EndSample - track.StartSample + 1 < OnScreenTextTuning.MinSamples)
            return;
        _done.Add(new TextTrack(
            track.StartSample, track.EndSample, track.X0, track.Y0, track.X1 - track.X0, track.Y1 - track.Y0,
            track.First.Strokes, track.Last.Strokes));
    }
}

/// <summary>The pixel work of the text pass: stroke maps, the steadiness test and the comparison of two readings.</summary>
public static class OnScreenTextStrokes
{
    /// <summary>The stroke pixels of the region <c>[x0,x1) x [y0,y1)</c> of a grey picture, as a bitmap of the region.</summary>
    public static bool[] Map(byte[] gray, int width, int height, int x0, int y0, int x1, int y1)
    {
        int rw = x1 - x0;
        bool[] map = new bool[rw * (y1 - y0)];
        int contrast = OnScreenTextTuning.StrokeContrast;
        foreach (int reach in OnScreenTextTuning.StrokeReach)
        {
            for (int y = y0; y < y1; y++)
            {
                int row = y * width;
                for (int x = x0; x < x1; x++)
                {
                    int at = row + x;
                    int centre = gray[at];
                    bool hit = false;
                    if (x >= reach && x + reach < width)
                        hit = IsStroke(centre, gray[at - reach], gray[at + reach], contrast);
                    if (!hit && y >= reach && y + reach < height)
                        hit = IsStroke(centre, gray[at - reach * width], gray[at + reach * width], contrast);
                    if (hit)
                        map[(y - y0) * rw + (x - x0)] = true;
                }
            }
        }

        return map;
    }

    private static bool IsStroke(int centre, int a, int b, int contrast) =>
        (centre - a >= contrast && centre - b >= contrast) || (a - centre >= contrast && b - centre >= contrast);

    /// <summary>The stroke pixels of <paramref name="current"/> that also have a stroke within a pixel on a neighbouring sample.</summary>
    public static bool[] Stable(bool[] current, bool[]? previous, bool[]? next, int width, int height)
    {
        bool[] neighbours = new bool[current.Length];
        for (int i = 0; i < neighbours.Length; i++)
            neighbours[i] = (previous is not null && previous[i]) || (next is not null && next[i]);
        bool[] near = Dilate(neighbours, width, height);
        bool[] stable = new bool[current.Length];
        for (int i = 0; i < stable.Length; i++)
            stable[i] = current[i] && near[i];
        return stable;
    }

    public static bool[] Dilate(bool[] map, int width, int height)
    {
        bool[] horizontal = new bool[map.Length];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
                horizontal[row + x] = map[row + x] || (x > 0 && map[row + x - 1]) || (x + 1 < width && map[row + x + 1]);
        }

        bool[] result = new bool[map.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                result[y * width + x] = horizontal[y * width + x] || (y > 0 && horizontal[(y - 1) * width + x]) || (y + 1 < height && horizontal[(y + 1) * width + x]);
        }

        return result;
    }

    /// <summary>How alike two readings are: the share of the pixels of either that both have, at the same place. Same text near 1; other words in the same place well under half.</summary>
    public static double Similarity(TextStrokeSet a, TextStrokeSet b)
    {
        int x0 = Math.Min(a.X, b.X);
        int y0 = Math.Min(a.Y, b.Y);
        int w = Math.Max(a.X + a.Width, b.X + b.Width) - x0;
        int h = Math.Max(a.Y + a.Height, b.Y + b.Height) - y0;
        bool[] mapA = Place(a, x0, y0, w, h);
        bool[] mapB = Place(b, x0, y0, w, h);
        int both = 0, either = 0;
        for (int i = 0; i < mapA.Length; i++)
        {
            if (mapA[i] || mapB[i])
                either++;
            if (mapA[i] && mapB[i])
                both++;
        }

        return either == 0 ? 0 : both / (double)either;
    }

    private static bool[] Place(TextStrokeSet set, int x0, int y0, int w, int h)
    {
        bool[] map = new bool[w * h];
        for (int y = 0; y < set.Height; y++)
        {
            for (int x = 0; x < set.Width; x++)
            {
                if (set.Data[y * set.Width + x])
                    map[(set.Y - y0 + y) * w + (set.X - x0 + x)] = true;
            }
        }

        return map;
    }

    /// <summary>The share of the reference strokes a full-rate frame shows in the reference's place, at the same pixels.</summary>
    public static double PresenceScore(byte[] gray, int width, int height, TextStrokeSet reference)
    {
        int pad = 2 + OnScreenTextTuning.StrokeReach.Max();
        int x0 = Math.Max(0, reference.X - pad);
        int y0 = Math.Max(0, reference.Y - pad);
        int x1 = Math.Min(width, reference.X + reference.Width + pad);
        int y1 = Math.Min(height, reference.Y + reference.Height + pad);
        int rw = x1 - x0;
        bool[] near = Map(gray, width, height, x0, y0, x1, y1);
        int total = 0, hits = 0;
        for (int y = 0; y < reference.Height; y++)
        {
            for (int x = 0; x < reference.Width; x++)
            {
                if (!reference.Data[y * reference.Width + x])
                    continue;
                total++;
                if (near[(reference.Y - y0 + y) * rw + (reference.X - x0 + x)])
                    hits++;
            }
        }

        return total == 0 ? 0 : hits / (double)total;
    }
}

/// <summary>A run of full-rate frames to decode: frames <see cref="First"/> to <see cref="Last"/> inclusive; <see cref="Last"/> is null to the end of the file.</summary>
public sealed record FrameWindow(int First, int? Last);

/// <summary>Where a text's two edges are looked for at full frame rate, and how they are placed once the frames are decoded.</summary>
public static class OnScreenTextRefiner
{
    public static (FrameWindow? Start, FrameWindow? End) WindowsOf(TextTrack track, int step, int sampleCount)
    {
        FrameWindow? start = track.StartSample > 0 && step > 1
            ? new FrameWindow((track.StartSample - 1) * step + 1, track.StartSample * step - 1)
            : null;
        bool lastSample = track.EndSample >= sampleCount - 1;
        FrameWindow? end = lastSample
            ? new FrameWindow(track.EndSample * step + 1, null)
            : step > 1 ? new FrameWindow(track.EndSample * step + 1, (track.EndSample + 1) * step - 1) : null;
        return (start, end);
    }

    public static IReadOnlyList<FrameWindow> Merge(IEnumerable<FrameWindow?> windows)
    {
        List<FrameWindow> merged = [];
        foreach (FrameWindow window in windows.OfType<FrameWindow>().OrderBy(w => w.First))
        {
            if (merged.Count > 0 && (merged[^1].Last is null || window.First <= merged[^1].Last + 1))
            {
                FrameWindow previous = merged[^1];
                merged[^1] = new FrameWindow(previous.First, previous.Last is null || window.Last is null ? null : Math.Max(previous.Last.Value, window.Last.Value));
            }
            else
            {
                merged.Add(window);
            }
        }

        return merged;
    }

    public static string SelectExpression(IReadOnlyList<FrameWindow> windows) =>
        "select='" + string.Join('+', windows.Select(w => w.Last is { } last ? $"between(n,{w.First},{last})" : $"gte(n,{w.First})")) + "'";

    public static bool Contains(IReadOnlyList<FrameWindow> windows, int frame) =>
        windows.Any(w => frame >= w.First && (w.Last is null || frame <= w.Last));

    /// <summary>
    /// The first frame of a text: walks back from the first sample through the decoded frames before it, and stops at the first frame
    /// that does not show the text. <paramref name="decoded"/> holds the frames that exist between the previous sample and this one.
    /// </summary>
    public static int StartFrame(int firstSampleFrame, IReadOnlyDictionary<int, byte[]> decoded, int step, int width, int height, TextStrokeSet reference)
    {
        for (int frame = firstSampleFrame - 1; frame > firstSampleFrame - step; frame--)
        {
            if (!decoded.TryGetValue(frame, out byte[]? gray) || OnScreenTextStrokes.PresenceScore(gray, width, height, reference) < OnScreenTextTuning.PresentScore)
                return frame + 1;
        }

        return firstSampleFrame - step + 1;
    }

    /// <summary>The last frame of a text: walks on from the last sample and stops before the first frame that does not show it, or at the last decoded frame.</summary>
    public static int EndFrame(int lastSampleFrame, IReadOnlyDictionary<int, byte[]> decoded, int step, int width, int height, TextStrokeSet reference, bool toEndOfFile)
    {
        int limit = toEndOfFile ? int.MaxValue : lastSampleFrame + step - 1;
        int frame = lastSampleFrame + 1;
        while (frame <= limit)
        {
            if (!decoded.TryGetValue(frame, out byte[]? gray) || OnScreenTextStrokes.PresenceScore(gray, width, height, reference) < OnScreenTextTuning.PresentScore)
                return frame - 1;
            frame++;
        }

        return limit;
    }
}
