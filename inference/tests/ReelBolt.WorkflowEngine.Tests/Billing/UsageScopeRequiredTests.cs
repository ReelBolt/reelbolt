using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// Every reviewed spend path opens a usage scope before it calls a provider. The metering tripwire
/// makes an unscoped Platform call throw in tests, and the inventory ties each host to the file that
/// opens its scope.
/// </summary>
public sealed class UsageScopeRequiredTests
{
    private static readonly Guid OrgId = Guid.NewGuid();

    private static ResolvedInferenceProvider Platform(string model = "gpt-test") => new(
        Guid.NewGuid(), "platform", InferenceProviderKind.OpenAICompatible, "http://x", model, "", 30);

    private static UsageRecorder Recorder() =>
        new(new StaticPriceService(), new CapturingSink(), NullLogger<UsageRecorder>.Instance,
            new UsageRecorderOptions(),
            metering: Microsoft.Extensions.Options.Options.Create(new MeteringOptions { FailOnUnattributed = true }));

    private static IDisposable Scope() =>
        UsageScope.Begin(OrgId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow);

    [Fact]
    public async Task A_metered_call_with_no_ambient_scope_fails_loudly()
    {
        IChatClient client = new MeteringChatClient(new UsageReportingChatClient(10, 10), Platform(), Recorder());

        Func<Task> call = () => client.GetResponseAsync("hi");

        await call.Should().ThrowAsync<UnattributedUsageException>();
    }

    [Fact]
    public async Task The_same_call_inside_a_scope_is_metered_without_throwing()
    {
        IChatClient client = new MeteringChatClient(new UsageReportingChatClient(10, 10), Platform(), Recorder());

        using (Scope())
        {
            ChatResponse response = await client.GetResponseAsync("hi");
            response.Text.Should().Be("ok");
        }
    }

    [Fact]
    public void Every_reviewed_spend_path_opens_a_usage_scope_at_its_entry_point()
    {
        string root = RepositoryRoot();

        foreach ((string type, SpendPathRow row) in SpendPathCatalog.Reviewed)
        {
            string file = Path.Combine(root, row.ScopeOpenedByFile.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(file).Should().BeTrue($"the scope file for {type} must exist at {file}");
            File.ReadAllText(file).Should().Contain("UsageScope.Begin",
                because: $"{type} is paid work and {row.ScopeOpenedByFile} must open its usage scope");
        }
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        DirectoryInfo? dir = new FileInfo(sourceFile).Directory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ReelBolt.Inference.Api")))
            dir = dir.Parent;

        dir.Should().NotBeNull("the test runs inside the repository, under inference/tests/");
        return Path.Combine(dir!.FullName, "src", "ReelBolt.Inference.Api");
    }
}
