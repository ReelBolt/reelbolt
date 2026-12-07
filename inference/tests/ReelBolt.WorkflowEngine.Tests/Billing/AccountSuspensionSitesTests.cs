using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>Every deferred start that must honour suspension has to call the shared helper.</summary>
public sealed class AccountSuspensionSitesTests
{
    [Fact]
    public void EveryDeferredStartSiteCallsTheSharedHelper()
    {
        string root = AppContext_SrcRoot();
        foreach (string site in AccountSuspension.DeferredStartSites)
        {
            string type = site.Split('.')[0];
            string[] files = Directory.GetFiles(root, type + ".cs", SearchOption.AllDirectories);
            files.Should().NotBeEmpty($"{type} must exist");
            files.Any(f => File.ReadAllText(f).Contains("AccountSuspension.IsSuspendedAsync"))
                .Should().BeTrue($"{site} must call AccountSuspension.IsSuspendedAsync");
        }
    }

    private static string AppContext_SrcRoot()
    {
        string? dir = System.AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new DirectoryNotFoundException("src"), "src");
    }
}
