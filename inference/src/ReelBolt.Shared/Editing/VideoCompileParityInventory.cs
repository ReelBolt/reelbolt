namespace ReelBolt.Shared.Editing;

/// <summary>What the timeline render does with one <c>VideoCompileStepConfig</c> member.</summary>
public enum ParityStatus
{
    /// <summary>The timeline render carries it.</summary>
    Parity = 0,

    /// <summary>The timeline render does not carry it, on purpose; the entry says why.</summary>
    NotCarried = 1,

    /// <summary>Not decided or not built yet. The parity report lists these.</summary>
    Open = 2,
}

/// <summary>One inventory row. <paramref name="Approximation"/> is set where a slice declared an approximation for the member.</summary>
public sealed record ParityInventoryEntry(string Member, ParityStatus Status, string Reason, string? Approximation = null);

/// <summary>
/// Reflection inventory: every public member of <c>VideoCompileStepConfig</c> is decided here as parity, notCarried (with a
/// reason) or open. <c>ParityCheckTests</c> fails on a member with no entry and on a stale entry, so a new member
/// breaks the build until it is decided. Starting point is <see cref="LineageConfigCoverage"/> (mapped = parity, irrelevant =
/// notCarried, fallback and marked = open); the declared approximations override it.
/// </summary>
public static class VideoCompileParityInventory
{

    public static readonly IReadOnlyDictionary<string, ParityInventoryEntry> Entries = Build();


    /// <summary>
    /// The members <paramref name="config"/> sets away from the defaults (a default config is the record read from an empty object),
    /// compared by their JSON form. Read from the config itself, never typed.
    /// </summary>
    public static IReadOnlyList<string> MembersSet(Workflows.VideoCompileStepConfig config)
    {
        var defaults = System.Text.Json.JsonSerializer.Deserialize<Workflows.VideoCompileStepConfig>("{}", ConfigJson)
            ?? throw new InvalidOperationException("a default VideoCompileStepConfig could not be built");
        var set = new List<string>();
        foreach (var prop in typeof(Workflows.VideoCompileStepConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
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
    /// <c>VideoCompileConfigJson</c> with, so a config the compile can run is a config this inventory can read.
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
            Workflows.VideoCompileStepConfig? config = System.Text.Json.JsonSerializer.Deserialize<Workflows.VideoCompileStepConfig>(configJson, ConfigJson);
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

    /// <summary>The members of <paramref name="members"/> whose status is Open, in name order.</summary>
    public static IReadOnlyList<string> OpenOnly(IEnumerable<string> members) =>
        [.. members.Where(m => Entries.TryGetValue(m, out var e) && e.Status == ParityStatus.Open).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal)];

    /// <summary>The customer-facing words for a member, or a spaced-out form of its name when it has no label (a test requires every Open member to have one).</summary>
    public static string LabelOf(string member) => Labels.TryGetValue(member, out string? label) ? label : member;

    /// <summary>A plain label per member that can be Open, kept next to the inventory, shown when a start is refused for it.</summary>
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

    private static Dictionary<string, ParityInventoryEntry> Build()
    {
        var map = new Dictionary<string, ParityInventoryEntry>(StringComparer.Ordinal);

        void Add(ParityStatus status, string reason, string? approx, params string[] members)
        {
            foreach (string m in members)
            {
                if (!map.TryAdd(m, new ParityInventoryEntry(m, status, reason, approx)))
                {
                    throw new InvalidOperationException($"inventory lists '{m}' twice");
                }
            }
        }

        // ---- parity: the timeline render carries it ----
        Add(ParityStatus.Parity, "carried into the document or its own tracks (LineageConfigCoverage mapped)", null,
            "AnalysisStepResultId", "MusicPlan", "MusicTrackProjectFileId", "EnableMusic",
            "SfxPlan", "EnableSfx", "MaxSfxCues",
            "EnableCaptions", "CaptionMaxCharsPerCue", "MaxCaptionCues", "CaptionSource", "CaptionTranslationStepOrder");

        Add(ParityStatus.Parity, "each burned caption is drawn as the compile drew it: the compile's style, resolved size, resolved font (a brand-replaced face included), text, box and highlight colours, band rectangle, text inset and position are kept from the compile and laid on the caption clip, and a karaoke line is one clip per spoken word carrying that word's spoken prefix in the highlight colour; CaptionLookKeptDataTests proves the kept values and the fold, a mutation of any one fails it, and CaptionParityRealFfmpegTests compares the compile's and the timeline's caption frames on a two-compile baseline", null,
            "CaptionStyle", "CaptionFontSizePct", "CaptionFontColor", "CaptionBoxColor", "CaptionPosition", "CaptionHighlightColor", "CaptionFont");

        Add(ParityStatus.Parity, "the music bed is the clip of its track the compile resolved: its level and its dip under speech (the dipped level except over the lift windows, with the compile's ramp), its fade-in and fade-out, where it stops playing, and the track repeated end to end when the compile loops it, all kept from the compile, with its fades laid as afade so they match the compile's own ramp; known difference: the sole-soundtrack limiter is not laid", null,
            "MusicDucking", "MusicFitPolicy",
            "MusicFadeInMs", "MusicFadeOutMs", "MusicBedQuietDb", "MusicBedBalancedDb", "MusicBedFeatureDb", "MusicDuckLightDb",
            "MusicDuckNormalDb", "MusicDuckHeavyDb", "MusicDuckRampMs", "MinMusicLiftWindowMs", "MaxMusicLiftWindows", "MusicLiftMergeMs");

        Add(ParityStatus.Parity, "each sound-effect cue is an audio clip of its file at the level (subtle, normal or strong), the start the compile resolved (the anchor's mapped moment with its lead or lag), play length (capped at the compile's cue length) and fade-out the compile resolved, kept from the compile", null,
            "MaxSfxCueSeconds", "SfxSubtleDb", "SfxNormalDb", "SfxStrongDb", "SfxLeadMs", "SfxLagMs", "SfxFadeOutMs");

        Add(ParityStatus.Parity, "a drawn graphic is a band title drawn through the compile's own drawtext builder (box, band, text, subtext, fade)", null,
            "GraphicsPlan", "EnableGraphics", "OverlayBoxColor", "OverlayBoxHeightPct", "OverlayBoxWidthPct",
            "MaxOverlays", "OverlayShortMs", "OverlayMediumMs", "OverlayHoldMs", "OverlayFadeMs", "OverlayFontSizePct", "MinOverlayCapHeightPct", "ClampedMinOverlayCapHeightPct",
            "OverlayFontColor", "MaxOverlayTextChars", "MaxOverlaySubtextChars");

        Add(ParityStatus.Parity, "a picture or video over the film is a media clip placed as the compile places it (card or inset, box, margin, border, opacity, window, loop); known difference: a looping video whose rate is not the film's starts each loop exactly as the compile does, and a frame inside a loop can sit one film frame from the compile's; a still picture is held for its whole window, under a speed ramp too", null,
            "MediaOverlays", "MediaOverlayPlan", "MaxMediaOverlays", "MediaOverlaySafeMargin");

        Add(ParityStatus.Parity, "a card that mutes the film's sound puts every program audio track 60 dB down (the render's mute floor, which is not the compile's exact silence) over its window with a 50 ms edge each side; an overlay's own sound plays after it", null,
            "MediaOverlayCardAudioDefault");

        Add(ParityStatus.Parity, "the final loudness is the render's own two-pass normalisation to the compile's target (social -14, web -16, broadcast -23), the compile's web default for a music bed included; known differences: a program with nothing mixed in is delivered in its source's channel layout (mono stays mono, 5.1 stays 5.1, anything mixed in is stereo) as the compile delivers it, and with a target the true peak comes out lower than the compile's by up to 1 dB in stereo, 1.2 dB in mono and 2.3 dB in 5.1, because the compile encodes the sound twice after normalising and the render once; the integrated loudness agrees within 0.2 LU", null,
            "LoudnessTarget");

        Add(ParityStatus.Parity, "the start and end fades of the whole program are the document's program fades, drawn with the compile's own filters (picture last before the privacy blank, sound last before the loudness target)", null,
            "ProgramFadeInMs", "ProgramFadeOutMs", "ProgramAudioFadeInMs", "ProgramAudioFadeOutMs", "ProgramFadeColor");
        Add(ParityStatus.Parity, "each seam the compile resolved is laid where it cuts: a blend overlaps the two clips (the program is as short as the compile's) with the compile's own transition word, a dip fades both pictures to black and back, a sound ramp fades the sound out and in; fades are whole frames, so a dip or a ramp differs from the compile's by at most half a frame. A joined or split stretch has a clip of its own, laid from the compile's kept resolved spans, so its seams are placed; seams into generated clips, seam bridges, cold opens and end cards come with the generated-clips slice", null,
            "TransitionPolicy", "AudioSeamRampMs", "SoftCutMs", "DissolveMs", "DipToBlackMs", "DipCutMs", "MaxTransitionMs",
            "MaxTransitionRatioPct", "MaxTransitionSegments");
        Add(ParityStatus.Parity, "the music level the compile was told is the music clip's own gain, kept from the compile", null, "MusicGainDb");
        Add(ParityStatus.Parity, "each voice-over or pick-up line is an audio clip of its own file where the compile placed it, the film's sound under it is dipped or silenced with the compile's own gain (depth, ramp and windows kept from the compile, laid as keys on the cut's sound), and a line that runs past the last picture is followed by a held last picture as long as the compile held it; known differences: (1) inside a silenced window the render's floor is 60 dB under the film's level, not exact silence; (2) an edge sits on a whole frame (up to half a frame from the compile's); (3) a voice line moved later in the editor does not move its dip; (4) the held last picture matches the compile's within one frame in length", null,
            "EnableVoiceover", "VoiceoverStepOrder", "VoiceoverMode", "VoiceoverDuckDb", "VoiceoverDuckRampMs", "EnablePickups", "PickupVoiceoverStepOrder");
        Add(ParityStatus.Parity, "each region effect the compile resolved is carried to the run timeline (its effect, strength, feather, opacity, target tracks and window) and laid through the compile's own effect builder on the cut clips its masks follow, so the object region is affected at the same frames and the rest of the frame is untouched; known difference: an effect window's ends sit on whole frames (up to half a frame from the compile's); RegionEffectsCarryTests proves the carry and TimelineRenderRegionEffectRealFfmpegTests the render", null, "RegionEffects");
        Add(ParityStatus.Parity, "each censor target the compile resolved is carried to the run timeline as a labelled region (its label, style, padding, hold, source window and tracked boxes) and the render obscures exactly that box through the compile's own censor builder, so the same frames are obscured and the rest of the frame is untouched; a target the carry cannot resolve keeps its whole window blank, and a preview blanks each carried region whole; known difference: a carried region's window ends sit on whole frames and a carried box on the document's frame grid; CensorRegionCarryTests proves the carry and TimelineRenderCensorRegionRealFfmpegTests the render", null,
            "CensorLabels", "CensorStyle", "CensorPadding", "CensorHoldSec");


        Add(ParityStatus.Parity, "each camera move the compile resolved (a hand-written reframe, a follow, an event move) is carried as the compile's own key times, zoom and centre on the clip's source clock and rendered with the compile's own fps,zoompan crop on the source window before the fit (MediaClip.ReframeZoompan), so the picture is the compile's frame at every sampled time, eased ones included: MotionCarryTests and MotionParityRealFfmpegTests (SSIM 0.999, PSNR 52.4 dB against the two-compile baseline)", null,
            "Reframes", "FollowSubject", "EventMoves");
        Add(ParityStatus.Parity, "each flash the compile resolved is a keyed flash generator over the event's own window with the compile's colour, peak and half-peak step: VideoCompileNarrationAndFormatTests.Real_ffmpeg_a_slow_motion_ramp_and_a_flash_render_alike_through_the_compile_and_the_timeline", null,
            "FlashCues");
        Add(ParityStatus.Parity, "each speed ramp the compile resolved retimes the finished program at the event with the compile's own ramp, strength and span tables, and the sound follows it: VideoCompileNarrationAndFormatTests.Real_ffmpeg_a_slow_motion_ramp_and_a_flash_render_alike_through_the_compile_and_the_timeline", null,
            "SpeedRamps");
        Add(ParityStatus.Parity, "a cut the compile placed on an event resolves through the compile's own event lookup before the kept spans are written — an event inside speech moves to the nearest silence gap, never into the word — and the fold lays exactly those kept spans: ResolveRunTimelineCutParityRealFfmpegTests.A_cut_on_an_event_resolves_through_the_compiles_event_lookup_instead_of_being_refused and A_cut_on_an_event_inside_speech_moves_to_the_silence_gap_as_the_compile_does", null,
            "CutOnEvents");
        Add(ParityStatus.NotCarried, "motion planning input; the cues the compile accepted are the resolved reframes, flashes and ramps the run timeline lays (MotionCarryTests), and the plan itself has no separate effect", null,
            "EnableMotion", "MotionPlan", "MaxMotionCues");
        Add(ParityStatus.NotCarried, "reserved member with no effect: the compile reads no span motion from it (ramps and moves carry the motion), so setting it changes nothing the run timeline shows", null,
            "EnableSpanMotion");


        // ---- declared approximations: carried only approximately or not yet, named by the slice that declared them ----
        Add(ParityStatus.Parity, "the colour grade plan's four words are the document's program grade and the render maps them through the compile's own ColorGradeFilterBuilder chain: N7 CutPlanningParityRealFfmpegTests.A_colour_grade_plan_makes_the_timeline_film_match_the_compiles_grade compares the compile's film and the timeline of the same run with real ffmpeg", null,
            "ColorGradePlan", "EnableColorGrade");

        Add(ParityStatus.Parity, "the brand font replaces the caption font inside the compile when the config opts in: the resolved face is kept in the caption look and laid with that face's own bundled file; BrandLookCarryTests proves the derivation reaches the look and CaptionParityRealFfmpegTests renders the kept face against the compile", null,
            "DesignSystemFonts");
        Add(ParityStatus.Parity, "the brand palette replaces the compile's title text and box colours when the config opts in: the replaced colours are kept in the title look and drawn by the run timeline; BrandLookCarryTests proves the derivation reaches the look the fold lays", null,
            "DesignSystemColors");
        Add(ParityStatus.Parity, "the run timeline starts on the compile's own canvas and lays each clip through the compile's fit: the fixed output format's platform size (or the canonical source's size, and a chosen resolution), each source's own fit (Crop/Subject as the cover transform that shows the same window, Pad as the same pad) and SourceFits overrides; a source a motion-plan cue reframes is refused by name at the resolver when the run's format would also fit it, and an identity fit proceeds; FormatFitCarryTests proves the carry and FormatFitParityRealFfmpegTests the real-ffmpeg picture",
            "a clip a carried reframe owns keeps the reframed source framing and the format's fit is not composed with it: measured between the compile and the timeline with real ffmpeg at SSIM 0.70 and PSNR 14.2 dB (the timeline letterboxes where the compile covers); FormatFitParityRealFfmpegTests.A_reframe_plus_a_non_native_format_measures_its_known_difference",
            "OutputFormat", "OutputFit", "SourceFits");
        Add(ParityStatus.Parity, "a padded clip's bars are filled by a blurred cover of the same picture, laid under the cut on its own track",
            "the Pad blurred fill is laid as editor blur effects and a colour grade rather than the compile's single gblur sigma 40 and eq brightness -0.08 chain: measured within 6 of 255 per channel on the blurred bar's body and within 21 where the blur crosses the source seam (the picture itself within 6 of 255); FormatFitParityRealFfmpegTests.A_vertical_run_matches_the_compiles_canvas_crop_window_and_bars",
            "CanvasFill");
        Add(ParityStatus.Parity, "with MuteSourceAudio on, the cut's linked sound clip is not laid, so the film's own sound never reaches the program; FormatFitCarryTests.Muted_source_sound_lays_no_sound_clip_for_the_cut", null,
            "MuteSourceAudio");
        Add(ParityStatus.Parity, "a source's named camera profile the compile applied is the clip's own input profile, so the render converts it at the start of the leg as the compile does; an automatic choice needs the compile's decode probe (the resolver runs before it), so it is refused by name at the resolver rather than laid from a guess", null,
            "SourceInputProfiles");

        Add(ParityStatus.Parity, "each shot the subject safe area pads is carried on its resolved span as the compile's own uniform scale (the safe-box fit over the canvas fit) and the fold lays it as the clip's transform scale, so the whole picture sits inside the compile's margin, centred, exactly where the compile put it: DynamicsParityRealFfmpegTests.A_safe_area_pad_puts_the_picture_in_the_same_box_on_the_timeline measures the same picture box on the compile and the timeline; known difference: a blurred safe-area fill is not laid (the CanvasFill entry is open)", null,
            "SubjectSafeArea");
        Add(ParityStatus.Parity, "the compiler resolves dynamics punches, speeds, one-frame strobes and whip seams; the run timeline lays the punches (reframes), the speeds (each span's playback rate and length), the strobes (a one-frame white or black flash generator on the span's own program frame) and the whips (each span's last and first frames slide horizontally with a sideways Gaussian blur, carried as the clip's own whip value and rendered with the compile's own scroll and gblur at the compile's frames, duration-neutral so no cut moves): DynamicsCarryTests proves the carry and DynamicsParityRealFfmpegTests the render", null,
            "Dynamics", "DynamicsPlan");
        Add(ParityStatus.Parity, "each screen insert the compile composited is an insert clip over its program window with the compile's tracked quad per frame, its matte, its reflections and the sound its content carries; a selection setting shapes what the compile resolves and the resolved list reaches the document unchanged, proven by InsertCarryTests and InsertParityRealFfmpegTests", null,
            "EnableInserts", "MinInsertConfidence", "MaxInserts", "MaxInsertExprKeyframes", "InsertOverscan", "EnableInsertMatte",
            "InsertContentProjectFileId", "InsertReflections", "InsertContents", "InsertContentRef", "MixInsertAudio", "InsertAudioGainDb");

        Add(ParityStatus.Parity, "the compile's own resolved surface mesh is kept on the insert as every tracked frame's control grid (whatever InsertSurface, MinInsertCurvature, InsertMeshTolerancePx and MaxInsertMeshCells chose upstream) and the fold lays it as the insert's mesh surface, rendered by the compile's own ScreenInsertMeshFilterBuilder cells: a moving curved plate is laid on the same frames as the compile's mesh; InsertCarryTests proves the carry and InsertParityRealFfmpegTests.A_moving_mesh_surface_lands_on_the_same_pixels_as_the_compiles_own_cells the render", null,
            "InsertSurface", "MinInsertCurvature", "InsertMeshTolerancePx", "MaxInsertMeshCells");
        Add(ParityStatus.Parity, "the content fit the compile resolved (stretch, or a contain pad or cover crop to its target box, plus the matted overscan pad the compile appended) is kept typed on the insert and laid with the compile's own InsertContentFitFilter pad/crop before the warp: InsertCarryTests proves the carry and InsertParityRealFfmpegTests.A_contain_content_fit_lands_on_the_same_pixels_as_the_compiles_own_pad the render", null,
            "InsertFit");
        Add(ParityStatus.Parity, "the compile's dip treatment of the insert's video content (Freeze or Cut) is kept on the insert and the run timeline render reproduces the derived-content stage before compositing: ffmpeg blackdetect with the compile's own thresholds (d=0.08:pic_th=0.98:pix_th=0.10), then a re-encoded video-only copy substituted for the insert's content, derived once per (content file, thresholds, treatment) and cached; content with no black, mostly-black content and a failed re-encode keep the original bytes, and an unreadable content file is refused by name; InsertCarryTests proves the carry and InsertContentDipsParityRealFfmpegTests the real-ffmpeg picture and timing", null,
            "InsertContentDips");
        Add(ParityStatus.Parity, "each delivered generated clip is registered as a project file and carried in the compile's resolved spans with its kind, file, output window and audio: a cutaway is a picture replacement over its anchor window with the film's sound left alone, a cold open and an end card are picture segments before and after the body, and a seam bridge is spliced before its anchor within MaxSeamBridgeMs, picture only, and a generated screen-content clip is registered as a project file and composited through the tracked-insert path over its program window; known differences: a generated clip's own audio follows the render's mix stage and a cutaway's picture uses the source file rather than the compile's normalized copy", null,
            "GeneratedClips", "EnableGeneratedClips", "MaxGeneratedClips");

        Add(ParityStatus.Parity, "each generated clip's own sound follows the compile: a cold open or end card plays its own audio under Auto and Keep (the compile's dialogue and ambience) and is muted under Mute, a cutaway is picture only so the film's own sound is left alone, and a seam bridge is picture only; GeneratedClipCarryTests proves the carry, and GeneratedClipParityRealFfmpegTests renders a generated screen insert but not a clip's own audio, which is carried and not yet rendered", null,
            "GeneratedClipAudio");

        // ---- notCarried: no effect on what the seeded document shows ----
        Add(ParityStatus.NotCarried, "cut planning input; the compile resolves it upstream and the run timeline keeps the result: N18 CutPlanningParityRealFfmpegTests.A_length_targeting_setting_keeps_the_timeline_on_the_compiles_stretches_and_film proves the compile and the timeline of one input lay the same kept stretches and film", null,
            "TargetDurationSec", "TargetDurationMode", "KeepWholeSources", "MinSegmentMs", "MaxSegments", "SnapCutsToSpeech");
        Add(ParityStatus.Parity, "the compile's SilenceTrim Mute silences the source and dialogue sound before any music mix: the compile's own output mute spans are kept on the cut's dialogue track as the document's muted spans and the render's audio mix silences exactly them, so the run renders the same quiet gaps as the compile's Mute_leaves_the_picture_alone_and_silences_the_compiled_output; Remove, Cap and Pad are already in the kept spans the run timeline keeps (VideoCompileStepExecutorTests.Remove_trims_the_whole_gap_out_of_the_kept_span, Cap_keeps_the_max_gap_split_evenly_mid_silence and Pad_keeps_the_pad_either_side_of_the_speech), and TimelineSilenceMuteCarryTests proves the carry and the render", null,
            "SilenceTrim");
        Add(ParityStatus.NotCarried, "cut planning input; the order is in the kept spans the compile writes to the run timeline: N18 CutPlanningParityRealFfmpegTests.An_ordering_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null,
            "KeepOrder", "AllowEditorOrder", "ReorderPermitted");
        Add(ParityStatus.NotCarried, "cut planning input; the compile snaps the spans and keeps the result: N18 CutPlanningParityRealFfmpegTests.A_beat_sync_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null, "BeatSync");
        Add(ParityStatus.NotCarried, "cut planning input; the selected takes are already in the kept spans: N18 CutPlanningParityRealFfmpegTests.A_take_selection_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null, "TakeSelection");
        Add(ParityStatus.NotCarried, "cut planning input; the compile snaps the cuts before it writes them: N18 CutPlanningParityRealFfmpegTests.A_snapping_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null,
            "AllowKeyframeSnapping", "SectionBreakGapMs");
        Add(ParityStatus.NotCarried, "cut planning input; a generated seam bridge is already in the kept spans: N18 CutPlanningParityRealFfmpegTests.A_seam_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null, "MaxSeamBridgeMs");
        Add(ParityStatus.NotCarried, "cut planning input; the compile pads and checks the spans before it writes them: N18 CutPlanningParityRealFfmpegTests.A_padding_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null,
            "PrePaddingMs", "PostPaddingMs", "Expect");
        Add(ParityStatus.NotCarried, "analysis wiring; it names the inputs the compile reads, and the run timeline keeps the resolved spans: N18 CutPlanningParityRealFfmpegTests.An_analysis_wiring_setting_keeps_the_timeline_on_the_compiles_stretches_and_film", null,
            "Version", "Decision", "AnalysisStepOrder", "Mode");

        Add(ParityStatus.NotCarried, "mapped into the run-timeline render's Encode contract by NewEngine.CarryEncodeSettings, the compile's own defaults (Crf 20, veryfast) carried too: N18 EncoderCarryTests.A_mapped_encoder_setting_reaches_the_converteds_render_config and The_compiles_default_encode_is_carried_not_the_renders_own_default", null,
            "RateControl", "VideoBitrateKbps", "Crf", "Preset", "VideoCodec");
        Add(ParityStatus.NotCarried, "mapped onto the run-timeline render's delivery seam by NewEngine.CarryEncodeSettings, under the compile's own sanitized name, and named and registered through the render's own API-side publish: N18 EncoderCarryTests and EncoderDeliveryApiTests", null,
            "OutputFileName", "RegisterProjectFile");
        Add(ParityStatus.Parity, "the delivered sound is the compile's own codec word, carried by NewEngine.CarryEncodeSettings into the render's Encode contract: aac and libmp3lame are muxed with the same ffmpeg encoder the compile names; a copy against the render's mixed program, and MP3 in the audio-only preset's .m4a container, are accepted, the default AAC is encoded, and the step output carries a visible warning (a plain sentence and a stable code) rather than failing or staying silent; AudioEncodeSettingsParityRealFfmpegTests compares the compile's and the timeline's delivered stream on a two-compile baseline, per codec, and proves the warning and delivered codec for both ignored values", null, "AudioCodec");
        Add(ParityStatus.Parity, "the render is the run's one encode, carried by NewEngine.CarryEncodeSettings as the Final stage when any compile names Final (or none names a stage); a run whose compiles all name Plan carries the render's Plan stage, which resolves the timeline and delivers no file exactly as the compile's Plan stage does, so the same setting delivers the same stream properties (or none) on both engines; AudioEncodeSettingsParityRealFfmpegTests proves the delivered stream per stage", null, "EncodeStage");
        Add(ParityStatus.NotCarried, "internal selector with no customer path: the snapshot sets shadowTimeline/shadowOnly and the switch decides; no recipe carries them", null, "ShadowTimeline", "ShadowOnly");

        return map;
    }
}
