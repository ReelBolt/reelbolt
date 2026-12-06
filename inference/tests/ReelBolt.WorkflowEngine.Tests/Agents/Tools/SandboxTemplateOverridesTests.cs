using System;
using System.IO;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents.Tools;

public class SandboxTemplateOverridesTests
{
    private static readonly Version FixedWs = new(8, 23, 0);

    private static string TemplateDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "sandbox", "template", "package-lock.json")))
            dir = Path.GetDirectoryName(dir);
        return dir is null ? throw new InvalidOperationException("repo root not found") : Path.Combine(dir, "sandbox", "template");
    }

    [Fact]
    public void WsOverride_IsKeptOnlyWhileRemotionRendererPinsAVulnerableWs()
    {
        string template = TemplateDir();
        using JsonDocument pkg = JsonDocument.Parse(File.ReadAllText(Path.Combine(template, "package.json")));
        using JsonDocument lck = JsonDocument.Parse(File.ReadAllText(Path.Combine(template, "package-lock.json")));
        JsonElement packages = lck.RootElement.GetProperty("packages");

        string rendererWs = packages.GetProperty("node_modules/@remotion/renderer")
            .GetProperty("dependencies").GetProperty("ws").GetString()!;
        string lockedWs = packages.GetProperty("node_modules/ws").GetProperty("version").GetString()!;
        bool hasOverride = pkg.RootElement.GetProperty("overrides").TryGetProperty("ws", out JsonElement pinned);

        if (Version.Parse(rendererWs) >= FixedWs)
        {
            hasOverride.Should().BeFalse("@remotion/renderer now depends on ws {0}; the ws override only holds back later fixes", rendererWs);
            return;
        }

        hasOverride.Should().BeTrue("@remotion/renderer still depends on ws {0}, below the fixed {1}", rendererWs, FixedWs);
        Version.Parse(pinned.GetString()!).Should().BeGreaterThanOrEqualTo(FixedWs);
        Version.Parse(lockedWs).Should().BeGreaterThanOrEqualTo(FixedWs);
    }
}
