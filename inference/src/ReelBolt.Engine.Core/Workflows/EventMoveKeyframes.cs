using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ReelBolt.Shared.Workflows.VideoEvents;

namespace ReelBolt.Shared.Workflows;

/// <summary>
/// The word tables and keyframe shape of a camera move: the one translation the run engine and the MCP host both use, so the same
/// <see cref="EventMoveRequest"/> writes the same framing wherever it is compiled. Numbers are the compile's own tables.
/// </summary>
public static class EventMoveKeyframes
{
    /// <summary>Peak zoom of a zoom move (1 = the full frame).</summary>
    public static double PeakZoom(EventMoveIntensity i) => i switch
    {
        EventMoveIntensity.Subtle => 1.10,
        EventMoveIntensity.Strong => 1.50,
        _ => 1.25
    };

    /// <summary>The zoom a pan holds while it travels.</summary>
    public static double PanZoom(EventMoveIntensity i) => i switch
    {
        EventMoveIntensity.Subtle => 1.15,
        EventMoveIntensity.Strong => 1.40,
        _ => 1.25
    };

    /// <summary>The share of the available room a pan travels across.</summary>
    public static double PanTravel(EventMoveIntensity i) => i switch
    {
        EventMoveIntensity.Subtle => 0.4,
        EventMoveIntensity.Strong => 1.0,
        _ => 0.7
    };

    /// <summary>Seconds the move lasts after the event.</summary>
    public static double HoldSeconds(EventMoveHold h) => h switch
    {
        EventMoveHold.Short => 0.4,
        EventMoveHold.Long => 1.8,
        _ => 0.9
    };

    /// <summary>Shake: the constant zoom headroom.</summary>
    public const double ShakeZoom = 1.08;

    /// <summary>Shake: how many jolts a second.</summary>
    public const double ShakeHz = 10;

    /// <summary>Shake: the per-intensity offset amplitude as a fraction of the frame.</summary>
    public static double ShakeAmplitude(EventMoveIntensity i) => i switch
    {
        EventMoveIntensity.Subtle => 0.006,
        EventMoveIntensity.Strong => 0.022,
        _ => 0.012
    };

    /// <summary>Seconds the framing takes to snap in.</summary>
    public const double SnapSeconds = 0.12;

    /// <summary>Seconds the framing takes to settle out.</summary>
    public const double ReleaseSeconds = 0.35;

    /// <summary>Seconds a shake starts before its event.</summary>
    public const double ShakeLeadSeconds = 0.1;

    /// <summary>The 3x3 centre of an event region (or the middle when it has none).</summary>
    public static (double X, double Y) CellCentre(VideoEventRegion? region)
    {
        if (region is null)
            return (0.5, 0.5);
        double cx = region.X + region.W / 2, cy = region.Y + region.H / 2;
        static double Cell(double v) => v < 1.0 / 3 ? 1.0 / 6 : v >= 2.0 / 3 ? 5.0 / 6 : 0.5;
        return (Cell(cx), Cell(cy));
    }

    /// <summary>The deterministic shake seed of an event move.</summary>
    public static ulong Seed(string eventId, int sourceIndex, int frame)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{eventId}|{sourceIndex}|{frame}")));
        return BitConverter.ToUInt64(hash, 0) | 1UL;
    }

    private static double Unit(ref ulong state)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        ulong r = state * 2685821657736338717UL;
        return (r >> 11) * (1.0 / (1UL << 53));
    }

    private static double ClampCentre(double c, double zoom) => Math.Clamp(c, 0.5 / zoom, 1 - 0.5 / zoom);

    /// <summary>The keyframes of one move, times relative to the reframe's start (the first keyframe at 0).</summary>
    public static List<ReframeKeyframe> Keyframes(EventMoveRequest m, double cx, double cy, ulong seed)
    {
        double hold = HoldSeconds(m.Hold);
        ReframeEasing e = m.Easing;
        var k = new List<ReframeKeyframe>();
        switch (m.Move)
        {
            case EventMoveKind.PunchIn:
                {
                    double z = PeakZoom(m.Intensity);
                    k.Add(new(0, 1.0, 0.5, 0.5, e));
                    k.Add(new(SnapSeconds, z, ClampCentre(cx, z), ClampCentre(cy, z), ReframeEasing.Hold));
                    k.Add(new(SnapSeconds + hold, z, ClampCentre(cx, z), ClampCentre(cy, z), e));
                    k.Add(new(SnapSeconds + hold + ReleaseSeconds, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    break;
                }
            case EventMoveKind.PushIn:
                {
                    double z = PeakZoom(m.Intensity);
                    k.Add(new(0, 1.0, 0.5, 0.5, e));
                    k.Add(new(hold, z, ClampCentre(cx, z), ClampCentre(cy, z), e));
                    k.Add(new(hold + ReleaseSeconds, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    break;
                }
            case EventMoveKind.PullOut:
                {
                    double z = PeakZoom(m.Intensity);
                    k.Add(new(0, z, ClampCentre(cx, z), ClampCentre(cy, z), e));
                    k.Add(new(hold, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    break;
                }
            case EventMoveKind.PanLeft:
            case EventMoveKind.PanRight:
            case EventMoveKind.PanUp:
            case EventMoveKind.PanDown:
                {
                    double z = PanZoom(m.Intensity);
                    double room = 0.5 * (1 - 1 / z) * PanTravel(m.Intensity);
                    (double dx, double dy) = m.Move switch
                    {
                        EventMoveKind.PanLeft => (-room, 0.0),
                        EventMoveKind.PanRight => (room, 0.0),
                        EventMoveKind.PanUp => (0.0, -room),
                        _ => (0.0, room)
                    };
                    double bx = ClampCentre(cx, z), by = ClampCentre(cy, z);
                    k.Add(new(0, 1.0, 0.5, 0.5, e));
                    k.Add(new(SnapSeconds, z, ClampCentre(bx - dx, z), ClampCentre(by - dy, z), e));
                    k.Add(new(SnapSeconds + hold, z, ClampCentre(bx + dx, z), ClampCentre(by + dy, z), e));
                    k.Add(new(SnapSeconds + hold + ReleaseSeconds, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    break;
                }
            default:
                {
                    double amp = ShakeAmplitude(m.Intensity);
                    int steps = Math.Max(2, (int)Math.Round(hold * ShakeHz));
                    double step = 1.0 / ShakeHz;
                    ulong state = seed;
                    k.Add(new(0, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    for (int i = 0; i < steps; i++)
                    {
                        double decay = 1.0 - (double)i / steps;
                        double ox = (Unit(ref state) * 2 - 1) * amp * decay;
                        double oy = (Unit(ref state) * 2 - 1) * amp * decay;
                        k.Add(new(ShakeLeadSeconds + i * step, ShakeZoom, ClampCentre(0.5 + ox, ShakeZoom), ClampCentre(0.5 + oy, ShakeZoom), ReframeEasing.Linear));
                    }

                    k.Add(new(ShakeLeadSeconds + steps * step, 1.0, 0.5, 0.5, ReframeEasing.Linear));
                    break;
                }
        }

        return k;
    }
}
