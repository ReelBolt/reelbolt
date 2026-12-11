using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Briefs;

/// <summary>What a group of source files is for. <b>APPEND ONLY</b> - persisted by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RunBriefFileRole>))]
public enum RunBriefFileRole
{
    Video,
    Code,
    Music,
    Sfx,
    Image,
    Document,

    /// <summary>What goes on a tracked screen (green-screen app): one picture or video. Appended.</summary>
    InsertContent,

    /// <summary>Pictures or videos to show over the film (transitional overlay): at most four. Appended.</summary>
    Overlay
}
