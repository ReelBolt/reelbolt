using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

public static class CoverCropFilters
{
    public static string CoverCropFilter(int cw, int ch, CropFocus? focus) =>
        focus is null || focus.IsCentre
            ? $"crop={cw}:{ch}"
            : $"crop={cw}:{ch}:'max(0,min(iw-ow,{FfmpegArgvFormat.Number(focus.X)}*iw-ow/2))':'max(0,min(ih-oh,{FfmpegArgvFormat.Number(focus.Y)}*ih-oh/2))'";
}
