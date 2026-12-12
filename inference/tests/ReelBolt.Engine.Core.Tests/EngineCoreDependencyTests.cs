using System.Reflection;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

public class EngineCoreDependencyTests
{
    private static readonly string[] AllowedPrefixes =
    [
        "System.",
        "Microsoft.Extensions.Logging.Abstractions",
    ];

    private static readonly string[] AllowedExact =
    [
        "System",
        "mscorlib",
        "Microsoft.Win32.Primitives",
        "netstandard",
        "ReelBolt.Engine.Core",
    ];

    private static Assembly CoreAssembly => typeof(ReelBolt.Shared.Editing.EditTimeline).Assembly;

    [Fact]
    public void Core_assembly_is_the_engine_core_assembly()
    {
        CoreAssembly.GetName().Name.Should().Be("ReelBolt.Engine.Core");
    }

    [Fact]
    public void Core_references_only_allowlisted_assemblies()
    {
        string[] referenced = [.. CoreAssembly.GetReferencedAssemblies().Select(a => a.Name!)];

        string[] outside = [.. referenced.Where(name => !IsAllowed(name))];

        outside.Should().BeEmpty("the engine core may reference only the BCL and Microsoft.Extensions.Logging.Abstractions");
    }

    [Fact]
    public void Core_does_not_reference_shared_or_workflow_engine()
    {
        string[] referenced = [.. CoreAssembly.GetReferencedAssemblies().Select(a => a.Name!)];

        referenced.Should().NotContain(["ReelBolt.Shared", "ReelBolt.WorkflowEngine", "ReelBolt.Inference.Api"]);
    }

    private static bool IsAllowed(string name) =>
        AllowedExact.Contains(name, StringComparer.Ordinal)
        || AllowedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
}
