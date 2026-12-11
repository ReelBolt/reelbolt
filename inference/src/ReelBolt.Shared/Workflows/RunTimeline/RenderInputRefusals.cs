namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The refusals of a render whose cause is an input that is missing or invalid (an unreadable artifact, an unresolved decision, a setting that
/// cannot be read, a stored output made before a field existed, a spoken line that is gone), each with its own code and the sentence the customer sees.
/// </summary>
public static class RenderInputRefusals
{
    public const string OutputOutdated = "RENDER_OUTPUT_OUTDATED";
    public const string SavedOutputUnreadable = "RENDER_SAVED_OUTPUT_UNREADABLE";
    public const string ResolverSettingsMissing = "RENDER_RESOLVER_SETTINGS_MISSING";
    public const string ResolverSettingsUnreadable = "RENDER_RESOLVER_SETTINGS_UNREADABLE";
    public const string AnalysisUnreadable = "RENDER_ANALYSIS_UNREADABLE";
    public const string DecisionUnresolved = "RENDER_DECISION_UNRESOLVED";
    public const string DecisionUnreadable = "RENDER_DECISION_UNREADABLE";
    public const string DecisionInvalid = "RENDER_DECISION_INVALID";
    public const string GeneratedManifestMissing = "RENDER_GENERATED_MANIFEST_MISSING";
    public const string GeneratedManifestUnreadable = "RENDER_GENERATED_MANIFEST_UNREADABLE";
    public const string TakeSelectionUnresolved = "RENDER_TAKE_SELECTION_UNRESOLVED";
    public const string TakeSelectionUnreadable = "RENDER_TAKE_SELECTION_UNREADABLE";
    public const string GeneratedClipRefused = "RENDER_GENERATED_CLIP_REFUSED";
    public const string GeneratedClipsNeedReencode = "GENERATED_CLIPS_REQUIRE_REENCODE";
    public const string VoiceLineFileGone = "VOICE_LINE_FILE_GONE";

    public static readonly IReadOnlyDictionary<string, string> Sentences = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [OutputOutdated] = "This film's video step was run before the edit kept some of its parts, so the film was not made. Run the video step again.",
        [SavedOutputUnreadable] = "The result saved by the video step cannot be read back, so the film was not made. Run the video step again.",
        [ResolverSettingsMissing] = "The video step has no cut settings, so the film was not made. Open the step, check its settings and run it again.",
        [ResolverSettingsUnreadable] = "The cut settings of the video step cannot be read, so the film was not made. Open the step, check its settings and run it again.",
        [AnalysisUnreadable] = "The analysis of your video cannot be read, so the film was not made. Run the analysis step again.",
        [DecisionUnresolved] = "The editing decision this film is cut from was not found in the run, so the film was not made. Run the step that decides the edit again.",
        [DecisionUnreadable] = "The editing decision this film is cut from cannot be read, so the film was not made. Run the step that decides the edit again.",
        [DecisionInvalid] = "The editing decision names footage that cannot be cut as written, so the film was not made. Run the step that decides the edit again.",
        [GeneratedManifestMissing] = "Generated clips are switched on but no list of generated clips is chosen, so the film was not made. Choose the step that makes the clips, or switch them off.",
        [GeneratedManifestUnreadable] = "The list of generated clips cannot be found or read, so the film was not made. Run the step that makes the clips again.",
        [TakeSelectionUnresolved] = "The choice of takes for the generated clips was not found in the run, so the film was not made. Run the step that picks the takes again.",
        [TakeSelectionUnreadable] = "The choice of takes for the generated clips cannot be read, so the film was not made. Run the step that picks the takes again.",
        [GeneratedClipRefused] = "A generated clip of this film is listed in a way that cannot be placed on the timeline, so the film was not made. Run the step that makes the clips again.",
        [GeneratedClipsNeedReencode] = "Generated clips are switched on while the video step copies the footage without re-encoding, so the film was not made. Switch the generated clips off, or set the video step to re-encode.",
        [VoiceLineFileGone] = "A voiceover line of this film is no longer in the project, so the film was not made. Run the steps that speak the lines again."
    };

    public static bool Contains(string? code) => code is not null && Sentences.ContainsKey(code);
}
