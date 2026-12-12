using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class MusicBeatProbeCauseTests
{
    [Fact]
    public void A_remote_session_failure_reports_its_own_code()
    {
        Exception failure = new RunnerSessionOpException("stage_failed", "the stage failed", sessionLost: false, retryable: true);

        MusicBeatProbe.CauseOf(failure).Should().Be("stage_failed");
    }

    [Fact]
    public void A_workspace_failure_reports_its_own_code()
    {
        Exception failure = new MediaWorkspaceException("argv_empty", "an empty argv");

        MusicBeatProbe.CauseOf(failure).Should().Be("argv_empty");
    }

    [Fact]
    public void A_file_over_the_read_limit_reports_file_too_large()
    {
        Exception failure = new MediaWorkspaceFileTooLargeException("a/b.wav", 10, 5);

        MusicBeatProbe.CauseOf(failure).Should().Be("file_too_large");
    }

    [Fact]
    public void Any_other_failure_reports_its_class_name()
    {
        MusicBeatProbe.CauseOf(new InvalidOperationException("boom")).Should().Be("InvalidOperationException");
    }

    [Fact]
    public void Only_the_two_known_exceptions_carry_a_code()
    {
        Type[] implementers = [.. new[] { typeof(MediaWorkspaceException).Assembly, typeof(RunnerSessionOpException).Assembly }
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(t => t is { IsClass: true } && typeof(ICodedException).IsAssignableFrom(t))];

        implementers.Should().BeEquivalentTo([typeof(MediaWorkspaceException), typeof(RunnerSessionOpException)]);
    }

    [Fact]
    public void Every_workspace_exception_code_is_a_fixed_lower_snake_literal()
    {
        string source = File.ReadAllText(Path.Combine(RepositoryRoot(), "inference", "src", "ReelBolt.WorkflowEngine", "Services", "Video", "RemoteMediaWorkspace.cs"));
        MatchCollection constructions = Regex.Matches(source, @"new\s+MediaWorkspaceException\(\s*([^,]+),");

        constructions.Should().NotBeEmpty();
        foreach (Match construction in constructions)
        {
            construction.Groups[1].Value.Trim().Should().MatchRegex("^\"[a-z][a-z0-9_]*\"$", "the code is a fixed token, never text built from a path or an argument");
        }
    }

    private static string RepositoryRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "inference", "ReelBolt.sln")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("the test runs inside the repository");
        return dir!;
    }
}
