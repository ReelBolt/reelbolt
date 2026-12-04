using System.Security.Claims;
using System.Text.Json;

namespace ReelBolt.Inference.Api.Services.Assistant.McpListings;

/// <summary>The outcome of working out which MCP directory listing a request belongs to.</summary>
public enum McpListingKind
{
    /// <summary>Neither the claim nor the header is present: today's full catalog, unchanged.</summary>
    None,

    /// <summary>A known listing id: serve only what that listing allows.</summary>
    Listing,

    /// <summary>A listing was named but is malformed or unknown: serve nothing (fail closed).</summary>
    Unknown,

    /// <summary>The claim and the header name different listings: the request is refused with a 403.</summary>
    Mismatch,
}

/// <param name="Kind">What the request carried.</param>
/// <param name="ListingId">The listing id when <paramref name="Kind"/> is <see cref="McpListingKind.Listing"/>.</param>
public readonly record struct McpListingResolution(McpListingKind Kind, string? ListingId = null);

/// <summary>
/// Which tools each MCP directory listing serves, enforced server-side (data files in this folder, schema in README.md).
/// A tool is served at a listing only if it has a classification entry, none of its categories is excluded there and it is
/// not in the listing's <c>excludeTools</c>. Listing ids are a closed set; an unknown id serves nothing. Loaded once.
/// </summary>
public static class McpListingPolicy
{
    /// <summary>The JWT claim the Go OAuth token endpoint mints from the RFC 8707 resource parameter.</summary>
    public const string ClaimType = "mcpListing";

    /// <summary>The header the MCP server forwards with the listing of the endpoint the client connected to.</summary>
    public const string HeaderName = "X-ReelBolt-Mcp-Listing";

    public const string MismatchErrorCode = "mcp_listing_mismatch";
    public const string ToolNotInListingErrorCode = "mcp_tool_not_in_listing";

    /// <summary>The closed set of listing ids.</summary>
    public static readonly IReadOnlySet<string> ListingIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "claude", "chatgpt", "microsoft", "gemini", "cursor", "vscode", "community",
    };

    public const string Read = "read";
    public const string Edit = "edit";
    public const string Run = "run";
    public const string GenerateVideo = "generate-video";
    public const string GenerateAudio = "generate-audio";
    public const string GenerateImage = "generate-image";
    public const string Likeness = "likeness";
    public const string MediaEgress = "media-egress";
    public const string OpenWorld = "open-world";
    public const string Spend = "spend";
    public const string Admin = "admin";
    public const string Social = "social";
    public const string LibraryVoice = "library-voice";

    /// <summary>The closed category set (a new one needs a schema bump and a code change).</summary>
    public static readonly IReadOnlySet<string> Categories = new HashSet<string>(StringComparer.Ordinal)
    {
        Read, Edit, Run, GenerateVideo, GenerateAudio, GenerateImage, Likeness, MediaEgress, OpenWorld, Spend, Admin, Social, LibraryVoice,
    };

    /// <summary>The categories a <c>runGate</c> tool is not judged on statically; the run-time gate checks the actual run.</summary>
    public static readonly IReadOnlySet<string> RunGatedCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        GenerateVideo, GenerateAudio, GenerateImage, Likeness, LibraryVoice,
    };

    private sealed record ListingRule(IReadOnlySet<string> ExcludedCategories, IReadOnlySet<string> ExcludedTools);

    private static readonly Lazy<(IReadOnlyDictionary<string, IReadOnlySet<string>> Tools, IReadOnlyDictionary<string, ListingRule> Listings, IReadOnlySet<string> RunGateTools)> Data =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The classification entries: collapsed MCP tool name to its categories. Empty when the data failed to load.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> Classification => Data.Value.Tools;

    /// <summary>True when the entry is <c>runGate</c>: its generate/likeness/library-voice categories are checked per call.</summary>
    public static bool IsRunGateTool(string? toolName) => toolName is not null && Data.Value.RunGateTools.Contains(toolName);

    /// <summary>
    /// True when a served <c>runGate</c> tool at this listing must have each run approved by the run-time gate, i.e. the
    /// listing excludes at least one of the run-gated categories.
    /// </summary>
    public static bool RunNeedsGate(string? listingId, string? toolName) =>
        listingId is not null && IsRunGateTool(toolName) && IsKnownListing(listingId)
        && ExcludedCategories(listingId).Any(RunGatedCategories.Contains);

    /// <summary>The listing ids the data file defines a rule for.</summary>
    public static IReadOnlyCollection<string> DefinedListings => Data.Value.Listings.Keys.ToList();

    /// <summary>The categories a listing excludes; everything is excluded for an unknown listing.</summary>
    public static IReadOnlySet<string> ExcludedCategories(string listingId) =>
        Data.Value.Listings.TryGetValue(listingId, out ListingRule? rule) ? rule.ExcludedCategories : Categories;

    public static bool IsKnownListing(string? listingId) =>
        listingId is not null && ListingIds.Contains(listingId) && Data.Value.Listings.ContainsKey(listingId);

    /// <summary>True when the tool is served at the listing. Unknown listing, missing entry, excluded category or tool: false.</summary>
    public static bool IsServed(string? listingId, string? toolName)
    {
        if (listingId is null || toolName is null || !IsKnownListing(listingId))
            return false;
        ListingRule rule = Data.Value.Listings[listingId];
        if (rule.ExcludedTools.Contains(toolName))
            return false;
        if (!Data.Value.Tools.TryGetValue(toolName, out IReadOnlySet<string>? categories) || categories.Count == 0)
            return false;
        bool gated = Data.Value.RunGateTools.Contains(toolName);
        return !categories.Any(c => !Categories.Contains(c)
            || (rule.ExcludedCategories.Contains(c) && !(gated && RunGatedCategories.Contains(c))));
    }

    /// <summary>Combines the claim and header values (null = absent) into the effective listing.</summary>
    public static McpListingResolution Resolve(IReadOnlyCollection<string> claimValues, string? header)
    {
        string? claim = null;
        bool claimPresent = claimValues.Count > 0;
        if (claimPresent)
        {
            // Several claim values that disagree cannot name one listing.
            claim = claimValues.Distinct(StringComparer.Ordinal).Count() == 1 ? claimValues.First() : "\u0000conflict";
        }

        if (claimPresent && header is not null)
        {
            if (!string.Equals(claim, header, StringComparison.Ordinal))
                return new McpListingResolution(McpListingKind.Mismatch);
        }

        string? effective = claimPresent ? claim : header;
        if (!claimPresent && header is null)
            return new McpListingResolution(McpListingKind.None);

        return effective is not null && IsKnownListing(effective)
            ? new McpListingResolution(McpListingKind.Listing, effective)
            : new McpListingResolution(McpListingKind.Unknown);
    }

    public static McpListingResolution Resolve(ClaimsPrincipal? user, string? header) =>
        Resolve(user?.FindAll(ClaimType).Select(c => c.Value).ToList() ?? [], header);

    /// <summary>
    /// The retired in-app <c>Propose*</c> / <c>Apply*</c> names. They are not MCP tools at any listing and keep their
    /// "unknown tool" answer, so the listing refusal leaves them to the existing path.
    /// </summary>
    public static bool IsRetiredPairName(string? name)
    {
        if (name is null)
            return false;
        if (AssistantMcpToolSurface.NotOverMcp.Contains(name))
            return true;
        return AssistantMcpToolSurface.Collapsed.Any(p => p.ProposeName == name || p.ApplyName == name)
            || name == AssistantMcpToolSurface.BeginUpload.ProposeName
            || name == AssistantMcpToolSurface.CompleteUpload.ApplyName;
    }

    private static (IReadOnlyDictionary<string, IReadOnlySet<string>>, IReadOnlyDictionary<string, ListingRule>, IReadOnlySet<string>) Load()
    {
        try
        {
            Dictionary<string, IReadOnlySet<string>> tools = new(StringComparer.Ordinal);
            HashSet<string> runGate = new(StringComparer.Ordinal);
            using (JsonDocument doc = ReadResource("McpListings.mcp-tool-classification.json"))
            {
                foreach (JsonProperty tool in doc.RootElement.GetProperty("tools").EnumerateObject())
                {
                    HashSet<string> categories = tool.Value.GetProperty("categories").EnumerateArray()
                        .Select(c => c.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
                    tools[tool.Name] = categories;
                    if (tool.Value.TryGetProperty("runGate", out JsonElement gate) && gate.ValueKind == JsonValueKind.True)
                        runGate.Add(tool.Name);
                }
            }

            Dictionary<string, ListingRule> listings = new(StringComparer.Ordinal);
            using (JsonDocument doc = ReadResource("McpListings.mcp-listings.json"))
            {
                foreach (JsonProperty listing in doc.RootElement.GetProperty("listings").EnumerateObject())
                {
                    listings[listing.Name] = new ListingRule(
                        listing.Value.GetProperty("excludeCategories").EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal),
                        listing.Value.GetProperty("excludeTools").EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal));
                }
            }

            return (tools, listings, runGate);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            // Fail closed: no data serves nothing. The drift test fails the build when the data is unreadable.
            return (new Dictionary<string, IReadOnlySet<string>>(), new Dictionary<string, ListingRule>(), new HashSet<string>(StringComparer.Ordinal));
        }
    }

    private static JsonDocument ReadResource(string resource)
    {
        using Stream stream = typeof(McpListingPolicy).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException($"Missing embedded resource {resource}");
        return JsonDocument.Parse(stream);
    }
}
