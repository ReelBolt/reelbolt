using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalMcpAnalysisTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-mcp-analysis-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_stored_analysis_row_is_served_through_the_mcp_tool()
    {
        LocalStore store = new(_root);
        ProjectRecord project = store.UpsertProject("P", Path.Combine(_root, "P"));
        FileRecord file = new(
            Guid.NewGuid(), project.Id, "clip.mp4", 1, 0, "sha-mcp-analysis", FileKinds.Video,
            "{\"durationSec\":1,\"hasVideo\":true}", FileStates.Indexed, DateTimeOffset.UtcNow);
        store.InsertFile(file);
        store.SaveAnalysis(new AnalysisRecord(
            file.Sha256, FootageKinds.Shots, MediaAnalysisFootagePasses.VersionOfKind(FootageKinds.Shots),
            "{\"shots\":[{\"startSec\":0,\"endSec\":1}],\"truncated\":false}", null, DateTimeOffset.UtcNow));

        LocalMcpService service = LocalMcpService.Open(_root);
        Dictionary<string, JsonElement> arguments = new()
        {
            ["mediaRef"] = JsonSerializer.SerializeToElement($"file:{file.Id}"),
            ["kind"] = JsonSerializer.SerializeToElement(FootageKinds.Shots)
        };

        string text = await service.InvokeAsync("GetMediaAnalysis", arguments, default);
        JsonObject answer = JsonNode.Parse(text)!.AsObject();

        answer["ok"]!.GetValue<bool>().Should().BeTrue();
        answer["status"]!.GetValue<string>().Should().Be("ready");
        answer["items"]!.AsArray().Should().HaveCount(1);
    }
}
