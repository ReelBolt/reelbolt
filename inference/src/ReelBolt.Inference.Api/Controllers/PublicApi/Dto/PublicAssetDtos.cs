namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

/// <summary>One voice of a project. <c>kind</c> is <c>library</c> or <c>cloned</c>; a voice that cannot narrate says why in <c>unselectableReason</c>.</summary>
public sealed record PublicVoiceView(
    string Id, string Name, string? Description, string Kind, bool Selectable, string? UnselectableReason,
    DateTime? RetentionUntil, DateTime CreatedAt);

public sealed record PublicVoiceListView(IReadOnlyList<PublicVoiceView> Items);

/// <summary>One voice of the speech provider's public library: pass <c>voiceId</c> to add it to a project.</summary>
public sealed record PublicLibraryVoiceView(
    string VoiceId, string Name, IReadOnlyList<string> Languages, IReadOnlyList<string> Tags, bool PreviewAvailable);

public sealed record PublicVoiceLibraryView(IReadOnlyList<PublicLibraryVoiceView> Items, int Total, int Page, int PageSize);

/// <summary>Adds a public library voice to a project. A cloned voice is never created over the API.</summary>
public sealed record PublicAddLibraryVoiceRequest(string? VoiceId, string? Name);

/// <summary>The counts of the pictures, videos and recordings an avatar holds.</summary>
public sealed record PublicAvatarReferenceCounts(int Images, int Videos, int Audio);

/// <summary>
/// One avatar of a project. <c>kind</c> is <c>person</c> or <c>object</c>. A person's consent is recorded only by the user in the
/// app and is reported here (<c>selectable</c>, <c>unselectableReason</c>), never changed.
/// </summary>
public sealed record PublicAvatarView(
    string? Id, string Name, string Kind, string? Description, bool Selectable, string? UnselectableReason,
    bool? CoversPictures, PublicAvatarReferenceCounts? References, string? VariantOf, string? VariantLabel,
    string? VariantDescription, bool FromLibrary, string? KeepUntil);

/// <summary>A build that still runs in the background (a variant made by the picture model, an object pulled out of a video) or failed in the last day.</summary>
public sealed record PublicAvatarBuildView(string Name, string Kind, string State, string? Stage, string? Message);

/// <summary><c>mediaConsentRecorded</c> says whether the project's one-time agreement to send avatar media to AI providers is on file; only the user records it in the app.</summary>
public sealed record PublicAvatarListView(
    bool Available, IReadOnlyList<PublicAvatarView> Items, IReadOnlyList<PublicAvatarBuildView> Builds, bool MediaConsentRecorded);

public sealed record PublicLibraryAvatarView(
    string Name, string Kind, string? Description, bool Usable, string? UnusableReason,
    PublicAvatarReferenceCounts? References, string? KeepUntil, int UsedInProjects, bool? InThisProject,
    string? VariantOf, string? VariantLabel, string? VariantDescription, int? Variants);

public sealed record PublicAvatarLibraryView(bool Available, IReadOnlyList<PublicLibraryAvatarView> Items);

/// <summary>A project file an object avatar is made from, by its path in the project; <c>role</c> is Front, Angle, Detail or Motion.</summary>
public sealed record PublicAvatarFileRef(string? Path, string? Role);

/// <summary>
/// Makes an object avatar from project files. <c>statement</c> is the object statement of <c>locale</c>, verbatim: the member's own
/// confirmation that the files show no identifiable person. Without it the call is refused with the statement to confirm.
/// </summary>
public sealed record PublicCreateObjectAvatarRequest(
    string? Name, IReadOnlyList<PublicAvatarFileRef>? Files, string? Description, string? Locale, string? Statement);

public sealed record PublicExtractObjectRequest(
    string? Video, string? ObjectDescription, string? Name, string? Description, IReadOnlyList<double>? AtSeconds,
    string? Locale, string? Statement, bool? AllowMediaEgress, string? ConfirmationToken);

public sealed record PublicAvatarVariantRequest(
    string? Label, string? Description, IReadOnlyList<PublicAvatarFileRef>? Files, string? Instruction, bool? IncludeVideos,
    string? Locale, string? Statement, bool? AllowMediaEgress, string? ConfirmationToken);

public sealed record PublicImportLibraryAvatarRequest(string? Name);

/// <summary>
/// What an avatar action would do and cost, before anything is written. <c>free</c> is true when it costs no credits, otherwise
/// <c>credits</c> is the stated amount. Send <c>confirmationToken</c> with the same body to run it.
/// </summary>
public sealed record PublicAvatarEstimateView(
    string ConfirmationToken, string? Summary, bool Free, double? Credits, string? Name, string? Kind);

/// <summary>
/// The avatar a free action made or brought in (<c>created</c> / <c>imported</c>), or the background build a paid action started
/// (<c>started</c>, with its <c>state</c>); follow a build in the avatar list's <c>builds</c>.
/// </summary>
public sealed record PublicAvatarOutcomeView(
    bool Created, bool Imported, bool AlreadyImported, bool Started, string? Name, string? Kind, string? VariantOf, string? VariantLabel,
    string? State, int? Pictures, int? Videos, bool? FromLibrary);

public sealed record PublicSubjectClipSubject(string? AvatarId);

public sealed record PublicSubjectClipRequest(
    IReadOnlyList<PublicSubjectClipSubject>? Subjects, string? Prompt, Guid? CapabilityId, int? DurationSeconds, string? Ratio,
    string? Resolution, int? Takes, Guid? SpeechFileId, string? SubjectMode, bool? AllowMediaEgress);

public sealed record PublicSubjectClipEstimateView(
    bool BillingEnabled, double? Credits, double? CreditsHigh, double? BalanceCredits, bool Affordable, string? Path,
    bool StillIncluded, string? UnavailableReason, string? UnavailableCode);

public sealed record PublicSubjectClipStartedView(string ExecutionId, string State, double? Credits);

public sealed record PublicSubjectClipSubjectView(string Name, string Kind);

public sealed record PublicSubjectClipStatusView(
    string ExecutionId, string State, IReadOnlyList<string> OutputFileIds, string? Message, string? FailureCode,
    IReadOnlyList<PublicSubjectClipSubjectView> Subjects);

/// <summary>Cleans a file's audio. <c>target</c> is VoiceBasic, Hum, Wind, Hiss or Echo (free, on our own servers); a hosted AI target is refused with <c>NEEDS_CUSTOMER_OK</c> because the customer's consent is only given in the editor.</summary>
public sealed record PublicAudioCleanupRequest(string? Target, string? OutputKind, string? ConfirmationToken);

/// <summary>Enhances a video (upscale, slow motion, denoise, motion blur, extend). A hosted engine needs the project's existing consent; a route never records it.</summary>
public sealed record PublicVideoEnhanceRequest(
    string? Op, string? Engine, int? UpscaleFactor, int? TargetHeight, int? FrameMultiplier, string? DenoiseStrength,
    bool? KeepGrain, int? ShutterAngle, string? TargetAspect, double? MarginLeft, double? MarginRight, double? MarginTop,
    double? MarginBottom, string? Prompt, string? ConfirmationToken);

/// <summary>Puts an effect on an object found in a clip of a timeline. Needs the project's existing video-frame consent; a route never records it.</summary>
public sealed record PublicObjectEffectRequest(
    string? ObjectDescription, string? Effect, string? FileName, double? Strength, bool? EverythingExceptObject, string? ConfirmationToken);

/// <summary>Adds a picture or video over the film in the render plan step of a workflow.</summary>
public sealed record PublicMediaOverlayRequest(
    Guid? MediaFileId, string? Form, string? Anchor, string? Size, double? StartSec, double? EndSec, int? Opacity,
    string? CardAudio, string? Audio, string? AudioLevel);

/// <summary>What a media action would do and cost before it starts. Send <c>confirmationToken</c> with the same body to run it.</summary>
public sealed record PublicMediaEstimateView(
    string ConfirmationToken, string? Summary, bool Free, double? Credits, bool? Hosted, string? Source, double? Seconds);

/// <summary>A media action that was accepted: the run to follow, or for an object effect the <c>status</c> (<c>queued</c>, <c>added</c>, <c>needs_review</c>, <c>not_added</c>).</summary>
public sealed record PublicMediaStartedView(
    string? ExecutionId, string? State, string? Status, string? Summary, bool? Hosted, double? Credits, string? Target, string? Source);

public sealed record PublicMediaOverlayView(string WorkflowId, int StepOrder, string? StepLabel, string? MediaFileName, string? Form);
