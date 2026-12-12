using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class WindowsPathConfinementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-winout-" + Guid.NewGuid().ToString("N"));

    public WindowsPathConfinementTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var junction in Directory.EnumerateDirectories(_root).Where(d => new DirectoryInfo(d).LinkTarget is not null))
        {
            Directory.Delete(junction);
        }

        Directory.Delete(_root, recursive: true);
    }

    [WindowsOnlyFact]
    public void The_output_policy_refuses_streams_reserved_names_and_trailing_dots()
    {
        var policy = new OutputPathPolicy(_root, null);

        foreach (var name in new[] { "out.mp4:stream", "NUL.mp4", "out.mp4.", "out .mp4 " })
        {
            var validate = () => policy.Validate(Path.Combine(_root, name), ".mp4");
            validate.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");
        }
    }

    [WindowsOnlyFact]
    public void The_output_policy_compares_the_root_without_regard_to_case()
    {
        var policy = new OutputPathPolicy(_root, null);

        policy.Validate(Path.Combine(_root.ToUpperInvariant(), "out.mp4"), ".mp4").Should().EndWith("out.mp4");
    }

    [WindowsOnlyFact]
    public void The_output_policy_refuses_a_folder_that_is_a_junction()
    {
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(real);
        var junction = Path.Combine(_root, "junction");
        using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{real}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!)
        {
            process.WaitForExit();
            process.ExitCode.Should().Be(0);
        }

        var policy = new OutputPathPolicy(_root, null);
        var validate = () => policy.Validate(Path.Combine(junction, "out.mp4"), ".mp4");

        validate.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");
    }

    [WindowsOnlyFact]
    public void A_file_that_appears_before_the_commit_is_never_replaced()
    {
        var policy = new OutputPathPolicy(_root, null);
        var final = Path.Combine(_root, "out.mp4");
        var temporary = policy.TemporaryNameFor(final);
        File.WriteAllText(temporary, "rendered");
        File.WriteAllText(final, "someone else's file");

        var commit = () => policy.Commit(temporary, final);

        commit.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");
        File.ReadAllText(final).Should().Be("someone else's file");
    }

    [WindowsOnlyFact]
    public void A_committed_output_can_be_replaced_by_the_next_render_of_the_same_path()
    {
        var policy = new OutputPathPolicy(_root, null);
        var final = Path.Combine(_root, "out.mp4");
        var first = policy.TemporaryNameFor(final);
        File.WriteAllText(first, "first");
        policy.Commit(first, final);
        var second = policy.TemporaryNameFor(final);
        File.WriteAllText(second, "second");

        policy.Commit(second, final);

        File.ReadAllText(final).Should().Be("second");
        File.Exists(second).Should().BeFalse();
    }

    [WindowsOnlyFact]
    public void Host_paths_refuse_unc_device_and_drive_relative_forms_with_a_named_code()
    {
        foreach (var path in new[] { @"\\server\share\a.mp4", @"\\.\pipe\x", @"C:a.mp4", @"\\?\UNC\server\share\a.mp4" })
        {
            var open = () => HostPathRules.MediaInput("input", path);
            open.Should().Throw<RpcException>().Which.Message.Should().Contain("WINDOWS_");
        }
    }
}
