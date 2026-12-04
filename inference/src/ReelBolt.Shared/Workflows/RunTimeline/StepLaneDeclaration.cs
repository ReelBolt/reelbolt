using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The lanes a timeline step declares it reads and writes (docs/design/shared-project-engine.md "Lanes and the
/// dependency graph"). They live under a top-level <c>lanes</c> member of the step's <c>InputMappingJson</c>:
/// <c>{"lanes":{"reads":["cut","grade"],"writes":["grade"]}}</c>. Members are append-only; names are the
/// <see cref="TimelineLane"/> names, matched case-insensitively.
/// <para>
/// A step with no <c>lanes</c> member is <b>undeclared</b>: for the dependency graph it reads and writes every lane,
/// so every existing workflow keeps its behaviour, but for authority it writes NOTHING (<see cref="WriteAuthority"/>:
/// no timeline write tool is granted). A step that declares only one of the two lists is declared; the other list is empty.
/// A name that is not a lane is ignored here and reported by <see cref="Unknown"/> (the lint rule).
/// </para>
/// </summary>
public sealed record StepLaneDeclaration(
    bool Declared,
    IReadOnlySet<TimelineLane> Reads,
    IReadOnlySet<TimelineLane> Writes,
    IReadOnlyList<string> Unknown,
    IReadOnlySet<TimelineLane>? ExplicitReadLanes = null,
    IReadOnlyList<LaneMember>? MemberList = null)
{
    /// <summary>
    /// What the step may WRITE, for the tool grant and the commit check: authority fails closed. An undeclared step
    /// has none (and so is granted no timeline write tool), unlike the dependency graph, where an undeclared step
    /// counts as reading and writing every lane ("when in doubt, it depends"). Pass this as
    /// <c>TimelineCommitRequest.WritableLanes</c>.
    /// </summary>
    public IReadOnlySet<TimelineLane> WriteAuthority => Declared ? Writes : EmptyLanes;

    /// <summary>True when the step declares at least one lane it may write: the only steps granted a write tool.</summary>
    public bool CanWriteTimeline => WriteAuthority.Count > 0;

    private static readonly IReadOnlySet<TimelineLane> EmptyLanes = new HashSet<TimelineLane>();

    /// <summary>The lanes the step names in <c>reads</c> itself, without the implicit <c>cut</c> edge.</summary>
    public IReadOnlySet<TimelineLane> ExplicitReads => ExplicitReadLanes ?? Reads;

    /// <summary>
    /// A <c>Parallel</c> step's members, from <c>lanes.members</c> (<c>[{"reads":[..],"writes":[..]}, ..]</c>); empty
    /// for any other step. The step's own <see cref="Reads"/> and <see cref="Writes"/> are the union of its members and
    /// of its top-level lists.
    /// </summary>
    public IReadOnlyList<LaneMember> Members => MemberList ?? [];

    public const string MemberName = "lanes";

    private static readonly IReadOnlySet<TimelineLane> AllLanes = new HashSet<TimelineLane>(Enum.GetValues<TimelineLane>());

    /// <summary>The undeclared answer: every lane, read and written.</summary>
    public static StepLaneDeclaration Undeclared { get; } = new(false, AllLanes, AllLanes, []);

    /// <summary>
    /// What <paramref name="step"/> declares. A declared step also reads <c>cut</c> when it reads or writes any
    /// clip-anchored lane (the implicit edge of the design), so <see cref="Reads"/> is already the effective set.
    /// </summary>
    public static StepLaneDeclaration Read(WorkflowStep step) => Parse(step.InputMappingJson);

    public static StepLaneDeclaration Parse(string? inputMappingJson)
    {
        if (string.IsNullOrWhiteSpace(inputMappingJson))
            return Undeclared;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(inputMappingJson) as JsonObject;
        }
        catch (JsonException)
        {
            return Undeclared;
        }

        JsonObject? lanes = root is null ? null : FindIgnoreCase(root, MemberName) as JsonObject;
        if (lanes is null)
            return Undeclared;

        List<string> unknown = [];
        HashSet<TimelineLane> reads = ReadList(lanes, "reads", unknown);
        HashSet<TimelineLane> writes = ReadList(lanes, "writes", unknown);

        List<LaneMember> members = [];
        if (FindIgnoreCase(lanes, "members") is JsonArray memberArray)
        {
            foreach (JsonNode? node in memberArray)
            {
                if (node is not JsonObject member)
                    continue;
                HashSet<TimelineLane> memberReads = ReadList(member, "reads", unknown);
                HashSet<TimelineLane> memberWrites = ReadList(member, "writes", unknown);
                members.Add(new LaneMember(memberReads, memberWrites));
                reads.UnionWith(memberReads);
                writes.UnionWith(memberWrites);
            }
        }

        HashSet<TimelineLane> explicitReads = [.. reads];
        // A step sees the lanes it writes: it must read back its own items to revise or remove them.
        reads.UnionWith(writes);
        if (reads.Any(TimelineLanes.IsClipAnchored) || writes.Any(TimelineLanes.IsClipAnchored))
            reads.Add(TimelineLane.Cut);

        return new StepLaneDeclaration(true, reads, writes, unknown, explicitReads, members);
    }

    /// <summary>
    /// Exact, case-insensitive match against the lane names. Never <c>Enum.TryParse</c>, which also accepts numbers,
    /// comma lists and undefined values.
    /// </summary>
    public static bool TryParseLane(string? text, out TimelineLane lane)
    {
        lane = default;
        if (text is null)
            return false;
        foreach (string name in Enum.GetNames<TimelineLane>())
        {
            if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
            {
                lane = Enum.Parse<TimelineLane>(name);
                return true;
            }
        }

        return false;
    }

    private static HashSet<TimelineLane> ReadList(JsonObject lanes, string name, List<string> unknown)
    {
        HashSet<TimelineLane> result = [];
        JsonNode? member = FindIgnoreCase(lanes, name);
        if (member is null)
            return result;
        if (member is not JsonArray array)
        {
            // A present value that is not a list is a declaration that cannot be read: reported, never ignored.
            unknown.Add("(not a list)");
            return result;
        }

        foreach (JsonNode? item in array)
        {
            string? text = item is JsonValue v && v.TryGetValue(out string? s) ? s : null;
            if (TryParseLane(text, out TimelineLane lane))
                result.Add(lane);
            else
                unknown.Add(text ?? "(not a word)");
        }

        return result;
    }

    private static JsonNode? FindIgnoreCase(JsonObject obj, string name)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }

        return null;
    }
}

/// <summary>One member of a <c>Parallel</c> step's lane declaration.</summary>
public sealed record LaneMember(IReadOnlySet<TimelineLane> Reads, IReadOnlySet<TimelineLane> Writes);

/// <summary>Which step types can write timeline lanes: everything that hosts an agent or changes the film.</summary>
public static class LaneWriters
{
    /// <summary>
    /// True for every step type except the ones that only read or compute outside the timeline. An undeclared step of
    /// one of these types counts as writing every lane in the dependency graph ("when in doubt, it depends"), so a
    /// new step type is a writer until it is listed here.
    /// </summary>
    public static bool IsWriterType(StepType type) => type is not (StepType.Conditional or StepType.Extract
        or StepType.VideoAnalyze or StepType.ThumbnailGenerate or StepType.DesignSystem or StepType.ExtractFrame
        or StepType.TimelineRender);
}
