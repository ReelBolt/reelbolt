using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// S14: the program's default seam. With <c>settings.program.transition</c> (an xfade word) every cut between two adjacent enabled
/// media clips that has no <c>Transition</c> item gets one, <c>settings.program.transitionFrames</c> long (half before the cut, half
/// after, default half a second), through the engine's own <c>addTransition</c> primitive, so a clip without the source handle the
/// blend needs keeps its hard cut. The audio ramp of each seam is the program's <c>seamAudio</c> (default crossfade). Absent words
/// are identity. Applies to picture and dialogue tracks (the linked dialogue gets the matching sound seam), never to music, sound-effect or voice-over tracks.
/// </summary>
public static class SeamPolicy
{
    public static EditTimeline Apply(EditTimeline document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ProgramIntent? program = document.Settings.Program;
        if (program?.Transition is not { } type || !EditTimelineValidator.TransitionTypes.Contains(type)) return document;

        double fps = document.Settings.Rate is { Den: > 0, Num: > 0 } r ? r.Num / (double)r.Den : 30.0;
        long frames = Math.Clamp(program.TransitionFrames ?? (long)Math.Round(0.5 * fps, MidpointRounding.AwayFromZero), 1, 120);
        long before = frames / 2;
        long after = frames - before;
        string audio = program.SeamAudio is { } word && EditTimelineValidator.SeamAudioWords.Contains(word) ? word : "crossfade";
        TimelinePrimitives primitives = new();

        // Picture and dialogue only (the render plan never crossfades the music bed, sound effects or a voice-over line).
        foreach (Guid trackId in document.Tracks.Where(t => t.Kind == TrackKind.Video || DuckSolver.IsDialogue(t)).Select(t => t.Id).ToList())
        {
            HashSet<Guid> tried = [];
            while (true)
            {
                Track track = document.Tracks.Single(t => t.Id == trackId);
                IReadOnlyList<Item> items = [.. track.Items.OrderBy(i => i.RecordIn)];
                int at = -1;
                for (int i = 0; i + 1 < items.Count; i++)
                {
                    if (items[i] is MediaClip { Enabled: true, Hold: false } from && items[i + 1] is MediaClip { Enabled: true, Hold: false } to
                        && from.RecordOut == to.RecordIn && !tried.Contains(from.Id))
                    {
                        at = i;
                        break;
                    }
                }

                if (at < 0) break;
                Item outgoing = items[at];
                tried.Add(outgoing.Id);
                JsonObject node = new()
                {
                    ["id"] = IdOf(trackId, outgoing.Id).ToString(),
                    ["name"] = "Seam",
                    ["transitionType"] = type,
                    ["easing"] = "linear",
                    ["enabled"] = true,
                    ["audioRamp"] = audio
                };
                PrimitiveResult result = primitives.AddTransition(document, outgoing.Id.ToString(), node, before, after);
                if (result.Edit is { } edit) document = edit.Document;
            }
        }

        return document;
    }

    private static Guid IdOf(Guid track, Guid outgoing) => new(MD5.HashData(Encoding.UTF8.GetBytes($"seam:{track:N}:{outgoing:N}")));
}
