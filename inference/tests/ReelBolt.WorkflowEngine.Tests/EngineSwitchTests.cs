using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The hosted switch: off is the in-process renderer, byte-identical; on is the engine process.</summary>
public sealed class EngineSwitchTests
{
    private sealed class Host(string name) : IEngineHost
    {
        public string Name { get; } = name;

        public Task<TimelineRenderResult> RenderAsync(
            ReelBolt.Shared.Editing.EditTimeline document,
            TimelineRenderStepConfig config,
            IReadOnlyDictionary<ReelBolt.Shared.Editing.AssetRef, LocalAsset> assets,
            string outputPath,
            TimelineRenderEnvironment environment,
            ReelBolt.Shared.Moderation.IContentModerationGate? moderation,
            int moderationMaxChars,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Off_selects_the_in_process_host()
    {
        var inProcess = new Host("in-process");
        var process = new Host("process");

        EngineHostSelection.Select(new EngineProcessOptions { Enabled = false }, inProcess, process).Should().BeSameAs(inProcess);
    }

    [Fact]
    public void On_selects_the_process_host()
    {
        var inProcess = new Host("in-process");
        var process = new Host("process");

        EngineHostSelection.Select(new EngineProcessOptions { Enabled = true }, inProcess, process).Should().BeSameAs(process);
    }
}
