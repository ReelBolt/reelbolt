#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Services.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// The three render codes of the retired renderer exist only so a stored run result keeps its class and its sentence:
/// no production code may emit them, and the new render path names its behaviour instead of refusing.
/// </summary>
public sealed class RetiredRenderCodesGuardTests
{
    private static readonly string[] RetiredCodes = ["RENDER_NOT_SUPPORTED_YET", "RENDER_SETTING_UNAVAILABLE", "RENDER_PART_UNSUPPORTED"];

    private static readonly Regex UnsupportedRenderCode = new("\"RENDER_[A-Z0-9_]*(?:NOT_SUPPORTED|UNSUPPORTED)[A-Z0-9_]*\"", RegexOptions.Compiled);

    private static readonly string[] ProductionRoots = ["inference/src", "api", "mcp", "sandbox", "cli", "web"];

    private static readonly string[] SkippedDirectories = ["node_modules", "bin", "obj", "Migrations", ".next", "tests", "__tests__", "messages", "e2e"];

    private static readonly HashSet<string> LegacyFiles = new(StringComparer.Ordinal)
    {
        "inference/src/ReelBolt.WorkflowEngine/Services/Billing/FailureClassifier.cs",
        "inference/src/ReelBolt.WorkflowEngine/Services/Billing/FailureMessages.cs",
        "web/components/workflow-apps/run-model.ts",
    };

    [Fact]
    public void The_classifier_maps_every_retired_render_code_as_a_platform_failure()
    {
        foreach (string code in RetiredCodes)
        {
            FailureClassifier.TryGetCode(code, out FailureClass failureClass).Should().BeTrue(code);
            failureClass.Should().Be(FailureClass.PlatformInternal, code);
        }
    }

    [Fact]
    public void No_production_source_emits_a_retired_render_code_outside_the_legacy_mapping()
    {
        string repo = RepositoryRoot();
        List<string> offenders = [];
        foreach (string root in ProductionRoots)
        {
            string dir = Path.Combine(repo, root);
            if (!Directory.Exists(dir))
                continue;

            foreach (string file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
                bool source = file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".ts", StringComparison.Ordinal)
                    || file.EndsWith(".tsx", StringComparison.Ordinal) || file.EndsWith(".go", StringComparison.Ordinal)
                    || file.EndsWith(".py", StringComparison.Ordinal);
                if (!source || LegacyFiles.Contains(rel) || rel.Split('/').Any(part => SkippedDirectories.Contains(part)) || rel.Contains(".test.", StringComparison.Ordinal))
                    continue;

                string text = File.ReadAllText(file);
                if (RetiredCodes.Any(code => text.Contains(code, StringComparison.Ordinal)) || UnsupportedRenderCode.IsMatch(text))
                    offenders.Add(rel);
            }
        }

        offenders.Should().BeEmpty("a retired render code may only be mapped for stored runs, never emitted");
    }

    private static string RepositoryRoot([CallerFilePath] string sourceFile = "")
    {
        DirectoryInfo? dir = new FileInfo(sourceFile).Directory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "inference", "src")))
            dir = dir.Parent;

        dir.Should().NotBeNull("the test runs inside the repository");
        return dir!.FullName;
    }
}
