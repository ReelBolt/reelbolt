using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class SegmentationRegistryTests : IDisposable
{
    private static readonly Guid Step = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-seg-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly Guid _projectId;
    private readonly string _project;
    private readonly string _folder;

    public SegmentationRegistryTests()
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

    [Fact]
    public void A_verified_mask_resolves_with_its_tracks()
    {
        // Given a mask file and a manifest that records its hash
        Register("mask.mkv", "pixels");

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then its tracks are known and nothing is unverified
        resolution.TrackIds[Step].Should().BeEquivalentTo(["g1", "g2"]);
        resolution.Unverified.Should().BeEmpty();
    }

    [Fact]
    public void A_hash_mismatch_makes_the_mask_unverified()
    {
        // Given a registered mask whose bytes then change
        Register("mask.mkv", "pixels");
        File.WriteAllText(Path.Combine(_folder, "mask.mkv"), "tampered");

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then it is refused
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_missing_file_makes_the_mask_unverified()
    {
        // Given a registered mask whose file is gone
        Register("mask.mkv", "pixels");
        File.Delete(Path.Combine(_folder, "mask.mkv"));

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then it is refused
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_symlink_leading_outside_the_folder_makes_the_mask_unverified()
    {
        // Given a manifest entry whose file is a link to an outside file with the right hash
        var outside = Path.Combine(_root, "outside.mkv");
        File.WriteAllText(outside, "pixels");
        Register("mask.mkv", "pixels", writeFile: false);
        File.CreateSymbolicLink(Path.Combine(_folder, "mask.mkv"), outside);

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then it is refused
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_linked_segmentation_folder_makes_the_mask_unverified()
    {
        // Given the segmentation folder is a link to a folder outside the project
        Register("mask.mkv", "pixels");
        var outside = Path.Combine(_root, "elsewhere");
        Directory.Move(_folder, outside);
        Directory.CreateSymbolicLink(_folder, outside);

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then nothing is trusted
        resolution.TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_file_named_outside_the_folder_by_dots_is_not_registered()
    {
        // Given an entry that climbs out with ..
        Register("../mask.mkv", "pixels");

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then the entry is dropped
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().BeEmpty();
    }

    [Fact]
    public void Another_project_does_not_see_the_mask()
    {
        // Given a mask registered in one project
        Register("mask.mkv", "pixels");
        Resolve(_projectId).TrackIds.Should().ContainKey(Step);
        var otherFolder = Path.Combine(_root, "other");
        Directory.CreateDirectory(otherFolder);
        var other = _store.UpsertProject("other", otherFolder).Id;

        // When another project resolves the same analysis id
        var resolution = Resolve(other);

        // Then it is absent there
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().BeEmpty();
    }

    [Fact]
    public void A_directory_in_place_of_the_file_makes_the_mask_unverified()
    {
        // Given the mask path is a directory
        Register("mask.mkv", "pixels", writeFile: false);
        Directory.CreateDirectory(Path.Combine(_folder, "mask.mkv"));

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then it is refused
        resolution.Unverified.Should().Equal(Step);
    }

    private SegmentationResolution Resolve(Guid projectId) =>
        new SegmentationRegistry(_store).Resolve(projectId, [Step]);

    private void Register(string file, string content, bool writeFile = true)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        if (writeFile)
        {
            File.WriteAllBytes(Path.Combine(_folder, file), bytes);
        }

        var manifest = new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["analysisStepResultId"] = Step.ToString(),
                ["trackIds"] = new JsonArray("g1", "g2"),
                ["file"] = file,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                ["artifactFile"] = DefaultArtifact,
                ["artifactSha256"] = WriteArtifact(DefaultArtifact),
            }),
        };
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), manifest.ToJsonString());
    }

    [Fact]
    public async Task A_fifo_in_place_of_the_file_is_refused_without_being_opened()
    {
        // Given the mask path is a FIFO and the manifest records some hash
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Register("mask.mkv", "pixels", writeFile: false);
        var made = System.Diagnostics.Process.Start("mkfifo", Path.Combine(_folder, "mask.mkv"))!;
        await made.WaitForExitAsync();
        made.ExitCode.Should().Be(0);

        // When it is resolved
        var resolving = Task.Run(() => Resolve(_projectId));
        var finished = await Task.WhenAny(resolving, Task.Delay(TimeSpan.FromSeconds(10)));

        // Then it is refused promptly
        finished.Should().BeSameAs(resolving);
        (await resolving).Unverified.Should().Equal(Step);
    }

    public static TheoryData<string, string> MalformedEntries() => new()
    {
        { "bad track id", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":["x1"],"file":"m.mkv","sha256":"SHA"}""" },
        { "no tracks", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":[],"file":"m.mkv","sha256":"SHA"}""" },
        { "bad sha", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":["g1"],"file":"m.mkv","sha256":"abc"}""" },
        { "rooted file", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":["g1"],"file":"/etc/passwd","sha256":"SHA"}""" },
        { "dot-dot file", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":["g1"],"file":"../m.mkv","sha256":"SHA"}""" },
        { "artifact without hash", """{"analysisStepResultId":"3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10","trackIds":["g1"],"file":"m.mkv","sha256":"SHA","artifactFile":"a.json"}""" },
        { "empty step id", """{"analysisStepResultId":"00000000-0000-0000-0000-000000000000","trackIds":["g1"],"file":"m.mkv","sha256":"SHA"}""" },
    };

    [Theory]
    [MemberData(nameof(MalformedEntries))]
    public void A_malformed_manifest_entry_is_not_registered(string label, string entry)
    {
        // Given a manifest whose only entry is malformed, over a file that exists
        label.Should().NotBeEmpty();
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        WriteManifest(entry.Replace("SHA", Convert.ToHexString(SHA256.HashData(bytes))));

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then nothing is registered
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().BeEmpty();
    }

    [Fact]
    public void A_well_formed_entry_with_the_same_text_is_registered()
    {
        // Given the same shape without the malformation
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(bytes))}}"}""");

        // Then it resolves
        Resolve(_projectId).TrackIds.Should().ContainKey(Step);
    }

    [Fact]
    public void A_duplicated_step_result_id_registers_neither_entry()
    {
        // Given two entries for the same analysis
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        var entry = $$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(bytes))}}"}""";
        WriteManifest(entry + "," + entry);

        // Then neither is trusted
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_manifest_with_more_entries_than_the_limit_registers_nothing()
    {
        // Given one more entry than allowed, each valid
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var entries = Enumerable.Range(0, SegmentationRegistry.MaxEntries + 1)
            .Select(i => $$"""{"analysisStepResultId":"{{(i == 0 ? Step : Guid.NewGuid())}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{sha}}"}""");
        WriteManifest(string.Join(",", entries));

        // Then the whole manifest is refused
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_manifest_over_the_size_limit_registers_nothing()
    {
        // Given a valid entry padded past the byte limit
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        var entry = $$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(bytes))}}"}""";
        WriteManifest(entry + new string(' ', SegmentationRegistry.MaxManifestBytes));

        // Then it is refused
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void Two_analyses_sharing_a_file_hash_it_once_within_one_resolve()
    {
        // Given two registered analyses over the same verified file
        var other = Guid.Parse("4d2e1b63-0a5f-4c8b-9e32-7b6c5d4e3f21");
        var bytes = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        WriteManifest(
            $$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{sha}}"},"""
            + $$"""{"analysisStepResultId":"{{other}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{sha}}"}""");
        var registry = new SegmentationRegistry(_store);

        // When one resolve names both
        var resolution = registry.Resolve(_projectId, [Step, other]);

        // Then both verify with one hash of the mask and one of the artifact
        resolution.TrackIds.Should().HaveCount(2);
        registry.HashesComputed.Should().Be(2);
    }

    [Fact]
    public void Every_validation_hashes_the_file_again_and_sees_a_swap_that_keeps_size_and_mtime()
    {
        // Given a verified mask
        Register("mask.mkv", "pixels");
        var path = Path.Combine(_folder, "mask.mkv");
        var registry = new SegmentationRegistry(_store);
        var mtime = File.GetLastWriteTimeUtc(path);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        registry.HashesComputed.Should().Be(2);

        // When same-length bytes replace it and the old mtime is restored
        File.WriteAllText(path, "PIXELS");
        File.SetLastWriteTimeUtc(path, mtime);
        var second = registry.Resolve(_projectId, [Step]);

        // Then the second validation hashed it again and refused it
        registry.HashesComputed.Should().Be(3);
        second.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void Only_the_analyses_a_document_names_are_hashed()
    {
        // Given a registered mask
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);

        // When a document names no mask, or another analysis
        registry.Resolve(_projectId, []);
        registry.Resolve(_projectId, [Guid.NewGuid()]);

        // Then nothing is hashed
        registry.HashesComputed.Should().Be(0);
    }

    [Theory]
    [InlineData("\\ud800")]
    [InlineData("\\udc00x")]
    [InlineData("a\\ud800b")]
    public void A_lone_surrogate_in_the_manifest_fails_closed_instead_of_throwing(string escaped)
    {
        // Given a manifest whose file name holds a lone UTF-16 surrogate
        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"{{escaped}}","sha256":"{{new string('a', 64)}}"}""");

        // When it is resolved
        var resolve = () => Resolve(_projectId);

        // Then nothing throws and the mask is not usable
        resolve.Should().NotThrow();
        resolve().TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_lone_surrogate_in_an_artifact_track_id_fails_closed()
    {
        // Given a manifest whose track id holds a lone surrogate
        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["\ud800"],"file":"m.mkv","sha256":"{{new string('a', 64)}}"}""");

        // When it is resolved
        var resolve = () => Resolve(_projectId);

        // Then nothing throws
        resolve.Should().NotThrow();
        resolve().TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void One_timeline_validation_hashes_each_mask_once()
    {
        // Given a verified mask that a document names
        Register("mask.mkv", "pixels");
        var timelines = new TimelineStore(_store);
        var document = DocumentNamingTheMask();

        // When the document is validated
        var violations = TimelineDocuments.Violations(timelines, _projectId, document.Id, document);

        // Then the mask and its artifact were each hashed exactly once
        timelines.Segmentation.HashesComputed.Should().Be(2);
        violations.Should().NotContain(v => v.Path == "analysisStepResultId");
    }

    [Fact]
    public void A_mask_over_the_byte_cap_is_refused_before_it_is_hashed()
    {
        // Given a registered mask larger than the cap
        Register("mask.mkv", "pixels");
        using (var big = new FileStream(Path.Combine(_folder, "mask.mkv"), FileMode.Open))
        {
            big.SetLength(SegmentationRegistry.MaxMaskBytes + 1);
        }

        var registry = new SegmentationRegistry(_store);

        // When it is resolved
        var resolution = registry.Resolve(_projectId, [Step]);

        // Then it is unverified and nothing was hashed
        resolution.Unverified.Should().Equal(Step);
        registry.HashesComputed.Should().Be(0);
    }

    [Fact]
    public void An_artifact_over_the_byte_cap_is_refused_before_it_is_hashed()
    {
        // Given a verified mask whose artifact is larger than the cap
        var mask = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), mask);
        using (var big = new FileStream(Path.Combine(_folder, "a.json"), FileMode.Create))
        {
            big.SetLength(ReelBolt.Shared.Editing.SegmentationTrackIdLookup.MaxArtifactBytes + 1);
        }

        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(mask))}}","artifactFile":"a.json","artifactSha256":"{{new string('a', 64)}}"}""");
        var registry = new SegmentationRegistry(_store);

        // When it is resolved
        var resolution = registry.Resolve(_projectId, [Step]);

        // Then it is unverified and only the mask was hashed
        resolution.Unverified.Should().Equal(Step);
        registry.HashesComputed.Should().Be(1);
    }

    [Fact]
    public void An_unchanged_manifest_does_not_rewrite_the_registered_rows()
    {
        // Given a manifest already imported
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]);
        var first = RegisteredAt();

        // When it is resolved again with the manifest unchanged
        registry.Resolve(_projectId, [Step]);

        // Then the rows are untouched
        RegisteredAt().Should().Be(first);
    }

    [Fact]
    public void A_changed_manifest_replaces_the_registered_rows()
    {
        // Given a manifest already imported
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]);

        // When the manifest changes
        Register("other.mkv", "different");

        // Then the new file is what is registered
        registry.Resolve(_projectId, [Step]).Unverified.Should().BeEmpty();
        RegisteredFile().Should().Be("other.mkv");
    }

    private string RegisteredAt() => Scalar("SELECT registered_at FROM segmentation_masks WHERE project_id = $p");

    private string RegisteredFile() => Scalar("SELECT file FROM segmentation_masks WHERE project_id = $p");

    private string Scalar(string sql)
    {
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$p", _projectId.ToString());
        return (string)command.ExecuteScalar()!;
    }

    private static ReelBolt.Shared.Editing.EditTimeline DocumentNamingTheMask(string fixture = "region-effects-with-stabilize-refused")
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "web", "lib", "editing", "__fixtures__", "contract")))
        {
            directory = directory.Parent;
        }

        var file = Path.Combine(directory!.FullName, "web", "lib", "editing", "__fixtures__", "contract", fixture + ".json");
        var document = JsonNode.Parse(File.ReadAllText(file))!["document"]!.ToJsonString();
        return System.Text.Json.JsonSerializer.Deserialize<ReelBolt.Shared.Editing.EditTimeline>(document, ReelBolt.Shared.Editing.EditTimelineJson.Options)!;
    }

    private string MaskEntry(string trackIds = "\"g1\"", string step = "", string extra = "")
    {
        var mask = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), mask);
        return $$"""{"analysisStepResultId":"{{(step.Length > 0 ? step : Step.ToString())}}","trackIds":[{{trackIds}}],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(mask))}}"{{extra}}}""";
    }

    private string ArtifactFields(string sha) => $",\"artifactFile\":\"{DefaultArtifact}\",\"artifactSha256\":\"{sha}\"";

    [Fact]
    public void An_entry_without_an_artifact_is_not_registered_and_says_why()
    {
        // Given a verified mask whose manifest entry names no artifact
        WriteManifest(MaskEntry(), withArtifact: false);

        // When it is resolved
        var resolution = Resolve(_projectId);

        // Then it is not registered, with the named reason
        resolution.TrackIds.Should().BeEmpty();
        resolution.Refused![Step].Should().Be(SegmentationRegistry.ArtifactRequiredReason);
    }

    [Fact]
    public void A_validation_names_the_reason_when_the_artifact_is_missing_from_the_entry()
    {
        // Given such an entry and a document that names the mask
        WriteManifest(MaskEntry(), withArtifact: false);
        var document = DocumentNamingTheMask();

        // When the document is validated
        var violations = TimelineDocuments.Violations(new TimelineStore(_store), _projectId, document.Id, document);

        // Then the violation carries the code and the reason
        violations.Should().Contain(v => v.Path == "analysisStepResultId"
            && v.Message.Contains(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal)
            && v.Message.Contains(SegmentationRegistry.ArtifactRequiredReason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_tampered_mask_carries_the_unverified_code_in_the_violation()
    {
        // Given a registered mask whose bytes then change
        Register("mask.mkv", "pixels");
        File.WriteAllText(Path.Combine(_folder, "mask.mkv"), "tampered");
        var document = DocumentNamingTheMask();

        // When the document is validated
        var violations = TimelineDocuments.Violations(new TimelineStore(_store), _projectId, document.Id, document);

        // Then the violation names the code and the analysis
        violations.Should().Contain(v => v.Path == "analysisStepResultId"
            && v.Message.StartsWith(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal)
            && v.Message.Contains(Step.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void An_artifact_whose_hash_differs_makes_the_mask_unverified()
    {
        // Given a verified mask and an artifact recorded with another hash
        WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(extra: ArtifactFields(new string('b', 64))), withArtifact: false);

        // Then the mask is refused
        Resolve(_projectId).Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_track_the_artifact_does_not_hold_makes_the_mask_unverified()
    {
        // Given a manifest naming a track the artifact lacks
        var sha = WriteArtifact(DefaultArtifact, tracks: 2);
        WriteManifest(MaskEntry(trackIds: "\"g1\",\"g3\"", extra: ArtifactFields(sha)), withArtifact: false);

        // Then the mask is refused
        Resolve(_projectId).Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_manifest_entry_with_more_than_the_track_limit_is_not_registered()
    {
        // Given an entry naming one track too many
        var tracks = string.Join(",", Enumerable.Range(1, SegmentationRegistry.MaxTracksPerEntry + 1).Select(n => $"\"g{n}\""));
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(trackIds: tracks, extra: ArtifactFields(sha)), withArtifact: false);

        // Then nothing is registered
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void An_entry_with_the_track_limit_is_registered()
    {
        // Given an entry naming exactly the limit
        var tracks = string.Join(",", Enumerable.Range(1, SegmentationRegistry.MaxTracksPerEntry).Select(n => $"\"g{n}\""));
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(trackIds: tracks, extra: ArtifactFields(sha)), withArtifact: false);

        // Then it resolves
        Resolve(_projectId).TrackIds[Step].Should().HaveCount(SegmentationRegistry.MaxTracksPerEntry);
    }

    [Fact]
    public void Duplicate_track_ids_in_one_entry_are_not_registered()
    {
        // Given an entry that names g1 twice
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(trackIds: "\"g1\",\"g1\"", extra: ArtifactFields(sha)), withArtifact: false);

        // Then nothing is registered
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_nil_step_id_is_not_registered()
    {
        // Given an entry whose step id is the empty Guid
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(step: Guid.Empty.ToString(), extra: ArtifactFields(sha)), withArtifact: false);

        // Then nothing resolves for it
        new SegmentationRegistry(_store).Resolve(_projectId, [Guid.Empty]).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_swap_of_an_intermediate_directory_after_the_confinement_check_is_refused_on_the_opened_handle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Given a mask inside a real subfolder and a same-content file outside the folder
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "m.mkv"), "pixels");
        var sub = Path.Combine(_folder, "sub");
        Directory.CreateDirectory(sub);
        var sha = WriteArtifact(DefaultArtifact);
        var entry = MaskEntry(extra: ArtifactFields(sha)).Replace("\"m.mkv\"", "\"sub/m.mkv\"");
        File.Move(Path.Combine(_folder, "m.mkv"), Path.Combine(sub, "m.mkv"));
        WriteManifest(entry, withArtifact: false);
        var swaps = 0;
        var registry = new SegmentationRegistry(_store)
        {
            BeforeOpen = path =>
            {
                if (path.EndsWith("m.mkv", StringComparison.Ordinal) && swaps++ == 0)
                {
                    Directory.Delete(sub, recursive: true);
                    Directory.CreateSymbolicLink(sub, outside);
                }
            },
        };

        // When the folder is swapped for a link between the check and the open
        var resolution = registry.Resolve(_projectId, [Step]);

        // Then the opened file is outside the folder and the mask is unverified
        swaps.Should().Be(1);
        resolution.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void An_unchanged_mask_is_hashed_once_across_two_validations()
    {
        // Given a verified mask and artifact
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        var first = registry.HashesComputed;

        // When it is validated again unchanged
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // Then only the artifact was hashed again
        (registry.HashesComputed - first).Should().Be(1);
    }

    [Fact]
    public void A_replacement_with_a_new_inode_and_the_old_size_and_mtime_is_hashed_and_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Given a verified mask whose validation was cached
        Register("mask.mkv", "pixels");
        var path = Path.Combine(_folder, "mask.mkv");
        var registry = new SegmentationRegistry(_store);
        var mtime = File.GetLastWriteTimeUtc(path);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        var first = registry.HashesComputed;

        // When a same-size file is renamed over it and the old mtime is restored
        var replacement = Path.Combine(_folder, "replacement.tmp");
        File.WriteAllText(replacement, "PIXELS");
        File.SetLastWriteTimeUtc(replacement, mtime);
        File.Move(replacement, path, overwrite: true);
        var second = registry.Resolve(_projectId, [Step]);

        // Then the mask is hashed again and refused
        registry.HashesComputed.Should().BeGreaterThan(first);
        second.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void Without_a_change_time_nothing_is_cached_across_validations()
    {
        // Given a platform that gives no identity of an opened file
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store) { IdentityOf = _ => null };
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
        var first = registry.HashesComputed;

        // When it is validated again
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // Then the mask and the artifact were both hashed again
        (registry.HashesComputed - first).Should().Be(2);
    }

    [Fact]
    public void A_mask_inside_a_linked_subfolder_that_leaves_the_folder_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Given a subfolder link that points outside, holding a file with the recorded hash
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "m.mkv"), "pixels");
        Directory.CreateSymbolicLink(Path.Combine(_folder, "sub"), outside);
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(extra: ArtifactFields(sha)).Replace("\"m.mkv\"", "\"sub/m.mkv\""), withArtifact: false);

        // Then it is refused
        Resolve(_projectId).Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_link_to_a_file_inside_the_folder_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Given a symlink to a real file in the same folder
        File.WriteAllText(Path.Combine(_folder, "real.mkv"), "pixels");
        File.CreateSymbolicLink(Path.Combine(_folder, "link.mkv"), Path.Combine(_folder, "real.mkv"));
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest(MaskEntry(extra: ArtifactFields(sha)).Replace("\"m.mkv\"", "\"link.mkv\""), withArtifact: false);

        // Then it is refused
        Resolve(_projectId).Unverified.Should().Equal(Step);
    }

    private string WriteRawArtifact(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(Path.Combine(_folder, DefaultArtifact), bytes);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string ArtifactOf(Guid source) =>
        $$"""{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0},{"id":"g2","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}],"sources":[{"sourceIndex":0,"projectFileId":"{{source}}"}]}""";

    public static TheoryData<string> BrokenArtifacts() =>
    [
        """{"segmentationTracks":[null],"sources":[]}""",
        """{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0},null],"sources":[]}""",
        """{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}],"sources":[null]}""",
        """{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}],"sources":[null,{"sourceIndex":0}]}""",
        """{"segmentationTracks":{"id":"g1"},"sources":[]}""",
        """{"segmentationTracks":[{"id":"g1","sourceIndex":"zero","endSec":3600}],"sources":[]}""",
        """{"segmentationTracks":[{"id":7,"sourceIndex":0}],"sources":[]}""",
        """{"segmentationTracks":[{"id":"g1","sourceIndex":0,"endSec":"far"}],"sources":"none"}""",
        """{"segmentationTracks":[{"id":"\ud800","sourceIndex":0,"endSec":3600}],"sources":[]}""",
        """[1,2,3]""",
        """null""",
    ];

    [Theory]
    [MemberData(nameof(BrokenArtifacts))]
    public void An_artifact_that_matches_its_hash_but_breaks_parsing_fails_the_mask_instead_of_throwing(string artifact)
    {
        // Given a verified mask and an artifact whose bytes match the recorded hash but do not parse into facts
        var sha = WriteRawArtifact(artifact);
        WriteManifest(MaskEntry(extra: ArtifactFields(sha)), withArtifact: false);

        // When it is resolved
        var resolve = () => Resolve(_projectId);

        // Then nothing throws and the mask is unverified
        resolve.Should().NotThrow();
        resolve().Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_broken_artifact_answers_the_normal_unverified_violation()
    {
        // Given a hash-matching artifact with a null track and a document that names the mask
        var sha = WriteRawArtifact("""{"segmentationTracks":[null],"sources":[null]}""");
        WriteManifest(MaskEntry(extra: ArtifactFields(sha)), withArtifact: false);
        var document = DocumentNamingTheMask();

        // When the document is validated
        var violations = TimelineDocuments.Violations(new TimelineStore(_store), _projectId, document.Id, document);

        // Then the refusal is the normal one
        violations.Should().Contain(v => v.Path == "analysisStepResultId"
            && v.Message.StartsWith(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal)
            && v.Message.Contains(Step.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_artifact_facts_refuse_a_mask_cut_from_another_source()
    {
        // Given a verified mask whose artifact says it was cut from a source that is not the clip's
        var document = DocumentNamingTheMask("segmentation-mask-accepted");
        var sha = WriteRawArtifact(ArtifactOf(Guid.NewGuid()));
        WriteManifest(MaskEntry(trackIds: "\"g1\",\"g2\"", extra: ArtifactFields(sha)), withArtifact: false);

        // When the document is validated
        var violations = TimelineDocuments.Violations(new TimelineStore(_store), _projectId, document.Id, document);

        // Then the binding rule refuses it, which only the artifact's facts can do
        violations.Should().Contain(v => v.Message.Contains("was cut from a different source than this clip", StringComparison.Ordinal));
        violations.Should().NotContain(v => v.Message.StartsWith(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal));
    }

    [Fact]
    public void The_same_mask_cut_from_the_clips_own_source_is_accepted()
    {
        // Given the artifact names the clip's own source
        var document = DocumentNamingTheMask("segmentation-mask-accepted");
        var sha = WriteRawArtifact(ArtifactOf(SourceFile));
        WriteManifest(MaskEntry(trackIds: "\"g1\",\"g2\"", extra: ArtifactFields(sha)), withArtifact: false);

        // Then the binding rule has nothing to say about the mask
        var violations = TimelineDocuments.Violations(new TimelineStore(_store), _projectId, document.Id, document);
        violations.Should().NotContain(v => v.Message.Contains("different source", StringComparison.Ordinal)
            || v.Message.Contains("analysis of only part", StringComparison.Ordinal)
            || v.Message.Contains("ends before", StringComparison.Ordinal)
            || v.Message.Contains("segmentation mask does not name", StringComparison.Ordinal)
            || v.Message.StartsWith(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal));
    }

    [Fact]
    public void A_valid_manifest_padded_past_the_cap_registers_nothing()
    {
        // Given a manifest that is valid JSON and has a valid entry, followed by whitespace past the cap
        var sha = WriteArtifact(DefaultArtifact);
        var entry = MaskEntry(extra: ArtifactFields(sha));
        File.WriteAllText(
            Path.Combine(_folder, SegmentationRegistry.ManifestFileName),
            "{\"entries\":[" + entry + "]}" + new string(' ', SegmentationRegistry.MaxManifestBytes));

        // Then only the cap refuses it
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_manifest_that_grows_past_the_cap_after_the_size_check_fails_the_mask_without_throwing()
    {
        // Given a valid manifest that a writer grows with trailing whitespace between the size check and the read
        var sha = WriteArtifact(DefaultArtifact);
        var entry = MaskEntry(extra: ArtifactFields(sha));
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        File.WriteAllText(manifest, "{\"entries\":[" + entry + "]}");
        var registry = new SegmentationRegistry(_store)
        {
            AfterManifestSizeCheck = path => File.AppendAllText(path, new string(' ', SegmentationRegistry.MaxManifestBytes)),
        };

        // When it is resolved
        SegmentationResolution? resolution = null;
        var resolve = () => resolution = registry.Resolve(_projectId, [Step]);

        // Then nothing throws and that first resolve registers nothing
        resolve.Should().NotThrow();
        new FileInfo(manifest).Length.Should().BeGreaterThan(SegmentationRegistry.MaxManifestBytes);
        resolution!.TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void A_manifest_change_of_only_the_mask_hash_replaces_the_stored_row()
    {
        // Given an imported manifest
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // When only the recorded mask hash changes, same size and same entries
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        var text = File.ReadAllText(manifest);
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("pixels"))).ToLowerInvariant();
        File.WriteAllText(manifest, text.Replace(sha, new string('c', 64)));

        // Then the mask is no longer verified
        registry.Resolve(_projectId, [Step]).Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_manifest_change_of_only_the_mask_file_name_replaces_the_stored_row()
    {
        // Given an imported manifest over mask.mkv, with a copy named mask2.mkv beside it
        Register("mask.mkv", "pixels");
        File.WriteAllText(Path.Combine(_folder, "mask2.mkv"), "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // When only the file name changes and the old file is removed
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("mask.mkv", "mask2.mkv"));
        File.Delete(Path.Combine(_folder, "mask.mkv"));

        // Then the new row is the one resolved and it verifies
        var resolution = registry.Resolve(_projectId, [Step]);
        resolution.TrackIds.Should().ContainKey(Step);
        RegisteredFile().Should().Be("mask2.mkv");
    }

    [Fact]
    public void A_manifest_change_of_only_the_track_ids_replaces_the_stored_row()
    {
        // Given an imported manifest naming g1 and g2
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds[Step].Should().BeEquivalentTo(["g1", "g2"]);

        // When only the track ids change
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"g1\",\"g2\"", "\"g1\",\"g3\""));

        // Then the new tracks are the registered ones
        registry.Resolve(_projectId, [Step]).TrackIds[Step].Should().BeEquivalentTo(["g1", "g3"]);
    }

    [Fact]
    public void A_manifest_change_of_only_the_artifact_file_name_replaces_the_stored_row()
    {
        // Given an imported manifest with a copy of the artifact beside it
        Register("mask.mkv", "pixels");
        File.Copy(Path.Combine(_folder, DefaultArtifact), Path.Combine(_folder, "artifact2.json"));
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // When only the artifact file name changes and the old artifact is removed
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(DefaultArtifact, "artifact2.json"));
        File.Delete(Path.Combine(_folder, DefaultArtifact));

        // Then the new row verifies
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);
    }

    [Fact]
    public void A_manifest_change_of_only_the_artifact_hash_replaces_the_stored_row()
    {
        // Given an imported manifest
        Register("mask.mkv", "pixels");
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]).TrackIds.Should().ContainKey(Step);

        // When only the recorded artifact hash changes
        var manifest = Path.Combine(_folder, SegmentationRegistry.ManifestFileName);
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(_folder, DefaultArtifact)))).ToLowerInvariant();
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(sha, new string('d', 64)));

        // Then the mask is no longer verified
        registry.Resolve(_projectId, [Step]).Unverified.Should().Equal(Step);
    }

    private static string RelativePathOfLength(int length)
    {
        var directories = (length - 1) / 51;
        var path = string.Concat(Enumerable.Repeat(new string('a', 50) + "/", directories));
        return path + new string('b', length - path.Length);
    }

    private void WriteAt(string relative, byte[] bytes)
    {
        var full = Path.Combine(_folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    [Theory]
    [InlineData(259, true)]
    [InlineData(260, true)]
    [InlineData(261, false)]
    public void A_mask_path_is_registered_up_to_260_characters(int length, bool registered)
    {
        // Given a verified mask at a relative path of that length
        var relative = RelativePathOfLength(length);
        relative.Length.Should().Be(length);
        var mask = Encoding.UTF8.GetBytes("pixels");
        WriteAt(relative, mask);
        var sha = WriteArtifact(DefaultArtifact);
        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"{{relative}}","sha256":"{{Convert.ToHexString(SHA256.HashData(mask))}}"{{ArtifactFields(sha)}}}""", withArtifact: false);

        // Then only the length decides
        Resolve(_projectId).TrackIds.ContainsKey(Step).Should().Be(registered);
    }

    [Theory]
    [InlineData(259, true)]
    [InlineData(260, true)]
    [InlineData(261, false)]
    public void An_artifact_path_is_registered_up_to_260_characters(int length, bool registered)
    {
        // Given a verified mask and an artifact at a relative path of that length
        var relative = RelativePathOfLength(length);
        var artifact = Encoding.UTF8.GetBytes(ArtifactOf(SourceFile));
        WriteAt(relative, artifact);
        var mask = Encoding.UTF8.GetBytes("pixels");
        File.WriteAllBytes(Path.Combine(_folder, "m.mkv"), mask);
        WriteManifest($$"""{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"m.mkv","sha256":"{{Convert.ToHexString(SHA256.HashData(mask))}}","artifactFile":"{{relative}}","artifactSha256":"{{Convert.ToHexString(SHA256.HashData(artifact))}}"}""", withArtifact: false);

        // Then only the length decides
        Resolve(_projectId).TrackIds.ContainsKey(Step).Should().Be(registered);
    }

    [SymlinkFact]
    public void A_per_track_file_reached_through_a_link_to_another_directory_is_refused()
    {
        // Given an entry whose track file resolves outside
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "m.mkv"), "left");
        Directory.CreateSymbolicLink(Path.Combine(_folder, "sub"), outside);
        var artifactSha = WriteArtifact(DefaultArtifact);
        var manifest = $$"""
            {"entries":[{"analysisStepResultId":"{{Step}}","trackIds":["g1"],"file":"sub/m.mkv","sha256":"{{Hash("left")}}","tracks":[{"id":"g1","file":"sub/m.mkv","sha256":"{{Hash("left")}}"}],"artifactFile":"{{DefaultArtifact}}","artifactSha256":"{{artifactSha}}"}]}
            """;
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), manifest);

        // Then the entry is unverified
        Resolve(_projectId).Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_per_track_entry_verifies_each_track_from_its_own_file()
    {
        // Given a mask entry whose tracks each name their own file
        WriteTrackManifest(trackIds: ["g1", "g2"], tracks: [("g1", "g1.mkv", "left"), ("g2", "g2.mkv", "right")]);

        // When it is resolved and read for a render
        var resolution = Resolve(_projectId);
        var render = new SegmentationRegistry(_store).ResolveForRender(_projectId, [Step]);

        // Then both tracks are verified from their own file and hash
        resolution.TrackIds[Step].Should().BeEquivalentTo(["g1", "g2"]);
        resolution.Unverified.Should().BeEmpty();
        render.Files[Step]["g1"].LocalPath.Should().EndWith(Path.Combine("segmentation", "g1.mkv"));
        render.Files[Step]["g2"].LocalPath.Should().EndWith(Path.Combine("segmentation", "g2.mkv"));
        render.Files[Step]["g1"].Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData("left"u8.ToArray())));
        render.Files[Step]["g2"].Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData("right"u8.ToArray())));
    }

    [Fact]
    public void A_per_track_entry_that_does_not_cover_its_track_ids_is_dropped()
    {
        // Given an entry naming g1 and g2 but carrying only g1's file
        WriteTrackManifest(trackIds: ["g1", "g2"], tracks: [("g1", "g1.mkv", "left")]);

        // Then the entry is malformed and nothing is registered
        Resolve(_projectId).TrackIds.Should().BeEmpty();
        Resolve(_projectId).Unverified.Should().BeEmpty();
    }

    [Fact]
    public void A_per_track_entry_with_a_track_outside_its_track_ids_is_dropped()
    {
        // Given an entry naming g1 and g2 but carrying g1 and g3
        WriteTrackManifest(trackIds: ["g1", "g2"], tracks: [("g1", "g1.mkv", "left"), ("g3", "g3.mkv", "other")]);

        // Then the entry is malformed and nothing is registered
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void Duplicate_per_track_ids_are_dropped()
    {
        // Given an entry naming the same track twice
        WriteTrackManifest(trackIds: ["g1", "g2"], tracks: [("g1", "g1.mkv", "left"), ("g1", "other.mkv", "left")]);

        // Then the entry is malformed and nothing is registered
        Resolve(_projectId).TrackIds.Should().BeEmpty();
    }

    [Fact]
    public void One_track_file_with_the_wrong_hash_makes_the_whole_entry_unverified()
    {
        // Given two files but a manifest whose g2 hash is not the file's
        File.WriteAllText(Path.Combine(_folder, "g1.mkv"), "left");
        File.WriteAllText(Path.Combine(_folder, "g2.mkv"), "right");
        var artifactSha = WriteArtifact(DefaultArtifact);
        var manifest = $$"""
            {"entries":[{"analysisStepResultId":"{{Step}}","trackIds":["g1","g2"],"file":"g1.mkv","sha256":"{{Hash("left")}}","tracks":[{"id":"g1","file":"g1.mkv","sha256":"{{Hash("left")}}"},{"id":"g2","file":"g2.mkv","sha256":"{{new string('0', 64)}}"}],"artifactFile":"{{DefaultArtifact}}","artifactSha256":"{{artifactSha}}"}]}
            """;
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), manifest);

        // Then no track is usable
        var resolution = Resolve(_projectId);
        resolution.TrackIds.Should().BeEmpty();
        resolution.Unverified.Should().Equal(Step);
    }

    [Fact]
    public void A_per_track_entry_round_trips_through_same_as_stored()
    {
        // Given a per-track manifest already imported
        WriteTrackManifest(trackIds: ["g1", "g2"], tracks: [("g1", "g1.mkv", "left"), ("g2", "g2.mkv", "right")]);
        var registry = new SegmentationRegistry(_store);
        registry.Resolve(_projectId, [Step]);
        var first = RegisteredAt();
        var storedTracks = Scalar("SELECT track_files_json FROM segmentation_masks WHERE project_id = $p");

        // When it is resolved again with the manifest unchanged
        registry.Resolve(_projectId, [Step]);

        // Then the rows and their per-track files are untouched
        RegisteredAt().Should().Be(first);
        Scalar("SELECT track_files_json FROM segmentation_masks WHERE project_id = $p").Should().Be(storedTracks);
        storedTracks.Should().Contain("g1.mkv").And.Contain("g2.mkv");
    }

    [Fact]
    public void A_legacy_single_file_entry_files_every_track_from_it()
    {
        // Given a legacy single-file entry naming two tracks and one file
        Register("mask.mkv", "pixels");

        // When it is read for a render
        var render = new SegmentationRegistry(_store).ResolveForRender(_projectId, [Step]);

        // Then both tracks read that same file and hash
        render.Files[Step]["g1"].LocalPath.Should().Be(render.Files[Step]["g2"].LocalPath);
        render.Files[Step]["g1"].Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData("pixels"u8.ToArray())));
    }

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private void WriteTrackManifest(string[] trackIds, (string Id, string File, string Content)[] tracks)
    {
        foreach (var track in tracks)
        {
            File.WriteAllText(Path.Combine(_folder, track.File), track.Content);
        }

        File.WriteAllText(Path.Combine(_folder, "common.mkv"), "fallback");
        var artifactSha = WriteArtifact(DefaultArtifact);
        var trackJson = string.Join(",", tracks.Select(t => $$"""{"id":"{{t.Id}}","file":"{{t.File}}","sha256":"{{Hash(t.Content)}}"}"""));
        var idsJson = string.Join(",", trackIds.Select(id => $"\"{id}\""));
        var manifest = $$"""
            {"entries":[{"analysisStepResultId":"{{Step}}","trackIds":[{{idsJson}}],"file":"common.mkv","sha256":"{{Hash("fallback")}}","tracks":[{{trackJson}}],"artifactFile":"{{DefaultArtifact}}","artifactSha256":"{{artifactSha}}"}]}
            """;
        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), manifest);
    }

    private const string DefaultArtifact = "artifact.json";
    private static readonly Guid SourceFile = Guid.Parse("7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01");

    private string WriteArtifact(string name, int tracks = 70)
    {
        var list = string.Join(",", Enumerable.Range(1, tracks).Select(n => $$"""{"id":"g{{n}}","sourceIndex":0,"endSec":3600,"frameCount":0,"fps":0}"""));
        var bytes = Encoding.UTF8.GetBytes($$"""{"segmentationTracks":[{{list}}],"sources":[{"sourceIndex":0,"projectFileId":"{{SourceFile}}"}]}""");
        File.WriteAllBytes(Path.Combine(_folder, name), bytes);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private void WriteManifest(string entriesJson, bool withArtifact = true)
    {
        if (withArtifact)
        {
            var sha = WriteArtifact(DefaultArtifact);
            entriesJson = System.Text.RegularExpressions.Regex.Replace(
                entriesJson,
                """\}(?=,\{"analysisStepResultId"|\s*$)""",
                match => entriesJson.Contains("artifactFile") ? "}" : $$""","artifactFile":"{{DefaultArtifact}}","artifactSha256":"{{sha}}"}""");
        }

        File.WriteAllText(Path.Combine(_folder, SegmentationRegistry.ManifestFileName), "{\"entries\":[" + entriesJson + "]}");
    }
}
