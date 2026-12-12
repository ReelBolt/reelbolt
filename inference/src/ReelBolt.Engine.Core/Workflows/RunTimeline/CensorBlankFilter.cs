namespace ReelBolt.Shared.Workflows.RunTimeline;

public static class CensorBlankFilter
{
    /// <summary>
    /// The ffmpeg filter chain that blanks the whole frame in each window (a black <c>drawbox</c> enabled over [start, end]); empty for none.
    /// The ONE function every render path applies as the last picture stage (see <c>TimelineRenderer</c>). Numbers come from the stored windows.
    /// </summary>
    public static string BlankFilter(IReadOnlyList<CensorWindow>? windows) =>
        windows is not { Count: > 0 }
            ? string.Empty
            : string.Join(',', windows.Select(w => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"drawbox=x=0:y=0:w=iw:h=ih:color=black@1:t=fill:enable='between(t,{w.StartSec:R},{w.EndSec:R})'")));
}
