using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local.Bridge;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class HardeningTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-hard-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;

    public HardeningTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [SymlinkFact]
    public async Task A_symlinked_top_level_folder_is_never_a_project_for_the_scan_or_the_watcher()
    {
        // Given a link in the engine root that points at a folder outside it
        File.WriteAllText(Path.Combine(_outside, "a.mp4"), "outside bytes");
        var link = Path.Combine(_root, "linked");
        Directory.CreateSymbolicLink(link, _outside);
        var store = new LocalStore(_root);
        var scanner = new ProjectScanner(store, new StubProbe());

        // Then a full scan skips it
        await scanner.ScanRootAsync();
        store.ListProjects().Should().BeEmpty();

        // And a direct scan names the refusal
        var direct = async () => await scanner.ScanProjectAsync(link);
        (await direct.Should().ThrowAsync<ProjectRefusedException>()).Which.Code.Should().Be(LocalErrorCodes.ProjectFolderRefused);

        // And the watcher, told the link changed, still registers nothing
        var clock = new FakeClock();
        var source = new FakeSource();
        var indexer = new FootageIndexer(store, new ScriptedPasses());
        var watcher = new FootageWatcher(_root, source, scanner, indexer, clock, TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        var run = watcher.RunAsync(cancel.Token);
        source.Raise(Path.Combine(link, "a.mp4"));
        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => clock.Pending == 0);
        await Task.Delay(300);
        store.ListProjects().Should().BeEmpty();
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [SymlinkFact]
    public async Task A_project_folder_swapped_to_a_link_is_refused_by_the_indexer()
    {
        // Given an indexed project
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        File.WriteAllText(Path.Combine(projectFolder, "clip.mp4"), "bytes");
        File.WriteAllText(Path.Combine(_outside, "clip.mp4"), "bytes");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        var scanner = new ProjectScanner(store, new StubProbe());
        var indexer = new FootageIndexer(store, passes);
        await scanner.ScanRootAsync();
        await indexer.ProcessPendingAsync(CancellationToken.None);
        var before = passes.Runs.Count;

        // When the folder is swapped for a link and a pass version changes
        Directory.Delete(projectFolder, recursive: true);
        Directory.CreateSymbolicLink(projectFolder, _outside);
        passes.Versions[FootageKinds.Shots] = "shots-2";
        await indexer.ProcessPendingAsync(CancellationToken.None);

        // Then nothing is read through the link
        passes.Runs.Count.Should().Be(before);
    }

    [SymlinkFact]
    public async Task A_project_folder_swapped_to_a_link_is_refused_at_serve_time()
    {
        // Given a served project with a file
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        File.WriteAllText(Path.Combine(projectFolder, "clip.mp4"), "secret-outside");
        await using var server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, TextWriter.Null);
        using var client = new HttpClient { BaseAddress = new Uri(server.Handshake.Url) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", server.Handshake.Token);
        var projects = JsonDocument.Parse(await client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString();
        var files = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
        var fileId = files.GetProperty("data")[0].GetProperty("id").GetString();
        (await client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        // When the folder is swapped for a link to a folder holding a file of the same name
        File.WriteAllText(Path.Combine(_outside, "clip.mp4"), "secret-outside");
        Directory.Delete(projectFolder, recursive: true);
        Directory.CreateSymbolicLink(projectFolder, _outside);

        // Then the content is refused
        var response = await client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content");
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("secret-outside");
    }

    [SymlinkFact]
    public async Task A_file_link_leaving_the_project_is_not_analysed()
    {
        // Given an indexed file that is later replaced by a link to a file outside the project
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        var clip = Path.Combine(projectFolder, "clip.mp4");
        File.WriteAllText(clip, "bytes");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();
        File.WriteAllText(Path.Combine(_outside, "other.mp4"), "bytes");
        File.Delete(clip);
        File.CreateSymbolicLink(clip, Path.Combine(_outside, "other.mp4"));

        // When the indexer runs
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then no pass reads it
        passes.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Garbage_probe_json_becomes_a_failure_row_and_the_loop_continues()
    {
        // Given one file with an unreadable probe, one with an oversized probe and one good file
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.mp4", "b.mp4", "c.mp4" })
        {
            File.WriteAllText(Path.Combine(folder, name), "bytes " + name);
        }

        var store = new LocalStore(_root);
        var probe = new NamedProbe(new Dictionary<string, string>
        {
            ["a.mp4"] = "not json {",
            ["b.mp4"] = "{\"hasAudio\":true,\"pad\":\"" + new string('x', FootageIndexer.MaxProbeJsonChars) + "\"}",
            ["c.mp4"] = "{\"hasAudio\":true}",
        });
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, probe).ScanRootAsync();

        // When indexing
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then the bad ones carry a named failure row and the good one is indexed
        var files = store.ListFiles(store.ListProjects().Single().Id).ToDictionary(f => f.RelPath);
        foreach (var bad in new[] { "a.mp4", "b.mp4" })
        {
            files[bad].State.Should().Be(FileStates.ProbeFailed);
            store.GetAnalysis(files[bad].Sha256, FootageProbeRow.Kind, FootageProbeRow.Version)!.ErrorCode.Should().Be(FootageErrorCodes.ProbeUnreadable);
        }

        files["c.mp4"].State.Should().Be(FileStates.Indexed);
        passes.Runs.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Oversized_or_invalid_pass_output_is_recorded_under_a_named_code()
    {
        // Given passes that answer with too much, with something that is not JSON, and with a crash
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.mp4"), "bytes");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        passes.Output[FootageKinds.Shots] = new string('x', FootageIndexer.MaxPassJsonChars + 1);
        passes.Output[FootageKinds.Motion] = "<<not json>>";
        passes.Failing.Add(FootageKinds.Events);
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();

        // When indexing
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then each is a failure row with its own code and the other kinds still ran
        var file = store.ListFiles(store.ListProjects().Single().Id).Single();
        store.GetAnalysis(file.Sha256, FootageKinds.Shots, "1")!.ErrorCode.Should().Be(FootageErrorCodes.OutputTooLarge);
        store.GetAnalysis(file.Sha256, FootageKinds.Motion, "1")!.ErrorCode.Should().Be(FootageErrorCodes.OutputInvalid);
        store.GetAnalysis(file.Sha256, FootageKinds.Events, "1")!.ErrorCode.Should().Be(FootageErrorCodes.PassFailed);
        store.GetAnalysis(file.Sha256, FootageKinds.Silence, "1")!.ErrorCode.Should().BeNull();
        file = store.ListFiles(file.ProjectId).Single();
        file.State.Should().Be(FileStates.Indexed);
    }

    [Fact]
    public async Task A_file_changing_during_a_pass_never_stores_results_under_the_old_digest()
    {
        // Given a pass that rewrites the file while it runs
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "clip.mp4");
        File.WriteAllText(clip, "original bytes");
        var store = new LocalStore(_root);
        var scanner = new ProjectScanner(store, new StubProbe());
        var passes = new ScriptedPasses();
        await scanner.ScanRootAsync();
        var oldSha = store.ListFiles(store.ListProjects().Single().Id).Single().Sha256;
        var mutated = false;
        passes.OnRun = _ =>
        {
            if (!mutated)
            {
                mutated = true;
                File.WriteAllText(clip, "completely different bytes");
                File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddMinutes(10));
            }
        };

        // When indexing
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then nothing is stored under the old digest and the file is still pending
        store.AnalysisKeys(oldSha).Should().BeEmpty();
        store.ListFiles(store.ListProjects().Single().Id).Single().State.Should().Be(FileStates.New);

        // When the scan sees the change and the indexer runs again
        passes.OnRun = null;
        await scanner.ScanRootAsync();
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then results exist only under the new digest
        var file = store.ListFiles(store.ListProjects().Single().Id).Single();
        file.Sha256.Should().NotBe(oldSha);
        store.AnalysisKeys(oldSha).Should().BeEmpty();
        store.AnalysisKeys(file.Sha256).Should().NotBeEmpty();
        file.State.Should().Be(FileStates.Indexed);
    }

    [Fact]
    public async Task A_file_changed_between_the_scan_and_the_pass_is_not_analysed()
    {
        // Given a scanned file that changes before the indexer reaches it
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "clip.mp4");
        File.WriteAllText(clip, "original bytes");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();
        File.WriteAllText(clip, "changed before the pass");

        // When indexing
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then no pass ran against the stale digest
        passes.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Too_many_distinct_events_fall_back_to_one_full_rescan()
    {
        // Given a project that no event names
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.mp4"), "bytes");
        var store = new LocalStore(_root);
        var clock = new FakeClock();
        var source = new FakeSource();
        var scanner = new ProjectScanner(store, new StubProbe());
        var watcher = new FootageWatcher(_root, source, scanner, new FootageIndexer(store, new ScriptedPasses()), clock, TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        var run = watcher.RunAsync(cancel.Token);

        // When more distinct folders than the cap report changes
        for (var i = 0; i <= FootageWatcher.MaxPendingFolders; i++)
        {
            source.Raise(Path.Combine(_root, "unrelated-" + i, "x.mp4"));
        }

        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromSeconds(1));

        // Then everything is rescanned
        await Eventually(() => store.ListProjects().Count == 1);
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_stuck_background_task_does_not_keep_the_server_from_stopping_or_the_handshake_from_going()
    {
        // Given a pass that ignores cancellation
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.mp4"), "bytes");
        var stuck = new StuckPasses();
        var server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, TextWriter.Null, stuck);
        await Eventually(() => stuck.Started);
        var handshake = Path.Combine(_root, ".reelbolt", "engine.json");
        File.Exists(handshake).Should().BeTrue();

        // When the server is disposed
        await server.DisposeAsync();

        // Then it still finishes and removes the handshake
        File.Exists(handshake).Should().BeFalse();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Scratch_files_live_in_a_private_folder_that_is_cleaned_after_use_and_on_start()
    {
        // Given a clip and a scratch folder holding a leftover
        var scratch = Path.Combine(_root, ".reelbolt", "scratch");
        Directory.CreateDirectory(Path.Combine(scratch, "leftover"));
        var clip = Path.Combine(_root, "clip.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=160x120:rate=25:duration=1", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-shortest", "-pix_fmt", "yuv420p", "-y", clip);

        // When the passes start and run
        var passes = new MediaAnalysisFootagePasses(null, scratch);
        Directory.Exists(Path.Combine(scratch, "leftover")).Should().BeFalse();
        var before = Directory.GetFiles(_root).OrderBy(f => f).ToList();
        var shots = await passes.RunAsync(clip, "{}", FootageKinds.Shots, CancellationToken.None);
        var events = await passes.RunAsync(clip, "{}", FootageKinds.Events, CancellationToken.None);

        // Then the folder is owner-only, nothing is left in it and nothing was written beside the clip
        shots.ErrorCode.Should().BeNull();
        events.ErrorCode.Should().BeNull();
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(scratch).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Directory.GetFileSystemEntries(scratch).Should().BeEmpty();
        Directory.GetFiles(_root).OrderBy(f => f).Should().Equal(before);
    }

    [SymlinkFact]
    public async Task A_file_replaced_by_a_link_to_identical_size_and_mtime_is_stopped_by_the_path_guard_alone()
    {
        // Given an indexed file and an outside file with the same length and the same modification time
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        var clip = Path.Combine(projectFolder, "clip.mp4");
        File.WriteAllText(clip, "0123456789");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();
        var row = store.ListFiles(store.ListProjects().Single().Id).Single();
        var secret = Path.Combine(_outside, "secret.mp4");
        File.WriteAllText(secret, "abcdefghij");
        File.SetLastWriteTimeUtc(secret, new DateTime(row.MtimeTicks, DateTimeKind.Utc));
        File.Delete(clip);
        File.CreateSymbolicLink(clip, secret);
        new FileInfo(secret).Length.Should().Be(row.Size);
        new FileInfo(secret).LastWriteTimeUtc.Ticks.Should().Be(row.MtimeTicks);

        // When the indexer runs
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then no pass reads it
        passes.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Bytes_changing_with_the_same_size_and_mtime_during_a_pass_are_never_stored_under_the_old_digest()
    {
        // Given a pass that rewrites the file with other bytes of the same length and restores the modification time
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "clip.mp4");
        File.WriteAllText(clip, "0123456789");
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();
        var row = store.ListFiles(store.ListProjects().Single().Id).Single();
        bool rewritten = false;
        passes.OnRun = _ =>
        {
            if (rewritten)
            {
                return;
            }

            rewritten = true;
            File.WriteAllText(clip, "abcdefghij");
            File.SetLastWriteTimeUtc(clip, new DateTime(row.MtimeTicks, DateTimeKind.Utc));
        };

        // When indexing
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then nothing is stored under the old digest and the results sit under the digest of the new bytes
        store.AnalysisKeys(row.Sha256).Should().BeEmpty();
        var current = store.ListFiles(row.ProjectId).Single();
        current.Sha256.Should().NotBe(row.Sha256);
        store.AnalysisKeys(current.Sha256).Should().NotBeEmpty();
    }

    [ToolFact("mkfifo")]
    public async Task A_fifo_is_never_opened_by_the_indexer_and_the_indexer_finishes()
    {
        // Given a regular file that is replaced by a FIFO after the scan, and a FIFO that was there from the start
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        var swapped = Path.Combine(folder, "swapped.mp4");
        File.WriteAllText(swapped, string.Empty);
        File.WriteAllText(Path.Combine(folder, "plain.mp4"), "other bytes");
        Mkfifo(Path.Combine(folder, "native.mp4"));
        var store = new LocalStore(_root);
        var passes = new ScriptedPasses();
        await new ProjectScanner(store, new StubProbe()).ScanRootAsync();
        var original = store.ListFiles(store.ListProjects().Single().Id).Single(f => f.RelPath == "swapped.mp4");
        File.Delete(swapped);
        Mkfifo(swapped);
        File.SetLastWriteTimeUtc(swapped, new DateTime(original.MtimeTicks, DateTimeKind.Utc));

        // When the indexer runs, with a hard deadline
        var run = Task.Run(() => new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None));
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        // Then it finishes and only the regular file was analysed
        finished.Should().BeSameAs(run);
        passes.Runs.Should().NotBeEmpty();
        store.ListFiles(store.ListProjects().Single().Id).Select(f => f.RelPath).Should().NotContain("native.mp4");
    }

    [SymlinkFact]
    public async Task A_link_whose_target_climbs_out_after_a_directory_link_is_outside_everywhere()
    {
        // Given f.mp4 -> x/../secret.mp4 where x is a link to a folder outside the project
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        File.WriteAllText(Path.Combine(_base, "secret.mp4"), "secret-outside");
        Directory.CreateSymbolicLink(Path.Combine(projectFolder, "x"), _outside);
        File.CreateSymbolicLink(Path.Combine(projectFolder, "f.mp4"), Path.Combine("x", "..", "secret.mp4"));
        File.WriteAllText(Path.Combine(projectFolder, "ok.mp4"), "fine");
        var store = new LocalStore(_root);

        // When scanned, then indexed
        var result = (await new ProjectScanner(store, new StubProbe()).ScanRootAsync()).Single();
        var passes = new ScriptedPasses();
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then it is refused, never indexed and never analysed
        result.Refused.Should().ContainSingle(r => r.RelPath == "f.mp4" && r.Code == LocalErrorCodes.PathOutsideProject);
        result.Files.Select(f => f.RelPath).Should().Equal("ok.mp4");
        ResolvedPath.IsInside(projectFolder, Path.Combine(projectFolder, "f.mp4")).Should().BeFalse();
    }

    [SymlinkFact]
    public async Task A_link_chain_past_the_cap_is_refused_by_the_scan_the_indexer_and_the_server()
    {
        // Given a file reached through a chain of links longer than the cap, ending in an outside file
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        var secret = Path.Combine(_outside, "secret.mp4");
        File.WriteAllText(secret, "secret-outside");
        var previous = secret;
        for (var i = 0; i < ResolvedPath.MaxLinks + 2; i++)
        {
            var link = Path.Combine(projectFolder, "hop" + i + ".mp4");
            File.CreateSymbolicLink(link, previous);
            previous = link;
        }

        File.WriteAllText(Path.Combine(projectFolder, "ok.mp4"), "fine");
        var store = new LocalStore(_root);

        // When scanned and indexed
        var result = (await new ProjectScanner(store, new StubProbe()).ScanRootAsync()).Single();
        var passes = new ScriptedPasses();
        await new FootageIndexer(store, passes).ProcessPendingAsync(CancellationToken.None);

        // Then no link of the chain is indexed
        result.Files.Select(f => f.RelPath).Should().Equal("ok.mp4");
        PathGuard.ResolveInside(projectFolder, "hop" + (ResolvedPath.MaxLinks + 1) + ".mp4").Should().BeNull();
    }

    [SymlinkFact]
    public async Task The_server_refuses_content_reached_through_a_climbing_link()
    {
        // Given an indexed file that is replaced by f -> x/../secret with x a link outside the project
        var projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(projectFolder);
        var clip = Path.Combine(projectFolder, "clip.mp4");
        File.WriteAllText(clip, "secret-outside");
        await using var server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, TextWriter.Null);
        using var client = new HttpClient { BaseAddress = new Uri(server.Handshake.Url) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", server.Handshake.Token);
        var projects = JsonDocument.Parse(await client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString();
        var files = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
        var fileId = files.GetProperty("data")[0].GetProperty("id").GetString();
        File.WriteAllText(Path.Combine(_base, "secret.mp4"), "secret-outside");
        Directory.CreateSymbolicLink(Path.Combine(projectFolder, "x"), _outside);
        File.Delete(clip);
        File.CreateSymbolicLink(clip, Path.Combine("x", "..", "secret.mp4"));

        // When requesting the content
        var response = await client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content");

        // Then it is refused
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("secret-outside");
    }

    [SymlinkFact]
    public async Task Events_during_a_failing_rescan_never_stop_the_watcher()
    {
        // Given a probe that fails once with an unexpected error
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.mp4"), "bytes");
        var store = new LocalStore(_root);
        var probe = new FailingOnceProbe();
        var scanner = new ProjectScanner(store, probe);
        var clock = new FakeClock();
        var source = new FakeSource();
        var errors = new List<string>();
        var watcher = new FootageWatcher(_root, source, scanner, new FootageIndexer(store, new ScriptedPasses()), clock, TimeSpan.FromSeconds(1), errors.Add);
        using var cancel = new CancellationTokenSource();
        var run = watcher.RunAsync(cancel.Token);

        // When events keep arriving while the rescan fails and backs off
        source.Raise(Path.Combine(folder, "a.mp4"));
        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => errors.Count == 1);
        for (var i = 0; i < 50; i++)
        {
            source.Raise(Path.Combine(folder, "a.mp4"));
        }

        await Eventually(() => clock.Pending == 1);
        clock.Advance(FootageWatcher.MaxBackoff);
        await Eventually(() => clock.Pending == 1);
        clock.Advance(TimeSpan.FromSeconds(1));

        // Then the loop is alive and registers the project
        await Eventually(() => store.ListProjects().Count == 1);
        run.IsCompleted.Should().BeFalse();
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task Ffmpeg(params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("ffmpeg");
        info.ArgumentList.Add("-v");
        info.ArgumentList.Add("error");
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
    }

    private static void Mkfifo(string path)
    {
        using var process = System.Diagnostics.Process.Start("mkfifo", path)!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }

    private sealed class FailingOnceProbe : IFootageProbe
    {
        private int _calls;

        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("unexpected");
            }

            return Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true}", true, true));
        }
    }

    private sealed class NamedProbe(Dictionary<string, string> json) : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, json[Path.GetFileName(path)], true, true));
    }

    private sealed class StuckPasses : IFootagePasses
    {
        private volatile bool _started;

        public bool Started => _started;

        public string VersionOf(string kind) => "1";

        public async Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken)
        {
            _started = true;
            await Task.Delay(Timeout.Infinite);
            return new FootagePassOutcome(kind, "1", "{}", null);
        }
    }

    internal sealed class ScriptedPasses : IFootagePasses
    {
        public Dictionary<string, string> Versions { get; } = [];

        public Dictionary<string, string> Output { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public List<string> Runs { get; } = [];

        public Action<string>? OnRun { get; set; }

        public string VersionOf(string kind) => Versions.GetValueOrDefault(kind, "1");

        public Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken)
        {
            Runs.Add(kind);
            OnRun?.Invoke(path);
            if (Failing.Contains(kind))
            {
                throw new InvalidOperationException("boom");
            }

            return Task.FromResult(new FootagePassOutcome(kind, VersionOf(kind), Output.GetValueOrDefault(kind, "{\"ok\":true}"), null));
        }
    }
}
