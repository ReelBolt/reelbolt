using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Snaps a kept span's edges to whole frames without landing a cut inside a spoken word: the start rounds down and the end rounds up
/// (the span always covers its planned range), unless that frame falls inside a word and the other neighbouring frame does not.
/// </summary>
public static class SpeechFrameSnap
{
    private const double Epsilon = 1e-6;
    private const double MaxReachSec = 0.5;

    public static (long StartFrame, long EndFrame) Frames(
        double startSec, double endSec, int fpsNum, int fpsDen, IReadOnlyList<(double Start, double End)> speech)
    {
        long startFrame = PickOutsideWords(startSec, fpsNum, fpsDen, speech, preferFloor: true);
        long endFrame = PickOutsideWords(endSec, fpsNum, fpsDen, speech, preferFloor: false);
        return (startFrame, Math.Max(startFrame + 1, endFrame));
    }

    public static IReadOnlyList<(double Start, double End)> SpeechOf(VideoAnalysisArtifact artifact, int sourceIndex)
    {
        List<(double Start, double End)> words = [.. artifact.Words.Where(w => w.SourceIndex == sourceIndex).Select(w => (w.StartSec, w.EndSec))];
        return words.Count > 0
            ? words
            : [.. artifact.Segments.Where(sg => sg.SourceIndex == sourceIndex).Select(sg => (sg.StartSec, sg.EndSec))];
    }

    private static long PickOutsideWords(double sec, int fpsNum, int fpsDen, IReadOnlyList<(double Start, double End)> words, bool preferFloor)
    {
        double frames = sec * fpsNum / fpsDen;
        long floor = (long)Math.Floor(frames);
        long ceil = (long)Math.Ceiling(frames);
        long preferred = preferFloor ? floor : ceil;
        long other = preferFloor ? ceil : floor;
        int direction = preferFloor ? -1 : 1;
        int reach = (int)Math.Ceiling(MaxReachSec * fpsNum / fpsDen);
        for (int step = 0; step <= reach; step++)
        {
            long onPreferredSide = preferred + direction * step;
            if (!InsideWord(onPreferredSide, fpsNum, fpsDen, words)) return onPreferredSide;
            long onOtherSide = other - direction * step;
            if (!InsideWord(onOtherSide, fpsNum, fpsDen, words)) return onOtherSide;
        }

        return preferred;
    }

    private static bool InsideWord(long frame, int fpsNum, int fpsDen, IReadOnlyList<(double Start, double End)> words)
    {
        double sec = frame * (double)fpsDen / fpsNum;
        foreach ((double wordStart, double wordEnd) in words)
            if (sec > wordStart + Epsilon && sec < wordEnd - Epsilon) return true;
        return false;
    }
}
