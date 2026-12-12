namespace ReelBolt.Shared.Editing;

/// <summary>
/// Reads the stored compile step config (<c>workflow_steps.video_compile_config_json</c> of a <c>StepType.VideoCompile</c> step): stored data
/// kept expand-only for runs and saved workflows made before the timeline render. It tells the converter which settings a stored config sets
/// and which it cannot read; nothing here encodes or plans.
/// </summary>
public static class StoredCompileConfigReader
{
    /// <summary>The stored column that holds a render plan step's config: <c>workflow_steps.video_compile_config_json</c>.</summary>
    public const string ColumnName = "video_compile_config_json";

    /// <summary>The JSON name every wire, snapshot and history shape gives the plan config.</summary>
    public const string WireName = "videoCompileConfigJson";

    /// <summary>The field name callers read in errors and the step cache key hashes, kept so existing keys and messages are unchanged.</summary>
    public const string LegacyPropertyName = "VideoCompileConfigJson";

    /// <summary>
    /// The members <paramref name="config"/> sets away from the defaults (a default config is the record read from an empty object),
    /// compared by their JSON form. Read from the config itself, never typed.
    /// </summary>
    public static IReadOnlyList<string> MembersSet(Workflows.RunTimelineStepConfig config)
    {
        var defaults = System.Text.Json.JsonSerializer.Deserialize<Workflows.RunTimelineStepConfig>("{}", ConfigJson)
            ?? throw new InvalidOperationException("a default RunTimelineStepConfig could not be built");
        var set = new List<string>();
        foreach (var prop in typeof(Workflows.RunTimelineStepConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            string now = System.Text.Json.JsonSerializer.Serialize(prop.GetValue(config), ConfigJson);
            string was = System.Text.Json.JsonSerializer.Serialize(prop.GetValue(defaults), ConfigJson);
            // An empty list means the same as no list: a config that saves [] for a list it never set is not setting it.
            bool emptyList = (now == "[]" && was == "null") || (now == "null" && was == "[]");
            if (!emptyList && !string.Equals(now, was, StringComparison.Ordinal))
            {
                set.Add(prop.Name);
            }
        }
        return set;
    }

    /// <summary>
    /// How a stored compile config is read: web defaults with enums as words, the options the compile step itself reads
    /// <c>PlanConfigJson</c> with, so a config the compile can run is a config this inventory can read.
    /// </summary>
    public static readonly System.Text.Json.JsonSerializerOptions ConfigJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    /// <summary>
    /// Reads the members of a stored compile config (<paramref name="configJson"/>) that are set away from the defaults. Returns false
    /// when the config cannot be read (not an object, a value of the wrong kind): the caller must refuse then, never treat it as unset.
    /// An absent or empty config sets nothing (the compile reports that itself).
    /// </summary>
    public static bool TryMembersSet(string? configJson, out IReadOnlyList<string> members)
    {
        members = [];
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return true;
        }
        try
        {
            Workflows.RunTimelineStepConfig? config = System.Text.Json.JsonSerializer.Deserialize<Workflows.RunTimelineStepConfig>(configJson, ConfigJson);
            if (config is null)
            {
                return false;
            }
            members = MembersSet(config);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>What an unreadable config is called when no single setting can be named (the config as a whole is not an object).</summary>
    public const string WholeConfig = "the settings as a whole";

    /// <summary>
    /// The setting of <paramref name="configJson"/> that could not be read, named in the customer's words when the inventory has them, or null when the
    /// config reads (or sets nothing). A config that is not an object at all is <see cref="WholeConfig"/>.
    /// </summary>
    public static string? UnreadableSetting(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Workflows.RunTimelineStepConfig>(configJson, ConfigJson) is null ? WholeConfig : null;
        }
        catch (System.Text.Json.JsonException ex)
        {
            string[] path = (ex.Path ?? "$").Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (path.Length < 2)
            {
                return WholeConfig;
            }
            string member = path[1].Split('[')[0];
            string pascal = char.ToUpperInvariant(member[0]) + member[1..];
            return Labels.TryGetValue(pascal, out string? label) ? label : pascal;
        }
    }

    /// <summary>The customer-facing words for a member, or its name when it has no label.</summary>
    public static string LabelOf(string member) => Labels.TryGetValue(member, out string? label) ? label : member;

    /// <summary>A plain label per member, kept next to the inventory, shown when a start is refused for it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["RegionEffects"] = "hiding or changing an object in the picture",
        ["ColorGradePlan"] = "colour grade",
        ["EnableColorGrade"] = "colour grade",
        ["MediaOverlays"] = "pictures or videos shown over the film",
        ["MediaOverlayPlan"] = "pictures or videos shown over the film",
        ["GraphicsPlan"] = "on-screen titles and graphics",
        ["EnableGraphics"] = "on-screen titles and graphics",
        ["OverlayBoxColor"] = "colour of the title box",
        ["OverlayBoxHeightPct"] = "height of the title box",
        ["OverlayBoxWidthPct"] = "width of the title box",
        ["ProgramFadeInMs"] = "fade at the start of the video",
        ["ProgramFadeOutMs"] = "fade at the end of the video",
        ["ProgramAudioFadeInMs"] = "sound fade at the start of the video",
        ["ProgramAudioFadeOutMs"] = "sound fade at the end of the video",
        ["ProgramFadeColor"] = "colour of the start and end fades",
        ["MusicGainDb"] = "music volume",
        ["LoudnessTarget"] = "final loudness of the video",
        ["CensorLabels"] = "hiding named things in the picture",
        ["CensorStyle"] = "how hidden things are covered",
        ["CensorPadding"] = "margin around hidden things",
        ["CensorHoldSec"] = "how long hidden things stay covered",
        ["MaxOverlays"] = "number of on-screen titles",
        ["OverlayShortMs"] = "length of a short title",
        ["OverlayMediumMs"] = "length of a medium title",
        ["OverlayHoldMs"] = "length of a long title",
        ["OverlayFadeMs"] = "fade of on-screen titles",
        ["OverlayFontSizePct"] = "size of on-screen titles",
        ["MinOverlayCapHeightPct"] = "smallest readable title size",
        ["ClampedMinOverlayCapHeightPct"] = "smallest readable title size",
        ["OverlayFontColor"] = "colour of on-screen titles",
        ["MaxOverlayTextChars"] = "length of title text",
        ["MaxOverlaySubtextChars"] = "length of title subtext",
        ["TransitionPolicy"] = "transitions between shots",
        ["AudioSeamRampMs"] = "sound blend between shots",
        ["SoftCutMs"] = "length of soft cuts",
        ["DissolveMs"] = "length of dissolves",
        ["DipToBlackMs"] = "length of dips to black",
        ["DipCutMs"] = "length of dip cuts",
        ["MaxTransitionMs"] = "longest transition",
        ["MaxTransitionRatioPct"] = "share of the film given to transitions",
        ["MaxTransitionSegments"] = "number of transitions",
        ["EnableVoiceover"] = "voice-over",
        ["VoiceoverStepOrder"] = "voice-over",
        ["VoiceoverMode"] = "how the voice-over is mixed",
        ["VoiceoverDuckDb"] = "how far the film sound dips under the voice-over",
        ["VoiceoverDuckRampMs"] = "how fast the film sound dips under the voice-over",
        ["EnablePickups"] = "voice pick-up lines",
        ["PickupVoiceoverStepOrder"] = "voice pick-up lines",
        ["EnableSpanMotion"] = "motion on each shot",
        ["Reframes"] = "reframing",
        ["FollowSubject"] = "following the subject",
        ["EventMoves"] = "camera moves on events",
        ["FlashCues"] = "flashes",
        ["SpeedRamps"] = "speed ramps",
        ["CutOnEvents"] = "cutting on events",
        ["EnableMotion"] = "motion effects",
        ["MotionPlan"] = "motion effects",
        ["MaxMotionCues"] = "number of motion effects",
        ["SubjectSafeArea"] = "safe area around the subject",
        ["Dynamics"] = "pace of the edit",
        ["DynamicsPlan"] = "pace of the edit",
        ["EnableInserts"] = "screen inserts",
        ["MinInsertConfidence"] = "how sure a screen must be to get an insert",
        ["MaxInserts"] = "number of screen inserts",
        ["MaxInsertExprKeyframes"] = "detail of insert movement",
        ["InsertOverscan"] = "insert overscan",
        ["InsertSurface"] = "the surface inserts sit on",
        ["MinInsertCurvature"] = "how curved a surface may be for an insert",
        ["InsertMeshTolerancePx"] = "insert surface accuracy",
        ["MaxInsertMeshCells"] = "insert surface detail",
        ["EnableInsertMatte"] = "insert cut-outs",
        ["InsertContentProjectFileId"] = "the picture or video shown in screen inserts",
        ["InsertFit"] = "how insert content fits the screen",
        ["InsertReflections"] = "reflections on inserts",
        ["InsertContents"] = "the pictures or videos shown in screen inserts",
        ["InsertContentDips"] = "dips between insert content",
        ["InsertContentRef"] = "the picture or video shown in screen inserts",
        ["MixInsertAudio"] = "sound from screen inserts",
        ["InsertAudioGainDb"] = "volume of sound from screen inserts",
        ["GeneratedClips"] = "generated clips",
        ["EnableGeneratedClips"] = "generated clips",
        ["MaxGeneratedClips"] = "number of generated clips",
        ["GeneratedClipAudio"] = "sound of generated clips",
        ["LoudnessTarget"] = "final loudness",
        ["MaxMediaOverlays"] = "number of pictures or videos shown over the film",
        ["MediaOverlaySafeMargin"] = "margin around pictures or videos shown over the film",
        ["MediaOverlayCardAudioDefault"] = "sound of full-frame pictures or videos",
        ["MusicDucking"] = "music dipping under speech",
        ["MusicFitPolicy"] = "how the music fits the film length",
        ["MusicFadeInMs"] = "music fade in",
        ["MusicFadeOutMs"] = "music fade out",
        ["MusicBedQuietDb"] = "music level",
        ["MusicBedBalancedDb"] = "music level",
        ["MusicBedFeatureDb"] = "music level",
        ["MusicDuckLightDb"] = "music dipping under speech",
        ["MusicDuckNormalDb"] = "music dipping under speech",
        ["MusicDuckHeavyDb"] = "music dipping under speech",
        ["MusicDuckRampMs"] = "music dipping under speech",
        ["MinMusicLiftWindowMs"] = "music rising in speech gaps",
        ["MaxMusicLiftWindows"] = "music rising in speech gaps",
        ["MusicLiftMergeMs"] = "music rising in speech gaps",
        ["MaxSfxCueSeconds"] = "length of sound effects",
        ["SfxSubtleDb"] = "volume of sound effects",
        ["SfxNormalDb"] = "volume of sound effects",
        ["SfxStrongDb"] = "volume of sound effects",
        ["SfxLeadMs"] = "timing of sound effects",
        ["SfxLagMs"] = "timing of sound effects",
        ["SfxFadeOutMs"] = "fade of sound effects",
        ["CaptionStyle"] = "caption style",
        ["CaptionFontSizePct"] = "caption size",
        ["CaptionFontColor"] = "caption text colour",
        ["CaptionBoxColor"] = "caption box colour",
        ["CaptionHighlightColor"] = "caption highlight colour",
        ["CaptionFont"] = "caption font",
        ["CaptionPosition"] = "caption position",
        ["DesignSystemFonts"] = "brand fonts",
        ["DesignSystemColors"] = "brand colours",
        ["OutputFormat"] = "output format of the video",
        ["OutputFit"] = "how footage is fitted to the output format",
        ["SourceFits"] = "how each source is fitted to the output format",
        ["CanvasFill"] = "fill of the bars around footage",
        ["SourceInputProfiles"] = "input colour profile of sources",
        ["MuteSourceAudio"] = "muting the sound of the footage",
        ["SilenceTrim"] = "silence trimming that mutes quiet parts",
        ["AudioCodec"] = "audio codec",
        ["EncodeStage"] = "encoding stage",
        ["VideoCodec"] = "video codec",
        ["Preset"] = "encoding speed",
        ["Crf"] = "video quality setting",
        ["RateControl"] = "video bitrate limit",
        ["VideoBitrateKbps"] = "video bitrate",
        ["OutputFileName"] = "name of the video file",
        ["RegisterProjectFile"] = "saving the video to the project files"
    };
}
