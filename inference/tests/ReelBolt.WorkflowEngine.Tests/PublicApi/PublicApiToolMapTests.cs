using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.PublicApi;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>
/// The drift guard between the two published surfaces: every tool the MCP catalog publishes must map
/// to one public-API entity operation or carry a named exclusion, and every route a mapping names must
/// exist in the committed OpenAPI document. A new assistant tool that is neither mapped nor excluded
/// fails here, which is the only thing that keeps the two surfaces from drifting apart again.
/// </summary>
public sealed class PublicApiToolMapTests
{
    /// <summary>
    /// The published MCP tool names, built from the same static sources the catalog endpoint uses:
    /// the registered tool set projected by <see cref="AssistantMcpToolSurface"/>, plus the MCP-only
    /// timeline tools. <c>WatchExecution</c> is chat-only and is never registered without a thread.
    /// </summary>
    private static IReadOnlySet<string> PublishedTools()
    {
        IReadOnlyList<AIFunction> registered = [.. AssistantPlatformTools.Tools.Keys
            .Where(name => !string.Equals(name, "WatchExecution", StringComparison.Ordinal))
            .Select(name => AIFunctionFactory.Create(() => string.Empty, name: name))];

        IReadOnlyList<McpToolDescriptor> catalog =
            AssistantMcpToolSurface.Project(registered, new HashSet<string>(StringComparer.Ordinal));

        HashSet<string> published = new(catalog.Select(tool => tool.Name), StringComparer.Ordinal);
        published.UnionWith(McpTimelineCatalog.All);
        return published;
    }

    [Fact]
    public void Every_published_mcp_tool_is_mapped_or_excluded()
    {
        IReadOnlySet<string> published = PublishedTools();

        string[] missing = [.. published.Where(name => PublicApiToolMap.For(name) is null).Order(StringComparer.Ordinal)];
        missing.Should().BeEmpty(
            "every published MCP tool needs a row in PublicApiToolMap (docs/design/public-api-parity.md); " +
            "map it to an entity operation, or list it as excluded with a reason");

        string[] unknown = [.. PublicApiToolMap.All
            .Where(row => row.Kind != PublicApiMappingKind.ApiOnly && !published.Contains(row.Tool))
            .Select(row => row.Tool)
            .Order(StringComparer.Ordinal)];
        unknown.Should().BeEmpty("the map names tools the MCP catalog no longer publishes: {0}", string.Join(", ", unknown));
    }

    [Fact]
    public void Every_row_is_well_formed()
    {
        PublicApiToolMap.All.Select(row => row.Tool).Should().OnlyHaveUniqueItems();

        foreach (PublicApiToolMapping row in PublicApiToolMap.All)
        {
            if (row.Kind == PublicApiMappingKind.ApiOnly)
            {
                row.Route.Should().NotBeNullOrWhiteSpace(row.Tool);
                row.Tool.Should().Be(row.OperationId);
            }

            if (row.Kind == PublicApiMappingKind.Excluded)
            {
                row.ExclusionReason.Should().NotBeNullOrWhiteSpace(row.Tool);
                row.Entity.Should().BeNull(row.Tool);
                row.Operation.Should().BeNull(row.Tool);
                row.Route.Should().BeNull(row.Tool);
                continue;
            }

            row.Entity.Should().NotBeNullOrWhiteSpace(row.Tool);
            row.Operation.Should().NotBeNullOrWhiteSpace(row.Tool);
            row.ExclusionReason.Should().BeNull(row.Tool);
        }
    }

    [Fact]
    public void Every_route_a_row_names_exists_in_the_committed_openapi_document()
    {
        HashSet<string> routes = CommittedRoutes();

        string[] stale = [.. PublicApiToolMap.All
            .Where(row => row.Route is not null)
            .Select(row => row.Route!)
            .Distinct(StringComparer.Ordinal)
            .Where(route => !routes.Contains(route))
            .Order(StringComparer.Ordinal)];
        stale.Should().BeEmpty(
            "a mapped route drifted from docs/public-api/openapi-v1.json; regenerate the document with " +
            "UPDATE_PUBLIC_OPENAPI=1 or correct the mapping");
    }

    [Fact]
    public void Every_operation_has_an_operation_id()
    {
        string[] missing = [.. CommittedOperations()
            .Where(op => string.IsNullOrWhiteSpace(op.OperationId))
            .Select(op => op.Route)
            .Order(StringComparer.Ordinal)];
        missing.Should().BeEmpty("every public operation needs a PublicOperationId equal to its PublicApiToolMap row: {0}", string.Join(", ", missing));
    }

    [Fact]
    public void Operation_ids_are_unique()
    {
        string[] duplicated = [.. CommittedOperations()
            .Where(op => !string.IsNullOrWhiteSpace(op.OperationId))
            .GroupBy(op => op.OperationId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key!)
            .Order(StringComparer.Ordinal)];
        duplicated.Should().BeEmpty("an operationId names exactly one operation");
    }

    [Fact]
    public void Every_operation_id_equals_a_map_row_of_its_route()
    {
        Dictionary<string, HashSet<string>> idsByRoute = PublicApiToolMap.All
            .Where(row => row.Route is not null)
            .GroupBy(row => row.Route!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(row => row.OperationId!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

        string[] wrong = [.. CommittedOperations()
            .Where(op => !idsByRoute.TryGetValue(op.Route, out HashSet<string>? ids) || !ids.Contains(op.OperationId ?? string.Empty))
            .Select(op => $"{op.Route} -> {op.OperationId}")
            .Order(StringComparer.Ordinal)];
        wrong.Should().BeEmpty("each operation's id must be the Entity.Operation of a PublicApiToolMap row for the same route (use an ApiOnly row for a route without an assistant tool)");
    }

    [Fact]
    public void Every_documented_operation_declares_scopes_security_examples_and_typed_bodies()
    {
        JsonNode doc = LoadDocument();
        List<string> problems = [];
        foreach ((string path, JsonNode? item) in doc["paths"]!.AsObject())
        {
            if (path.EndsWith("openapi.json", StringComparison.Ordinal) || path.StartsWith("/api/public/v1/oauth/", StringComparison.Ordinal)) continue;
            foreach ((string method, JsonNode? op) in item!.AsObject())
            {
                string name = $"{method.ToUpperInvariant()} {path}";
                if (op!["x-required-scopes"] is null) problems.Add($"{name}: x-required-scopes");
                if (op["security"] is not JsonArray { Count: > 0 }) problems.Add($"{name}: security");
                JsonObject successes = op["responses"]!.AsObject();
                bool returnsJson = successes.Any(r => r.Key.StartsWith('2') && r.Value!["content"]?["application/json"] is not null);
                if (returnsJson && !successes.Any(r => r.Key.StartsWith('2') && HasExample(r.Value!))) problems.Add($"{name}: example");
                if (op["responses"]!["401"] is null || op["responses"]!["429"] is null) problems.Add($"{name}: 401/429");
                foreach ((string status, JsonNode? response) in op["responses"]!.AsObject())
                {
                    JsonObject? content = response!["content"]?.AsObject();
                    if (status.StartsWith('2') && status != "204" && content is null) problems.Add($"{name}: untyped {status}");
                    foreach ((string media, JsonNode? mt) in content ?? [])
                        if (mt!["schema"] is null || (mt["schema"]!["type"]?.GetValue<string>() == "object" && mt["schema"]!["properties"] is null && mt["schema"]!["additionalProperties"] is null))
                            problems.Add($"{name}: bare schema {status} {media}");
                }
                if (op["requestBody"] is { } body && body["content"]!.AsObject().Any(m => m.Value!["schema"] is null))
                    problems.Add($"{name}: untyped request");
            }
        }
        problems.Should().BeEmpty("the public document must be complete: {0}", string.Join("; ", problems));
    }

    private static bool HasExample(JsonNode response) =>
        response["content"]?.AsObject().Any(m => m.Value!["example"] is not null || m.Value["examples"] is not null) == true;

    private sealed record DocumentedOperation(string Route, string? OperationId);

    private static List<DocumentedOperation> CommittedOperations()
    {
        JsonNode doc = LoadDocument();
        return [.. doc["paths"]!.AsObject()
            .Where(p => !p.Key.EndsWith("openapi.json", StringComparison.Ordinal))
            .SelectMany(p => p.Value!.AsObject().Select(op =>
                new DocumentedOperation($"{op.Key.ToUpperInvariant()} {p.Key}", op.Value!["operationId"]?.GetValue<string>())))];
    }

    private static JsonNode LoadDocument()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "docs")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull();
        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir!, "docs", "public-api", "openapi-v1.json")))!;
    }

    /// <summary>
    /// The operations that are agreed but not built yet. This test is a reminder, not a gate: it fails
    /// only if a gap is accidentally left without an entity or operation (covered above). The number is
    /// asserted so a slice that closes gaps must update it, and a slice cannot quietly widen parity.
    /// </summary>
    [Fact]
    public void The_gap_count_is_the_committed_number()
    {
        PublicApiToolMap.Gaps.Should().HaveCount(15,
            "update this number when a slice closes a gap, together with the roadmap section of docs/design/public-api-parity.md");
        PublicApiToolMap.Gaps.Should().OnlyContain(gap => gap.Kind == PublicApiMappingKind.EntityOperation);
    }

    private static HashSet<string> CommittedRoutes()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "docs")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull();
        string path = Path.Combine(dir!, "docs", "public-api", "openapi-v1.json");
        File.Exists(path).Should().BeTrue();

        JsonNode doc = JsonNode.Parse(File.ReadAllText(path))!;
        return [.. doc["paths"]!.AsObject()
            .SelectMany(p => p.Value!.AsObject().Select(op => $"{op.Key.ToUpperInvariant()} {p.Key}"))];
    }
}
