using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>With the switch off, the render step is the in-process renderer and no engine process exists.</summary>
public sealed class EngineOffPathTests
{
    [Fact]
    public void The_default_host_is_the_in_process_renderer()
    {
        var executor = new TimelineRenderStepExecutor(
            Mock.Of<IVideoToolRunner>(),
            Mock.Of<IMediaProbe>(),
            Mock.Of<IProjectFileWorkspace>(),
            Options.Create(new VideoEditingOptions { ScratchPath = System.IO.Path.GetTempPath() }),
            Mock.Of<IServiceScopeFactory>(),
            NullLogger<TimelineRenderStepExecutor>.Instance);

        executor.EngineHostName.Should().Be("in-process");
    }

    [Theory]
    [InlineData(false, "in-process")]
    [InlineData(true, "process")]
    public async Task The_di_factory_selects_the_host_from_the_switch(bool enabled, string expected)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Engine:Process:Enabled"] = enabled ? "true" : "false" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<VideoEditingOptions>(_ => { });
        services.AddSingleton<IConfiguration>(configuration);
        services.AddEngineHost(configuration);

        await using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IEngineHost>().Name.Should().Be(expected);
    }
}
