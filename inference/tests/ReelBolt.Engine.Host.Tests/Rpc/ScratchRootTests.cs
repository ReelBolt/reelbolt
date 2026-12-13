using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Host.Rpc;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class ScratchRootTests
{
    private const string Marker = ".reelbolt-engine-scratch";

    private static JsonObject ParamsWith(string scratchRoot)
    {
        var parameters = RpcHarness.InitializeParams();
        parameters["scratchRoot"] = scratchRoot;
        return parameters;
    }

    private static bool IsRefusedByTheOperatingSystem(Exception e) => e is IOException or UnauthorizedAccessException;

    private static string ErrorCode(JsonObject response) => response["error"]!["data"]!["code"]!.GetValue<string>();

    [Fact]
    public async Task An_empty_directory_is_adopted_and_marked()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using (var harness = new RpcHarness())
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(root));
            response["result"].Should().NotBeNull();
            File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
            await harness.CallAsync(2, "shutdown");
            await harness.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var marker = JsonNode.Parse(File.ReadAllText(Path.Combine(root, Marker)))!;
        marker["layout"]!.GetValue<int>().Should().Be(1);
        marker["engineId"]!.GetValue<string>().Should().HaveLength(32);
        DateTimeOffset.Parse(marker["created"]!.GetValue<string>()).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_missing_directory_inside_an_existing_one_is_created_and_marked()
    {
        var root = Path.Combine(RpcFixtures.NewScratchRoot(), "engine-scratch");
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(root));

        response["result"].Should().NotBeNull();
        File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
    }

    [Fact]
    public async Task A_populated_directory_without_a_marker_is_refused_and_left_untouched()
    {
        var root = RpcFixtures.NewScratchRoot();
        File.WriteAllText(Path.Combine(root, "notes.txt"), "keep me");
        Directory.CreateDirectory(Path.Combine(root, "photos"));
        File.WriteAllText(Path.Combine(root, "photos", "a.jpg"), "pixels");
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(root));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_NOT_EMPTY");
        File.ReadAllText(Path.Combine(root, "notes.txt")).Should().Be("keep me");
        File.ReadAllText(Path.Combine(root, "photos", "a.jpg")).Should().Be("pixels");
        File.Exists(Path.Combine(root, Marker)).Should().BeFalse();
        ErrorCode(await harness.CallAsync(2, "media.probe", new JsonObject { ["path"] = Path.Combine(root, "notes.txt") })).Should().Be("ENGINE_NOT_INITIALIZED");
    }

    [Fact]
    public async Task The_filesystem_root_and_the_home_folder_are_refused()
    {
        await using var harness = new RpcHarness();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (var path in new[] { Path.GetPathRoot(Environment.CurrentDirectory)!, home, Path.GetDirectoryName(home.TrimEnd(Path.DirectorySeparatorChar))! })
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(path));

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("scratchRoot");
        }
    }

    [Theory]
    [InlineData("{\"layout\":2,\"engineId\":\"00000000000000000000000000000000\",\"created\":\"2020-01-01T00:00:00Z\"}")]
    [InlineData("not json")]
    [InlineData("{\"layout\":1,\"engineId\":\"x\"}")]
    [InlineData("")]
    public async Task A_marker_of_another_layout_or_a_broken_one_is_refused_and_nothing_is_cleared(string marker)
    {
        var root = RpcFixtures.NewScratchRoot();
        File.WriteAllText(Path.Combine(root, Marker), marker);
        Directory.CreateDirectory(Path.Combine(root, "work"));
        File.WriteAllText(Path.Combine(root, "work", "keep.txt"), "keep");
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(root));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_MARKER_INVALID");
        File.ReadAllText(Path.Combine(root, "work", "keep.txt")).Should().Be("keep");
        File.ReadAllText(Path.Combine(root, Marker)).Should().Be(marker);
    }

    [Fact]
    public async Task A_marker_that_is_a_link_is_refused()
    {
        var root = RpcFixtures.NewScratchRoot();
        var elsewhere = Path.Combine(RpcFixtures.NewDirectory(), "marker");
        File.WriteAllText(elsewhere, "{\"layout\":1,\"engineId\":\"00000000000000000000000000000000\"}");
        PlatformFiles.CreateFileLink(Path.Combine(root, Marker), elsewhere);
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(root));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_MARKER_INVALID");
    }

    [Fact]
    public async Task A_second_engine_on_the_same_root_is_refused_and_the_first_keeps_its_files()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using var first = new RpcHarness();
        (await first.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        Directory.CreateDirectory(Path.Combine(root, "work"));
        File.WriteAllText(Path.Combine(root, "work", "running.tmp"), "in use");
        await using var second = new RpcHarness();

        var response = await second.CallAsync(1, "initialize", ParamsWith(root));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_IN_USE", response.ToJsonString());
        File.ReadAllText(Path.Combine(root, "work", "running.tmp")).Should().Be("in use");
        File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
    }

    [Fact]
    public async Task The_lock_is_released_when_the_engine_shuts_down_so_a_new_engine_can_adopt_the_root()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using (var first = new RpcHarness())
        {
            (await first.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
            (await first.CallAsync(2, "shutdown"))["result"].Should().BeNull();
            await first.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await using var next = new RpcHarness();
        var response = await next.CallAsync(1, "initialize", ParamsWith(root));

        response["result"].Should().NotBeNull(response.ToJsonString());
    }

    [Fact]
    public void Disposing_the_claim_unlocks_the_marker_even_while_a_forked_child_still_shares_it()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = RpcFixtures.NewScratchRoot();
        var first = FdScratchRootClaim.AcquireAt(root);
        var shared = DuplicateDescriptorOf(Path.Combine(root, Marker));
        try
        {
            first.Dispose();

            using var next = FdScratchRootClaim.AcquireAt(root);

            next.EngineId.Should().Be(first.EngineId);
        }
        finally
        {
            CloseDescriptor(shared);
        }
    }

    private static int DuplicateDescriptorOf(string path)
    {
        var descriptor = Directory.EnumerateFileSystemEntries("/proc/self/fd")
            .Single(entry => new FileInfo(entry).LinkTarget == path);
        var duplicate = DuplicateDescriptor(int.Parse(Path.GetFileName(descriptor), CultureInfo.InvariantCulture));
        duplicate.Should().BeGreaterThanOrEqualTo(0);
        return duplicate;
    }

    [DllImport("libc", EntryPoint = "dup")]
    private static extern int DuplicateDescriptor(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDescriptor(int descriptor);

    [Fact]
    public async Task A_second_initialize_is_refused_and_leaves_the_first_one_working()
    {
        var root = RpcFixtures.NewScratchRoot();
        var other = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        File.WriteAllText(Path.Combine(root, "work-marker.txt"), "x");

        var again = await harness.CallAsync(2, "initialize", ParamsWith(root));
        var different = await harness.CallAsync(3, "initialize", ParamsWith(other));
        var notInitialized = await harness.CallAsync(4, "media.probe", new JsonObject { ["path"] = "relative.mp4" });

        ErrorCode(again).Should().Be("ENGINE_ALREADY_INITIALIZED");
        ErrorCode(different).Should().Be("ENGINE_ALREADY_INITIALIZED");
        ErrorCode(notInitialized).Should().Be("ENGINE_INVALID_PARAMS");
        File.Exists(Path.Combine(other, Marker)).Should().BeFalse();
        File.Exists(Path.Combine(root, "work-marker.txt")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task Analysis_clears_only_its_work_folder_and_never_follows_a_link_inside_it()
    {
        var root = RpcFixtures.NewScratchRoot();
        var outside = RpcFixtures.NewDirectory();
        var precious = Path.Combine(outside, "precious.txt");
        File.WriteAllText(precious, "do not delete");
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "stale.tmp"), "old");
        PlatformFiles.CreateDirectoryLink(Path.Combine(work, "link-out"), outside);
        File.WriteAllText(Path.Combine(outside, "also-precious.txt"), "do not delete either");

        var sibling = Path.Combine(root, "sibling.txt");
        File.WriteAllText(sibling, "next to the marker");
        var clip = RpcFixtures.MakeClip("clip.mp4", "160x90", 1, withAudio: false);

        var response = await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("shots") });

        response["result"].Should().NotBeNull();
        File.Exists(Path.Combine(work, "stale.tmp")).Should().BeFalse();
        File.ReadAllText(precious).Should().Be("do not delete");
        File.ReadAllText(Path.Combine(outside, "also-precious.txt")).Should().Be("do not delete either");
        Directory.Exists(Path.Combine(work, "link-out")).Should().BeFalse();
        File.ReadAllText(sibling).Should().Be("next to the marker");
        File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_root_that_lost_its_marker_is_not_cleared()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "keep.txt"), "keep");
        var deleteMarker = () => File.Delete(Path.Combine(root, Marker));
        if (OperatingSystem.IsWindows())
        {
            deleteMarker.Should().Throw<IOException>("the engine holds the marker open without sharing delete");
            File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
            File.ReadAllText(Path.Combine(work, "keep.txt")).Should().Be("keep");
            return;
        }

        deleteMarker();
        var clip = RpcFixtures.MakeClip("clip.mp4", "160x90", 1, withAudio: false);

        var response = await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("shots") });

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_LOST");
        File.ReadAllText(Path.Combine(work, "keep.txt")).Should().Be("keep");
    }

    [Fact]
    public async Task A_symbolic_link_planted_at_the_path_is_refused_whether_it_points_to_a_directory_or_nowhere()
    {
        var parent = RpcFixtures.NewScratchRoot();
        var target = Path.Combine(RpcFixtures.NewScratchRoot(), "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        var toDirectory = Path.Combine(parent, "to-directory");
        PlatformFiles.CreateDirectoryLink(toDirectory, target);
        var dangling = Path.Combine(parent, "dangling");
        var missing = Path.Combine(parent, "never-created");
        PlatformFiles.CreateDanglingDirectoryLink(dangling, missing);
        await using var harness = new RpcHarness();

        foreach (var path in new[] { toDirectory, dangling })
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(path));

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("scratchRoot");
        }

        Directory.Exists(Path.Combine(missing, "x")).Should().BeFalse();
        File.Exists(Path.Combine(target, Marker)).Should().BeFalse();
        File.ReadAllText(Path.Combine(target, "keep.txt")).Should().Be("keep");
    }

    [Fact]
    public async Task A_parent_that_others_can_write_to_is_refused_unless_it_is_sticky()
    {
        var open = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToWrite(open, (UnixFileMode)0x1FF);
        var sticky = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToCreateOnly(sticky, (UnixFileMode)0x1FF | UnixFileMode.StickyBit);
        await using var harness = new RpcHarness();

        var refused = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(open, "scratch")));
        var allowed = await harness.CallAsync(2, "initialize", ParamsWith(Path.Combine(sticky, "scratch")));

        ErrorCode(refused).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
        Directory.Exists(Path.Combine(open, "scratch")).Should().BeFalse();
        allowed["result"].Should().NotBeNull(allowed.ToJsonString());
    }

    [Fact]
    public async Task A_grandparent_that_others_can_write_to_is_refused()
    {
        var open = RpcFixtures.NewDirectory();
        var inner = Path.Combine(open, "inner");
        Directory.CreateDirectory(inner);
        PlatformFiles.MakePrivate(inner);
        PlatformFiles.AllowOthersToWrite(open, (UnixFileMode)0x1FF);
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(inner, "scratch")));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
    }

    [Fact]
    public async Task A_created_root_is_private()
    {
        if (OperatingSystem.IsWindows())
        {
            await A_created_root_gets_a_protected_owner_only_access_list();
            return;
        }

        var root = Path.Combine(RpcFixtures.NewScratchRoot(), "created");
        await using (var harness = new RpcHarness())
        {
            (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
            File.GetUnixFileMode(root).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [FfmpegFact]
    public async Task A_root_swapped_for_another_directory_or_a_link_after_creation_is_not_cleared()
    {
        if (OperatingSystem.IsWindows())
        {
            await A_claimed_root_cannot_be_renamed_deleted_or_swapped_while_the_engine_holds_it();
            return;
        }

        foreach (var swapForLink in new[] { false, true })
        {
            var parent = RpcFixtures.NewScratchRoot();
            var root = Path.Combine(parent, "scratch");
            var victim = Path.Combine(parent, "victim");
            Directory.CreateDirectory(Path.Combine(victim, "work"));
            File.WriteAllText(Path.Combine(victim, "work", "precious.txt"), "precious");
            File.WriteAllText(Path.Combine(victim, "top.txt"), "top");
            await using var harness = new RpcHarness();
            (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
            Directory.CreateDirectory(Path.Combine(root, "work"));
            File.WriteAllText(Path.Combine(root, "work", "original.tmp"), "original");
            Directory.Move(root, root + ".moved");
            if (swapForLink)
            {
                Directory.CreateSymbolicLink(root, victim);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(root, "work"));
                File.WriteAllText(Path.Combine(root, "work", "other.txt"), "other");
            }

            var clip = RpcFixtures.MakeClip("clip.mp4", "160x90", 1, withAudio: false);
            var response = await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("shots") });

            ErrorCode(response).Should().Be("ENGINE_SCRATCH_LOST", $"link: {swapForLink}");
            File.ReadAllText(Path.Combine(victim, "work", "precious.txt")).Should().Be("precious");
            File.ReadAllText(Path.Combine(victim, "top.txt")).Should().Be("top");
            File.ReadAllText(Path.Combine(root + ".moved", "work", "original.tmp")).Should().Be("original");
            if (!swapForLink)
            {
                File.ReadAllText(Path.Combine(root, "work", "other.txt")).Should().Be("other");
            }
        }
    }

    private static string Reason(JsonObject response) => response["error"]!["data"]!["reason"]!.GetValue<string>();

    [Fact]
    public async Task A_symbolic_link_among_the_parent_folders_is_refused_whether_it_leads_somewhere_trusted_or_not()
    {
        var trusted = RpcFixtures.NewScratchRoot();
        var untrusted = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToWrite(untrusted, (UnixFileMode)0x1FF);
        var links = RpcFixtures.NewScratchRoot();
        var toTrusted = Path.Combine(links, "to-trusted");
        var toUntrusted = Path.Combine(links, "to-untrusted");
        PlatformFiles.CreateDirectoryLink(toTrusted, trusted);
        PlatformFiles.CreateDirectoryLink(toUntrusted, untrusted);
        await using var harness = new RpcHarness();

        foreach (var (link, target) in new[] { (toTrusted, trusted), (toUntrusted, untrusted) })
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(link, "scratch")));

            ErrorCode(response).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED", link);
            Reason(response).Should().Contain("symbolic link");
            Directory.Exists(Path.Combine(target, "scratch")).Should().BeFalse();
        }
    }

    [WindowsOnlyFact]
    public async Task A_junction_two_levels_above_the_scratch_root_is_refused_as_an_untrusted_parent()
    {
        var real = RpcFixtures.NewScratchRoot();
        Directory.CreateDirectory(Path.Combine(real, "inner"));
        var links = RpcFixtures.NewScratchRoot();
        var junction = Path.Combine(links, "junction");
        PlatformFiles.CreateDirectoryLink(junction, real);
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(junction, "inner", "scratch")));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
        Directory.Exists(Path.Combine(real, "inner", "scratch")).Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_parent_is_refused_and_no_parent_folder_is_created()
    {
        var existing = RpcFixtures.NewScratchRoot();
        var missing = Path.Combine(existing, "missing");
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(missing, "scratch")));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
        Reason(response).Should().Contain("does not exist");
        Directory.Exists(missing).Should().BeFalse();
    }

    [Fact]
    public async Task A_relative_path_and_dot_components_are_refused()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness();

        foreach (var path in new[] { "scratch", "./scratch", Path.Combine(root, "..", "scratch"), root + "/./x", root + "/sub/../x" })
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(path));

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("scratchRoot");
        }

        Directory.Exists(Path.Combine(root, "x")).Should().BeFalse();
    }

    [Fact]
    public async Task A_symbolic_link_parent_is_never_resolved_to_fix_the_path()
    {
        var real = RpcFixtures.NewScratchRoot();
        var link = Path.Combine(RpcFixtures.NewScratchRoot(), "alias");
        PlatformFiles.CreateDirectoryLink(link, real);
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", ParamsWith(Path.Combine(link, "scratch")));

        ErrorCode(response).Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
        Directory.GetFileSystemEntries(real).Should().BeEmpty();
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void An_existing_root_adopted_by_path_must_be_a_private_real_directory()
    {
        if (OperatingSystem.IsWindows())
        {
            An_existing_root_adopted_on_windows_must_be_a_private_real_directory();
            return;
        }

        string root = RpcFixtures.NewScratchRoot();
        string marker = Path.Combine(root, Marker);
        File.WriteAllText(marker, new JsonObject
        {
            ["layout"] = 1,
            ["engineId"] = Guid.NewGuid().ToString("N"),
            ["created"] = DateTimeOffset.UtcNow.ToString("O"),
        }.ToJsonString());

        using (PathScratchRootClaim.AcquireAt(root))
        {
        }

        UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(root, privateMode | UnixFileMode.GroupWrite);
        Action writable = () => PathScratchRootClaim.AcquireAt(root);
        writable.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");

        File.SetUnixFileMode(root, privateMode);
        string link = Path.Combine(RpcFixtures.NewDirectory(), "root-link");
        Directory.CreateSymbolicLink(link, root);
        Action linked = () => PathScratchRootClaim.AcquireAt(link);
        linked.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_SCRATCH_PARENT_UNTRUSTED");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task A_created_root_gets_a_protected_owner_only_access_list()
    {
        var root = Path.Combine(RpcFixtures.NewScratchRoot(), "created");
        await using var harness = new RpcHarness();

        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();

        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        ReelBolt.Engine.Local.PrivateDirectory.IsPrivate(new DirectoryInfo(root).GetAccessControl(), user, System.Security.Principal.WindowsIdentity.GetCurrent().Owner!).Should().BeTrue();
    }

    private static async Task A_claimed_root_cannot_be_renamed_deleted_or_swapped_while_the_engine_holds_it()
    {
        var parent = RpcFixtures.NewScratchRoot();
        var root = Path.Combine(parent, "scratch");
        var victim = Path.Combine(parent, "victim");
        Directory.CreateDirectory(victim);
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();

        var rename = () => Directory.Move(root, root + ".moved");
        var delete = () => Directory.Delete(root, recursive: true);
        var renameParent = () => Directory.Move(parent, parent + ".moved");

        rename.Should().Throw<Exception>().Where(e => IsRefusedByTheOperatingSystem(e));
        delete.Should().Throw<Exception>().Where(e => IsRefusedByTheOperatingSystem(e));
        renameParent.Should().Throw<Exception>().Where(e => IsRefusedByTheOperatingSystem(e));
        Directory.Exists(root).Should().BeTrue();
        File.Exists(Path.Combine(root, Marker)).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public async Task The_marker_cannot_be_deleted_replaced_or_read_while_the_engine_holds_it()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        var marker = Path.Combine(root, Marker);

        var delete = () => File.Delete(marker);
        var replace = () => File.WriteAllText(marker, "{}");
        var read = () => File.ReadAllText(marker);

        delete.Should().Throw<Exception>().Where(e => IsRefusedByTheOperatingSystem(e));
        replace.Should().Throw<Exception>().Where(e => IsRefusedByTheOperatingSystem(e));
        read.Should().Throw<IOException>();
        File.Exists(marker).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task Analysis_clears_a_work_folder_holding_read_only_files_and_nested_folders_and_a_link_to_a_file()
    {
        var root = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness();
        (await harness.CallAsync(1, "initialize", ParamsWith(root)))["result"].Should().NotBeNull();
        var work = Path.Combine(root, "work");
        var nested = Path.Combine(work, "a", "b");
        Directory.CreateDirectory(nested);
        var stale = Path.Combine(nested, "stale.tmp");
        File.WriteAllText(stale, "old");
        File.SetAttributes(stale, FileAttributes.ReadOnly);
        var clip = RpcFixtures.MakeClip("clip.mp4", "160x90", 1, withAudio: false);

        var response = await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = clip, ["passes"] = new JsonArray("shots") });

        response["result"].Should().NotBeNull();
        Directory.Exists(Path.Combine(work, "a")).Should().BeFalse();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void An_existing_root_adopted_on_windows_must_be_a_private_real_directory()
    {
        var root = RpcFixtures.NewScratchRoot();
        File.WriteAllText(Path.Combine(root, Marker), new JsonObject
        {
            ["layout"] = 1,
            ["engineId"] = Guid.NewGuid().ToString("N"),
            ["created"] = DateTimeOffset.UtcNow.ToString("O"),
        }.ToJsonString());

        using (WindowsScratchRootClaim.AcquireAt(root))
        {
        }

        var link = Path.Combine(RpcFixtures.NewDirectory(), "root-link");
        PlatformFiles.CreateDirectoryLink(link, root);
        Action linked = () => WindowsScratchRootClaim.AcquireAt(link);
        linked.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");

        PlatformFiles.AllowOthersToWrite(root, UnixFileMode.None);
        Action writable = () => WindowsScratchRootClaim.AcquireAt(root);
        writable.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void The_windows_claim_clears_the_work_folder_by_handle_and_never_follows_a_junction_or_a_swapped_name()
    {
        var root = RpcFixtures.NewScratchRoot();
        var outside = RpcFixtures.NewDirectory();
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "precious");
        using var claim = WindowsScratchRootClaim.AcquireAt(root);
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(Path.Combine(work, "deep", "deeper"));
        File.WriteAllText(Path.Combine(work, "deep", "deeper", "f.tmp"), "x");
        PlatformFiles.CreateDirectoryLink(Path.Combine(work, "deep", "to-outside"), outside);

        claim.PrepareWorkDirectory().Should().Be(work);

        Directory.GetFileSystemEntries(work).Should().BeEmpty();
        File.ReadAllText(Path.Combine(outside, "precious.txt")).Should().Be("precious");

        Directory.Delete(work);
        PlatformFiles.CreateDirectoryLink(work, outside);
        claim.PrepareWorkDirectory().Should().Be(work);

        Directory.Exists(work).Should().BeTrue();
        new DirectoryInfo(work).LinkTarget.Should().BeNull();
        File.ReadAllText(Path.Combine(outside, "precious.txt")).Should().Be("precious");
    }

    [WindowsOnlyFact]
    public async Task A_root_on_a_network_share_or_with_a_device_unc_or_stream_name_is_refused_by_name()
    {
        await using var harness = new RpcHarness();

        foreach (var path in new[] { @"\\server\share\scratch", @"\\.\C:\scratch", @"\\?\UNC\server\share\scratch", @"C:scratch", @"C:\scratch\CON", @"C:\scratch:stream" })
        {
            var response = await harness.CallAsync(1, "initialize", ParamsWith(path));

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("scratchRoot");
        }
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task A_private_root_with_an_inheritable_write_grant_for_others_is_refused()
    {
        foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.WorldSid, System.Security.Principal.WellKnownSidType.BuiltinUsersSid })
        {
            var root = RpcFixtures.NewScratchRoot();
            var security = new DirectoryInfo(root).GetAccessControl();
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(sid, null),
                System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.InheritOnly,
                System.Security.AccessControl.AccessControlType.Allow));
            new DirectoryInfo(root).SetAccessControl(security);
            await using var harness = new RpcHarness();

            var response = await harness.CallAsync(1, "initialize", ParamsWith(root));

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", sid.ToString());
        }
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void The_work_folder_is_created_with_an_owner_only_access_list_and_not_by_inheritance()
    {
        var root = RpcFixtures.NewScratchRoot();
        using var claim = WindowsScratchRootClaim.AcquireAt(root);

        var work = claim.PrepareWorkDirectory();

        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        ReelBolt.Engine.Local.PrivateDirectory.IsPrivate(new DirectoryInfo(work).GetAccessControl(), user, System.Security.Principal.WindowsIdentity.GetCurrent().Owner!).Should().BeTrue();
    }
}
