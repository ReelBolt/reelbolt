using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class McpStdioTests
{
    [Fact]
    public async Task The_mcp_command_serves_the_timeline_tools_over_anonymous_stdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-stdio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Guid projectId;
            Guid timelineId;
            var store = new LocalStore(root);
            var timelines = new TimelineStore(store);
            string projectDirectory = Path.Combine(root, "sample-project");
            Directory.CreateDirectory(projectDirectory);
            projectId = store.UpsertProject("sample", projectDirectory).Id;
            timelineId = Guid.NewGuid();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            EditTimeline document = TimelineDocuments.Blank(projectId, timelineId, "cut", null);
            timelines.Insert(new TimelineRecord(
                timelineId, projectId, "cut", JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, now, now));

            using var process = Start(root);
            var stdout = process.StandardOutput;
            var stdin = process.StandardInput;

            await Send(stdin, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1.0" }
                }
            });
            JsonObject initialized = await Read(stdout, 1, timeout.Token);
            await Send(stdin, new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

            await Send(stdin, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list", ["params"] = new JsonObject() });
            JsonObject listed = await Read(stdout, 2, timeout.Token);
            JsonArray tools = listed["result"]!["tools"]!.AsArray();
            tools.Should().HaveCount(31);
            tools.Select(t => t!["name"]!.GetValue<string>()).Should().Contain("ReadTimeline").And.Contain("AskSpecialist");
            tools.Single(t => t!["name"]!.GetValue<string>() == "AskSpecialist")!["description"]!.GetValue<string>()
                .Should().Contain("Not available in the local editor");
            tools.Single(t => t!["name"]!.GetValue<string>() == "ReadTimeline")!["description"]!.GetValue<string>()
                .Should().NotContain("Not available in the local editor");

            await Send(stdin, Call(3, "ReadTimeline", new JsonObject()));
            JsonObject readResponse = await Read(stdout, 3, timeout.Token);
            bool? readIsError = readResponse["result"]?["isError"] is JsonValue readErrorValue
                ? readErrorValue.GetValue<bool>()
                : null;
            Assert.False(readIsError is true, "a successful answer is not an error");
            JsonObject read = ToolText(readResponse);
            read["ok"]!.GetValue<bool>().Should().BeTrue();
            read["items"].Should().BeOfType<JsonArray>();
            read["total"]!.GetValue<int>().Should().Be(0);

            await Send(stdin, Call(4, "AddNote", new JsonObject { ["text"] = "Review this cut" }));
            JsonObject staged = ToolText(await Read(stdout, 4, timeout.Token));
            staged["ok"]!.GetValue<bool>().Should().BeTrue();

            await Send(stdin, Call(5, "ApplyTimelineChanges", new JsonObject { ["baseRevision"] = 1 }));
            JsonObject appliedAnswer = ToolText(await Read(stdout, 5, timeout.Token));
            appliedAnswer["ok"]!.GetValue<bool>().Should().BeTrue();
            appliedAnswer["revision"]!.GetValue<int>().Should().Be(2);

            await Send(stdin, Call(6, "AskSpecialist", new JsonObject { ["craft"] = "colour", ["instruction"] = "warm it up" }));
            JsonObject unavailableResponse = await Read(stdout, 6, timeout.Token);
            unavailableResponse["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
            JsonObject unavailable = ToolText(unavailableResponse);
            unavailable["ok"]!.GetValue<bool>().Should().BeFalse();
            unavailable["error"]!.GetValue<string>().Should().Be(LocalTimelineToolCatalog.NotAvailableLocally);

            await Send(stdin, Call(7, "NoSuchTool", new JsonObject()));
            JsonObject refused = await Read(stdout, 7, timeout.Token);
            bool refusedUnknown = refused["error"] is not null
                || refused["result"]?["isError"]?.GetValue<bool>() == true;
            refusedUnknown.Should().BeTrue();

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_read_never_stages_a_change_set()
    {
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = new LocalStore(root);
            var timelines = new TimelineStore(store);
            var toolStore = new SqliteTimelineToolStore(store, timelines);
            Guid projectId = store.UpsertProject("sample", Path.Combine(root, "sample-project")).Id;
            Guid timelineId = Guid.NewGuid();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            EditTimeline document = TimelineDocuments.Blank(projectId, timelineId, "cut", null);
            timelines.Insert(new TimelineRecord(
                timelineId, projectId, "cut", JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, now, now));
            LocalMcpService service = LocalMcpService.Open(root);

            JsonObject first = JsonNode.Parse(await service.InvokeAsync("ReadTimeline", null, CancellationToken.None))!.AsObject();
            first["ok"]!.GetValue<bool>().Should().BeTrue();
            ChangeSetRows(store).Should().Be(0);
            (await toolStore.FindOpenChangeSetAsync(projectId, timelineId, LocalMcpService.LocalUser, LocalMcpService.Agent, DateTime.UtcNow, CancellationToken.None))
                .Should().BeNull();

            var addNote = new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement("Review this cut") };
            JsonObject staged = JsonNode.Parse(await service.InvokeAsync("AddNote", addNote, CancellationToken.None))!.AsObject();
            staged["ok"]!.GetValue<bool>().Should().BeTrue();
            var open = await toolStore.FindOpenChangeSetAsync(
                projectId, timelineId, LocalMcpService.LocalUser, LocalMcpService.Agent, DateTime.UtcNow, CancellationToken.None);
            open.Should().NotBeNull();

            JsonObject read = JsonNode.Parse(await service.InvokeAsync("ReadTimeline", null, CancellationToken.None))!.AsObject();
            read["ok"]!.GetValue<bool>().Should().BeTrue();
            var after = await toolStore.FindOpenChangeSetAsync(
                projectId, timelineId, LocalMcpService.LocalUser, LocalMcpService.Agent, DateTime.UtcNow, CancellationToken.None);
            after!.Id.Should().Be(open!.Id);
            after.UpdatedAt.Should().Be(open.UpdatedAt);
            ChangeSetRows(store).Should().Be(1);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static long ChangeSetRows(LocalStore store)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM timeline_tool_change_sets";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Repeating_a_flag_is_an_argument_error()
    {
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-args-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var info = new ProcessStartInfo(FixturePaths.DotnetHost())
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
            info.ArgumentList.Add("mcp");
            info.ArgumentList.Add("--root");
            info.ArgumentList.Add(root);
            info.ArgumentList.Add("--root");
            info.ArgumentList.Add(root);

            using var process = Process.Start(info)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);

            process.ExitCode.Should().Be(2);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Process Start(string root)
    {
        var info = new ProcessStartInfo(FixturePaths.DotnetHost())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        info.ArgumentList.Add("mcp");
        info.ArgumentList.Add("--root");
        info.ArgumentList.Add(root);
        Process process = Process.Start(info)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    private static JsonObject Call(int id, string name, JsonObject arguments) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments }
    };

    private static async Task Send(StreamWriter stdin, JsonObject message)
    {
        await stdin.WriteLineAsync(message.ToJsonString());
        await stdin.FlushAsync();
    }

    private static async Task<JsonObject> Read(StreamReader stdout, int id, CancellationToken ct)
    {
        while (true)
        {
            string? line = await stdout.ReadLineAsync(ct);
            line.Should().NotBeNull("stdout must stay a stream of JSON-RPC lines");
            JsonObject message = JsonNode.Parse(line!)!.AsObject();
            message["jsonrpc"]!.GetValue<string>().Should().Be("2.0");
            if (message["id"] is JsonNode responseId && responseId.GetValue<int>() == id)
                return message;
        }
    }

    private static JsonObject ToolText(JsonObject response) =>
        JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
}
