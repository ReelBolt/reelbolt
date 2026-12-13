using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class SegmentationHardeningTests : IDisposable
{
    private static readonly Guid Step = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private static readonly Guid Step2 = Guid.Parse("4d2f0a52-9d4e-4b7a-8e21-6a5b4c3d2e11");
    private static readonly Guid SourceFile = Guid.Parse("7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-seg-hard-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly Guid _projectId;
    private readonly string _project;
    private readonly string _folder;

    public SegmentationHardeningTests()
    {
        _project = Path.Combine(_root, "trip");
        _folder = SegmentationRegistry.FolderOf(_project);
        Directory.CreateDirectory(_folder);
        _store = new LocalStore(_root);
        _projectId = _store.UpsertProject("trip", _project).Id;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private string Artifact(string dir)
    {
        var list = string.Join(",", Enumerable.Range(1, 2).Select(n => $$"""{"id":"g{{n}}","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}"""));
        var bytes = Encoding.UTF8.GetBytes($$"""{"segmentationTracks":[{{list}}],"sources":[{"sourceIndex":0,"projectFileId":"{{SourceFile}}"}]}""");
        File.WriteAllBytes(Path.Combine(dir, "artifact.json"), bytes);
        return Sha(bytes);
    }

    private void Manifest(params Guid[] steps)
    {
        var mask = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), mask);
        var art = Artifact(_folder);
        var entries = string.Join(",", steps.Select(s =>
            $$"""{"analysisStepResultId":"{{s}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Sha(mask)}}","artifactFile":"artifact.json","artifactSha256":"{{art}}"}"""));
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), "{\"entries\":[" + entries + "]}");
    }

    [Fact]
    public void A_rewrite_between_two_opens_of_one_validation_is_not_cached_as_the_old_hash()
    {
        Manifest(Step, Step2);
        var path = Path.Combine(_folder, "m.mkv");
        var mtime = File.GetLastWriteTimeUtc(path);
        var opens = 0;
        var registry = new SegmentationRegistry(_store)
        {
            BeforeOpen = p =>
            {
                if (p.EndsWith("m.mkv", StringComparison.Ordinal) && ++opens == 2)
                {
                    File.WriteAllText(path, "PIXELS");
                    File.SetLastWriteTimeUtc(path, mtime);
                }
            },
        };

        registry.Resolve(_projectId, [Step, Step2]);
        File.ReadAllText(path).Should().Be("PIXELS");
        var before = registry.HashesComputed;
        var later = registry.Resolve(_projectId, [Step]);
        var fresh = new SegmentationRegistry(_store).Resolve(_projectId, [Step]);

        fresh.Unverified.Should().Equal(Step);
        (registry.HashesComputed - before).Should().Be(0);
        later.Unverified.Should().Contain(Step);
    }

    [Fact]
    public void A_swap_of_the_segmentation_folder_before_the_open_is_refused()
    {
        Manifest(Step);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "m.mkv"), "pixels");
        File.Copy(Path.Combine(_folder, "artifact.json"), Path.Combine(outside, "artifact.json"));
        var moved = _folder + "-moved";
        var swapped = false;
        var restored = false;
        var registry = new SegmentationRegistry(_store)
        {
            BeforeOpen = p =>
            {
                if (p.EndsWith("m.mkv", StringComparison.Ordinal) && !swapped)
                {
                    swapped = true;
                    Directory.Move(_folder, moved);
                    Directory.CreateSymbolicLink(_folder, outside);
                }
            },
            IdentityOf = s =>
            {
                if (swapped && !restored)
                {
                    restored = true;
                    Directory.Delete(_folder);
                    Directory.Move(moved, _folder);
                }

                return RegularFile.IdentityOf(s);
            },
        };

        var resolution = registry.Resolve(_projectId, [Step]);
        swapped.Should().BeTrue();
        resolution.Unverified.Should().Contain(Step);
    }

    [Fact]
    public void A_swap_of_an_ancestor_of_the_segmentation_folder_before_the_open_is_refused()
    {
        Manifest(Step);
        var outsideRoot = Path.Combine(_root, "outside");
        Directory.CreateDirectory(Path.Combine(outsideRoot, "segmentation"));
        File.WriteAllText(Path.Combine(outsideRoot, "segmentation", "m.mkv"), "pixels");
        File.Copy(Path.Combine(_folder, "artifact.json"), Path.Combine(outsideRoot, "segmentation", "artifact.json"));
        var ancestor = Path.GetDirectoryName(_folder)!;
        var moved = ancestor + "-moved";
        var swapped = false;
        var restored = false;
        var registry = new SegmentationRegistry(_store)
        {
            BeforeOpen = p =>
            {
                if (p.EndsWith("m.mkv", StringComparison.Ordinal) && !swapped)
                {
                    swapped = true;
                    Directory.Move(ancestor, moved);
                    Directory.CreateSymbolicLink(ancestor, outsideRoot);
                }
            },
            IdentityOf = s =>
            {
                if (swapped && !restored)
                {
                    restored = true;
                    Directory.Delete(ancestor);
                    Directory.Move(moved, ancestor);
                }

                return RegularFile.IdentityOf(s);
            },
        };

        var resolution = registry.Resolve(_projectId, [Step]);

        swapped.Should().BeTrue();
        resolution.Unverified.Should().Contain(Step);
    }

    [Fact]
    public void An_in_place_rewrite_with_the_old_size_and_mtime_keeps_the_inode_and_is_refused_on_ctime()
    {
        Manifest(Step);
        var path = Path.Combine(_folder, "m.mkv");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        FileIdentity? before;
        using (var stream = RegularFile.OpenRead(path)!)
        {
            before = RegularFile.IdentityOf(stream);
        }

        var mtime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "PIXELS");
        File.SetLastWriteTimeUtc(path, mtime);
        FileIdentity? after;
        using (var stream = RegularFile.OpenRead(path)!)
        {
            after = RegularFile.IdentityOf(stream);
        }

        after!.Value.Inode.Should().Be(before!.Value.Inode);
        after.Value.CtimeNanoseconds.Should().NotBe(before.Value.CtimeNanoseconds);
        registry.Resolve(_projectId, [Step]).Unverified.Should().Equal(Step);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("inode")]
    [InlineData("ctime")]
    [InlineData("mtime")]
    [InlineData("size")]
    public void Every_field_of_the_identity_is_part_of_the_cache_key(string field)
    {
        Manifest(Step);
        var generation = 0;
        var registry = new SegmentationRegistry(_store)
        {
            IdentityOf = stream =>
            {
                var real = RegularFile.IdentityOf(stream)!.Value;
                return field switch
                {
                    "device" => real with { Device = real.Device + (ulong)generation },
                    "inode" => real with { Inode = real.Inode + (ulong)generation },
                    "ctime" => real with { CtimeNanoseconds = real.CtimeNanoseconds + generation },
                    "mtime" => real with { MtimeNanoseconds = real.MtimeNanoseconds + generation },
                    _ => real with { Size = real.Size + generation },
                };
            },
        };
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        var first = registry.HashesComputed;
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        (registry.HashesComputed - first).Should().Be(1);

        generation = 1;
        registry.Resolve(_projectId, [Step]);

        (registry.HashesComputed - first).Should().Be(3);
    }

    [Fact]
    public void The_hash_cache_never_grows_past_its_bound_and_an_evicted_entry_is_hashed_again()
    {
        Manifest(Step);
        var generation = 0;
        var registry = new SegmentationRegistry(_store)
        {
            IdentityOf = stream => RegularFile.IdentityOf(stream)!.Value with { Inode = (ulong)generation },
        };
        for (generation = 1; generation <= 1100; generation++)
        {
            registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
            registry.CachedHashes.Should().BeLessThanOrEqualTo(1024);
        }

        generation = 1;
        var before = registry.HashesComputed;
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        (registry.HashesComputed - before).Should().Be(2);
    }

    [Fact]
    public void A_identity_that_changes_while_the_mask_is_hashed_refuses_the_mask_and_caches_nothing()
    {
        Manifest(Step);
        var calls = 0;
        var registry = new SegmentationRegistry(_store)
        {
            IdentityOf = stream =>
            {
                var real = RegularFile.IdentityOf(stream)!.Value;
                return ++calls == 2 ? real with { CtimeNanoseconds = real.CtimeNanoseconds + 1 } : real;
            },
        };

        var resolution = registry.Resolve(_projectId, [Step]);

        calls.Should().BeGreaterThanOrEqualTo(2);
        resolution.Unverified.Should().Equal(Step);
        resolution.TrackIds.Should().NotContainKey(Step);
        registry.CachedHashes.Should().Be(0);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(1024)]
    public void A_hit_still_avoids_hashing_while_the_cache_holds_up_to_its_bound(int entries)
    {
        Manifest(Step);
        var generation = 0;
        var registry = new SegmentationRegistry(_store)
        {
            IdentityOf = stream => RegularFile.IdentityOf(stream)!.Value with { Inode = (ulong)generation },
        };
        for (generation = 1; generation <= entries; generation++)
        {
            registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        }

        registry.CachedHashes.Should().Be(entries);
        generation = 1;
        var before = registry.HashesComputed;
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        (registry.HashesComputed - before).Should().Be(1);
        registry.CachedHashes.Should().Be(entries);
    }

    [Fact]
    public void The_cache_clears_only_beyond_its_bound()
    {
        Manifest(Step);
        var generation = 0;
        var registry = new SegmentationRegistry(_store)
        {
            IdentityOf = stream => RegularFile.IdentityOf(stream)!.Value with { Inode = (ulong)generation },
        };
        for (generation = 1; generation <= 1025; generation++)
        {
            registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        }

        registry.CachedHashes.Should().Be(1);
    }

    [Theory]
    [InlineData(3000, 3)]
    [InlineData(2999, 2)]
    [InlineData(1000, 1)]
    [InlineData(999, 0)]
    public void The_bytes_hashed_in_one_validation_are_capped_and_the_masks_past_the_cap_are_refused(long budget, int verified)
    {
        var steps = new[] { Step, Step2, Guid.Parse("5e3f0a52-9d4e-4b7a-8e21-6a5b4c3d2e12") };
        var art = Artifact(_folder);
        var entries = new List<string>();
        for (var n = 0; n < steps.Length; n++)
        {
            var mask = Encoding.UTF8.GetBytes(new string((char)('a' + n), 1000));
            File.WriteAllBytes(Path.Combine(_folder, $"m{n}.mkv"), mask);
            entries.Add($$"""{"analysisStepResultId":"{{steps[n]}}","trackIds":["g1"],"file":"m{{n}}.mkv","sha256":"{{Sha(mask)}}","artifactFile":"artifact.json","artifactSha256":"{{art}}"}""");
        }

        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), "{\"entries\":[" + string.Join(",", entries) + "]}");
        var registry = new SegmentationRegistry(_store) { TotalHashBudget = budget };

        var resolution = registry.Resolve(_projectId, steps);

        resolution.TrackIds.Should().HaveCount(verified);
        resolution.Unverified.Should().HaveCount(steps.Length - verified);
    }

    [Fact]
    public void A_mask_already_hashed_earlier_does_not_spend_the_budget_again()
    {
        Manifest(Step);
        var registry = new SegmentationRegistry(_store) { TotalHashBudget = 6 };

        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
    }

    [Fact]
    public void A_swap_of_the_segmentation_folder_after_the_manifest_size_check_registers_nothing()
    {
        Manifest(Step);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        foreach (var name in new[] { "m.mkv", "artifact.json", SegmentationRegistry.ManifestFileName })
        {
            File.Copy(Path.Combine(_folder, name), Path.Combine(outside, name));
        }

        var moved = _folder + "-moved";
        var swapped = false;
        var registry = new SegmentationRegistry(_store)
        {
            AfterManifestSizeCheck = _ =>
            {
                if (!swapped)
                {
                    swapped = true;
                    Directory.Move(_folder, moved);
                    Directory.CreateSymbolicLink(_folder, outside);
                }
            },
        };

        registry.ImportManifest(_projectId).Should().Be(0);
        swapped.Should().BeTrue();
    }

    [Fact]
    public void A_folder_replaced_by_another_directory_at_the_same_path_after_it_was_resolved_is_refused()
    {
        Manifest(Step);
        var moved = _folder + "-moved";
        var swapped = false;
        var registry = new SegmentationRegistry(_store)
        {
            BeforeOpen = p =>
            {
                if (p.EndsWith("m.mkv", StringComparison.Ordinal) && !swapped)
                {
                    swapped = true;
                    Directory.Move(_folder, moved);
                    Directory.CreateDirectory(_folder);
                    foreach (var file in Directory.GetFiles(moved))
                    {
                        File.Copy(file, Path.Combine(_folder, Path.GetFileName(file)));
                    }
                }
            },
        };

        var resolution = registry.Resolve(_projectId, [Step]);

        swapped.Should().BeTrue();
        resolution.Unverified.Should().Contain(Step);
    }

    [Theory]
    [InlineData("COM0", false)]
    [InlineData("lpt0.mkv", false)]
    [InlineData("conin$", false)]
    [InlineData("CONOUT$.txt", false)]
    [InlineData("COM¹.mkv", false)]
    [InlineData("lpt³", false)]
    [InlineData("CON  .txt", false)]
    [InlineData("NUL.", false)]
    [InlineData("a\u0085b", false)]
    [InlineData("a\u0000b", false)]
    [InlineData("mask.mkv.", false)]
    [InlineData("a\u001fb", false)]
    [InlineData("COM⁰", true)]
    [InlineData("COM⁴", true)]
    [InlineData("COM10", true)]
    public void Windows_names(string name, bool portable) => WindowsNames.IsPortablePart(name).Should().Be(portable);
}
