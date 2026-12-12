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
        var expected = new Dictionary<string, string>
        {
            [@"\\server\share\a.mp4"] = "WINDOWS_UNC_PATH_UNSUPPORTED",
            [@"\\?\UNC\server\share\a.mp4"] = "WINDOWS_UNC_PATH_UNSUPPORTED",
            [@"\\.\pipe\x"] = "WINDOWS_DEVICE_PATH_UNSUPPORTED",
            [@"C:a.mp4"] = "WINDOWS_DRIVE_RELATIVE_PATH_UNSUPPORTED",
            [@"\a.mp4"] = "WINDOWS_ROOT_RELATIVE_PATH_UNSUPPORTED",
            [@"C:\a\b.mp4:stream"] = "WINDOWS_ALTERNATE_STREAM_UNSUPPORTED",
        };
        foreach (var (path, code) in expected)
        {
            var open = () => HostPathRules.MediaInput("input", path);
            open.Should().Throw<RpcException>().Which.Message.Should().Contain($"({code})");
        }
    }

    [WindowsOnlyFact]
    public void The_home_folder_rule_ignores_case()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var refuse = () => HostPathRules.ScratchRoot("scratchRoot", home.ToUpperInvariant());

        refuse.Should().Throw<RpcException>().Which.Message.Should().Contain("home folder");
    }

    [WindowsOnlyFact]
    public void An_output_path_longer_than_260_characters_is_validated_and_committed_without_replacing()
    {
        var deep = Path.Combine(_root, string.Join('\\', Enumerable.Repeat(new string('d', 40), 7)));
        Directory.CreateDirectory(@"\\?\" + deep);
        var policy = new OutputPathPolicy(_root, null);
        var final = Path.Combine(deep, "out.mp4");
        policy.Validate(final, ".mp4").Should().Be(final);
        var temporary = policy.TemporaryNameFor(final);
        File.WriteAllText(@"\\?\" + temporary, "rendered");

        policy.Commit(temporary, final);

        File.ReadAllText(@"\\?\" + final).Should().Be("rendered");
        final.Length.Should().BeGreaterThan(260);
    }

    [WindowsOnlyFact]
    public void A_root_that_is_itself_a_junction_is_refused()
    {
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(real);
        var junction = Path.Combine(_root, "junctionroot");
        MakeJunction(junction, real);

        var policy = new OutputPathPolicy(junction, null);
        var validate = () => policy.Validate(Path.Combine(junction, "out.mp4"), ".mp4");

        validate.Should().Throw<RpcException>().Which.Message.Should().Contain("WINDOWS_LINKED_ROOT");
    }

    [WindowsOnlyFact]
    public void A_case_variant_sibling_of_the_root_in_a_case_sensitive_folder_is_refused()
    {
        var parent = Path.Combine(_root, "cs");
        Directory.CreateDirectory(parent);
        RunFsutil($"file setCaseSensitiveInfo \"{parent}\" enable");
        var root = Path.Combine(parent, "Root");
        var variant = Path.Combine(parent, "root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(variant);

        var policy = new OutputPathPolicy(root, null);
        var validate = () => policy.Validate(Path.Combine(variant, "out.mp4"), ".mp4");

        validate.Should().Throw<RpcException>().Which.Message.Should().Contain("WINDOWS_CASE_VARIANT_PATH");
    }

    private static void MakeJunction(string link, string target) =>
        RunTool("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"");

    private static void RunFsutil(string arguments) => RunTool("fsutil.exe", arguments);

    private static void RunTool(string tool, string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool, arguments)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }
}
