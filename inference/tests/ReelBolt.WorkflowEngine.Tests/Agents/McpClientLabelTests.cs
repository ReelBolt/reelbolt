using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>The author shown on a change set staged over MCP is the connected assistant's own name (display only).</summary>
public sealed class McpClientLabelTests
{
    [Theory]
    [InlineData("ChatGPT", null, null, "ChatGPT")]
    [InlineData("Cursor Agent", "cursor-vscode", "cursor", "Cursor Agent")]
    [InlineData(null, "ChatGPT", "chatgpt", "ChatGPT")]
    [InlineData(null, null, "cursor", "Cursor")]
    [InlineData(null, null, "vscode", "VS Code")]
    [InlineData(null, null, null, "Assistant")]
    [InlineData(null, null, "unknown-listing", "Assistant")]
    public void Resolve_prefers_title_then_name_then_listing_then_assistant(string? title, string? name, string? listing, string expected) =>
        McpClientLabel.Resolve(title, name, listing).Should().Be(expected);

    [Fact]
    public void A_hostile_name_is_sanitized_and_capped()
    {
        string hostile = "‮evil‬​‍\u0000\u0007 <script>alert(1)</script>\n\tname  " + new string('x', 500);
        string label = McpClientLabel.Resolve(hostile, null, null);
        label.Length.Should().BeLessThanOrEqualTo(McpClientLabel.MaxLength);
        label.Should().NotContain("<").And.NotContain(">").And.NotContain("‮").And.NotContain("​").And.NotContain("\n");
        label.Should().StartWith("evil scriptalert(1)/script name");
        McpClientLabel.Resolve(new string('y', 500), null, null).Should().HaveLength(McpClientLabel.MaxLength);
    }

    [Theory]
    [InlineData("‮​ \u0000")]
    [InlineData("   ")]
    [InlineData("<>")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("a1b2c3d4e5f6a7b8c9d0")]
    [InlineData("name 3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    public void A_name_that_is_empty_or_id_shaped_after_sanitizing_falls_back(string raw)
    {
        McpClientLabel.Sanitize(raw).Should().BeNull();
        McpClientLabel.Resolve(raw, raw, "cursor").Should().Be("Cursor");
        McpClientLabel.Resolve(raw, null, null).Should().Be("Assistant");
    }

    [Fact]
    public void An_unpaired_surrogate_never_reaches_the_label()
    {
        McpClientLabel.Sanitize("Chat\uD800GPT")!.Should().Be("ChatGPT");
        McpClientLabel.Sanitize("é")!.Should().Be("é", "normalized to NFC");
    }

    [Fact]
    public void Only_the_bridge_tool_call_route_reads_the_client_headers()
    {
        string root = AppContext.BaseDirectory;
        while (root is not null && !Directory.Exists(Path.Combine(root, "inference", "src"))) root = Path.GetDirectoryName(root)!;
        string src = Path.Combine(root!, "inference", "src");
        string[] readers = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("McpClientLabel.TitleHeaderName") || File.ReadAllText(f).Contains("McpClientLabel.NameHeaderName"))
            .Select(Path.GetFileName).ToArray()!;
        readers.Should().BeEquivalentTo(["AssistantToolBridgeController.cs"]);
    }

    [Theory]
    [InlineData("ChatGPT", "ChatGPT")]
    [InlineData(null, "Assistant")]
    public async Task A_staged_change_set_stores_the_label_and_the_actor_stays_the_token_user(string? label, string expected)
    {
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Guid timelineId = Guid.NewGuid();
        EditTimeline doc = new(
            id: timelineId,
            projectId: project,
            name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, Array.Empty<Item>())],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            Revision = 1,
            DocumentJson = System.Text.Json.JsonSerializer.Serialize(doc, EditTimelineJson.Options)
        });
        await db.SaveChangesAsync();
        McpTimelineToolFactory factory = new(db, new Access(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance);
        AIFunction fn = factory.Create(new AssistantToolContext(user, project, Initiator: ExecutionInitiator.Mcp, ClientLabel: label))
            .Single(f => f.Name == "AddNote");
        await fn.InvokeAsync(new AIFunctionArguments(new System.Collections.Generic.Dictionary<string, object?> { ["text"] = "hi" }));

        EditTimelineChangeSet row = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync();
        row.ClientLabel.Should().Be(expected);
        row.UserId.Should().Be(user);
        row.Agent.Should().Be(McpTimelineToolFactory.McpAgent);
        _ = JsonNode.Parse(row.OutcomeJson!);
    }

    private sealed class Access(Guid project) : ReelBolt.Inference.Api.Services.Auth.IProjectAccessService
    {
        public Task<ReelBolt.Inference.Api.Services.Auth.ProjectAccessResult> GetAsync(Guid projectId, ReelBolt.Inference.Api.Services.Auth.ProjectPermission permission, System.Threading.CancellationToken ct) =>
            Task.FromResult(new ReelBolt.Inference.Api.Services.Auth.ProjectAccessResult(ReelBolt.Inference.Api.Services.Auth.ProjectAccessOutcome.Found, new Project { Id = project }));

        public ReelBolt.Inference.Api.Services.Auth.ProjectAccessResult Get(Guid projectId, ReelBolt.Inference.Api.Services.Auth.ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ReelBolt.Inference.Api.Services.Auth.ProjectAccessOutcome AuthorizeOrganization(ReelBolt.Inference.Api.Services.Auth.ProjectPermission permission) => ReelBolt.Inference.Api.Services.Auth.ProjectAccessOutcome.Found;
    }
}
