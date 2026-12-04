using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Caching;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class SourcePassDigestAddressTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly string Digest = new('a', 64);

    private static SourcePassIdentity Id(string key, string? digest) => new(ProjectId, key, "etag", digest);

    [Fact]
    public void The_digest_key_ignores_the_storage_key_and_version_and_keeps_the_entry_shape()
    {
        string? a = SourcePassCache.DigestEntryKey(Id("projects/x/a.mp4", Digest), "shots", "1", "p=1");
        string? b = SourcePassCache.DigestEntryKey(Id("projects/x/copy.mp4", Digest) with { Version = "other" }, "shots", "1", "p=1");
        a.Should().NotBeNull().And.Be(b);
        SourcePassCache.IsEntryKey(ProjectId, a).Should().BeTrue();
        a.Should().NotBe(SourcePassCache.EntryKey(Id("projects/x/a.mp4", Digest), "shots", "1", "p=1"));
    }

    [Fact]
    public void A_source_without_a_digest_has_no_digest_key_and_its_by_key_entry_is_unchanged()
    {
        SourcePassCache.DigestEntryKey(Id("k", null), "shots", "1", "p=1").Should().BeNull();
        SourcePassCache.DigestEntryKey(Id("k", "short"), "shots", "1", "p=1").Should().BeNull();
        SourcePassCache.EntryKey(Id("k", null), "shots", "1", "p=1")
            .Should().Be(SourcePassCache.EntryKey(Id("k", Digest), "shots", "1", "p=1"), "a digest never moves the by-key address");
    }

    [Fact]
    public void Another_pass_or_parameter_is_another_digest_entry_and_the_option_is_off_by_default()
    {
        SourcePassCache.DigestEntryKey(Id("k", Digest), "shots", "1", "p=1")
            .Should().NotBe(SourcePassCache.DigestEntryKey(Id("k", Digest), "grid", "1", "p=1"))
            .And.NotBe(SourcePassCache.DigestEntryKey(Id("k", Digest), "shots", "1", "p=2"));
        new SourcePassCacheOptions().AddressByDigest.Should().BeFalse();
    }

    // ---- the digest comes from the store's own value, and works when on ----

    private sealed class FakeDigests(string? digest, bool throws = false) : IContentDigestLookup
    {
        public int Calls { get; private set; }

        public Task<string?> FindAsync(Guid projectId, string storageKey, string version, CancellationToken ct)
        {
            Calls++;
            return throws ? throw new InvalidOperationException("db down") : Task.FromResult(digest);
        }
    }

    private static SourcePassCache Store(SourcePassCacheTests.DictionaryFiles files, IContentDigestLookup? digests, bool byDigest) =>
        new(files,
            Options.Create(new VideoEditingOptions
            {
                ScratchPath = Path.Combine(Path.GetTempPath(), "source-pass-digest-tests", Guid.NewGuid().ToString("N")),
                SourcePassCache = new SourcePassCacheOptions { Enabled = true, AddressByDigest = byDigest }
            }),
            NullLogger<SourcePassCache>.Instance, digests);

    [Fact]
    public async Task Identify_carries_the_looked_up_digest_only_when_the_option_is_on()
    {
        SourcePassCacheTests.DictionaryFiles files = new();
        FakeDigests off = new(Digest);
        (await Store(files, off, byDigest: false).IdentifyAsync(ProjectId, "k", CancellationToken.None))!.Digest.Should().BeNull();
        off.Calls.Should().Be(0, "off means no lookup at all");

        (await Store(files, new FakeDigests(Digest), true).IdentifyAsync(ProjectId, "k", CancellationToken.None))!.Digest.Should().Be(Digest);
        (await Store(files, new FakeDigests(null, throws: true), true).IdentifyAsync(ProjectId, "k", CancellationToken.None))!
            .Digest.Should().BeNull("a failed lookup is no digest, never a failed identify");
    }

    private sealed class CountingSilence : ISilenceDetector
    {
        public int Runs { get; private set; }

        public Task<IReadOnlyList<(double StartSec, double EndSec)>> DetectAsync(
            IMediaWorkspace workspace, string virtualPath, double thresholdDb, double minSilenceSeconds, double? totalDurationSec, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult<IReadOnlyList<(double StartSec, double EndSec)>>([(1.0, 2.5)]);
        }

        public Task<IReadOnlyList<(double StartSec, double EndSec)>> DetectAsync(
            string localFilePath, double thresholdDb, double minSilenceSeconds, double? totalDurationSec, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task A_pass_written_for_one_path_is_a_hit_for_another_path_with_the_same_digest_when_on()
    {
        SourcePassCacheTests.DictionaryFiles files = new();
        VideoEditingOptions options = new() { SourcePassCache = new SourcePassCacheOptions { Enabled = true, AddressByDigest = true } };
        FakeDigests digests = new(Digest);

        CountingSilence first = new();
        SourcePassCache store = Store(files, digests, true);
        CachedSourcePasses writer = new(first, null!, null!, null, store, options, NullLogger.Instance);
        SourcePassIdentity? a = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/a.mp4", CancellationToken.None);
        (await writer.SilenceAsync(a, null!, "a.mp4", -34, 0.35, 10, CancellationToken.None)).Should().Equal((1.0, 2.5));
        first.Runs.Should().Be(1);

        // The same bytes under another key (a copy): the by-key entry misses, the digest entry answers.
        CountingSilence second = new();
        CachedSourcePasses reader = new(second, null!, null!, null, store, options, NullLogger.Instance);
        SourcePassIdentity? b = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/copy.mp4", CancellationToken.None);
        (await reader.SilenceAsync(b, null!, "copy.mp4", -34, 0.35, 10, CancellationToken.None)).Should().Equal((1.0, 2.5));
        second.Runs.Should().Be(0, "the digest address served it");
    }

    [Fact]
    public async Task With_the_option_off_a_copy_is_a_miss_and_only_the_by_key_entry_is_written()
    {
        SourcePassCacheTests.DictionaryFiles files = new();
        VideoEditingOptions options = new() { SourcePassCache = new SourcePassCacheOptions { Enabled = true, AddressByDigest = false } };
        SourcePassCache store = Store(files, new FakeDigests(Digest), false);
        CountingSilence first = new();
        CachedSourcePasses writer = new(first, null!, null!, null, store, options, NullLogger.Instance);
        SourcePassIdentity? a = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/a.mp4", CancellationToken.None);
        await writer.SilenceAsync(a, null!, "a.mp4", -34, 0.35, 10, CancellationToken.None);
        files.Objects.Should().HaveCount(1, "no second, digest-addressed entry");

        CountingSilence second = new();
        CachedSourcePasses reader = new(second, null!, null!, null, store, options, NullLogger.Instance);
        SourcePassIdentity? b = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/copy.mp4", CancellationToken.None);
        await reader.SilenceAsync(b, null!, "copy.mp4", -34, 0.35, 10, CancellationToken.None);
        second.Runs.Should().Be(1);
    }

    [Fact]
    public async Task Without_a_stored_hash_the_source_stays_addressed_by_key_and_still_caches()
    {
        // The hash sweep has not filled ContentSha256 yet: the lookup finds nothing, so there is no digest address.
        SourcePassCacheTests.DictionaryFiles files = new();
        VideoEditingOptions options = new() { SourcePassCache = new SourcePassCacheOptions { Enabled = true, AddressByDigest = true } };
        SourcePassCache store = Store(files, new FakeDigests(null), true);
        SourcePassIdentity? a = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/a.mp4", CancellationToken.None);
        a!.Digest.Should().BeNull();
        SourcePassCache.DigestEntryKey(a, "silence", "1", "p").Should().BeNull();

        CountingSilence first = new();
        CachedSourcePasses writer = new(first, null!, null!, null, store, options, NullLogger.Instance);
        await writer.SilenceAsync(a, null!, "a.mp4", -34, 0.35, 10, CancellationToken.None);
        files.Objects.Should().HaveCount(1, "only the by-key entry is written");

        CountingSilence second = new();
        CachedSourcePasses again = new(second, null!, null!, null, store, options, NullLogger.Instance);
        await again.SilenceAsync(a, null!, "a.mp4", -34, 0.35, 10, CancellationToken.None);
        second.Runs.Should().Be(0, "the same path still hits its by-key entry");

        // A copy under another key has no digest to share, so it misses: the run does the work, exactly as before.
        SourcePassIdentity? copy = await store.IdentifyAsync(ProjectId, $"projects/{ProjectId}/userFiles/copy.mp4", CancellationToken.None);
        CountingSilence third = new();
        await new CachedSourcePasses(third, null!, null!, null, store, options, NullLogger.Instance)
            .SilenceAsync(copy, null!, "copy.mp4", -34, 0.35, 10, CancellationToken.None);
        third.Runs.Should().Be(1);
    }
}
