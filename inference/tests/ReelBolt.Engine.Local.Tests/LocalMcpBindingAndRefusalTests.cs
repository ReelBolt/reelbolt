using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalMcpBindingAndRefusalTests
{
    private sealed record Seeded(string Root, Guid Alpha, Guid Beta, Guid AlphaTimeline, Guid BetaTimeline);

    private static Seeded Seed()
    {
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-binding-{Guid.NewGuid():N}");
        var store = new LocalStore(root);
        var timelines = new TimelineStore(store);
        ProjectRecord alpha = store.UpsertProject("Alpha", Path.Combine(root, "alpha"));
        ProjectRecord beta = store.UpsertProject("Beta", Path.Combine(root, "beta"));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid alphaTimeline = Guid.NewGuid();
        Guid betaTimeline = Guid.NewGuid();
        Insert(timelines, alpha.Id, alphaTimeline, "alpha cut", now);
        Insert(timelines, beta.Id, betaTimeline, "beta cut", now.AddHours(-1));
        return new Seeded(root, alpha.Id, beta.Id, alphaTimeline, betaTimeline);
    }

    private static void Insert(TimelineStore timelines, Guid projectId, Guid timelineId, string name, DateTimeOffset updated)
    {
        EditTimeline document = TimelineDocuments.Blank(projectId, timelineId, name, null);
        timelines.Insert(new TimelineRecord(
            timelineId, projectId, name, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, updated, updated));
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static Dictionary<string, JsonElement> TimelineArgs(Guid timelineId) => new()
    {
        [TimelineToolNames.TimelineArgument] = JsonSerializer.SerializeToElement(timelineId.ToString())
    };

    private static long ChangeSetRows(string root, Guid timelineId)
    {
        using var connection = new LocalStore(root).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM timeline_tool_change_sets WHERE timeline_id = $timeline";
        command.Parameters.AddWithValue("$timeline", timelineId.ToString());
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void The_project_option_binds_by_guid_and_by_exact_or_case_insensitive_name()
    {
        Seeded seeded = Seed();
        try
        {
            LocalMcpService.Open(seeded.Root, seeded.Alpha.ToString()).Binder.Bound.Should().Be(seeded.Alpha);
            LocalMcpService.Open(seeded.Root, "Alpha").Binder.Bound.Should().Be(seeded.Alpha);
            LocalMcpService.Open(seeded.Root, "alpha").Binder.Bound.Should().Be(seeded.Alpha);
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }

    [Fact]
    public void An_unknown_project_option_is_a_named_binding_error()
    {
        Seeded seeded = Seed();
        try
        {
            Action open = () => LocalMcpService.Open(seeded.Root, "no such project");
            open.Should().Throw<LocalProjectBindingException>();
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }

    [Fact]
    public async Task The_called_timeline_wins_over_the_newest_timeline()
    {
        Seeded seeded = Seed();
        try
        {
            LocalMcpService service = LocalMcpService.Open(seeded.Root);
            service.Binder.Bound.Should().BeNull();

            JsonObject read = Parse(await service.InvokeAsync(
                TimelineToolNames.ReadTools[0], TimelineArgs(seeded.BetaTimeline), CancellationToken.None));
            read["ok"]!.GetValue<bool>().Should().BeTrue();
            service.Binder.Bound.Should().Be(seeded.Beta);
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }

    [Fact]
    public async Task A_call_without_a_timeline_binds_the_newest_timeline_project()
    {
        Seeded seeded = Seed();
        try
        {
            LocalMcpService service = LocalMcpService.Open(seeded.Root);
            await service.InvokeAsync("CheckTimeline", null, CancellationToken.None);
            service.Binder.Bound.Should().Be(seeded.Alpha);
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }

    [Fact]
    public async Task The_bound_project_is_fixed_for_the_process()
    {
        Seeded seeded = Seed();
        try
        {
            LocalMcpService service = LocalMcpService.Open(seeded.Root, seeded.Alpha.ToString());
            service.Binder.Bound.Should().Be(seeded.Alpha);

            JsonObject read = Parse(await service.InvokeAsync(
                TimelineToolNames.ReadTools[0], TimelineArgs(seeded.BetaTimeline), CancellationToken.None));
            read["ok"]!.GetValue<bool>().Should().BeFalse();
            read["error"]!.GetValue<string>().Should().Be("bound_to_other_project");
            read["project"]!.GetValue<string>().Should().Be("Beta");
            read["projectId"]!.GetValue<string>().Should().Be(seeded.Beta.ToString());

            var addNote = TimelineArgs(seeded.BetaTimeline);
            addNote["text"] = JsonSerializer.SerializeToElement("does not belong to the bound project");
            JsonObject staged = Parse(await service.InvokeAsync("AddNote", addNote, CancellationToken.None));
            staged["ok"]!.GetValue<bool>().Should().BeFalse();
            staged["error"]!.GetValue<string>().Should().Be("bound_to_other_project");
            staged["project"]!.GetValue<string>().Should().Be("Beta");

            JsonObject missing = Parse(await service.InvokeAsync(
                TimelineToolNames.ReadTools[0], TimelineArgs(Guid.NewGuid()), CancellationToken.None));
            missing["ok"]!.GetValue<bool>().Should().BeFalse();
            missing["error"]!.GetValue<string>().Should().Be("not_found");
            service.Binder.Bound.Should().Be(seeded.Alpha);
            ChangeSetRows(seeded.Root, seeded.BetaTimeline).Should().Be(0);
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }

    [Fact]
    public void Two_projects_with_the_same_name_fail_closed()
    {
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-binding-{Guid.NewGuid():N}");
        try
        {
            var store = new LocalStore(root);
            store.UpsertProject("Same", Path.Combine(root, "a"));
            store.UpsertProject("Same", Path.Combine(root, "b"));

            Action bind = () => _ = LocalMcpService.Open(root, "Same");

            bind.Should().Throw<LocalProjectBindingException>().WithMessage("*more than one*");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Undo_answers_its_local_refusal_code_and_an_unknown_transcript_media_is_not_found()
    {
        Seeded seeded = Seed();
        try
        {
            LocalMcpService service = LocalMcpService.Open(seeded.Root, seeded.Alpha.ToString());

            JsonObject undo = Parse(await service.InvokeAsync(TimelineToolNames.ApplyTimelineOps, new Dictionary<string, JsonElement>
            {
                ["baseRevision"] = JsonSerializer.SerializeToElement(1),
                ["undo"] = JsonSerializer.SerializeToElement(true)
            }, CancellationToken.None));
            undo["ok"]!.GetValue<bool>().Should().BeFalse();
            undo["error"]!.GetValue<string>().Should().Be(LocalTimelineToolCatalog.NotAvailableLocally);
            undo["code"]!.GetValue<string>().Should().Be("UNDO_NOT_AVAILABLE_LOCALLY");

            JsonObject transcript = Parse(await service.InvokeAsync(TimelineToolNames.ReadProjectTranscript, new Dictionary<string, JsonElement>
            {
                ["mediaRef"] = JsonSerializer.SerializeToElement($"file:{Guid.NewGuid():D}"),
                ["fromSec"] = JsonSerializer.SerializeToElement(0.0),
                ["toSec"] = JsonSerializer.SerializeToElement(1.0)
            }, CancellationToken.None));
            transcript["ok"]!.GetValue<bool>().Should().BeFalse();
            transcript["status"]!.GetValue<string>().Should().Be(AnalysisStatus.NotFound);
        }
        finally
        {
            Directory.Delete(seeded.Root, recursive: true);
        }
    }
}
