using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Moderation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>
/// The picture management tools: list, copy and delete a picture, place a project image as a layer, cut subjects out
/// with prompts, set and remove a layer mask, record and list exports and count the pictures that show a file. Each
/// write is a propose/apply pair that runs the editor's own command exactly once and only for the proposed arguments.
/// </summary>
public sealed class PictureManagementTests
{
    private sealed class Caller(Guid id) : ICurrentUser
    {
        public Guid UserId { get; } = id;
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public bool IsPlatformAdmin => false;
        public Guid? OrganizationId => TestTenancy.OrgOf(UserId);
        public OrganizationRole? OrgRole { get; set; } = OrganizationRole.Member;
        public bool EmailVerified => true;
    }

    private sealed class ScriptedCommands : IImageDocumentCommands
    {
        public List<string> Calls { get; } = [];
        public List<object> Requests { get; } = [];
        public Dictionary<string, (int Status, string Body)> Script { get; } = [];

        public Task<ImageCommandOutcome> CreateDocumentAsync(Guid projectId, CreateEditImageDocumentRequest request, CancellationToken ct) => Answer("Create");
        public Task<ImageCommandOutcome> CreateTextLayerAsync(Guid projectId, Guid documentId, CreateTextLayerRequest request, CancellationToken ct) => Answer("Text");
        public Task<ImageCommandOutcome> UpdateLayerAsync(Guid projectId, Guid documentId, Guid layerId, UpdateEditImageLayerRequest request, CancellationToken ct) => Answer("Layer");
        public Task<ImageCommandOutcome> DeleteLayerAsync(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct) => Answer("DeleteLayer");
        public Task<ImageCommandOutcome> UpdateDocumentAsync(Guid projectId, Guid documentId, UpdateEditImageDocumentRequest request, CancellationToken ct) => Answer("Update");
        public Task<ImageCommandOutcome> RunOperationAsync(Guid projectId, Guid documentId, EditImageOperationRequest request, CancellationToken ct) => Answer("Run");
        public Task<string> StoreMaskAsync(Guid projectId, Guid organizationId, Guid documentId, byte[] png, CancellationToken ct) => Task.FromResult("key");

        public Task<ImageCommandOutcome> SegmentSubjectAsync(Guid projectId, Guid documentId, SegmentSubjectRequest request, CancellationToken ct) =>
            Answer("Segment", request);

        public Task<ImageCommandOutcome> ListDocumentsAsync(Guid projectId, CancellationToken ct) => Answer("List");
        public Task<ImageCommandOutcome> DuplicateDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) => Answer("Duplicate");
        public Task<ImageCommandOutcome> DeleteDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) => Answer("DeleteDocument");

        public Task<ImageCommandOutcome> CreateLayerFromFileAsync(Guid projectId, Guid documentId, CreateImageLayerFromFileRequest request, CancellationToken ct) =>
            Answer("FromFile", request);

        public Task<ImageCommandOutcome> PutLayerMatteAsync(Guid projectId, Guid documentId, Guid layerId, byte[] png, int? baseRevision, CancellationToken ct) =>
            Answer("PutMatte", png);

        public Task<ImageCommandOutcome> DeleteLayerMatteAsync(Guid projectId, Guid documentId, Guid layerId, int? baseRevision, CancellationToken ct) =>
            Answer("DeleteMatte");

        public Task<ImageCommandOutcome> ListExportsAsync(Guid projectId, Guid documentId, CancellationToken ct) => Answer("ListExports");

        public Task<ImageCommandOutcome> CreateExportAsync(
            Guid projectId, Guid organizationId, Guid documentId, byte[] image, string contentType, int width, int height, string? fileName, CancellationToken ct) =>
            Answer("Export", (image.Length, contentType, width, height, fileName));

        public Task<ImageCommandOutcome> GetPictureUsageAsync(Guid projectId, Guid fileId, CancellationToken ct) => Answer("Usage");

        private Task<ImageCommandOutcome> Answer(string name, object? request = null)
        {
            Calls.Add(name);
            if (request is not null)
                Requests.Add(request);
            (int status, string body) = Script.TryGetValue(name, out (int Status, string Body) scripted) ? scripted : (200, "{}");
            return Task.FromResult(new ImageCommandOutcome(status, JsonDocument.Parse(body).RootElement.Clone()));
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly SqliteConnection _connection;
        public InferenceApiDbContext Db { get; }
        public Guid Me { get; } = Guid.NewGuid();
        public Caller User { get; }
        public Project Project { get; }
        public EditImageDocument Document { get; }
        public EditImageLayer Photo { get; }
        public EditImageLayer Title { get; }
        public ProjectFile LogoFile { get; }
        public ProjectFile NotesFile { get; }
        public ProjectFile MaskFile { get; }
        public FakeFileStorage Storage { get; } = new();
        public ScriptedCommands Commands { get; } = new();
        public Mock<IInferenceProviderResolver> Resolver { get; } = new();
        public ProjectFile HeldMask { get; private set; } = null!;
        public ProjectFile HeldImage { get; private set; } = null!;
        public IConfirmationTokenService Tokens { get; } = ConfirmationTokenService.CreateEphemeral();

        public Rig()
        {
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();
            Db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options);
            Db.Database.EnsureCreated();
            User = new Caller(Me);
            Db.ApplicationUsers.Add(new ApplicationUser { Id = Me, Email = $"{Me:N}@t.local", DisplayName = "owner", MustChangePassword = false });
            Db.Organizations.Add(new Organization { Id = TestTenancy.OrgOf(Me), Name = "org", Slug = "org-" + Me.ToString("N"), Kind = OrganizationKind.Personal });
            Db.SaveChanges();

            Project = new Project { Id = Guid.NewGuid(), Name = "P", OwnerId = Me, OrganizationId = TestTenancy.OrgOf(Me), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            ProjectFile cover = NewFile("cover.png", "image/png", 64, 48);
            LogoFile = NewFile("logo.png", "image/png", 20, 10);
            NotesFile = NewFile("notes.md", "text/markdown", 0, 0);
            MaskFile = NewFile("mask.png", "image/png", 64, 48);
            Document = new EditImageDocument { Id = Guid.NewGuid(), ProjectId = Project.Id, Name = "Thumb", SourceProjectFileId = cover.Id, CanvasWidth = 1280, CanvasHeight = 720, BackgroundColor = "#101820", Revision = 3 };
            Photo = new EditImageLayer { Id = Guid.NewGuid(), DocumentId = Document.Id, ZOrder = 1, Kind = EditImageLayerKind.Source, Role = "background", Label = "Photo", StorageKey = cover.StorageKey, Width = 64, Height = 48, TransformJson = "{}" };
            Title = new EditImageLayer { Id = Guid.NewGuid(), DocumentId = Document.Id, ZOrder = 2, Kind = EditImageLayerKind.Text, Role = "overlay", Label = "Title", MimeType = "text/plain", TransformJson = "{}" };
            Db.Projects.Add(Project);
            Db.ProjectFiles.AddRange(cover, LogoFile, NotesFile, MaskFile);
            Db.EditImageDocuments.Add(Document);
            Db.EditImageLayers.AddRange(Photo, Title);
            HeldMask = OutputFile("held-mask.png", 64, 48);
            HeldImage = OutputFile("held.png", 20, 10);
            Db.ProjectFiles.AddRange(HeldMask, HeldImage);
            Db.SaveChanges();
            Db.ChangeTracker.Clear();
        }

        private ProjectFile OutputFile(string name, int width, int height)
        {
            byte[] bytes = Png(width, height);
            string key = ReelBolt.Shared.ProjectFilePath.BuildStorageKey(Project.Id, "outputFiles", null, name);
            Storage.Objects[key] = bytes;
            return new ProjectFile
            {
                Id = Guid.NewGuid(),
                ProjectId = Project.Id,
                OriginalFileName = name,
                OriginalPath = name,
                Category = "outputFiles",
                StorageFileName = name,
                StorageKey = key,
                MimeType = "image/png",
                SizeBytes = bytes.Length,
                CsamStatus = CsamScanStatus.Clean
            };
        }

        private PublishModeration Moderation()
        {
            Mock<IFileStorageService> storage = new();
            storage.Setup(s => s.GetMetadataAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StoredObjectMetadata(1000, "image/png", "\"e1\""));
            return new PublishModeration(
                new Mock<IContentModerationGate>().Object, storage.Object, new Mock<IModerationMediaSampler>().Object,
                new Mock<IInferenceProviderResolver>().Object, new Mock<ITranscriptionClientFactory>().Object, Db,
                Options.Create(new ContentModerationOptions { Enabled = true }), NullLogger<PublishModeration>.Instance);
        }

        private ProjectFile NewFile(string name, string mime, int width, int height)
        {
            Guid id = Guid.NewGuid();
            string key = $"projects/{Project.Id}/userFiles/{id}{Path.GetExtension(name)}";
            byte[] bytes = mime == "image/png" ? Png(width, height) : [1, 2, 3];
            Storage.Objects[key] = bytes;
            return new ProjectFile { Id = id, ProjectId = Project.Id, OriginalFileName = name, MimeType = mime, StorageKey = key, Category = "userFiles", SizeBytes = bytes.Length };
        }

        public static byte[] Png(int width, int height)
        {
            byte[] header = new byte[33];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(header, 0);
            header[16] = (byte)(width >> 24); header[17] = (byte)(width >> 16); header[18] = (byte)(width >> 8); header[19] = (byte)width;
            header[20] = (byte)(height >> 24); header[21] = (byte)(height >> 16); header[22] = (byte)(height >> 8); header[23] = (byte)height;
            header[24] = 8; header[25] = 6;
            return header;
        }

        public AssistantToolContext Context() => new(Me, Project.Id, null, Document.Id);

        public async Task<JsonElement> InvokeAsync(string name, params (string Key, object? Value)[] args)
        {
            AssistantPictureTools tools = AssistantToolTestFactory.PictureTools(Db, User, Tokens, Storage, Commands, Resolver.Object, publishModeration: Moderation());
            AIFunction tool = tools.GetTools(Context()).Single(t => t.Name == name);
            AIFunctionArguments arguments = new();
            foreach ((string key, object? value) in args)
                arguments[key] = value;
            object? raw = await tool.InvokeAsync(arguments);
            string text = raw is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString()! : raw is JsonElement other ? other.GetRawText() : raw!.ToString()!;
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        public async Task<JsonElement> ProposeThenApplyAsync(string pair, params (string Key, object? Value)[] args)
        {
            JsonElement proposal = await InvokeAsync("Propose" + pair, args);
            proposal.TryGetProperty("confirmationToken", out JsonElement token).Should().BeTrue(proposal.GetRawText());
            return await InvokeAsync("Apply" + pair, [.. args, ("confirmationToken", token.GetString())]);
        }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private static string? Error(JsonElement answer) => answer.TryGetProperty("error", out JsonElement e) ? e.GetString() : null;

    [Fact]
    public async Task Listing_pictures_is_bounded_and_names_each_picture_and_its_source()
    {
        using Rig rig = new();
        rig.Commands.Script["List"] = (200, JsonSerializer.Serialize(Enumerable.Range(0, 60).Select(i => new { id = Guid.NewGuid(), name = $"Pic {i}", sourceProjectFileId = (Guid?)null, revision = 1, layerCount = 2, createdAt = DateTime.UtcNow, updatedAt = DateTime.UtcNow })));

        JsonElement answer = await rig.InvokeAsync("ListPictureDocuments");

        answer.GetProperty("total").GetInt32().Should().Be(60);
        answer.GetProperty("pictures").GetArrayLength().Should().Be(AssistantPictureTools.MaxListedPictures);
        answer.GetProperty("notShown").GetInt32().Should().Be(10);
        answer.GetProperty("pictures")[0].GetProperty("name").GetString().Should().Be("Pic 0");
    }

    [Fact]
    public async Task Copying_a_picture_proposes_first_and_runs_the_editors_copy_once()
    {
        using Rig rig = new();
        rig.Commands.Script["Duplicate"] = (201, JsonSerializer.Serialize(new { id = Guid.NewGuid(), projectId = rig.Project.Id, name = "Copy of Thumb", revision = 1, createdAt = DateTime.UtcNow, updatedAt = DateTime.UtcNow, layers = new object[] { new { }, new { } } }));

        JsonElement proposal = await rig.InvokeAsync("ProposeDuplicatePictureDocument");
        rig.Commands.Calls.Should().BeEmpty("a proposal writes nothing");
        proposal.GetProperty("summary").GetString().Should().Contain("Thumb");

        JsonElement applied = await rig.InvokeAsync("ApplyDuplicatePictureDocument", ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));

        applied.GetProperty("applied").GetBoolean().Should().BeTrue();
        applied.GetProperty("copyName").GetString().Should().Be("Copy of Thumb");
        rig.Commands.Calls.Should().Equal("Duplicate");
    }

    [Fact]
    public async Task A_made_up_token_never_reaches_the_editor_on_any_write()
    {
        using Rig rig = new();

        foreach ((string tool, (string, object?)[] args) in new (string, (string, object?)[])[]
        {
            ("ApplyDuplicatePictureDocument", []),
            ("ApplyDeletePictureDocument", []),
            ("ApplyAddPictureLayerFromFile", [("fileId", rig.LogoFile.Id)]),
            ("ApplySetPictureLayerMatte", [("layerId", rig.Photo.Id), ("fileId", rig.MaskFile.Id)]),
            ("ApplyExportPicture", [("fileId", rig.LogoFile.Id)])
        })
        {
            JsonElement answer = await rig.InvokeAsync(tool, [.. args, ("confirmationToken", "made-up")]);
            Error(answer).Should().Be(AssistantPictureTools.StaleTokenMessage, tool);
        }

        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Deleting_a_picture_is_proposed_as_destructive_and_runs_the_editors_delete_once()
    {
        using Rig rig = new();
        rig.Commands.Script["DeleteDocument"] = (204, "null");

        JsonElement proposal = await rig.InvokeAsync("ProposeDeletePictureDocument");
        proposal.GetProperty("destructive").GetBoolean().Should().BeTrue();
        proposal.GetProperty("summary").GetString().Should().Contain("Thumb").And.Contain("2 layers");

        JsonElement applied = await rig.InvokeAsync("ApplyDeletePictureDocument", ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));

        applied.GetProperty("applied").GetBoolean().Should().BeTrue();
        rig.Commands.Calls.Should().Equal("DeleteDocument");
    }

    [Fact]
    public async Task A_picture_that_changed_after_the_proposal_makes_the_delete_token_stale()
    {
        using Rig rig = new();
        JsonElement proposal = await rig.InvokeAsync("ProposeDeletePictureDocument");
        EditImageDocument stored = await rig.Db.EditImageDocuments.SingleAsync();
        stored.Revision += 1;
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        JsonElement applied = await rig.InvokeAsync("ApplyDeletePictureDocument", ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));

        Error(applied).Should().Be(AssistantPictureTools.StaleTokenMessage);
        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Placing_a_file_refuses_a_non_image_and_otherwise_places_it_with_the_label_and_role()
    {
        using Rig rig = new();
        rig.Commands.Script["FromFile"] = (200, JsonSerializer.Serialize(new { id = Guid.NewGuid(), zOrder = 3, role = "overlay", kind = "Image", label = "Brand", mimeType = "image/png", opacity = 1.0, transform = new { }, createdAt = DateTime.UtcNow, imageUrl = "x" }));

        Error(await rig.InvokeAsync("ProposeAddPictureLayerFromFile", ("fileId", rig.NotesFile.Id))).Should().Contain("not an image");

        JsonElement applied = await rig.ProposeThenApplyAsync("AddPictureLayerFromFile", ("fileId", rig.LogoFile.Id), ("label", "Brand"), ("role", "overlay"));

        applied.GetProperty("layer").GetString().Should().Be("Brand");
        CreateImageLayerFromFileRequest request = rig.Commands.Requests.OfType<CreateImageLayerFromFileRequest>().Single();
        request.ProjectFileId.Should().Be(rig.LogoFile.Id);
        request.Label.Should().Be("Brand");
        request.Role.Should().Be("overlay");
    }

    [Fact]
    public async Task A_cut_out_needs_something_to_cut_and_bounds_its_prompts()
    {
        using Rig rig = new();

        Error(await rig.InvokeAsync("ProposeCutOutPictureSubject")).Should().Contain("say what to cut out");
        Error(await rig.InvokeAsync("ProposeCutOutPictureSubject", ("points", Enumerable.Range(0, 17).Select(i => new CutOutPoint(i, i, 1)).ToList())))
            .Should().Contain("at most 16");
        Error(await rig.InvokeAsync("ProposeCutOutPictureSubject", ("boxes", new List<CutOutBox> { new(10, 10, 5, 5) })))
            .Should().Contain("xMin < xMax");
        Error(await rig.InvokeAsync("ProposeCutOutPictureSubject", ("prompt", "the car"), ("layerId", rig.Title.Id)))
            .Should().Contain("text layer");
        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cut_out_is_quoted_and_then_runs_with_the_points_and_boxes_unchanged()
    {
        using Rig rig = new();
        rig.Resolver.Setup(r => r.ResolveSegmentationAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedImageAnalysisProvider(Guid.NewGuid(), "fal", InferenceProviderKind.FalAi,
                InferenceProviderCapability.Segmentation, "https://queue.fal.run", "fal-ai/sam2/auto-segment", "k", 60));
        Guid cutId = Guid.NewGuid();
        rig.Commands.Script["Segment"] = (200, JsonSerializer.Serialize(new[] { new { id = cutId, zOrder = 3, role = "subject", kind = "Cutout", label = "car", mimeType = "image/png", opacity = 1.0, transform = new { }, createdAt = DateTime.UtcNow, imageUrl = "x" } }));
        List<CutOutPoint> points = [new(30, 20, 1), new(2, 2, 0)];
        List<CutOutBox> boxes = [new(1, 1, 60, 40)];

        JsonElement proposal = await rig.InvokeAsync("ProposeCutOutPictureSubject", ("points", points), ("boxes", boxes), ("layerId", rig.Photo.Id));
        proposal.GetProperty("paid").GetBoolean().Should().BeTrue();
        proposal.TryGetProperty("estimatedCost", out _).Should().BeTrue();
        rig.Commands.Calls.Should().BeEmpty();

        JsonElement changed = await rig.InvokeAsync("ApplyCutOutPictureSubject",
            ("points", new List<CutOutPoint> { new(31, 20, 1), new(2, 2, 0) }), ("boxes", boxes), ("layerId", rig.Photo.Id),
            ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));
        Error(changed).Should().Be(AssistantPictureTools.StaleTokenMessage);

        JsonElement applied = await rig.InvokeAsync("ApplyCutOutPictureSubject",
            ("points", points), ("boxes", boxes), ("layerId", rig.Photo.Id),
            ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));

        applied.GetProperty("layers")[0].GetProperty("name").GetString().Should().Be("car");
        SegmentSubjectRequest request = rig.Commands.Requests.OfType<SegmentSubjectRequest>().Single();
        request.LayerId.Should().Be(rig.Photo.Id);
        request.PointPrompts.Should().HaveCount(2);
        request.BoxPrompts.Should().ContainSingle().Which.XMax.Should().Be(60);
    }

    [Fact]
    public async Task A_mask_must_be_a_png_of_the_layers_size_and_a_text_layer_has_none()
    {
        using Rig rig = new();

        Error(await rig.InvokeAsync("ProposeSetPictureLayerMatte", ("layerId", rig.Title.Id), ("fileId", rig.MaskFile.Id))).Should().Contain("text layer");
        Error(await rig.InvokeAsync("ProposeSetPictureLayerMatte", ("layerId", rig.Photo.Id), ("fileId", rig.NotesFile.Id))).Should().Contain("a mask is a PNG");
        Error(await rig.InvokeAsync("ProposeSetPictureLayerMatte", ("layerId", rig.Photo.Id), ("fileId", rig.LogoFile.Id))).Should().Contain("exactly the layer's size");
        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mask_of_the_right_size_is_read_from_the_file_and_sent_to_the_editors_matte_action()
    {
        using Rig rig = new();

        JsonElement applied = await rig.ProposeThenApplyAsync("SetPictureLayerMatte", ("layerId", rig.Photo.Id), ("fileId", rig.MaskFile.Id));

        applied.GetProperty("layer").GetString().Should().Be("Photo");
        rig.Commands.Calls.Should().Equal("PutMatte");
        rig.Commands.Requests.OfType<byte[]>().Single().Should().Equal(Rig.Png(64, 48));
    }

    [Fact]
    public async Task Removing_a_mask_needs_a_mask_and_then_runs_the_editors_delete_once()
    {
        using Rig rig = new();
        Error(await rig.InvokeAsync("ProposeRemovePictureLayerMatte", ("layerId", rig.Photo.Id))).Should().Contain("no mask");

        EditImageLayer stored = await rig.Db.EditImageLayers.SingleAsync(l => l.Id == rig.Photo.Id);
        stored.MatteStorageKey = "m";
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();

        JsonElement applied = await rig.ProposeThenApplyAsync("RemovePictureLayerMatte", ("layerId", rig.Photo.Id));

        applied.GetProperty("applied").GetBoolean().Should().BeTrue();
        rig.Commands.Calls.Should().Equal("DeleteMatte");
    }

    [Fact]
    public async Task An_export_reads_the_images_size_and_registers_it_through_the_editors_export_action()
    {
        using Rig rig = new();
        rig.Commands.Script["Export"] = (200, JsonSerializer.Serialize(new
        {
            export = new { id = Guid.NewGuid(), documentId = rig.Document.Id, projectFileId = Guid.NewGuid(), width = 20, height = 10, revision = 3, createdAt = DateTime.UtcNow },
            projectFile = new { id = Guid.NewGuid(), originalFileName = "thumb.png" },
            projectThumbnailApplied = false
        }));

        Error(await rig.InvokeAsync("ProposeExportPicture", ("fileId", rig.NotesFile.Id))).Should().Contain("PNG, JPEG, WebP or AVIF");

        JsonElement applied = await rig.ProposeThenApplyAsync("ExportPicture", ("fileId", rig.LogoFile.Id), ("fileName", "thumb.png"));

        applied.GetProperty("width").GetInt32().Should().Be(20);
        applied.GetProperty("height").GetInt32().Should().Be(10);
        applied.GetProperty("file").GetString().Should().Be("thumb.png");
        rig.Commands.Requests.OfType<ValueTuple<int, string, int, int, string?>>().Single().Should().Be((Rig.Png(20, 10).Length, "image/png", 20, 10, "thumb.png"));
    }

    [Fact]
    public async Task Exports_and_usage_are_read_with_names_and_bounds()
    {
        using Rig rig = new();
        rig.Commands.Script["ListExports"] = (200, JsonSerializer.Serialize(Enumerable.Range(0, 30).Select(i => new { id = Guid.NewGuid(), documentId = rig.Document.Id, projectFileId = (Guid?)rig.LogoFile.Id, width = 20, height = 10, revision = i, createdAt = DateTime.UtcNow })));
        rig.Commands.Script["Usage"] = (200, "{\"pictures\":2}");

        JsonElement exports = await rig.InvokeAsync("ListPictureExports");
        JsonElement usage = await rig.InvokeAsync("GetPictureUsage", ("fileId", rig.LogoFile.Id));

        exports.GetProperty("total").GetInt32().Should().Be(30);
        exports.GetProperty("exports").GetArrayLength().Should().Be(AssistantPictureTools.MaxListedExports);
        exports.GetProperty("exports")[0].GetProperty("file").GetString().Should().Be("logo.png");
        usage.GetProperty("file").GetString().Should().Be("logo.png");
        usage.GetProperty("pictures").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_project_the_caller_cannot_see_is_absent_for_the_project_level_reads()
    {
        using Rig rig = new();
        Guid missing = Guid.NewGuid();

        Error(await rig.InvokeAsync("ListPictureDocuments", ("projectId", missing))).Should().Be("project not found");
        Error(await rig.InvokeAsync("GetPictureUsage", ("fileId", rig.LogoFile.Id), ("projectId", missing))).Should().Be("project not found");
        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_real_adapter_lists_and_deletes_pictures_and_reads_a_mask_body_through_the_editors_own_actions()
    {
        using Rig rig = new();
        IImageDocumentCommands real = AssistantToolTestFactory.PictureCommands(rig.Db, rig.User, rig.Storage, rig.Resolver.Object);

        ImageCommandOutcome list = await real.ListDocumentsAsync(rig.Project.Id, CancellationToken.None);
        list.Ok.Should().BeTrue();
        list.Read<List<EditImageDocumentSummaryDto>>()!.Should().ContainSingle().Which.Name.Should().Be("Thumb");

        ImageCommandOutcome refusedMask = await real.PutLayerMatteAsync(rig.Project.Id, rig.Document.Id, rig.Photo.Id, [1, 2, 3, 4, 5, 6, 7, 8, 9], null, CancellationToken.None);
        refusedMask.StatusCode.Should().Be(400);

        ImageCommandOutcome noMatte = await real.DeleteLayerMatteAsync(rig.Project.Id, rig.Document.Id, rig.Photo.Id, null, CancellationToken.None);
        noMatte.StatusCode.Should().Be(204);

        ImageCommandOutcome exports = await real.ListExportsAsync(rig.Project.Id, rig.Document.Id, CancellationToken.None);
        exports.Ok.Should().BeTrue();

        ImageCommandOutcome deleted = await real.DeleteDocumentAsync(rig.Project.Id, rig.Document.Id, CancellationToken.None);
        deleted.StatusCode.Should().Be(204);
        (await real.ListDocumentsAsync(rig.Project.Id, CancellationToken.None)).Read<List<EditImageDocumentSummaryDto>>()!.Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_without_a_current_moderation_verdict_is_refused_as_a_layer_mask_and_export()
    {
        using Rig rig = new();

        Error(await rig.InvokeAsync("ProposeAddPictureLayerFromFile", ("fileId", rig.HeldImage.Id))).Should().Contain("not been checked yet");
        Error(await rig.InvokeAsync("ProposeSetPictureLayerMatte", ("layerId", rig.Photo.Id), ("fileId", rig.HeldMask.Id))).Should().Contain("not been checked yet");
        Error(await rig.InvokeAsync("ProposeExportPicture", ("fileId", rig.HeldImage.Id))).Should().Contain("not been checked yet");
        Error(await rig.InvokeAsync("ApplyExportPicture", ("fileId", rig.HeldImage.Id), ("confirmationToken", "x"))).Should().Contain("not been checked yet");
        Error(await rig.InvokeAsync("ApplySetPictureLayerMatte", ("layerId", rig.Photo.Id), ("fileId", rig.HeldMask.Id), ("confirmationToken", "x"))).Should().Contain("not been checked yet");
        rig.Commands.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_export_list_names_no_file_and_gives_no_id_for_a_quarantined_export()
    {
        using Rig rig = new();
        ProjectFile bad = new() { Id = Guid.NewGuid(), ProjectId = rig.Project.Id, OriginalFileName = "bad.png", StorageKey = "k-bad", MimeType = "image/png", CsamStatus = CsamScanStatus.Quarantined };
        rig.Db.ProjectFiles.Add(bad);
        await rig.Db.SaveChangesAsync();
        rig.Db.ChangeTracker.Clear();
        rig.Commands.Script["ListExports"] = (200, JsonSerializer.Serialize(new[]
        {
            new { id = Guid.NewGuid(), documentId = rig.Document.Id, projectFileId = (Guid?)rig.LogoFile.Id, width = 20, height = 10, revision = 1, createdAt = DateTime.UtcNow },
            new { id = Guid.NewGuid(), documentId = rig.Document.Id, projectFileId = (Guid?)bad.Id, width = 20, height = 10, revision = 1, createdAt = DateTime.UtcNow.AddMinutes(-1) }
        }));

        JsonElement exports = await rig.InvokeAsync("ListPictureExports");

        JsonElement[] rows = [.. exports.GetProperty("exports").EnumerateArray()];
        rows[0].GetProperty("fileId").GetString().Should().Be(rig.LogoFile.Id.ToString());
        rows[1].TryGetProperty("fileId", out _).Should().BeFalse();
        rows[1].TryGetProperty("file", out _).Should().BeFalse();
        exports.GetRawText().Should().NotContain(bad.Id.ToString()).And.NotContain("bad.png");
    }
}
