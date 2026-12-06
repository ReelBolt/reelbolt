using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Pronunciation;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>T-003: the core public entity routes (project update/delete/readiness, file content, workflows, catalogue, usage, glossary, sound effects).</summary>
public class PublicCoreEntitiesTests
{
    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public FakeUser User { get; }
        public FakeKeyContext Key { get; }
        public ProjectAccessService Access { get; }

        public Rig(OrganizationRole role = OrganizationRole.Member)
        {
            User = new FakeUser(OrgId, role, UserId);
            Key = new FakeKeyContext(Guid.NewGuid());
            Access = new ProjectAccessService(Db, User, Key);
            foreach (AgentType type in Enum.GetValues<AgentType>())
                Db.AgentDefinitions.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = type.ToString(), AgentType = type, IsBuiltIn = true, Description = type.ToString() });
            Db.SaveChanges();
        }

        public Project AddProject(string name = "P", Guid? owner = null, Guid? org = null)
        {
            Project p = new()
            {
                Id = Guid.NewGuid(),
                Name = name,
                OwnerId = owner ?? UserId,
                OrganizationId = org ?? OrgId,
                Status = ProjectStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(p);
            Db.SaveChanges();
            return p;
        }

        public ProjectFile AddFile(Project p, string name = "a.txt", string mime = "text/plain")
        {
            ProjectFile f = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = p.Id,
                OriginalFileName = name,
                OriginalPath = name,
                StorageKey = $"projects/{p.Id}/userFiles/{name}",
                MimeType = mime,
                SizeBytes = 5,
                CsamStatus = CsamScanStatus.Clean,
                ModerationStatus = FileModerationStatus.Clean,
                UploadedAt = DateTime.UtcNow
            };
            Db.ProjectFiles.Add(f);
            Db.SaveChanges();
            return f;
        }

        public WorkflowTemplateProvisioningService Templates() =>
            new(Db, Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkflowTemplateProvisioningService>.Instance,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        public PublicProjectsController Projects(
            ReelBolt.Inference.Api.Services.Projects.IProjectCreationService? creation = null,
            IProjectReadinessFacts? readiness = null) =>
            new(Db, User, Access, Key,
                creation ?? new ReelBolt.Inference.Api.Services.Projects.ProjectCreationService(Db, User, Templates()),
                readiness);

        public PublicFilesController Files(
            IFileStorageService? storage = null, ReelBolt.Inference.Api.Services.Projects.IProjectFileDeletionService? deletion = null,
            bool withFileTools = false) =>
            new(Db, User, Access, deletion ?? Mock.Of<ReelBolt.Inference.Api.Services.Projects.IProjectFileDeletionService>(),
                fileStorage: storage,
                fileTools: withFileTools
                    ? new ReelBolt.Inference.Api.Agents.Tools.AssistantFileTools(
                        Db, Mock.Of<ReelBolt.Inference.Api.Services.Assistant.IConfirmationTokenService>(),
                        storage ?? Mock.Of<IFileStorageService>(), Mock.Of<MassTransit.IPublishEndpoint>(),
                        Mock.Of<ReelBolt.Inference.Api.Services.Background.IBackgroundTaskQueue<ReelBolt.Inference.Api.Services.Background.FileSummarizationTask>>(), Access)
                    : null);

        public PublicWorkflowsController Workflows(IWorkflowEditDiffService? diff = null, IWorkflowValidationService? validation = null) =>
            new(Db, User, Access, Templates(), diffService: diff, validation: validation);
    }

    private static int Status(ActionResult r) => r switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => 200
    };

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string ErrorCode(ActionResult r) => Body(r).GetProperty("error").GetProperty("code").GetString()!;

    [Theory]
    [InlineData(typeof(PublicProjectsController), "Update", "projects.write")]
    [InlineData(typeof(PublicProjectsController), "Delete", "projects.write")]
    [InlineData(typeof(PublicProjectsController), "Readiness", "projects.read")]
    [InlineData(typeof(PublicProjectsController), "SetOrganization", "projects.write")]
    [InlineData(typeof(PublicProjectOrganizationController), "ListTags", "projects.read")]
    [InlineData(typeof(PublicProjectOrganizationController), "CreateTag", "projects.write")]
    [InlineData(typeof(PublicProjectOrganizationController), "ListFolders", "projects.read")]
    [InlineData(typeof(PublicProjectOrganizationController), "CreateFolder", "projects.write")]
    [InlineData(typeof(PublicWorkflowsController), "ValidateDraft", "workflows.read")]
    [InlineData(typeof(PublicFilesController), "GetContent", "files.read")]
    [InlineData(typeof(PublicFilesController), "CreateText", "files.write")]
    [InlineData(typeof(PublicFilesController), "PutContent", "files.write")]
    [InlineData(typeof(PublicFilesController), "EditContent", "files.write")]
    [InlineData(typeof(PublicFilesController), "InsertLines", "files.write")]
    [InlineData(typeof(PublicFilesController), "GetOutline", "files.read")]
    [InlineData(typeof(PublicFilesController), "GetLines", "files.read")]
    [InlineData(typeof(PublicWorkflowsController), "Patch", "workflows.write")]
    [InlineData(typeof(PublicWorkflowsController), "Clone", "workflows.write")]
    [InlineData(typeof(PublicWorkflowsController), "Validate", "workflows.read")]
    [InlineData(typeof(PublicTemplatesController), "Get", "workflows.read")]
    [InlineData(typeof(PublicAgentsController), "List", "workflows.read")]
    [InlineData(typeof(PublicCatalogController), "GetStepCatalog", "workflows.read")]
    [InlineData(typeof(PublicCatalogController), "StepSchemas", "workflows.read")]
    [InlineData(typeof(PublicUsageController), "Get", "usage.read")]
    [InlineData(typeof(PublicPronunciationController), "Put", "projects.write")]
    [InlineData(typeof(PublicSoundEffectsController), "Search", "files.read")]
    [InlineData(typeof(PublicSoundEffectsController), "Add", "files.write")]
    public void Each_new_action_requires_the_planned_scope(Type controller, string action, string scope)
    {
        MethodInfo m = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        m.GetCustomAttributes<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Should().Equal(scope);
    }

    [Fact]
    public async Task Project_update_changes_name_and_description_and_is_refused_for_billing()
    {
        Rig rig = new();
        Project p = rig.AddProject();

        ActionResult ok = await rig.Projects().Update(p.Id, new PublicUpdateProjectRequest(" Renamed ", "desc"), CancellationToken.None);
        Status(ok).Should().Be(200);
        rig.Db.ProjectFiles.Should().BeEmpty();
        Project saved = rig.Db.Projects.Single(x => x.Id == p.Id);
        saved.Name.Should().Be("Renamed");
        saved.Description.Should().Be("desc");

        Rig billing = new(OrganizationRole.Billing);
        Project bp = billing.AddProject();
        ActionResult denied = await billing.Projects().Update(bp.Id, new PublicUpdateProjectRequest("x", null), CancellationToken.None);
        Status(denied).Should().Be(403);
    }

    [Fact]
    public async Task Project_update_without_a_name_is_400_and_a_foreign_project_is_404()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Status(await rig.Projects().Update(p.Id, new PublicUpdateProjectRequest("  ", null), CancellationToken.None)).Should().Be(400);

        Project foreign = rig.AddProject("f", org: Guid.NewGuid());
        ActionResult r = await rig.Projects().Update(foreign.Id, new PublicUpdateProjectRequest("x", null), CancellationToken.None);
        Status(r).Should().Be(404);
        ErrorCode(r).Should().Be("not_found");
    }

    [Fact]
    public async Task Project_delete_is_refused_for_a_billing_role_and_a_foreign_project()
    {
        Rig rig = new();
        Project p = rig.AddProject();

        Rig billing = new(OrganizationRole.Billing);
        Project bp = billing.AddProject();
        Status(await billing.Projects().Delete(bp.Id, CancellationToken.None)).Should().Be(403);

        Project foreign = rig.AddProject("f", org: Guid.NewGuid());
        Status(await rig.Projects().Delete(foreign.Id, CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task Readiness_reads_the_shared_facts_or_says_it_is_unavailable()
    {
        Rig rig = new();
        Project p = rig.AddProject();

        Status(await rig.Projects().Readiness(p.Id, CancellationToken.None)).Should().Be(501);

        Mock<IProjectReadinessFacts> facts = new();
        facts.Setup(f => f.LoadAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectReadinessSnapshot(2, 1, 3, 4,
                new HashSet<InferenceProviderCapability> { InferenceProviderCapability.VideoGeneration }, true, true));
        ActionResult ok = await rig.Projects(readiness: facts.Object).Readiness(p.Id, CancellationToken.None);
        Status(ok).Should().Be(200);
        JsonElement b = Body(ok);
        b.GetProperty("videoFiles").GetInt32().Should().Be(2);
        b.GetProperty("hasDesignProfile").GetBoolean().Should().BeTrue();
        b.GetProperty("providerCapabilities").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("videoGeneration");
    }

    [Fact]
    public async Task File_content_is_read_bounded_and_a_non_text_file_is_the_named_refusal()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile text = rig.AddFile(p, "notes.txt");
        ProjectFile binary = rig.AddFile(p, "clip.mp4", "video/mp4");

        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(p.Id, text.StorageKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes("hello world")));
        PublicFilesController c = rig.Files(storage.Object);

        ActionResult ok = await c.GetContent(p.Id, text.Id, CancellationToken.None);
        Status(ok).Should().Be(200);
        Body(ok).GetProperty("content").GetString().Should().Be("hello world");

        ActionResult notText = await c.GetContent(p.Id, binary.Id, CancellationToken.None);
        Status(notText).Should().Be(409);
        ErrorCode(notText).Should().Be("not_text");
    }

    [Fact]
    public async Task File_delete_of_a_file_an_avatar_holds_is_the_named_409_and_deletes_nothing()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "face.png", "image/png");
        Guid avatarId = Guid.NewGuid();
        rig.Db.ProjectAvatars.Add(new ProjectAvatar
        {
            Id = avatarId,
            ProjectId = p.Id,
            Name = "Anna",
            ConsentAttestedByUserId = rig.UserId,
            ConsentAttestedAt = DateTime.UtcNow,
            ConsentSubjectAdult = true,
            RetentionUntil = DateTime.UtcNow.AddDays(90),
            CreatedByUserId = rig.UserId
        });
        rig.Db.ProjectAvatarReferences.Add(new ProjectAvatarReference { Id = Guid.NewGuid(), AvatarId = avatarId, ProjectFileId = f.Id });
        rig.Db.SaveChanges();
        Mock<ReelBolt.Inference.Api.Services.Projects.IProjectFileDeletionService> deletion = new();

        ActionResult r = await rig.Files(deletion: deletion.Object).Delete(p.Id, f.Id, CancellationToken.None);

        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be("FILE_IN_USE_BY_AVATAR");
        Body(r).GetProperty("error").GetProperty("avatarName").GetString().Should().Be("Anna");
        deletion.Verify(d => d.DeleteAsync(It.IsAny<Project>(), It.IsAny<ProjectFile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task File_put_content_with_a_bad_path_is_invalid_path_and_with_another_file_name_is_path_mismatch()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "notes.txt");
        PublicFilesController c = rig.Files(Mock.Of<IFileStorageService>(), withFileTools: true);

        ActionResult traversal = await c.PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("x", FileName: "../evil.txt"), CancellationToken.None);
        ActionResult empty = await c.PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("x", FileName: "//"), CancellationToken.None);
        ActionResult other = await c.PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("x", FileName: "other.txt"), CancellationToken.None);
        ActionResult directory = await c.PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("x", DirectoryPath: "docs"), CancellationToken.None);

        Status(traversal).Should().Be(400);
        ErrorCode(traversal).Should().Be("invalid_path");
        ErrorCode(empty).Should().Be("invalid_path");
        Status(other).Should().Be(400);
        ErrorCode(other).Should().Be("path_mismatch");
        ErrorCode(directory).Should().Be("path_mismatch");
    }

    [Fact]
    public async Task File_put_content_cannot_change_the_content_type_of_a_generated_output()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "out.txt");
        f.StorageKey = ReelBolt.Shared.Storage.ProjectOutputKeys.GeneratedPrefix(p.Id) + "out.txt";
        rig.Db.SaveChanges();

        ActionResult r = await rig.Files(Mock.Of<IFileStorageService>(), withFileTools: true)
            .PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("x", MimeType: "text/html"), CancellationToken.None);

        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be("OUTPUT_CONTENT_TYPE_LOCKED");
    }

    [Fact]
    public async Task File_lines_are_capped_at_sixty_thousand_characters_with_a_named_truncation()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "big.txt");
        string text = string.Join('\n', Enumerable.Range(0, 100).Select(i => new string('a', 999)));
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(p.Id, f.StorageKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(text)));

        ActionResult r = await rig.Files(storage.Object).GetLines(p.Id, f.Id, 1, 100, CancellationToken.None);

        Status(r).Should().Be(200);
        JsonElement body = Body(r);
        body.GetProperty("content").GetString()!.Length.Should().BeLessThanOrEqualTo(60_000);
        body.GetProperty("truncated").GetBoolean().Should().BeTrue();
        body.GetProperty("truncatedBy").GetString().Should().Be("max_chars");
    }

    [Fact]
    public async Task Tag_and_folder_counts_include_only_the_projects_the_key_can_see()
    {
        Rig rig = new();
        Project visible = rig.AddProject("V");
        Project hidden = rig.AddProject("H");
        ProjectTag tag = new() { Id = Guid.NewGuid(), OrganizationId = rig.OrgId, Name = "T", NameKey = "t", Color = "blue", CreatedAt = DateTime.UtcNow };
        ProjectFolder folder = new() { Id = Guid.NewGuid(), OrganizationId = rig.OrgId, Name = "F", NameKey = "f", CreatedAt = DateTime.UtcNow };
        rig.Db.ProjectTags.Add(tag);
        rig.Db.ProjectFolders.Add(folder);
        rig.Db.ProjectTagLinks.AddRange(new ProjectTagLink { ProjectId = visible.Id, TagId = tag.Id }, new ProjectTagLink { ProjectId = hidden.Id, TagId = tag.Id });
        rig.Db.Projects.Single(x => x.Id == visible.Id).FolderId = folder.Id;
        rig.Db.Projects.Single(x => x.Id == hidden.Id).FolderId = folder.Id;
        rig.Db.SaveChanges();
        FakeKeyContext restricted = new(Guid.NewGuid(), [visible.Id]);
        PublicProjectOrganizationController c = new(rig.Db, rig.User, rig.Access, restricted);

        JsonElement tags = JsonSerializer.SerializeToElement(((ObjectResult)await c.ListTags(CancellationToken.None)).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        JsonElement folders = JsonSerializer.SerializeToElement(((ObjectResult)await c.ListFolders(CancellationToken.None)).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        tags[0].GetProperty("projectCount").GetInt32().Should().Be(1);
        folders[0].GetProperty("projectCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public void Public_wording_replaces_the_assistant_tool_names()
    {
        string neutral = ReelBolt.Inference.Api.Services.PublicApi.PublicWording.Neutral(
            "no workflow (find it with ListWorkflows); fix it with ProposeWorkflow; use ReadProjectFileLines");

        neutral.Should().NotContain("ListWorkflows").And.NotContain("ProposeWorkflow").And.NotContain("ReadProjectFileLines");
    }

    [Fact]
    public async Task Workflow_validate_refuses_more_than_two_hundred_steps_with_a_named_400()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        List<CreateWorkflowStepRequest> steps = [.. Enumerable.Range(1, 201).Select(i => new CreateWorkflowStepRequest(Guid.NewGuid(), i, null, "s" + i))];

        ActionResult r = await rig.Workflows(validation: Mock.Of<IWorkflowValidationService>())
            .ValidateDraft(p.Id, new PublicValidateWorkflowDraftRequest(steps), CancellationToken.None);

        Status(r).Should().Be(400);
        ErrorCode(r).Should().Be("too_many_steps");
    }

    private static Mock<IFileStorageService> WritableStorage(Project p, ProjectFile f, string existingText)
    {
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(p.Id, f.StorageKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(existingText)));
        storage.Setup(s => s.UploadAsync(
                p.Id, f.Id, It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(() => new StoredFileObject(f.StorageKey, "bucket", "prefix", null, "userFiles", f.OriginalFileName, f.OriginalPath!, null, f.OriginalFileName));
        return storage;
    }

    private static ProjectFile Saved(Rig rig, ProjectFile f) =>
        rig.Db.ProjectFiles.AsNoTracking().Single(x => x.Id == f.Id);

    private static void AssertRewritten(ProjectFile row, long size)
    {
        row.SizeBytes.Should().Be(size);
        row.ModerationStatus.Should().Be(FileModerationStatus.Unmoderated);
        row.CsamStatus.Should().Be(CsamScanStatus.Pending);
        row.SummaryStatus.Should().Be(SummaryStatus.Pending);
        row.IndexingStatus.Should().Be(FileIndexingStatus.Pending);
    }

    [Fact]
    public async Task File_put_content_by_id_saves_the_row_and_resets_moderation_and_csam()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "notes.txt");
        Mock<IFileStorageService> storage = WritableStorage(p, f, "hello");

        ActionResult r = await rig.Files(storage.Object, withFileTools: true)
            .PutContent(p.Id, f.Id, new PublicWriteFileContentRequest("hello, world!"), CancellationToken.None);

        Status(r).Should().Be(200);
        AssertRewritten(Saved(rig, f), 13);
    }

    [Fact]
    public async Task File_create_text_saves_a_new_row_resets_moderation_and_refuses_a_taken_or_bad_path()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile taken = rig.AddFile(p, "taken.txt");
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.UploadAsync(
                p.Id, It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid pid, Guid id, Stream _, string name, string _, IReadOnlyDictionary<string, string>? _, CancellationToken _, string _, string? path) =>
                new StoredFileObject($"projects/{pid}/userFiles/{path}", "bucket", "prefix", null, "userFiles", name, path ?? name, "docs", name));
        PublicFilesController c = rig.Files(storage.Object, withFileTools: true);

        ActionResult created = await c.CreateText(p.Id, new PublicWriteFileContentRequest("hello", FileName: "new.txt", DirectoryPath: "docs"), CancellationToken.None);
        ActionResult exists = await c.CreateText(p.Id, new PublicWriteFileContentRequest("x", FileName: "taken.txt"), CancellationToken.None);
        ActionResult bad = await c.CreateText(p.Id, new PublicWriteFileContentRequest("x", FileName: "../evil.txt"), CancellationToken.None);

        Status(created).Should().Be(201);
        ProjectFile row = rig.Db.ProjectFiles.AsNoTracking().Single(x => x.OriginalFileName == "new.txt");
        AssertRewritten(row, 5);
        row.ProjectId.Should().Be(p.Id);
        ErrorCode(exists).Should().Be("file_exists");
        Status(exists).Should().Be(409);
        ErrorCode(bad).Should().Be("invalid_path");
        taken.SizeBytes.Should().Be(5);
    }

    [Fact]
    public async Task File_patch_content_saves_the_edited_row_and_resets_moderation_and_csam()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "notes.txt");
        Mock<IFileStorageService> storage = WritableStorage(p, f, "hello");

        ActionResult r = await rig.Files(storage.Object, withFileTools: true)
            .EditContent(p.Id, f.Id, new PublicEditFileContentRequest([new PublicFileEdit("hello", "hello there")]), CancellationToken.None);

        Status(r).Should().Be(200);
        AssertRewritten(Saved(rig, f), 11);
    }

    [Fact]
    public async Task File_insert_lines_saves_the_row_and_resets_moderation_and_csam()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p, "notes.txt");
        Mock<IFileStorageService> storage = WritableStorage(p, f, "hello");

        ActionResult r = await rig.Files(storage.Object, withFileTools: true)
            .InsertLines(p.Id, f.Id, new PublicInsertFileLinesRequest(-1, "world"), CancellationToken.None);

        Status(r).Should().Be(200);
        ProjectFile row = Saved(rig, f);
        row.SizeBytes.Should().BeGreaterThan(5);
        AssertRewritten(row, row.SizeBytes);
    }

    [Fact]
    public async Task File_content_of_a_foreign_or_quarantined_file_is_404()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile f = rig.AddFile(p);
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes("x")));

        Project foreign = rig.AddProject("f", org: Guid.NewGuid());
        Status(await rig.Files(storage.Object).GetContent(foreign.Id, f.Id, CancellationToken.None)).Should().Be(404);

        f.CsamStatus = CsamScanStatus.Quarantined;
        rig.Db.SaveChanges();
        Status(await rig.Files(storage.Object).GetContent(p.Id, f.Id, CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task File_write_requires_content_and_an_edit_of_a_missing_file_is_404()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        PublicFilesController c = rig.Files(Mock.Of<IFileStorageService>());

        Status(await c.PutContent(p.Id, Guid.NewGuid(), new PublicWriteFileContentRequest(null), CancellationToken.None)).Should().Be(400);
        Status(await c.EditContent(p.Id, Guid.NewGuid(), new PublicEditFileContentRequest([]), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task Workflow_validation_uses_the_same_diff_service_and_is_refused_for_billing()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        var workflow = new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            ProjectId = p.Id,
            Name = "W",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        rig.Db.WorkflowDefinitions.Add(workflow);
        rig.Db.SaveChanges();

        Mock<IWorkflowEditDiffService> diff = new();
        diff.Setup(d => d.ValidateProposedSteps(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<CreateWorkflowStepRequest>>()))
            .Returns(new WorkflowValidationResult(true, []));

        ActionResult ok = await rig.Workflows(diff.Object).Validate(
            p.Id, workflow.Id, new PublicValidateWorkflowRequest([]), CancellationToken.None);
        Status(ok).Should().Be(200);
        Body(ok).GetProperty("valid").GetBoolean().Should().BeTrue();

        Rig billing = new(OrganizationRole.Billing);
        Project bp = billing.AddProject();
        var bw = new WorkflowDefinition { Id = Guid.NewGuid(), ProjectId = bp.Id, Name = "W", Kind = WorkflowDefinitionKind.Standard, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        billing.Db.WorkflowDefinitions.Add(bw);
        billing.Db.SaveChanges();
        Status(await billing.Workflows(diff.Object).Validate(bp.Id, bw.Id, new PublicValidateWorkflowRequest([]), CancellationToken.None))
            .Should().Be(403);
    }

    [Fact]
    public async Task Template_get_returns_the_named_template_and_404_for_an_unknown_key()
    {
        Rig rig = new();
        PublicTemplatesController c = new(rig.Templates());
        IReadOnlyList<WorkflowTemplateDefinition> available = await rig.Templates().ListRecipesAsync(CancellationToken.None);
        available.Should().NotBeEmpty();

        ActionResult ok = await c.Get(available[0].Key, CancellationToken.None);
        Status(ok).Should().Be(200);
        Body(ok).GetProperty("key").GetString().Should().Be(available[0].Key);

        ActionResult missing = await c.Get("no-such-template", CancellationToken.None);
        Status(missing).Should().Be(404);
        ErrorCode(missing).Should().Be("template_not_found");
    }

    [Fact]
    public async Task Agents_list_returns_built_in_agents_and_a_billing_role_has_no_access()
    {
        Rig rig = new();
        ActionResult ok = await new PublicAgentsController(rig.Db, rig.User, rig.Access).List(CancellationToken.None);
        Status(ok).Should().Be(200);
        JsonElement data = JsonSerializer.SerializeToElement(((ObjectResult)ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        data.EnumerateArray().Should().NotBeEmpty();
        data.EnumerateArray().Should().OnlyContain(e => e.GetProperty("isBuiltIn").GetBoolean());

        Rig billing = new(OrganizationRole.Billing);
        Status(await new PublicAgentsController(billing.Db, billing.User, billing.Access).List(CancellationToken.None))
            .Should().Be(403);
    }

    [Fact]
    public void Step_catalog_returns_every_step_card()
    {
        PublicCatalogController c = new(new StepConfigSchemaExporter());
        ActionResult ok = c.GetStepCatalog();
        Status(ok).Should().Be(200);
        JsonElement body = JsonSerializer.SerializeToElement(((ObjectResult)ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("steps").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Usage_reports_billing_disabled_without_numbers_instead_of_404()
    {
        Rig rig = new();
        Mock<ICreditBalanceReader> balance = new();
        balance.Setup(b => b.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((CreditBalanceSnapshot?)null);
        PublicUsageController c = new(rig.Db, rig.User, balance.Object);

        ActionResult ok = await c.Get(CancellationToken.None);
        Status(ok).Should().Be(200);
        JsonElement body = JsonSerializer.SerializeToElement(((ObjectResult)ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("billingEnabled").GetBoolean().Should().BeFalse();
        body.TryGetProperty("balance", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Project_tags_and_folders_are_listed_and_created_with_the_app_limits()
    {
        Rig rig = new();
        PublicProjectOrganizationController c = new(rig.Db, rig.User, rig.Access, rig.Key);

        ActionResult tag = await c.CreateTag(new PublicProjectTagRequest(" Launch ", "blue"), CancellationToken.None);
        Status(tag).Should().Be(201);
        rig.Db.ProjectTags.Single().NameKey.Should().Be("launch");

        ActionResult folders = await c.CreateFolder(new PublicProjectFolderRequest("Drafts"), CancellationToken.None);
        Status(folders).Should().Be(201);

        ActionResult tags = await c.ListTags(CancellationToken.None);
        Status(tags).Should().Be(200);
        JsonSerializer.SerializeToElement(((ObjectResult)tags).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Project_organization_sets_tags_and_folder_and_refuses_foreign_ids()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectTag tag = new() { Id = Guid.NewGuid(), OrganizationId = rig.OrgId, Name = "T", NameKey = "t", Color = "blue", CreatedAt = DateTime.UtcNow };
        ProjectFolder folder = new() { Id = Guid.NewGuid(), OrganizationId = rig.OrgId, Name = "F", NameKey = "f", CreatedAt = DateTime.UtcNow };
        rig.Db.ProjectTags.Add(tag);
        rig.Db.ProjectFolders.Add(folder);
        rig.Db.SaveChanges();

        ProjectTag foreignTag = new() { Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), Name = "X", NameKey = "x", Color = "blue", CreatedAt = DateTime.UtcNow };
        rig.Db.ProjectTags.Add(foreignTag);
        rig.Db.SaveChanges();

        ActionResult ok = await rig.Projects().SetOrganization(p.Id,
            new PublicProjectOrganizationRequest([tag.Id], folder.Id), CancellationToken.None);
        Status(ok).Should().Be(200);
        rig.Db.ProjectTagLinks.Single().TagId.Should().Be(tag.Id);
        rig.Db.Projects.Single(x => x.Id == p.Id).FolderId.Should().Be(folder.Id);

        ActionResult foreign = await rig.Projects().SetOrganization(p.Id,
            new PublicProjectOrganizationRequest([foreignTag.Id], null), CancellationToken.None);
        Status(foreign).Should().Be(404);
    }

    [Fact]
    public async Task Workflow_validate_draft_returns_the_assistant_report_shape()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Mock<IWorkflowValidationService> validation = new();
        validation.Setup(v => v.ValidateAsync(It.IsAny<Project>(), It.IsAny<IReadOnlyList<CreateWorkflowStepRequest>>(),
                It.IsAny<JsonElement?>(), It.IsAny<JsonElement?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowValidationCall.Succeeded(new WorkflowValidationReport(true, [], [], [])));

        PublicWorkflowsController c = new(rig.Db, rig.User, rig.Access, rig.Templates(), validation: validation.Object);
        ActionResult ok = await c.ValidateDraft(p.Id,
            new PublicValidateWorkflowDraftRequest([new CreateWorkflowStepRequest(Guid.NewGuid(), 1, null, "Step")]), CancellationToken.None);
        Status(ok).Should().Be(200);
        JsonElement body = JsonSerializer.SerializeToElement(((ObjectResult)ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("valid").GetBoolean().Should().BeTrue();
        body.TryGetProperty("findings", out _).Should().BeTrue();
        body.TryGetProperty("needsBeforeRunning", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Pronunciation_put_creates_an_entry_and_a_billing_role_is_refused()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Mock<IContentModerationGate> gate = new();
        gate.Setup(g => g.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModerationDecision(ModerationAction.Allow, true, false, null, "", ""));
        var service = new ProjectPronunciationService(rig.Db, gate.Object);

        ActionResult ok = await new PublicPronunciationController(rig.User, rig.Access, service)
            .Put(p.Id, "Tommaso", new PublicPronunciationRequest("Tommaso", "to-MAH-so", false), CancellationToken.None);
        Status(ok).Should().Be(200);
        rig.Db.ProjectPronunciationEntries.Single().Spelling.Should().Be("to-MAH-so");

        Rig billing = new(OrganizationRole.Billing);
        Project bp = billing.AddProject();
        var bpService = new ProjectPronunciationService(billing.Db, gate.Object);
        Status(await new PublicPronunciationController(billing.User, billing.Access, bpService)
            .Put(bp.Id, "x", new PublicPronunciationRequest("x", "y", false), CancellationToken.None)).Should().Be(403);
    }

    [Fact]
    public async Task Sound_effect_search_lists_enabled_items_and_filters_by_query()
    {
        Rig rig = new();
        rig.Db.SfxLibraryItems.Add(new SfxLibraryItem
        {
            Id = Guid.NewGuid(),
            Slug = "whoosh-short",
            Title = "Whoosh short",
            Category = "whoosh",
            Tags = ["transition"],
            DurationMs = 400,
            SizeBytes = 1000,
            MimeType = "audio/wav",
            Licence = "CC0 1.0",
            IsEnabled = true
        });
        rig.Db.SfxLibraryItems.Add(new SfxLibraryItem
        {
            Id = Guid.NewGuid(),
            Slug = "disabled",
            Title = "Disabled",
            Category = "pop",
            Tags = [],
            DurationMs = 100,
            SizeBytes = 10,
            MimeType = "audio/wav",
            Licence = "CC0 1.0",
            IsEnabled = false
        });
        rig.Db.SaveChanges();

        PublicSoundEffectsController c = new(rig.Db, rig.User, rig.Access);

        ActionResult ok = await c.Search("whoosh", null, null, 1, 50, null, CancellationToken.None);
        Status(ok).Should().Be(200);
        JsonElement body = JsonSerializer.SerializeToElement(((ObjectResult)ok).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("total").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("slug").GetString().Should().Be("whoosh-short");
    }
}
