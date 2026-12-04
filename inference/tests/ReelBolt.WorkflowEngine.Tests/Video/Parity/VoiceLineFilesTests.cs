#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>Where a spoken line's file lives and which voices may be registered.</summary>
public class VoiceLineFilesTests
{
    [Fact]
    public void A_line_key_names_its_voice_and_a_library_line_names_none()
    {
        Guid project = Guid.NewGuid(), voice = Guid.NewGuid();
        VoiceLineStorage.VoiceOf(project, VoiceLineStorage.ObjectPrefix(project, voice) + "abc.wav").Should().Be(voice);
        VoiceLineStorage.VoiceOf(project, VoiceLineStorage.ObjectPrefix(project, null) + "abc.wav").Should().BeNull();
        VoiceLineStorage.VoiceOf(Guid.NewGuid(), VoiceLineStorage.ObjectPrefix(project, voice) + "abc.wav").Should().BeNull("another project's key");
        VoiceLineStorage.VoiceOf(project, VoiceLineStorage.ObjectPrefix(project, voice) + "../x.wav").Should().BeNull();
    }

    [Fact]
    public async Task A_voice_that_may_not_be_spoken_is_refused_by_name_and_nothing_is_registered()
    {
        Mock<IProjectVoiceResolver> resolver = new();
        resolver.Setup(r => r.FindRefusedVendorVoiceIdsAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(["revoked-voice"]);
        ServiceProvider services = new ServiceCollection().AddSingleton(resolver.Object).BuildServiceProvider();
        VoiceLineFiles files = new(services.GetRequiredService<IServiceScopeFactory>());

        VoiceLineRefusedException refusal = (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            files.RegisterAsync(Guid.NewGuid(), [new VoiceLineToRegister("L1", "projects/x/agentFiles/voiceover/lines/a.wav", "revoked-voice", 1)], CancellationToken.None)));

        refusal.Code.Should().Be("VOICE_CONSENT_MISSING");
    }

    [Fact]
    public async Task A_line_whose_voice_cannot_be_identified_is_refused_by_name_and_never_goes_to_the_library_folder()
    {
        ServiceProvider services = new ServiceCollection().AddSingleton(Mock.Of<IProjectVoiceResolver>()).BuildServiceProvider();
        VoiceLineFiles files = new(services.GetRequiredService<IServiceScopeFactory>());
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            files.RegisterAsync(Guid.NewGuid(), [new VoiceLineToRegister("L1", "k", null, 1)], CancellationToken.None))).Code.Should().Be("VOICE_CONSENT_MISSING");
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            files.RegisterAsync(Guid.NewGuid(), [new VoiceLineToRegister("L1", "k", "  ", 1)], CancellationToken.None))).Code.Should().Be("VOICE_CONSENT_MISSING");
    }

    [Fact]
    public void The_render_refuses_a_revoked_voices_line_whatever_the_file_row_says()
    {
        Guid project = Guid.NewGuid();
        ProjectVoice active = new() { Id = Guid.NewGuid(), ProjectId = project, Source = ProjectVoiceSource.Cloned, ConsentAttestedAt = DateTime.UtcNow, RemoteVoiceId = "a" };
        ProjectVoice revoked = new() { Id = Guid.NewGuid(), ProjectId = project, Source = ProjectVoiceSource.Cloned, ConsentAttestedAt = DateTime.UtcNow, ConsentRevokedAt = DateTime.UtcNow, RemoteVoiceId = "b" };
        Dictionary<Guid, ProjectVoice> voices = new() { [active.Id] = active, [revoked.Id] = revoked };
        AnchorVoiceLine Line(string? voice) => new("L", Guid.NewGuid(), 0, 1, voice);

        RunTimelineVoiceMix.AnyLineRefused([Line(active.Id.ToString("D"))], voices, DateTime.UtcNow).Should().BeFalse();
        RunTimelineVoiceMix.AnyLineRefused([Line(RunTimelineVoiceMix.LibraryVoice)], voices, DateTime.UtcNow).Should().BeFalse("a library line belongs to no clone");
        RunTimelineVoiceMix.AnyLineRefused([Line(active.Id.ToString("D")), Line(revoked.Id.ToString("D"))], voices, DateTime.UtcNow).Should().BeTrue("revoked, whatever the file row says");
        RunTimelineVoiceMix.AnyLineRefused([Line(Guid.NewGuid().ToString("D"))], voices, DateTime.UtcNow).Should().BeTrue("a voice that is gone");
        RunTimelineVoiceMix.AnyLineRefused([Line(null)], voices, DateTime.UtcNow).Should().BeTrue("a line that names no voice");
        RunTimelineVoiceMix.AnyLineRefused([Line("not-a-voice")], voices, DateTime.UtcNow).Should().BeTrue("a record that is not a voice");
    }

    [Fact]
    public void A_line_moved_out_of_its_voices_folder_is_still_refused_once_the_voice_is_revoked_because_consent_is_read_from_the_recorded_voice()
    {
        Guid project = Guid.NewGuid();
        ProjectVoice voice = new() { Id = Guid.NewGuid(), ProjectId = project, Source = ProjectVoiceSource.Cloned, ConsentAttestedAt = DateTime.UtcNow, RemoteVoiceId = "a" };
        // The kept line records its voice; the file's own key (moved to a tidied folder) is not read at all.
        AnchorVoiceLine moved = new("L1", Guid.NewGuid(), 0, 1, voice.Id.ToString("D"));
        Dictionary<Guid, ProjectVoice> voices = new() { [voice.Id] = voice };
        RunTimelineVoiceMix.AnyLineRefused([moved], voices, DateTime.UtcNow).Should().BeFalse();
        voice.ConsentRevokedAt = DateTime.UtcNow;
        RunTimelineVoiceMix.AnyLineRefused([moved], voices, DateTime.UtcNow).Should().BeTrue();
    }

    private static (VoiceLineFiles Files, Guid FileId) Registrar(Mock<IProjectVoiceResolver> resolver, Guid projectId)
    {
        Microsoft.EntityFrameworkCore.DbContextOptions<ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext> options =
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Guid fileId = Guid.NewGuid();
        using (ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext seed = new(options))
        {
            seed.ProjectFiles.Add(new ProjectFile { Id = fileId, ProjectId = projectId, OriginalFileName = "x.wav", MimeType = "audio/wav", Category = "agentFiles", StorageKey = "k" });
            seed.SaveChanges();
        }

        Mock<ReelBolt.WorkflowEngine.Services.Storage.IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, path, _) => { System.IO.File.WriteAllBytes(path, [1]); return Task.CompletedTask; });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync("k");
        workspace.Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(new ReelBolt.WorkflowEngine.Services.Storage.ProjectWorkspaceFile(fileId, projectId, "x.wav", "x.wav", "agentFiles", "k", "audio/wav", 1, DateTime.UtcNow, null));
        ServiceProvider services = new ServiceCollection()
            .AddSingleton(resolver.Object).AddSingleton(workspace.Object)
            .AddScoped(_ => new ReelBolt.WorkflowEngine.Data.WorkflowEngineDbContext(options)).BuildServiceProvider();
        return (new VoiceLineFiles(services.GetRequiredService<IServiceScopeFactory>()), fileId);
    }

    private static ResolvedProjectVoice Voice(Guid id, string remote, bool usable = true) =>
        new(id, "v", null, ProjectVoiceSource.Cloned, null, usable ? remote : null, usable, usable ? null : "consent_revoked");

    [Fact]
    public async Task A_revoked_clone_and_a_clone_named_by_a_lines_own_voice_id_are_refused_and_only_a_true_library_voice_passes()
    {
        Guid project = Guid.NewGuid(), clone = Guid.NewGuid();
        // a revoked clone: its vendor id is refused whether the step or the line itself names it
        Mock<IProjectVoiceResolver> revoked = new();
        revoked.Setup(r => r.FindRefusedVendorVoiceIdsAsync(project, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(["clone-x"]);
        (VoiceLineFiles files, _) = Registrar(revoked, project);
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() => files.RegisterAsync(project, [new VoiceLineToRegister("L1", "s", "clone-x", 1, null)], CancellationToken.None)))
            .Code.Should().Be("VOICE_CONSENT_MISSING");

        // a deleted clone, named by the step output's own project voice id
        Mock<IProjectVoiceResolver> deleted = new();
        deleted.Setup(r => r.ResolveAsync(project, clone, It.IsAny<CancellationToken>())).ReturnsAsync(ResolvedProjectVoice.NotFound(clone));
        (VoiceLineFiles deletedFiles, _) = Registrar(deleted, project);
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() => deletedFiles.RegisterAsync(project, [new VoiceLineToRegister("L1", "s", "clone-x", 1, clone)], CancellationToken.None)))
            .Code.Should().Be("VOICE_CONSENT_MISSING");

        // a line whose own voice id is a selectable project voice is filed under that voice, not the library
        Mock<IProjectVoiceResolver> selectable = new();
        selectable.Setup(r => r.FindRefusedVendorVoiceIdsAsync(project, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        selectable.Setup(r => r.ListSelectableAsync(project, It.IsAny<CancellationToken>())).ReturnsAsync([Voice(clone, "clone-own")]);
        (VoiceLineFiles ownFiles, _) = Registrar(selectable, project);
        (await ownFiles.RegisterWithVoicesAsync(project, [new VoiceLineToRegister("L1", "s", "clone-own", 1, null)], CancellationToken.None))["L1"].ProjectVoiceId.Should().Be(clone);

        // a true library override on a new output (the step recorded "library") passes, as library
        (VoiceLineFiles libraryFiles, _) = Registrar(selectable, project);
        (await libraryFiles.RegisterWithVoicesAsync(project, [new VoiceLineToRegister("L1", "s", "vendor-library-7", 1, null, RunTimelineVoiceMix.LibraryVoice)], CancellationToken.None))["L1"].ProjectVoiceId.Should().BeNull();

        // an older output (no per-line record) with a vendor id no project voice names is refused, never filed as library
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            libraryFiles.RegisterAsync(project, [new VoiceLineToRegister("L1", "s", "vendor-library-7", 1, null, null)], CancellationToken.None))).Code.Should().Be("VOICE_CONSENT_MISSING");

        // a deleted clone named only by the line's own recorded project voice id is refused
        Mock<IProjectVoiceResolver> gone = new();
        gone.Setup(r => r.ResolveAsync(project, clone, It.IsAny<CancellationToken>())).ReturnsAsync(ResolvedProjectVoice.NotFound(clone));
        (VoiceLineFiles goneFiles, _) = Registrar(gone, project);
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            goneFiles.RegisterAsync(project, [new VoiceLineToRegister("L1", "s", "clone-own", 1, null, clone.ToString("D"))], CancellationToken.None))).Code.Should().Be("VOICE_CONSENT_MISSING");
    }

    [Fact]
    public async Task A_voice_record_that_is_neither_a_voice_id_nor_library_counts_as_missing_and_is_refused_by_name()
    {
        Guid project = Guid.NewGuid();
        Mock<IProjectVoiceResolver> resolver = new();
        resolver.Setup(r => r.FindRefusedVendorVoiceIdsAsync(project, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        resolver.Setup(r => r.ListSelectableAsync(project, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        (VoiceLineFiles files, _) = Registrar(resolver, project);
        foreach (string bad in new[] { "garbage", "Library ", "{}" })
            (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
                files.RegisterAsync(project, [new VoiceLineToRegister("L1", "s", "vendor-7", 1, null, bad)], CancellationToken.None))).Code.Should().Be("VOICE_CONSENT_MISSING");
    }

    [Fact]
    public void A_line_recorded_with_its_vendor_voice_keeps_it_through_the_kept_data()
    {
        AnchorVoiceMix mix = new([new AnchorVoiceLine("L1", Guid.NewGuid(), 0, 1, RunTimelineVoiceMix.LibraryVoice, "vendor-7")], null);
        System.Text.Json.Nodes.JsonObject output = [];
        RunTimelineVoiceMix.Write(output, mix);
        RunTimelineVoiceMix.Read(output.ToJsonString())!.Lines.Should().ContainSingle().Which.RemoteVoiceId.Should().Be("vendor-7");
    }

    [Fact]
    public void A_line_file_placed_by_hand_is_held_to_the_same_consent()
    {
        Guid project = Guid.NewGuid();
        ProjectVoice active = new() { Id = Guid.NewGuid(), ProjectId = project, Source = ProjectVoiceSource.Cloned, ConsentAttestedAt = DateTime.UtcNow, RemoteVoiceId = "a" };
        ProjectVoice revoked = new() { Id = Guid.NewGuid(), ProjectId = project, Source = ProjectVoiceSource.Cloned, ConsentAttestedAt = DateTime.UtcNow, ConsentRevokedAt = DateTime.UtcNow, RemoteVoiceId = "b" };
        Dictionary<Guid, ProjectVoice> voices = new() { [active.Id] = active, [revoked.Id] = revoked };
        string Key(Guid? v) => VoiceLineStorage.ObjectPrefix(project, v) + "x.wav";
        RunTimelineVoiceMix.AnyHandPlacedRefused(project, [Key(active.Id), Key(null)], voices, DateTime.UtcNow).Should().BeFalse();
        RunTimelineVoiceMix.AnyHandPlacedRefused(project, [Key(revoked.Id)], voices, DateTime.UtcNow).Should().BeTrue();
        RunTimelineVoiceMix.AnyHandPlacedRefused(project, [Key(Guid.NewGuid())], voices, DateTime.UtcNow).Should().BeTrue("a voice that is gone");
        RunTimelineVoiceMix.AnyHandPlacedRefused(project, ["projects/" + project.ToString("D") + "/agentFiles/Voiceovers/x.wav"], voices, DateTime.UtcNow).Should().BeTrue("a moved line of unknown voice");
    }

    [Fact]
    public void The_render_does_not_retry_a_refused_voice_and_a_pickup_has_its_own_name()
    {
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode(RunTimelineVoiceMix.ConsentCode).Should().BeTrue();
        VoiceLineLabels.FileName("en", 3).Should().Be("Voiceover 3.wav");
        VoiceLineLabels.FileName("en", 2, pickup: true).Should().Be("Pickup 2.wav");
        VoiceLineLabels.FileName("it", 3).Should().Be("Voce narrante 3.wav");
        VoiceLineLabels.FileName("it-IT", 2, pickup: true).Should().Be("Correzione 2.wav");
        VoiceLineLabels.Folder("en").Should().Be("Voiceovers");
        VoiceLineLabels.Folder(null).Should().Be("Voiceovers");
        VoiceLineLabels.Folder("it").Should().Be("Voci narranti");
    }

    [Fact]
    public async Task Lines_with_a_voice_but_no_way_to_check_it_are_refused_by_name()
    {
        ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        VoiceLineFiles files = new(services.GetRequiredService<IServiceScopeFactory>());
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() =>
            files.RegisterAsync(Guid.NewGuid(), [new VoiceLineToRegister("L1", "k", "v", 1)], CancellationToken.None))).Code.Should().Be("VOICE_RESOLVER_UNAVAILABLE");
    }

    [Fact]
    public void A_refused_voice_is_a_user_input_failure_like_the_voiceover_steps_own_and_is_not_refunded()
    {
        RunTimelineVoiceMix.ConsentCode.Should().Be("VOICE_CONSENT_MISSING");
        VoiceLineFiles.ConsentCode.Should().Be(RunTimelineVoiceMix.ConsentCode);
        ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(RunTimelineVoiceMix.ConsentCode)
            .Should().Be(ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode("VOICE_CONSENT_MISSING"))
            .And.Be(ReelBolt.Shared.Data.Models.FailureClass.UserInput);
    }

    [Fact]
    public void The_refusal_sentences_say_nothing_of_charges_or_refunds_and_name_no_internals()
    {
        foreach (string message in new[] { RunTimelineVoiceMix.LineGoneMessage, RunTimelineVoiceMix.MissingMessage })
            message.ToLowerInvariant().Should().NotContainAny("charged", "refund", "shadow", "engine");
    }

    [Fact]
    public void A_cached_compile_result_whose_line_file_was_deleted_is_no_reuse()
    {
        Guid kept = Guid.NewGuid(), gone = Guid.NewGuid();
        string cached = "{\"voiceover\":{\"appliedLineCount\":2},\"voiceMix\":{\"lines\":[{\"lineId\":\"L1\",\"fileId\":\"" + kept + "\",\"startSec\":0,\"durationSec\":1},{\"lineId\":\"L2\",\"fileId\":\"" + gone + "\",\"startSec\":1,\"durationSec\":1}]}}";
        AnchorVoiceMix? mix = RunTimelineVoiceMix.Read(cached);
        RunTimelineVoiceMix.AnyLineGone(mix, new HashSet<Guid> { kept, gone }).Should().BeFalse();
        RunTimelineVoiceMix.AnyLineGone(mix, new HashSet<Guid> { kept }).Should().BeTrue("the second line's file was deleted from the project");
        RunTimelineVoiceMix.AnyLineGone(RunTimelineVoiceMix.Read(cached.Replace(kept.ToString(), Guid.Empty.ToString())), new HashSet<Guid> { gone }).Should().BeTrue("a line never registered is refused too");
    }
}
