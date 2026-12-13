using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ModelContextProtocol.Server;
using ReelBolt.Engine.Agentic;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Inference.Api.Services.Assistant;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalMcpCatalogParityTests
{
    private static (LocalMcpService Service, string Root) Open()
    {
        string root = Path.Combine(Path.GetTempPath(), $"reelbolt-mcp-parity-{Guid.NewGuid():N}");
        return (LocalMcpService.Open(root), root);
    }

    [Fact]
    public void Every_catalog_tool_matches_the_hosted_declaration()
    {
        var (service, root) = Open();
        try
        {
            IReadOnlyList<McpServerTool> local = service.Tools;

            local.Select(tool => tool.ProtocolTool.Name).Should().BeEquivalentTo(TimelineToolNames.All);
            local.Should().HaveCount(31);

            foreach (string name in McpTimelineCatalog.All)
            {
                var declaration = McpTimelineToolFactory.Declarations[name]();
                var tool = local.Single(t => t.ProtocolTool.Name == name).ProtocolTool;
                AssistantToolAnnotation annotation = McpTimelineCatalog.Annotation(name)!;

                tool.Title.Should().Be(annotation.Title);
                tool.Description.Should().Be(declaration.Description);
                tool.Annotations!.ReadOnlyHint.Should().Be(annotation.ReadOnlyHint);
                tool.Annotations.DestructiveHint.Should().Be(annotation.DestructiveHint);
                tool.Annotations.IdempotentHint.Should().Be(annotation.IdempotentHint);
                tool.Annotations.OpenWorldHint.Should().Be(annotation.OpenWorldHint);

                JsonElement served = TimelineToolShapes.WithTimelineArgument(declaration.JsonSchema);
                tool.InputSchema.GetRawText().Should().Be(served.GetRawText());
                JsonNode.Parse(tool.InputSchema.GetRawText())!["properties"]!["editTimelineId"].Should().NotBeNull(
                    $"every served timeline tool advertises {TimelineToolNames.TimelineArgument}");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_hosted_only_tools_answer_not_available_locally()
    {
        var (service, root) = Open();
        try
        {
            LocalTimelineToolCatalog.HostedOnly.Should().BeSubsetOf(TimelineToolNames.All);
            LocalTimelineToolCatalog.HostedOnly.Should().BeSubsetOf(service.Tools.Select(tool => tool.ProtocolTool.Name));

            foreach (string name in LocalTimelineToolCatalog.HostedOnly)
            {
                string text = await service.InvokeAsync(name, null, CancellationToken.None);
                JsonObject answer = JsonNode.Parse(text)!.AsObject();
                answer["ok"]!.GetValue<bool>().Should().BeFalse();
                answer["error"]!.GetValue<string>().Should().Be(LocalTimelineToolCatalog.NotAvailableLocally);
                answer["tool"]!.GetValue<string>().Should().Be(name);
            }

            JsonObject silence = JsonNode.Parse(await service.InvokeAsync(
                TimelineToolNames.ApplySilenceTrim, null, CancellationToken.None))!.AsObject();
            silence["ok"]!.GetValue<bool>().Should().BeFalse();
            silence["error"]!.GetValue<string>().Should().Be(LocalTimelineToolCatalog.NotAvailableLocally);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
