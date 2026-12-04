using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows.ChangeRequests;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>The template's per-scene duration word (design "The promo pipeline on the shared timeline"): never a number.</summary>
public enum PromoSceneLength
{
    Short,
    Medium,
    Long
}

/// <summary>A step that produced part of the promo: its id and the agent's display name.</summary>
public sealed record PromoShadowSource(Guid StepId, string AgentName);

/// <summary>
/// One spoken line of the Voiceover step. Each line is its own stored file (<paramref name="StorageKey"/>), registered as a project file
/// (<paramref name="ProjectFileId"/>) so a clip can name exactly that file. The measured length is a code-side number; it never reaches an action.
/// </summary>
public sealed record PromoVoiceLine(string LineId, double DurationSec, string? StorageKey = null, Guid? ProjectFileId = null, bool Spoken = true);

/// <summary>A scene's length in frames at <see cref="PromoShadowTranslator.Fps"/>, computed in code, and where it came from.</summary>
public sealed record PromoSceneTiming(string SceneId, int DurationFrames, bool FromVoice);

/// <summary>The shadow timeline of one promo run: strings-only actions plus the code-side scene timing.</summary>
public sealed record PromoShadowPlan(IReadOnlyList<TimelineAction> Actions, IReadOnlyList<PromoSceneTiming> Timing);

/// <summary>
/// Translates a recorded promo run (scriptwriter scenes, direction, voice lines, the single composition render) into
/// timeline actions: scenes to the script lane, direction to the direction lane, voice lines to the voice lane and the
/// one composition to one film item in the composition lane. Pure and advisory; the scene timing is computed in code the
/// way the voiceover <c>timing</c> staging computes it (<c>ceil(durationSec * 30)</c>).
/// </summary>
public static class PromoShadowTranslator
{
    public const int Fps = 30;

    /// <summary>The per-scene default of each duration word, in frames (3, 5 and 8 seconds).</summary>
    public static int FramesFor(PromoSceneLength length) => length switch
    {
        PromoSceneLength.Short => 3 * Fps,
        PromoSceneLength.Long => 8 * Fps,
        _ => 5 * Fps
    };

    /// <summary>The seconds behind a duration word (<c>short</c>, <c>medium</c>, <c>long</c>; anything else is medium).</summary>
    public static double SecondsFor(string? word) => word switch
    {
        "short" => 3,
        "long" => 8,
        _ => 5
    };

    public static string Word(PromoSceneLength length) => length switch
    {
        PromoSceneLength.Short => "short",
        PromoSceneLength.Long => "long",
        _ => "medium"
    };

    public static PromoShadowPlan Translate(
        string? scriptOutput,
        string? directionOutput,
        IReadOnlyList<PromoVoiceLine> voiceLines,
        PromoSceneLength defaultLength,
        PromoShadowSource script,
        PromoShadowSource? direction,
        PromoShadowSource? voice,
        PromoShadowSource author,
        Guid? filmStepResult = null)
    {
        JsonObject? scriptRoot = ScriptScenes.ParseObject(scriptOutput);
        IReadOnlyList<ScriptSceneInfo> scenes = SafeScenes(ScriptScenes.Read(scriptRoot));
        if (scenes.Count == 0)
            return new PromoShadowPlan([], []);

        JsonArray? rawScenes = scriptRoot is not null && ScriptScenes.TryGet(scriptRoot, "scenes", out JsonNode? n) ? n as JsonArray : null;
        List<TimelineAction> actions = [];
        List<PromoSceneTiming> timing = [];

        // The k-th scene with narration owns line vo{k} (the Voiceover step makes one line per such scene, in order, and a failed or
        // skipped line keeps its place), so lines are paired to scenes first and only then judged: a failed line never shifts a later scene.
        int voiced = 0;
        foreach (ScriptSceneInfo scene in scenes)
        {
            PromoVoiceLine? line = null;
            if (!string.IsNullOrWhiteSpace(scene.Voiceover))
                line = LineFor(voiceLines, voiced++);

            JsonObject? raw = rawScenes is not null && scene.Index < rawScenes.Count ? rawScenes[scene.Index] as JsonObject : null;
            string onScreen = raw is null ? "" : TextOf(raw, "onScreenText");
            string intent = $"visual: {scene.Visual}" + (onScreen.Length > 0 ? $"; on screen: {onScreen}" : "");
            PromoSceneLength sceneLength = scene.DurationSec is { } sec ? WordFor(sec) : defaultLength;
            bool spoken = line is { Spoken: true, DurationSec: > 0 };
            actions.Add(new TimelineAction(
                TimelineActionKind.WriteScene, TimelineLane.Script, [scene.Id],
                new Dictionary<string, string> { ["length"] = spoken ? "voice" : Word(sceneLength) },
                Cap(scene.Voiceover, TimelineAction.MaxTextLength), Cap(intent, TimelineAction.MaxReasonLength),
                script.AgentName, script.StepId));

            if (spoken)
            {
                timing.Add(new PromoSceneTiming(scene.Id, (int)Math.Ceiling(line!.DurationSec * Fps), true));
                actions.Add(new TimelineAction(
                    TimelineActionKind.PlaceSceneVoice, TimelineLane.Voice, [scene.Id, line.LineId],
                    new Dictionary<string, string>(), "", "spoken narration of the scene",
                    (voice ?? script).AgentName, (voice ?? script).StepId));
            }
            else
            {
                timing.Add(new PromoSceneTiming(scene.Id, FramesFor(sceneLength), false));
            }
        }

        if (direction is not null)
            actions.AddRange(DirectionActions(directionOutput, scenes, direction));

        // One film item spanning every scene: today's single composition.
        if (filmStepResult is { } film)
        {
            actions.Add(new TimelineAction(
                TimelineActionKind.PlaceFilm, TimelineLane.Composition, [film.ToString("D"), .. scenes.Select(s => s.Id)],
                new Dictionary<string, string> { ["span"] = "all" }, "", "the single composition render",
                author.AgentName, author.StepId));
        }

        return new PromoShadowPlan(actions, timing);
    }

    /// <summary>A scene id as the document's id rule allows it ([A-Za-z0-9_-]{1,64}), or null when it does not fit.</summary>
    public static string? SafeId(string? id) =>
        id is { Length: >= 1 and <= 64 } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-') ? id : null;

    /// <summary>Scenes whose model-written id does not fit the rule take their position's own id (<c>sc{n}</c>), so no odd text reaches a name.</summary>
    private static IReadOnlyList<ScriptSceneInfo> SafeScenes(IReadOnlyList<ScriptSceneInfo> scenes)
    {
        HashSet<string> taken = new(scenes.Select(s => SafeId(s.Id)).OfType<string>(), StringComparer.Ordinal);
        List<ScriptSceneInfo> result = [];
        foreach (ScriptSceneInfo scene in scenes)
        {
            string id = SafeId(scene.Id) ?? $"sc{scene.Index + 1}";
            while (SafeId(scene.Id) is null && !taken.Add(id))
                id += "x";
            result.Add(scene with { Id = id });
        }

        return result;
    }

    /// <summary>The line the k-th narrated scene owns: by its id <c>vo{k}</c>, else by position.</summary>
    private static PromoVoiceLine? LineFor(IReadOnlyList<PromoVoiceLine> lines, int k) =>
        lines.FirstOrDefault(l => l.LineId == $"vo{k}") ?? (k < lines.Count && !lines.Any(l => l.LineId.StartsWith("vo", StringComparison.Ordinal)) ? lines[k] : null);

    /// <summary>The duration word nearest the script scene's own per-scene length (3, 5 or 8 s); the number itself never reaches an action.</summary>
    public static PromoSceneLength WordFor(double seconds) =>
        seconds < 4 ? PromoSceneLength.Short : seconds > 6.5 ? PromoSceneLength.Long : PromoSceneLength.Medium;

    /// <summary>
    /// The Director's real output (<c>DirectorOutput</c>): <c>shots[]</c> (each with the <c>sceneId</c> it covers, a description and camera words)
    /// become notes on their scenes; the visual theme and audio guidance become one film-wide note. Only words reach an action: the shots'
    /// own start times and durations are agent numbers and are dropped.
    /// </summary>
    private static IEnumerable<TimelineAction> DirectionActions(string? output, IReadOnlyList<ScriptSceneInfo> scenes, PromoShadowSource d)
    {
        JsonObject? root = ScriptScenes.ParseObject(output);
        if (root is null)
            yield break;
        HashSet<string> known = scenes.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        if (ScriptScenes.TryGet(root, "shots", out JsonNode? n) && n is JsonArray shots)
        {
            foreach (JsonObject shot in shots.OfType<JsonObject>())
            {
                string scene = Str(shot, "sceneId");
                if (!known.Contains(scene))
                    continue;
                List<string> parts = [];
                Add(parts, "shot", Str(shot, "description"));
                if (ScriptScenes.TryGet(shot, "camera", out JsonNode? cam) && cam is JsonObject camera)
                {
                    Add(parts, "angle", Str(camera, "angle"));
                    Add(parts, "movement", Str(camera, "movement"));
                    Add(parts, "focus", Str(camera, "focus"));
                }

                Add(parts, "elements", TextOf(shot, "visualElements"));
                if (parts.Count > 0)
                {
                    yield return new TimelineAction(TimelineActionKind.DirectScene, TimelineLane.Direction, [scene],
                        new Dictionary<string, string>(), Cap(string.Join("; ", parts), TimelineAction.MaxTextLength), "shot direction", d.AgentName, d.StepId);
                }
            }
        }

        List<string> film = [];
        if (ScriptScenes.TryGet(root, "visualTheme", out JsonNode? t) && t is JsonObject theme)
        {
            Add(film, "mood", Str(theme, "mood"));
            Add(film, "grading", Str(theme, "colorGrading"));
            Add(film, "motifs", TextOf(theme, "visualMotifs"));
        }

        if (ScriptScenes.TryGet(root, "audio", out JsonNode? a) && a is JsonObject audio)
        {
            Add(film, "music", Str(audio, "musicStyle"));
            Add(film, "sound effects", Str(audio, "soundEffects"));
            Add(film, "voiceover", Str(audio, "voiceover"));
        }

        if (film.Count > 0)
        {
            yield return new TimelineAction(TimelineActionKind.DirectScene, TimelineLane.Direction, [],
                new Dictionary<string, string>(), Cap(string.Join("; ", film), TimelineAction.MaxTextLength), "film-wide direction", d.AgentName, d.StepId);
        }
    }

    private static void Add(List<string> parts, string label, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            parts.Add($"{label}: {value}");
    }

    /// <summary>A string property, or an array of strings joined by commas; empty when absent or another shape.</summary>
    private static string TextOf(JsonObject o, string name)
    {
        if (!ScriptScenes.TryGet(o, name, out JsonNode? v))
            return "";
        if (v is JsonArray array)
            return string.Join(", ", array.Select(i => i is JsonValue jv && jv.TryGetValue(out string? s) ? s : null).Where(x => !string.IsNullOrWhiteSpace(x)));
        return Str(o, name);
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];

    private static string Str(JsonObject o, string name) =>
        ScriptScenes.TryGet(o, name, out JsonNode? v) && v is JsonValue jv && jv.TryGetValue(out string? s) ? s ?? "" : "";
}
