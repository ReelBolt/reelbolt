using System;
using System.IO;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The process path's cache callbacks: a missing fetch destination is allowed, symlinked parents and files are not.</summary>
public sealed class EngineCachePathTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "engine-cache-" + Guid.NewGuid().ToString("N"));
    private readonly string outside = Path.Combine(Path.GetTempPath(), "engine-cache-out-" + Guid.NewGuid().ToString("N"));

    public EngineCachePathTests()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(outside, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_missing_fetch_destination_inside_the_root_is_allowed()
    {
        ProcessEngineClient.IsUnderScratch(root, Path.Combine(root, "region-abc.mp4")).Should().BeTrue();
    }

    [Fact]
    public void A_symlinked_parent_escaping_the_root_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, outside);

        ProcessEngineClient.IsUnderScratch(root, Path.Combine(link, "region.mp4")).Should().BeFalse();
    }

    [Fact]
    public void A_symlinked_file_escaping_the_root_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string target = Path.Combine(outside, "secret.bin");
        File.WriteAllText(target, "x");
        string link = Path.Combine(root, "region.mp4");
        File.CreateSymbolicLink(link, target);

        ProcessEngineClient.IsUnderScratch(root, link).Should().BeFalse();
    }
}
