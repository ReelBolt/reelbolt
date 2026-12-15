using Xunit;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local.Tests;

public sealed class DerivativeSchedulerTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "derivative-scheduler-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly ProjectRecord _project;
    private readonly string _work;
    private readonly DerivativeLibrary _library;
    private readonly List<DerivativeScheduler> _schedulers = [];

    public DerivativeSchedulerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        _store = new LocalStore(_root);
        _project = _store.UpsertProject("trip", Path.Combine(_root, "trip"));
        _work = Path.Combine(_root, LocalStore.StateDirectoryName, "derivative-work");
        _library = new DerivativeLibrary(Path.Combine(_root, LocalStore.StateDirectoryName, "derivatives"));
    }

    public void Dispose()
    {
        foreach (var scheduler in _schedulers)
        {
            scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_requested_proxy_goes_from_pending_to_ready_and_lists_its_file()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new GatedProducer();
        var scheduler = Start(producer);

        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await producer.Started.WaitAsync(Patience);

        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Running);
        scheduler.ReadyRows(file).Should().BeEmpty();

        producer.Release();
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);

        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Ready);
        scheduler.ReadyRows(file).Should().ContainSingle().Which.Kind.Should().Be(ProducedDerivativeKinds.Proxy);
    }

    [Fact]
    public async Task A_ready_copy_is_reused_after_a_restart_and_a_repeated_ask_does_not_run_the_producer_again()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var first = new CountingProducer();
        var scheduler = Start(first);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await scheduler.DisposeAsync();

        var second = new CountingProducer();
        var restarted = Start(second);
        restarted.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Task.Delay(300);

        first.Runs.Should().Be(1);
        second.Runs.Should().Be(0);
        restarted.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Ready);
    }

    [Fact]
    public async Task A_changed_source_drops_the_old_copy_and_is_made_again()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new CountingProducer();
        var scheduler = Start(producer);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);
        var changed = file with { Sha256 = Digest("two"), Size = file.Size + 1 };
        _store.UpdateFile(changed);

        scheduler.StateOf(changed, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Idle);
        Directory.Exists(_library.DirectoryOf(_project.Id, file.Id)).Should().BeFalse();

        scheduler.Request(changed, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, changed, ProducedDerivativeKinds.Proxy);

        producer.Runs.Should().Be(2);
        scheduler.StateOf(changed, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Ready);
    }

    [Fact]
    public async Task A_source_that_changes_while_it_is_being_made_discards_that_result_and_makes_it_again()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new GatedProducer();
        var scheduler = Start(producer);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await producer.Started.WaitAsync(Patience);
        var changed = file with { Sha256 = Digest("two"), Size = file.Size + 1 };
        _store.UpdateFile(changed);

        producer.Release();
        await producer.Started2.WaitAsync(Patience);
        producer.Release();
        await Settled(scheduler, changed, ProducedDerivativeKinds.Proxy);

        producer.Runs.Should().Be(2);
        scheduler.StateOf(changed, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Ready);
        _library.Read(_project.Id, file.Id)!.Sha256.Should().Be(changed.Sha256);
    }

    [Fact]
    public async Task A_removed_source_has_its_copies_deleted_by_the_sweep()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var scheduler = Start(new CountingProducer());
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);
        _store.DeleteFile(file.Id);

        var removed = scheduler.Sweep();

        removed.Should().Be(1);
        Directory.Exists(_library.DirectoryOf(_project.Id, file.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failure_is_named_and_stays_until_a_person_asks_again()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new ScriptedProducer(new DerivativeFailedException(DerivativeCodes.ToolFailed));
        var scheduler = Start(producer);

        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);

        var failed = scheduler.StateOf(file, ProducedDerivativeKinds.Proxy);
        failed.State.Should().Be(DerivativeStates.Failed);
        failed.Code.Should().Be(DerivativeCodes.ToolFailed);
        failed.Message.Should().NotBeNullOrWhiteSpace();

        producer.Next = null;
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Task.Delay(200);
        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Failed);

        scheduler.Request(file, [ProducedDerivativeKinds.Proxy], retryFailed: true);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy, DerivativeStates.Ready);

        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Ready);
    }

    [Fact]
    public async Task An_unexpected_error_is_a_named_failure_and_a_timeout_reported_by_the_producer_keeps_its_code()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new ScriptedProducer(new InvalidOperationException("ffmpeg proxy encode failed (exitCode=1, timedOut=False)."));
        var scheduler = Start(producer);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);
        var generic = scheduler.StateOf(file, ProducedDerivativeKinds.Proxy);

        producer.Next = new DerivativeFailedException(DerivativeCodes.Timeout);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy], retryFailed: true);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy, DerivativeStates.Failed, previous: generic);

        generic.Code.Should().Be(DerivativeCodes.ToolFailed);
        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).Code.Should().Be(DerivativeCodes.Timeout);
    }

    [Fact]
    public async Task A_tool_timeout_is_a_typed_fact_not_a_word_in_a_message()
    {
        var runner = new TimeoutNotingRunner(new StubRunner(new VideoToolResult(-1, "", "", TimedOut: true)));

        await runner.RunFfprobeAsync(["x"], TimeSpan.FromSeconds(1), CancellationToken.None);

        runner.TimedOut.Should().BeTrue();
        runner.Reset();
        runner.TimedOut.Should().BeFalse();
    }

    [Fact]
    public async Task Only_one_copy_is_made_at_a_time()
    {
        var first = AddFile("one.mp4", FileKinds.Video, "one");
        var second = AddFile("two.mp4", FileKinds.Video, "two");
        var producer = new CountingProducer { Delay = TimeSpan.FromMilliseconds(150) };
        var scheduler = Start(producer);

        scheduler.Request(first, ProducedDerivativeKinds.InOrder);
        scheduler.Request(second, ProducedDerivativeKinds.InOrder);
        await Settled(scheduler, second, ProducedDerivativeKinds.Filmstrip);

        producer.Runs.Should().Be(6);
        producer.MostAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task Stopping_the_scheduler_cancels_the_running_tool_and_records_nothing()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var producer = new GatedProducer();
        var scheduler = Start(producer);
        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await producer.Started.WaitAsync(Patience);

        await scheduler.DisposeAsync().AsTask().WaitAsync(Patience);

        producer.Cancelled.Should().BeTrue();
        _library.Read(_project.Id, file.Id).Should().BeNull();
        var restarted = Start(new CountingProducer());
        restarted.StateOf(file, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Idle);
    }

    [Fact]
    public void A_still_image_and_an_audio_file_say_what_they_do_not_need_instead_of_waiting()
    {
        var picture = AddFile("pic.png", FileKinds.Image, "pic");
        var song = AddFile("song.mp3", FileKinds.Audio, "song");
        var other = AddFile("notes.bin", FileKinds.Other, "notes");
        var scheduler = Start(new CountingProducer { Delay = TimeSpan.FromMinutes(5) });

        scheduler.Request(picture, ProducedDerivativeKinds.InOrder);
        scheduler.Request(song, ProducedDerivativeKinds.InOrder);
        scheduler.Request(other, ProducedDerivativeKinds.InOrder);

        foreach (var kind in ProducedDerivativeKinds.InOrder)
        {
            scheduler.StateOf(picture, kind).Should().Match<DerivativeKindState>(s => s.State == DerivativeStates.NotNeeded && s.Code == DerivativeCodes.StillImage);
            scheduler.StateOf(other, kind).Code.Should().Be(DerivativeCodes.NotMedia);
        }

        scheduler.StateOf(song, ProducedDerivativeKinds.Proxy).Code.Should().Be(DerivativeCodes.NoVideoStream);
        scheduler.StateOf(song, ProducedDerivativeKinds.Filmstrip).Code.Should().Be(DerivativeCodes.NoVideoStream);
        scheduler.StateOf(song, ProducedDerivativeKinds.WaveformPeaks).State.Should().BeOneOf(DerivativeStates.Pending, DerivativeStates.Running);
    }

    [Fact]
    public async Task A_producer_that_finds_nothing_to_make_is_recorded_as_not_needed()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var scheduler = Start(new ScriptedProducer(new DerivativeNotNeededException(DerivativeCodes.NoAudioStream)));

        scheduler.Request(file, [ProducedDerivativeKinds.WaveformPeaks]);
        await Settled(scheduler, file, ProducedDerivativeKinds.WaveformPeaks);

        scheduler.StateOf(file, ProducedDerivativeKinds.WaveformPeaks).Should().Match<DerivativeKindState>(s => s.State == DerivativeStates.NotNeeded && s.Code == DerivativeCodes.NoAudioStream);
    }

    [Fact]
    public void A_kind_the_engine_does_not_make_is_not_needed_with_a_named_reason()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        var scheduler = Start(new CountingProducer());

        var state = scheduler.StateOf(file, "stills");

        state.State.Should().Be(DerivativeStates.NotNeeded);
        state.Code.Should().Be(DerivativeCodes.NotProducedLocally);
    }

    [Theory]
    [InlineData("..\\outside.mp4")]
    [InlineData("C:\\Users\\someone\\clip.mp4")]
    [InlineData("sub\\..\\..\\outside.mp4")]
    [InlineData("/etc/passwd")]
    public void A_source_path_that_leaves_the_project_is_refused_with_a_named_code(string relPath)
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one") with { RelPath = relPath };

        var refusal = Assert.Throws<DerivativeFailedException>(() => DerivativeSource.Resolve(_store, _project, file));

        refusal.Code.Should().Be(LocalErrorCodes.PathOutsideProject);
    }

    [Fact]
    public async Task A_source_that_is_gone_from_disk_fails_with_a_named_code()
    {
        var file = AddFile("clip.mp4", FileKinds.Video, "one");
        File.Delete(Path.Combine(_project.Path, "clip.mp4"));
        var scheduler = Start(new CountingProducer());

        scheduler.Request(file, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, file, ProducedDerivativeKinds.Proxy);

        scheduler.StateOf(file, ProducedDerivativeKinds.Proxy).Code.Should().Be(DerivativeCodes.SourceMissing);
    }

    [Fact]
    public async Task A_store_that_cannot_be_written_ends_each_kind_in_a_named_failure_and_the_worker_goes_on()
    {
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "a regular file where the folder should be");
        var first = AddFile("one.mp4", FileKinds.Video, "one");
        var second = AddFile("two.mp4", FileKinds.Video, "two");
        var scheduler = new DerivativeScheduler(_store, new DerivativeLibrary(Path.Combine(blocker, "derivatives")), new CountingProducer(), _work, TimeSpan.FromMinutes(10));
        scheduler.Start();
        _schedulers.Add(scheduler);

        scheduler.Request(first, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, first, ProducedDerivativeKinds.Proxy);
        scheduler.Request(second, [ProducedDerivativeKinds.Proxy]);
        await Settled(scheduler, second, ProducedDerivativeKinds.Proxy);

        scheduler.StateOf(first, ProducedDerivativeKinds.Proxy).State.Should().Be(DerivativeStates.Failed);
        scheduler.StateOf(second, ProducedDerivativeKinds.Proxy).Code.Should().StartWith("DERIVATIVE_");
        await scheduler.DisposeAsync().AsTask().WaitAsync(Patience);
    }

    private DerivativeScheduler Start(IDerivativeProducer producer)
    {
        var scheduler = new DerivativeScheduler(_store, _library, producer, _work, TimeSpan.FromMinutes(10));
        scheduler.Start();
        _schedulers.Add(scheduler);
        return scheduler;
    }

    private FileRecord AddFile(string name, string kind, string content)
    {
        File.WriteAllText(Path.Combine(_project.Path, name), content);
        var file = new FileRecord(Guid.NewGuid(), _project.Id, name, content.Length, 1, Digest(content), kind, null, FileStates.Indexed, DateTimeOffset.UtcNow);
        _store.InsertFile(file);
        return file;
    }

    private static string Digest(string seed) => seed.PadRight(64, '0');

    private static async Task Settled(DerivativeScheduler scheduler, FileRecord file, string kind, string? expected = null, DerivativeKindState? previous = null)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            var state = scheduler.StateOf(file, kind);
            if (DerivativeStates.IsSettled(state.State) && (expected is null || state.State == expected) && !ReferenceEquals(state, previous) && state.UpdatedAt != previous?.UpdatedAt)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"{kind} did not settle: {scheduler.StateOf(file, kind).State}");
    }

    private static IReadOnlyList<DerivativeFileRow> RowFor(DerivativeJob job) =>
        [new DerivativeFileRow(DerivativeIds.Of(job.File.Id, job.Kind, 0), job.Kind, 0, job.Kind + ".bin", "application/octet-stream", 3, 1, null, null)];

    private static void Write(DerivativeJob job) => File.WriteAllText(Path.Combine(job.OutputDirectory, job.Kind + ".bin"), "abc");

    private sealed class StubRunner(VideoToolResult result) : IVideoToolRunner
    {
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Task.FromResult(result);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(result);
    }

    private sealed class CountingProducer : IDerivativeProducer
    {
        private int _runs;
        private int _now;
        private int _most;

        public int Runs => Volatile.Read(ref _runs);

        public int MostAtOnce => Volatile.Read(ref _most);

        public TimeSpan Delay { get; init; }

        public async Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(DerivativeJob job, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            var now = Interlocked.Increment(ref _now);
            InterlockedMax(ref _most, now);
            try
            {
                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }

                Write(job);
                return RowFor(job);
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
            {
            }
        }
    }

    private sealed class GatedProducer : IDerivativeProducer
    {
        private readonly SemaphoreSlim _gate = new(0);
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _runs;

        public Task Started => _first.Task;

        public Task Started2 => _second.Task;

        public int Runs => Volatile.Read(ref _runs);

        public bool Cancelled { get; private set; }

        public void Release() => _gate.Release();

        public async Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(DerivativeJob job, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref _runs);
            (number == 1 ? _first : _second).TrySetResult();
            try
            {
                await _gate.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            Write(job);
            return RowFor(job);
        }
    }

    private sealed class ScriptedProducer(Exception? next) : IDerivativeProducer
    {
        public Exception? Next { get; set; } = next;

        public Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(DerivativeJob job, CancellationToken cancellationToken)
        {
            if (Next is { } failure)
            {
                return Task.FromException<IReadOnlyList<DerivativeFileRow>>(failure);
            }

            Write(job);
            return Task.FromResult(RowFor(job));
        }
    }
}
