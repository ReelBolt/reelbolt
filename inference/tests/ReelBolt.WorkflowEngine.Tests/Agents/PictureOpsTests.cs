using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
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
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>
/// The picture batch (ApplyPictureOps) and the structural check (CheckPicture): a stale revision is refused, a refused
/// step rolls the whole batch back, the receipt's inverse undoes the batch, and the check reports what is off.
/// </summary>
public sealed class PictureOpsTests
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

    private sealed class Rig : IDisposable
    {
        private readonly SqliteConnection _connection;
        public InferenceApiDbContext Db { get; }
        public Guid Me { get; } = Guid.NewGuid();
        public Caller User { get; }
        public Project Project { get; }
        public EditImageDocument Document { get; }
        public FakeFileStorage Storage { get; } = new();
        public Mock<IInferenceProviderResolver> Resolver { get; } = new();
        public List<AssistantImageDocumentChange> Changes { get; } = [];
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
            ProjectFile file = new() { Id = Guid.NewGuid(), ProjectId = Project.Id, OriginalFileName = "cover.png", MimeType = "image/png", StorageKey = $"projects/{Project.Id}/userFiles/cover.png", Category = "userFiles" };
            Document = new EditImageDocument { Id = Guid.NewGuid(), ProjectId = Project.Id, Name = "Thumb", SourceProjectFileId = file.Id, CanvasWidth = 1280, CanvasHeight = 720, BackgroundColor = "#101820", Revision = 1 };
            Db.Projects.Add(Project);
            Db.ProjectFiles.Add(file);
            Db.EditImageDocuments.Add(Document);
            Db.EditImageLayers.AddRange(
                new EditImageLayer { Id = Guid.NewGuid(), DocumentId = Document.Id, ZOrder = 1, Kind = EditImageLayerKind.Source, Role = "background", Label = "cover.png", StorageKey = file.StorageKey, Width = 1280, Height = 720, TransformJson = "{}" },
                new EditImageLayer
                {
                    Id = Guid.NewGuid(),
                    DocumentId = Document.Id,
                    ZOrder = 2,
                    Kind = EditImageLayerKind.Text,
                    Role = "overlay",
                    Label = "Title",
                    MimeType = "text/plain",
                    TransformJson = "{\"x\":40,\"y\":60,\"scale\":1}",
                    ContentJson = JsonSerializer.Serialize(new TextContentDto("BIG SALE"), EditImageDocumentSupport.Json)
                },
                new EditImageLayer { Id = Guid.NewGuid(), DocumentId = Document.Id, ZOrder = 3, Kind = EditImageLayerKind.Image, Role = "overlay", Label = "Logo", StorageKey = file.StorageKey, Width = 200, Height = 100, TransformJson = "{\"x\":900,\"y\":500,\"scale\":1}" });
            Db.SaveChanges();
            Db.ChangeTracker.Clear();
        }

        public AssistantPictureTools Tools()
        {
            AssistantPictureTools tools = AssistantToolTestFactory.PictureTools(
                Db, User, Tokens, Storage,
                AssistantToolTestFactory.PictureCommands(Db, User, Storage, Resolver.Object), Resolver.Object);
            tools.OnChanged = (change, _) => { Changes.Add(change); return Task.CompletedTask; };
            return tools;
        }

        public AssistantToolContext Context() => new(Me, Project.Id, null, Document.Id);

        public async Task<JsonElement> InvokeAsync(string name, params (string Key, object? Value)[] args)
        {
            if (name == "ApplyPictureOps" && args.All(a => a.Key != "confirmationToken"))
            {
                JsonElement proposal = await InvokeAsync("ProposePictureOps", args);
                if (!proposal.TryGetProperty("confirmationToken", out JsonElement token))
                    return proposal;
                args = [.. args, ("confirmationToken", token.GetString())];
            }

            AIFunction tool = Tools().GetTools(Context()).Single(t => t.Name == name);
            AIFunctionArguments arguments = new();
            foreach ((string key, object? value) in args)
                arguments[key] = value;
            return Parse(await tool.InvokeAsync(arguments));
        }

        public static JsonElement Parse(object? raw)
        {
            string text = raw switch
            {
                JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!,
                JsonElement e => e.GetRawText(),
                _ => raw!.ToString()!
            };
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        public async Task<List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)>> SnapshotAsync()
        {
            using InferenceApiDbContext fresh = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options);
            return (await fresh.EditImageLayers.AsNoTracking().Where(l => l.DocumentId == Document.Id && l.DeletedAt == null).OrderBy(l => l.ZOrder).ToListAsync())
                .Select(l => (l.Label, l.ZOrder, l.Opacity, l.TransformJson, l.ContentJson, l.Visible)).ToList();
        }

        public async Task<EditImageDocument> ReadDocumentAsync()
        {
            using InferenceApiDbContext fresh = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options);
            return await fresh.EditImageDocuments.AsNoTracking().Include(d => d.Layers).SingleAsync(d => d.Id == Document.Id);
        }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private static List<PictureOp> Ops(params PictureOp[] ops) => [.. ops];

    [Fact]
    public async Task A_batch_applies_every_step_and_bumps_the_revision_once()
    {
        using Rig rig = new();

        JsonElement receipt = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("setCanvas", Width: 1920, Height: 1080),
            new PictureOp("addText", Layer: "Headline", Text: "Launch day", FontSize: 80, X: 100, Y: 200),
            new PictureOp("editLayer", Layer: "Title", Opacity: 0.5, Text: "HUGE SALE"),
            new PictureOp("reorder", Layer: "Headline", Position: 1))));

        receipt.GetProperty("applied").GetBoolean().Should().BeTrue();
        receipt.GetProperty("revision").GetInt32().Should().Be(2);
        receipt.GetProperty("previousRevision").GetInt32().Should().Be(1);
        receipt.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("op").GetString())
            .Should().Equal("setCanvas", "addText", "editLayer", "reorder");
        receipt.GetRawText().Should().NotContain(rig.Document.Id.ToString());

        EditImageDocument doc = await rig.ReadDocumentAsync();
        doc.Revision.Should().Be(2);
        doc.CanvasWidth.Should().Be(1920);
        (await rig.SnapshotAsync()).Select(l => l.Name).Should().Equal("Headline", "cover.png", "Title", "Logo");
        (await rig.SnapshotAsync()).Single(l => l.Name == "Title").Opacity.Should().Be(0.5);
        rig.Changes.Should().ContainSingle(c => c.Kind == "documentChanged");
    }

    [Fact]
    public async Task A_proposal_previews_every_step_and_writes_nothing()
    {
        using Rig rig = new();
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> before = await rig.SnapshotAsync();

        JsonElement proposal = await rig.InvokeAsync("ProposePictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("setCanvas", Width: 640, Height: 480),
            new PictureOp("addText", Layer: "Preview", Text: "hello"),
            new PictureOp("deleteLayer", Layer: "Logo"))));

        proposal.GetProperty("confirmationToken").GetString().Should().NotBeNullOrEmpty();
        proposal.GetProperty("steps").GetArrayLength().Should().Be(3);
        proposal.GetProperty("irreversible").EnumerateArray().Select(n => n.GetString()).Should().Equal("Logo");
        (await rig.SnapshotAsync()).Should().Equal(before);
        EditImageDocument doc = await rig.ReadDocumentAsync();
        (doc.Revision, doc.CanvasWidth).Should().Be((1, 1280));
    }

    [Fact]
    public async Task Applying_a_batch_other_than_the_proposed_one_is_refused()
    {
        using Rig rig = new();
        JsonElement proposal = await rig.InvokeAsync("ProposePictureOps", ("baseRevision", 1), ("ops", Ops(new PictureOp("editLayer", Layer: "Title", Opacity: 0.5))));

        JsonElement refused = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1),
            ("ops", Ops(new PictureOp("editLayer", Layer: "Title", Opacity: 0.1))),
            ("confirmationToken", proposal.GetProperty("confirmationToken").GetString()));

        refused.GetProperty("error").GetString().Should().Contain("stale confirmationToken");
        (await rig.ReadDocumentAsync()).Revision.Should().Be(1);
    }

    [Fact]
    public async Task A_stale_base_revision_is_refused_and_changes_nothing()
    {
        using Rig rig = new();
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> before = await rig.SnapshotAsync();

        JsonElement refusal = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 7), ("ops", Ops(new PictureOp("editLayer", Layer: "Title", Opacity: 0.2))));

        refusal.GetProperty("code").GetString().Should().Be("REVISION_CONFLICT");
        refusal.GetProperty("revision").GetInt32().Should().Be(1);
        (await rig.SnapshotAsync()).Should().Equal(before);
        (await rig.ReadDocumentAsync()).Revision.Should().Be(1);
    }

    [Fact]
    public async Task A_refused_step_rolls_back_the_steps_before_it()
    {
        using Rig rig = new();
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> before = await rig.SnapshotAsync();

        JsonElement refusal = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("setCanvas", Width: 800, Height: 600),
            new PictureOp("addText", Layer: "Extra", Text: "x"),
            new PictureOp("editLayer", Layer: "Title", BlendMode: "not-a-blend"))));

        refusal.GetProperty("error").GetString().Should().StartWith("Step 3 (editLayer):").And.Contain("Nothing was changed");
        EditImageDocument doc = await rig.ReadDocumentAsync();
        doc.CanvasWidth.Should().Be(1280);
        doc.Revision.Should().Be(1);
        (await rig.SnapshotAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task A_name_that_matches_no_layer_or_two_layers_is_refused()
    {
        using Rig rig = new();

        JsonElement missing = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(new PictureOp("deleteLayer", Layer: "Nope"))));
        missing.GetProperty("error").GetString().Should().Contain("no layer is named \"Nope\"").And.Contain("\"Title\"");

        rig.Db.EditImageLayers.Add(new EditImageLayer { Id = Guid.NewGuid(), DocumentId = rig.Document.Id, ZOrder = 4, Kind = EditImageLayerKind.Image, Role = "overlay", Label = "Title", StorageKey = "k", Width = 10, Height = 10, TransformJson = "{}" });
        await rig.Db.SaveChangesAsync();
        JsonElement ambiguous = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(new PictureOp("editLayer", Layer: "Title", Opacity: 0.1))));
        ambiguous.GetProperty("error").GetString().Should().Contain("2 layers are named \"Title\"");
    }

    [Fact]
    public async Task The_receipts_inverse_batch_restores_the_picture()
    {
        using Rig rig = new();
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> before = await rig.SnapshotAsync();

        JsonElement receipt = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("editLayer", Layer: "Title", Rename: "Heading", X: 300, Y: 10, Scale: 2, Opacity: 0.4, Text: "CHANGED", Color: "#ff0000"),
            new PictureOp("editLayer", Layer: "Logo", Crop: new PictureOpCrop(0, 0, 0.5, 0.5), Visible: false),
            new PictureOp("addText", Layer: "Badge", Text: "New"),
            new PictureOp("reorder", Layer: "Badge", Position: 1),
            new PictureOp("setCanvas", Width: 1000, Height: 1000, BackgroundColor: "#ffffff"))));
        receipt.GetProperty("applied").GetBoolean().Should().BeTrue();
        (await rig.SnapshotAsync()).Should().NotEqual(before);

        List<PictureOp> inverse = receipt.GetProperty("inverse").Deserialize<List<PictureOp>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        JsonElement undone = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", receipt.GetProperty("revision").GetInt32()), ("ops", inverse));

        undone.GetProperty("applied").GetBoolean().Should().BeTrue();
        EditImageDocument doc = await rig.ReadDocumentAsync();
        doc.CanvasWidth.Should().Be(1280);
        doc.CanvasHeight.Should().Be(720);
        doc.BackgroundColor.Should().Be("#101820");
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> after = await rig.SnapshotAsync();
        after.Select(l => (l.Name, l.Z, l.Opacity, l.Visible)).Should().Equal(before.Select(l => (l.Name, l.Z, l.Opacity, l.Visible)));
        TextContentDto restored = JsonSerializer.Deserialize<TextContentDto>(after.Single(l => l.Name == "Title").Content!, EditImageDocumentSupport.Json)!;
        restored.Text.Should().Be("BIG SALE");
        EditImageLayerTransformDto transform = EditImageDocumentSupport.ReadTransform(after.Single(l => l.Name == "Title").Transform);
        (transform.X, transform.Y, transform.Scale).Should().Be((40, 60, 1));
        doc.Layers.Single(l => l.Label == "Logo" && l.DeletedAt == null).CropJson.Should().BeNull();
    }

    [Fact]
    public async Task Deleting_a_text_layer_is_undone_by_the_inverse_and_a_picture_layer_is_reported_irreversible()
    {
        using Rig rig = new();

        JsonElement receipt = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("deleteLayer", Layer: "Title"),
            new PictureOp("deleteLayer", Layer: "Logo"))));

        receipt.GetProperty("irreversible").EnumerateArray().Select(n => n.GetString()).Should().Equal("Logo");
        (await rig.SnapshotAsync()).Select(l => l.Name).Should().Equal("cover.png");

        List<PictureOp> inverse = receipt.GetProperty("inverse").Deserialize<List<PictureOp>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 2), ("ops", inverse));
        (await rig.SnapshotAsync()).Select(l => l.Name).Should().Equal("cover.png", "Title");
    }

    [Fact]
    public async Task Renaming_a_layer_to_a_name_another_layer_has_is_refused()
    {
        using Rig rig = new();

        JsonElement refusal = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("editLayer", Layer: "Logo", Opacity: 0.5),
            new PictureOp("editLayer", Layer: "Logo", Rename: "title"))));

        refusal.GetProperty("error").GetString().Should().StartWith("Step 2 (editLayer):").And.Contain("already exists");
        (await rig.SnapshotAsync()).Single(l => l.Name == "Logo").Opacity.Should().Be(1);
    }

    [Fact]
    public async Task Deleting_a_text_layer_is_undone_with_its_line_height_spacing_shadow_width_and_capitals()
    {
        using Rig rig = new();
        JsonElement added = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("addText", Layer: "Rich", Text: "styled words", LineHeight: 1.6, LetterSpacing: 3, Uppercase: true, MaxWidth: 400,
                Shadow: new PictureOpShadow("#000000", 6, 2, 3)))));
        added.GetProperty("applied").GetBoolean().Should().BeTrue();

        JsonElement deleted = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 2), ("ops", Ops(new PictureOp("deleteLayer", Layer: "Rich"))));
        List<PictureOp> inverse = deleted.GetProperty("inverse").Deserialize<List<PictureOp>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 3), ("ops", inverse));

        TextContentDto restored = JsonSerializer.Deserialize<TextContentDto>(
            (await rig.SnapshotAsync()).Single(l => l.Name == "Rich").Content!, EditImageDocumentSupport.Json)!;
        (restored.LineHeight, restored.LetterSpacing, restored.Uppercase, restored.MaxWidth).Should().Be((1.6, 3, true, 400));
        restored.Shadow.Should().Be(new TextShadowDto("#000000", 6, 2, 3));
    }

    [Theory]
    [InlineData("""[{"op":"editLayer","layer":"Title","opacity":0.5,"Op":"deleteLayer"}]""")]
    [InlineData("""[{"op":"editLayer","op":"deleteLayer","layer":"Logo"}]""")]
    [InlineData("""[{"op":"editLayer","layer":"Logo","opacity":0.5,"surprise":1}]""")]
    public async Task A_step_with_repeated_case_variant_or_unknown_keys_is_refused_by_both_tools_and_changes_nothing(string ops)
    {
        using Rig rig = new();
        List<(string Name, int Z, double Opacity, string Transform, string? Content, bool Visible)> before = await rig.SnapshotAsync();
        JsonElement raw = JsonDocument.Parse(ops).RootElement.Clone();

        JsonElement proposal = await rig.InvokeAsync("ProposePictureOps", ("baseRevision", 1), ("ops", raw));
        JsonElement apply = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", raw), ("confirmationToken", "x"));

        foreach (JsonElement answer in new[] { proposal, apply })
        {
            answer.GetProperty("code").GetString().Should().Be(PictureOpsInput.InvalidCode);
            answer.GetProperty("error").GetString().Should().StartWith("Step 1:");
        }

        (await rig.SnapshotAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task A_well_formed_batch_given_as_json_runs()
    {
        using Rig rig = new();
        JsonElement raw = JsonDocument.Parse("""[{"op":"editLayer","layer":"Title","opacity":0.5,"crop":null}]""").RootElement.Clone();

        JsonElement receipt = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", raw));

        receipt.GetProperty("applied").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task The_batch_is_bounded_and_needs_steps()
    {
        using Rig rig = new();

        JsonElement tooMany = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1),
            ("ops", Enumerable.Range(0, PictureOpsApplier.MaxOps + 1).Select(_ => new PictureOp("editLayer", Layer: "Title", Opacity: 0.9)).ToList()));
        tooMany.GetProperty("error").GetString().Should().Contain("at most 100");

        JsonElement empty = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", new List<PictureOp>()));
        empty.GetProperty("error").GetString().Should().Contain("at least one step");

        JsonElement unknown = await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(new PictureOp("explode"))));
        unknown.GetProperty("error").GetString().Should().Contain("Step 1: op must be one of");
    }

    [Fact]
    public async Task A_viewer_cannot_apply_a_batch()
    {
        using Rig rig = new();
        Guid stranger = Guid.NewGuid();
        AssistantPictureTools tools = AssistantToolTestFactory.PictureTools(
            rig.Db, new Caller(stranger), rig.Tokens, rig.Storage,
            AssistantToolTestFactory.PictureCommands(rig.Db, new Caller(stranger), rig.Storage, rig.Resolver.Object), rig.Resolver.Object);
        AIFunction tool = tools.GetTools(new AssistantToolContext(stranger, rig.Project.Id, null, rig.Document.Id)).Single(t => t.Name == "ApplyPictureOps");

        JsonElement answer = Rig.Parse(await tool.InvokeAsync(new AIFunctionArguments
        {
            ["baseRevision"] = 1,
            ["confirmationToken"] = "x",
            ["ops"] = Ops(new PictureOp("editLayer", Layer: "Title", Opacity: 0.1))
        }));

        answer.GetProperty("error").GetString().Should().Be("picture not found");
        (await rig.ReadDocumentAsync()).Revision.Should().Be(1);
    }

    [Fact]
    public async Task A_batch_can_arrive_as_a_payload_file()
    {
        using Rig rig = new();
        string body = JsonSerializer.Serialize(new
        {
            baseRevision = 1,
            ops = new[] { new { op = "editLayer", layer = "Title", opacity = 0.3 } }
        });
        string key = $"projects/{rig.Project.Id}/userFiles/{Guid.NewGuid()}";
        rig.Storage.Objects[key] = Encoding.UTF8.GetBytes(body);
        ProjectFile payload = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            OriginalFileName = "ops.json",
            MimeType = "application/json",
            StorageKey = key,
            Category = "userFiles"
        };
        rig.Db.ProjectFiles.Add(payload);
        await rig.Db.SaveChangesAsync();
        IPayloadFileReader reader = new PayloadFileReader(rig.Db, TestTenancy.Access(rig.Db, rig.User), rig.Storage);

        IReadOnlyList<AIFunction> wrapped = PayloadFileTools.Wrap(rig.Tools().GetTools(rig.Context()), reader);
        JsonElement proposal = Rig.Parse(await wrapped.Single(t => t.Name == "ProposePictureOps").InvokeAsync(new AIFunctionArguments { ["payloadFileId"] = payload.Id }));
        JsonElement receipt = Rig.Parse(await wrapped.Single(t => t.Name == "ApplyPictureOps").InvokeAsync(new AIFunctionArguments
        {
            ["payloadFileId"] = payload.Id,
            ["confirmationToken"] = proposal.GetProperty("confirmationToken").GetString()
        }));

        PayloadFileTools.Names.Should().Contain(["ProposePictureOps", "ApplyPictureOps"]);
        receipt.GetProperty("applied").GetBoolean().Should().BeTrue();
        (await rig.SnapshotAsync()).Single(l => l.Name == "Title").Opacity.Should().Be(0.3);
    }

    [Fact]
    public async Task CheckPicture_reports_what_is_off_by_layer_name()
    {
        using Rig rig = new();
        await rig.InvokeAsync("ApplyPictureOps", ("baseRevision", 1), ("ops", Ops(
            new PictureOp("addText", Layer: "Fine print", Text: "tiny words", FontSize: 8, X: 10, Y: 10),
            new PictureOp("addText", Layer: "Off stage", Text: "lost", X: 5000, Y: 5000),
            new PictureOp("addText", Layer: "Dim", Text: "dim words", Color: "#101830", FontSize: 90, X: 10, Y: 300),
            new PictureOp("addText", Layer: "Spills", Text: "this is a very long headline that cannot fit", FontSize: 120, X: 600, Y: 100),
            new PictureOp("editLayer", Layer: "Logo", Visible: false),
            new PictureOp("editLayer", Layer: "Title", Opacity: 0))));

        JsonElement report = await rig.InvokeAsync("CheckPicture");

        report.GetProperty("clean").GetBoolean().Should().BeFalse();
        report.GetProperty("revision").GetInt32().Should().Be(2);
        report.GetProperty("canvas").GetProperty("width").GetInt32().Should().Be(1280);
        HashSet<string> issues = report.GetProperty("findings").EnumerateArray()
            .Select(f => $"{f.GetProperty("layer").GetString()}:{f.GetProperty("issue").GetString()}").ToHashSet();
        issues.Should().Contain(["Fine print:tinyText", "Off stage:offCanvas", "Dim:lowContrast", "Spills:textOverflowsCanvas", "Logo:hidden", "Title:zeroOpacity"]);
        report.GetRawText().Should().NotContain(rig.Document.Id.ToString());
    }

    [Fact]
    public void CheckPicture_is_clean_for_a_tidy_picture_and_bounded_for_a_messy_one()
    {
        EditImageDocument doc = new() { Id = Guid.NewGuid(), BackgroundColor = "#000000", Revision = 3 };
        doc.Layers.Add(new EditImageLayer
        {
            Id = Guid.NewGuid(),
            Kind = EditImageLayerKind.Text,
            Label = "Title",
            ZOrder = 1,
            TransformJson = "{\"x\":50,\"y\":50,\"scale\":1}",
            ContentJson = JsonSerializer.Serialize(new TextContentDto("Hello", FontSize: 90), EditImageDocumentSupport.Json)
        });
        PictureChecker.Check(doc, 1280, 720).Findings.Should().BeEmpty();

        for (int i = 0; i < 60; i++)
            doc.Layers.Add(new EditImageLayer { Id = Guid.NewGuid(), Kind = EditImageLayerKind.Image, Label = $"L{i}", ZOrder = i + 2, StorageKey = "k", Width = 10, Height = 10, Visible = false, TransformJson = "{}" });
        PictureCheckReport messy = PictureChecker.Check(doc, 1280, 720);
        messy.Findings.Should().HaveCount(PictureChecker.MaxFindings);
        messy.FindingsNotShown.Should().Be(20);
    }
}
