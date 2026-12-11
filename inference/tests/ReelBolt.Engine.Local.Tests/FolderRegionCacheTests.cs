using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class FolderRegionCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-region-cache-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _project = Guid.NewGuid();

    public FolderRegionCacheTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task A_stored_mezzanine_is_fetched_and_leaves_no_temporary_files()
    {
        var cache = new FolderRegionCache(_root);
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        var source = Path.Combine(_root, "mezz.mp4");
        File.WriteAllBytes(source, bytes);

        await cache.StoreAsync(_project, "abc123", source, default);
        var destination = Path.Combine(_root, "fetched.mp4");

        (await cache.TryFetchAsync(_project, "abc123", destination, default)).Should().BeTrue();
        File.ReadAllBytes(destination).Should().Equal(bytes);
        var entries = Directory.GetFiles(cache.DirectoryFor(_project));
        entries.Should().HaveCount(2);
        entries.Should().OnlyContain(entry => !Path.GetFileName(entry).Contains(".tmp-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_corrupt_cache_file_is_a_miss()
    {
        var cache = await StoredCacheAsync();
        File.WriteAllBytes(cache.PathFor(_project, "abc123"), [9, 9, 9, 9, 9, 9]);
        var destination = Path.Combine(_root, "fetched.mp4");

        (await cache.TryFetchAsync(_project, "abc123", destination, default)).Should().BeFalse();
        File.Exists(destination).Should().BeFalse();
    }

    [Fact]
    public async Task A_cache_file_without_its_sidecar_is_a_miss()
    {
        var cache = await StoredCacheAsync();
        File.Delete(cache.PathFor(_project, "abc123") + ".json");
        var destination = Path.Combine(_root, "fetched.mp4");

        (await cache.TryFetchAsync(_project, "abc123", destination, default)).Should().BeFalse();
        File.Exists(destination).Should().BeFalse();
    }

    [SymlinkFact]
    public async Task A_symlinked_cache_file_is_a_miss()
    {
        var cache = await StoredCacheAsync();
        var target = cache.PathFor(_project, "abc123");
        var outside = Path.Combine(_root, "outside.mp4");
        File.Copy(target, outside);
        File.Delete(target);
        File.CreateSymbolicLink(target, outside);
        var destination = Path.Combine(_root, "fetched.mp4");

        (await cache.TryFetchAsync(_project, "abc123", destination, default)).Should().BeFalse();
        File.Exists(destination).Should().BeFalse();
    }

    private async Task<FolderRegionCache> StoredCacheAsync()
    {
        var cache = new FolderRegionCache(_root);
        var source = Path.Combine(_root, "mezz.mp4");
        await File.WriteAllBytesAsync(source, [1, 2, 3, 4, 5]);
        await cache.StoreAsync(_project, "abc123", source, default);
        return cache;
    }
}
