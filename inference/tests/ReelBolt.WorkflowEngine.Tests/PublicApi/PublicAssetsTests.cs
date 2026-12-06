using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.Inference;
using ReelBolt.Inference.Api.Services.Storage;
using Microsoft.Extensions.Configuration;
using System.IO;
using System.Reflection;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Voices;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>Voices, avatars and subject clips over the public API: same authority as the app, named refusals, estimate first.</summary>
public class PublicAssetsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public FakeUser User { get; }
        public IProjectAccessService Access { get; }
        public Project Project { get; }
        public Project Foreign { get; }

        public Rig()
        {
            User = new FakeUser(OrgId, OrganizationRole.Member, UserId);
            Access = new ProjectAccessService(Db, User, new FakeKeyContext(Guid.NewGuid(), null));
            Project = new Project { Id = Guid.NewGuid(), Name = "Launch", OwnerId = UserId, OrganizationId = OrgId, Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            Foreign = new Project { Id = Guid.NewGuid(), Name = "Other", OwnerId = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            Db.Projects.AddRange(Project, Foreign);
            Db.SaveChanges();
        }

        public T Wire<T>(T controller) where T : ControllerBase
        {
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            return controller;
        }
    }

    private static JsonElement Body(ActionResult result, int status)
    {
        ObjectResult objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return JsonSerializer.SerializeToElement(objectResult.Value, Web);
    }

    private static string ErrorCode(JsonElement body) => body.GetProperty("error").GetProperty("code").GetString()!;

    private sealed class FakeInvoker(Func<string, IReadOnlyDictionary<string, object?>, JsonObject> answer) : IPublicToolInvoker
    {
        public List<(string Tool, IReadOnlyDictionary<string, object?> Arguments)> Calls { get; } = [];

        public Task<JsonObject> InvokeAsync(
            string tool, Guid projectId, Guid? timelineId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
        {
            Calls.Add((tool, arguments));
            return Task.FromResult(answer(tool, arguments));
        }
    }

    private static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    [Fact]
    public async Task Voices_list_the_projects_voices_and_a_foreign_project_is_not_found()
    {
        Rig rig = new();
        rig.Db.ProjectVoices.Add(new ProjectVoice
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            Name = "Aria",
            Source = ProjectVoiceSource.Library,
            RemoteVoiceId = "fish-aria",
            CreatedAt = DateTime.UtcNow
        });
        await rig.Db.SaveChangesAsync();
        PublicVoicesController controller = rig.Wire(new PublicVoicesController(rig.Db, rig.User, rig.Access, NoLibrary(rig.Db)));

        ActionResult ok = await controller.List(rig.Project.Id, CancellationToken.None);
        PublicVoiceListView list = ok.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicVoiceListView>().Subject;
        list.Items.Should().ContainSingle().Which.Should().Match<PublicVoiceView>(v => v.Name == "Aria" && v.Kind == "library" && v.Selectable);

        ErrorCode(Body(await controller.List(rig.Foreign.Id, CancellationToken.None), 404)).Should().Be("not_found");
    }

    [Fact]
    public async Task Adding_a_library_voice_needs_a_provider_with_a_library_and_a_library_voice_id()
    {
        Rig rig = new();
        PublicVoicesController none = rig.Wire(new PublicVoicesController(rig.Db, rig.User, rig.Access, NoLibrary(rig.Db)));

        ErrorCode(Body(await none.AddLibrary(rig.Project.Id, new PublicAddLibraryVoiceRequest("fish-aria", null), CancellationToken.None), 404))
            .Should().Be(PublicVoicesController.LibraryNotSupportedCode);
        ErrorCode(Body(await none.AddLibrary(rig.Project.Id, new PublicAddLibraryVoiceRequest("  ", null), CancellationToken.None), 400))
            .Should().Be("invalid_request");
        ErrorCode(Body(await none.AddLibrary(rig.Foreign.Id, new PublicAddLibraryVoiceRequest("fish-aria", null), CancellationToken.None), 404))
            .Should().Be("not_found");
        (await rig.Db.ProjectVoices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Adding_a_library_voice_writes_the_same_library_row_as_the_app_and_never_a_clone()
    {
        Rig rig = new();
        PublicVoicesController controller = rig.Wire(new PublicVoicesController(rig.Db, rig.User, rig.Access, WithLibrary(rig.Db)));

        ActionResult added = await controller.AddLibrary(rig.Project.Id, new PublicAddLibraryVoiceRequest("fish-aria", "My Aria"), CancellationToken.None);

        ObjectResult created = added.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        created.Value.Should().BeOfType<PublicVoiceView>().Which.Should().Match<PublicVoiceView>(v => v.Name == "My Aria" && v.Kind == "library" && v.Selectable);
        ProjectVoice row = await rig.Db.ProjectVoices.SingleAsync();
        row.Source.Should().Be(ProjectVoiceSource.Library);
        row.ConsentAttestedAt.Should().BeNull("no consent is captured or turned on for a library voice");

        ErrorCode(Body(await controller.AddLibrary(rig.Project.Id, new PublicAddLibraryVoiceRequest("not-in-the-library", null), CancellationToken.None), 404))
            .Should().Be(PublicVoicesController.NotALibraryVoiceCode);
    }

    private static ProjectVoiceLibraryService NoLibrary(InferenceApiDbContext db)
    {
        Mock<IInferenceProviderResolver> resolver = new();
        resolver.Setup(r => r.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ResolvedSpeechSynthesisProvider(Guid.NewGuid(), "other", InferenceProviderKind.OpenAICompatible, "https://example.test", "m", "k", 30));
        Mock<ISpeechSynthesisClientFactory> factory = new();
        factory.Setup(f => f.Get(It.IsAny<ResolvedSpeechSynthesisProvider>())).Returns(new Mock<ISpeechSynthesisClient>().Object);
        return new ProjectVoiceLibraryService(db, resolver.Object, factory.Object, NullLogger<ProjectVoiceLibraryService>.Instance);
    }

    private sealed class VendorLibrary : ISpeechSynthesisClient, IVoiceLibraryClient
    {
        public Task<SynthesizedSpeech> SynthesizeAsync(SpeechRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<VoiceLibraryPage> ListLibraryVoicesAsync(VoiceLibraryQuery query, CancellationToken ct) =>
            Task.FromResult(new VoiceLibraryPage([new VoiceLibraryVoice("fish-aria", "Aria", ["en"], ["warm"], true)], 1));

        public Task<VoiceLibraryVoice?> GetLibraryVoiceAsync(string voiceId, CancellationToken ct) =>
            Task.FromResult<VoiceLibraryVoice?>(voiceId == "fish-aria" ? new VoiceLibraryVoice("fish-aria", "Aria", ["en"], ["warm"], true) : null);
    }

    private static ProjectVoiceLibraryService WithLibrary(InferenceApiDbContext db)
    {
        Mock<IInferenceProviderResolver> resolver = new();
        resolver.Setup(r => r.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ResolvedSpeechSynthesisProvider(Guid.NewGuid(), "fish", InferenceProviderKind.FishAudio, "https://api.fish.audio", "s2.1-pro", "k", 30));
        Mock<ISpeechSynthesisClientFactory> factory = new();
        factory.Setup(f => f.Get(It.IsAny<ResolvedSpeechSynthesisProvider>())).Returns(new VendorLibrary());
        return new ProjectVoiceLibraryService(db, resolver.Object, factory.Object, NullLogger<ProjectVoiceLibraryService>.Instance);
    }

    [Fact]
    public async Task Avatars_list_names_with_ids_and_reports_consent_without_changing_it()
    {
        Rig rig = new();
        Guid avatarId = Guid.NewGuid();
        rig.Db.ProjectAvatars.Add(new ProjectAvatar { Id = avatarId, ProjectId = rig.Project.Id, Name = "Kettle", SubjectKind = AvatarSubjectKind.Object, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = rig.UserId });
        await rig.Db.SaveChangesAsync();
        FakeInvoker invoker = new((_, _) => Json("""
            {"available":true,"projectName":"Launch","mediaConsent":false,
             "avatars":[{"name":"Kettle","kind":"object","description":"red","selectable":false,"unselectableReason":"A picture is missing.","coversPictures":true,"references":{"images":2,"videos":0,"audio":0},"fromLibrary":false}],
             "builds":[{"name":"Kettle Red","kind":"variant","state":"running","stage":"pictures","message":null}],"clips":[]}
            """));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        PublicAvatarListView view = (await controller.List(rig.Project.Id, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicAvatarListView>().Subject;

        view.Items.Should().ContainSingle().Which.Should().Match<PublicAvatarView>(
            a => a.Id == avatarId.ToString("D") && a.Name == "Kettle" && a.Kind == "object" && !a.Selectable && a.UnselectableReason == "A picture is missing.");
        view.Builds.Should().ContainSingle().Which.State.Should().Be("running");
        view.MediaConsentRecorded.Should().BeFalse();
        invoker.Calls.Single().Tool.Should().Be("ListProjectAvatars");
    }

    [Fact]
    public async Task A_foreign_project_is_not_found_before_any_avatar_tool_runs()
    {
        Rig rig = new();
        FakeInvoker invoker = new((_, _) => Json("""{"available":true}"""));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        ErrorCode(Body(await controller.List(rig.Foreign.Id, CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.Library(rig.Foreign.Id, CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.CreateObject(rig.Foreign.Id, new PublicCreateObjectAvatarRequest("Kettle", [], null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.Import(rig.Foreign.Id, new PublicImportLibraryAvatarRequest("Kettle"), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.Extract(rig.Foreign.Id, new PublicExtractObjectRequest(null, null, null, null, null, null, null, null, "t"), CancellationToken.None), 404)).Should().Be("not_found");
        invoker.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_project_restricted_key_reaches_only_its_listed_projects_on_every_asset_route()
    {
        Rig rig = new();
        Project unlisted = new() { Id = Guid.NewGuid(), Name = "Unlisted", OwnerId = rig.UserId, OrganizationId = rig.OrgId, Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        Guid avatarId = Guid.NewGuid();
        rig.Db.Projects.Add(unlisted);
        rig.Db.ProjectAvatars.Add(new ProjectAvatar { Id = avatarId, ProjectId = unlisted.Id, Name = "Car", SubjectKind = AvatarSubjectKind.Object, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = rig.UserId });
        rig.Db.ProjectVoices.Add(new ProjectVoice { Id = Guid.NewGuid(), ProjectId = unlisted.Id, Name = "Hidden", Source = ProjectVoiceSource.Library, RemoteVoiceId = "v", CreatedAt = DateTime.UtcNow });
        await rig.Db.SaveChangesAsync();
        IProjectAccessService restricted = new ProjectAccessService(rig.Db, rig.User, new FakeKeyContext(Guid.NewGuid(), [rig.Project.Id]));
        FakeInvoker invoker = new((_, _) => Json("""{"available":true,"avatars":[]}"""));
        PublicAvatarsController avatars = rig.Wire(new PublicAvatarsController(rig.Db, restricted, invoker));
        PublicVoicesController voices = rig.Wire(new PublicVoicesController(rig.Db, rig.User, restricted, NoLibrary(rig.Db)));
        Mock<ISubjectClipService> clips = new();
        PublicSubjectClipsController subjectClips = rig.Wire(new PublicSubjectClipsController(
            rig.User, restricted, clips.Object, Options.Create(new AvatarOptions { Enabled = true }), new Mock<IMediaEgressCallPermission>().Object));

        (await avatars.List(rig.Project.Id, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        ErrorCode(Body(await avatars.List(unlisted.Id, CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await avatars.Library(unlisted.Id, CancellationToken.None), 404)).Should().Be("not_found");
        PublicAvatarVariantRequest variant = new("Red", "d", null, "i", false, "en", "s", null, "tok");
        ErrorCode(Body(await avatars.CreateVariant(unlisted.Id, avatarId, variant, CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await avatars.CreateVariant(rig.Project.Id, avatarId, variant, CancellationToken.None), 404)).Should().Be("not_found");
        invoker.Calls.Select(c => c.Tool).Should().Equal("ListProjectAvatars");

        PublicVoiceListView own = (await voices.List(rig.Project.Id, CancellationToken.None)).Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicVoiceListView>().Subject;
        own.Items.Should().BeEmpty();
        ErrorCode(Body(await voices.List(unlisted.Id, CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await voices.AddLibrary(unlisted.Id, new PublicAddLibraryVoiceRequest("x", null), CancellationToken.None), 404)).Should().Be("not_found");

        ErrorCode(Body(await subjectClips.Get(unlisted.Id, Guid.NewGuid(), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await subjectClips.Start(unlisted.Id, new PublicSubjectClipRequest(null, "p", null, null, null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        clips.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_object_avatar_without_the_statement_is_refused_with_the_statement_to_confirm()
    {
        Rig rig = new();
        FakeInvoker invoker = new((_, _) => Json("""
            {"error":"Making an object avatar needs the user's object statement.","code":"object_statement_required","requiredStatement":"these files show an object","locale":"en"}
            """));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        JsonElement body = Body(
            await controller.CreateObject(rig.Project.Id, new PublicCreateObjectAvatarRequest("Kettle", [new PublicAvatarFileRef("a.png", null)], null, "en", null), CancellationToken.None), 400);

        ErrorCode(body).Should().Be("object_statement_required");
        body.GetProperty("error").GetProperty("requiredStatement").GetString().Should().Contain("object");
        invoker.Calls.Select(c => c.Tool).Should().Equal("ProposeCreateObjectAvatar");
    }

    [Fact]
    public async Task A_free_object_avatar_runs_the_proposal_and_applies_it_with_its_token()
    {
        Rig rig = new();
        FakeInvoker invoker = new((tool, _) => tool == "ProposeCreateObjectAvatar"
            ? Json("""{"operation":"CreateObjectAvatar","confirmationToken":"tok-1","summary":"Make it","credits":"Free"}""")
            : Json("""{"created":true,"name":"Kettle","kind":"object","pictures":2,"videos":0}"""));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        ActionResult result = await controller.CreateObject(
            rig.Project.Id, new PublicCreateObjectAvatarRequest("Kettle", [new PublicAvatarFileRef("a.png", "Front")], null, "en", "stmt"), CancellationToken.None);

        ObjectResult created = result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        created.Value.Should().BeOfType<PublicAvatarOutcomeView>().Which.Should().Match<PublicAvatarOutcomeView>(v => v.Created && v.Name == "Kettle" && v.Pictures == 2);
        invoker.Calls.Select(c => c.Tool).Should().Equal("ProposeCreateObjectAvatar", "ApplyCreateObjectAvatar");
        invoker.Calls[1].Arguments["confirmationToken"].Should().Be("tok-1");
        invoker.Calls[1].Arguments["statement"].Should().Be("stmt");
    }

    [Fact]
    public async Task A_paid_avatar_action_needs_its_estimate_token_first_and_states_the_price()
    {
        Rig rig = new();
        Guid original = Guid.NewGuid();
        rig.Db.ProjectAvatars.Add(new ProjectAvatar { Id = original, ProjectId = rig.Project.Id, Name = "Car", SubjectKind = AvatarSubjectKind.Object, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = rig.UserId });
        await rig.Db.SaveChangesAsync();
        FakeInvoker invoker = new((tool, _) => tool switch
        {
            "ProposeExtractObjectFromVideo" => Json("""{"operation":"ExtractObjectFromVideo","confirmationToken":"tok-x","summary":"about 0.4 credits","credits":0.4,"name":"Kettle"}"""),
            "ProposeCreateAvatarVariant" => Json("""{"operation":"CreateAvatarVariant","confirmationToken":"tok-v","summary":"Free","credits":"Free"}"""),
            "ApplyExtractObjectFromVideo" => Json("""{"error":"Not enough credits.","code":"INSUFFICIENT_CREDITS","httpStatus":402}"""),
            _ => Json("""{"started":true,"name":"Car Red","original":"Car","label":"Red","state":"queued"}""")
        });
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));
        PublicExtractObjectRequest extract = new("clip.mp4", "the red kettle", "Kettle", null, null, "en", "stmt", true, null);

        ErrorCode(Body(await controller.Extract(rig.Project.Id, extract, CancellationToken.None), 400)).Should().Be(PublicToolControllerBase.EstimateRequiredCode);
        invoker.Calls.Should().BeEmpty("no credit-spending tool runs without the estimate token");

        PublicAvatarEstimateView estimate = (await controller.EstimateExtract(rig.Project.Id, extract, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicAvatarEstimateView>().Subject;
        estimate.Should().Match<PublicAvatarEstimateView>(e => e.ConfirmationToken == "tok-x" && !e.Free && e.Credits == 0.4);
        invoker.Calls.Single().Arguments["allowMediaEgress"].Should().Be(true);

        JsonElement poor = Body(await controller.Extract(rig.Project.Id, extract with { ConfirmationToken = "tok-x" }, CancellationToken.None), 402);
        ErrorCode(poor).Should().Be("INSUFFICIENT_CREDITS");

        PublicAvatarVariantRequest variant = new("Red", "red paint", null, "paint it red", false, "en", "stmt", null, null);
        ErrorCode(Body(await controller.CreateVariant(rig.Project.Id, original, variant, CancellationToken.None), 400)).Should().Be(PublicToolControllerBase.EstimateRequiredCode);
        ErrorCode(Body(await controller.CreateVariant(rig.Project.Id, Guid.NewGuid(), variant with { ConfirmationToken = "tok-v" }, CancellationToken.None), 404)).Should().Be("not_found");

        ObjectResult accepted = (await controller.CreateVariant(rig.Project.Id, original, variant with { ConfirmationToken = "tok-v" }, CancellationToken.None))
            .Should().BeAssignableTo<ObjectResult>().Subject;
        accepted.StatusCode.Should().Be(202);
        invoker.Calls.Last().Arguments["original"].Should().Be("Car");
    }

    [Theory]
    [InlineData("""{"error":"Avatars are not available in this workspace.","code":"AVATARS_NOT_AVAILABLE","httpStatus":404}""", 404, "AVATARS_NOT_AVAILABLE")]
    [InlineData("""{"error":"The plan has no objects.","code":"plan_feature_required","feature":"avatar_objects","httpStatus":402}""", 402, "plan_feature_required")]
    [InlineData("""{"error":"Sending the media was not allowed.","code":"media_egress_not_allowed"}""", 403, "media_egress_not_allowed")]
    [InlineData("""{"error":"stale confirmationToken, re-propose and try again"}""", 409, "confirmation_stale")]
    [InlineData("""{"error":"no avatar called \"x\".","code":"avatar_not_found"}""", 404, "avatar_not_found")]
    [InlineData("""{"ok":false,"error":"unavailable"}""", 503, "unavailable")]
    public async Task Every_tool_refusal_becomes_a_named_code_with_its_status(string answer, int status, string code)
    {
        Rig rig = new();
        FakeInvoker invoker = new((_, _) => Json(answer));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        ErrorCode(Body(await controller.Import(rig.Project.Id, new PublicImportLibraryAvatarRequest("Kettle"), CancellationToken.None), status)).Should().Be(code);
    }

    [Fact]
    public async Task A_person_library_item_is_imported_with_the_consent_it_carries_and_no_consent_is_written()
    {
        Rig rig = new();
        FakeInvoker invoker = new((tool, _) => tool == "ProposeImportLibraryAvatar"
            ? Json("""{"operation":"ImportLibraryAvatar","confirmationToken":"tok-i","summary":"Import","name":"Anna","kind":"person","credits":"Free"}""")
            : Json("""{"imported":true,"name":"Anna","kind":"person","fromLibrary":true}"""));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        ObjectResult created = (await controller.Import(rig.Project.Id, new PublicImportLibraryAvatarRequest("Anna"), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Subject;

        created.StatusCode.Should().Be(201);
        created.Value.Should().BeOfType<PublicAvatarOutcomeView>().Which.Should().Match<PublicAvatarOutcomeView>(v => v.Imported && v.Kind == "person" && v.FromLibrary == true);
        invoker.Calls.Select(c => c.Tool).Should().Equal("ProposeImportLibraryAvatar", "ApplyImportLibraryAvatar");
        (await rig.Db.ProjectAvatars.CountAsync()).Should().Be(0, "the route itself writes no avatar and no consent; the shared tool does the import");
    }

    [Fact]
    public void Persons_are_never_created_or_given_consent_through_a_public_avatar_route()
    {
        string[] verbs = typeof(PublicAvatarsController).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(m => m.Name).ToArray();

        verbs.Should().BeEquivalentTo(
            "List", "Library", "CreateObject", "Import", "EstimateExtract", "Extract", "EstimateVariant", "CreateVariant");
        verbs.Should().NotContain(v => v.Contains("Consent", StringComparison.Ordinal) || v.Contains("Revoke", StringComparison.Ordinal) || v.Contains("Delete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_subject_clip_states_its_price_and_refuses_with_the_apps_named_codes()
    {
        Rig rig = new();
        Mock<ISubjectClipService> clips = new();
        clips.Setup(c => c.EstimateAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubjectClipOutcome<SubjectClipEstimate>.Of(new SubjectClipEstimate(true, 1.5, 2, 10, true, "References", false)));
        clips.Setup(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubjectClipOutcome<SubjectClipStarted>.Refused(new AvatarRefusal(402, "INSUFFICIENT_CREDITS", "Not enough credits.")));
        Mock<IMediaEgressCallPermission> egress = new();
        PublicSubjectClipsController controller = rig.Wire(new PublicSubjectClipsController(
            rig.User, rig.Access, clips.Object, Options.Create(new AvatarOptions { Enabled = true }), egress.Object));
        PublicSubjectClipRequest body = new([new PublicSubjectClipSubject(Guid.NewGuid().ToString("D"))], "walks in", null, 5, null, null, 1, null, null, null);

        PublicSubjectClipEstimateView estimate = (await controller.Estimate(rig.Project.Id, body, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicSubjectClipEstimateView>().Subject;
        estimate.Credits.Should().Be(1.5);

        ErrorCode(Body(await controller.Start(rig.Project.Id, body, CancellationToken.None), 402)).Should().Be("INSUFFICIENT_CREDITS");
        ErrorCode(Body(await controller.Start(rig.Foreign.Id, body, CancellationToken.None), 404)).Should().Be("not_found");
        clips.Verify(c => c.StartAsync(It.IsAny<Project>(), It.Is<SubjectClipActor>(a => a.Initiator == ExecutionInitiator.Api), It.IsAny<SubjectClipRequest>(), false, It.IsAny<CancellationToken>()), Times.Once);
        egress.Verify(e => e.GrantorAsync(It.IsAny<MediaEgressCall>(), It.IsAny<CancellationToken>()), Times.Never, "no media word was said");
    }

    [Fact]
    public async Task A_subject_clip_may_send_media_for_one_call_only_when_the_egress_rule_allows_it()
    {
        Rig rig = new();
        Mock<ISubjectClipService> clips = new();
        clips.Setup(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubjectClipOutcome<SubjectClipStarted>.Of(new SubjectClipStarted(Guid.NewGuid(), "queued", 1)));
        Mock<IMediaEgressCallPermission> egress = new();
        egress.SetupSequence(e => e.GrantorAsync(It.IsAny<MediaEgressCall>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null)
            .ReturnsAsync(MediaEgressPermission.ByApiKey);
        PublicSubjectClipsController controller = rig.Wire(new PublicSubjectClipsController(
            rig.User, rig.Access, clips.Object, Options.Create(new AvatarOptions { Enabled = true }), egress.Object));
        PublicSubjectClipRequest body = new([new PublicSubjectClipSubject(Guid.NewGuid().ToString("D"))], "walks in", null, 5, null, null, 1, null, null, true);

        await controller.Start(rig.Project.Id, body, CancellationToken.None);
        await controller.Start(rig.Project.Id, body, CancellationToken.None);

        clips.Verify(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), false, It.IsAny<CancellationToken>()), Times.Once);
        clips.Verify(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), true, It.IsAny<CancellationToken>()), Times.Once);
        egress.Verify(e => e.GrantorAsync(It.Is<MediaEgressCall>(c => c.Surface == MediaEgressSurface.SubjectClip && c.Via == MediaEgressVia.Request), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static HttpRequest Request(string method, string path)
    {
        DefaultHttpContext http = new();
        http.Request.Method = method;
        http.Request.Path = path;
        return http.Request;
    }

    [Fact]
    public void The_public_routes_are_the_surfaces_own_routes_for_the_media_word()
    {
        string p = Guid.NewGuid().ToString();
        string a = Guid.NewGuid().ToString();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.SubjectClip, Request("POST", $"/api/public/v1/projects/{p}/subject-clips")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.SubjectClip, Request("POST", $"/api/public/v1/projects/{p}/subject-clips/estimate")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.AvatarVariant, Request("POST", $"/api/public/v1/projects/{p}/avatars/{a}/variants")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.AvatarVariant, Request("POST", $"/api/public/v1/projects/{p}/avatars/{a}/variants/estimate")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.AvatarVariant, Request("POST", $"/api/v1/projects/{p}/avatars/{a}/variants/estimate")).Should().BeFalse();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.ObjectExtraction, Request("POST", $"/api/public/v1/projects/{p}/avatars/extract-object")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.ObjectExtraction, Request("POST", $"/api/public/v1/projects/{p}/avatars/extract-object/estimate")).Should().BeTrue();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.ObjectExtraction, Request("POST", $"/api/public/v1/projects/{p}/avatars/import")).Should().BeFalse();
        MediaEgressCallPermission.IsOwnRoute(MediaEgressSurface.WorkflowEdit, Request("POST", $"/api/public/v1/projects/{p}/subject-clips")).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, "/projects/{0}/avatars/extract-object", true)]
    [InlineData(false, "/projects/{0}/avatars/extract-object", false)]
    [InlineData(true, "/projects/{0}/avatars/import", false)]
    public async Task An_api_key_tool_call_may_allow_media_only_with_the_scope_on_the_surfaces_own_route(bool holdsScope, string route, bool granted)
    {
        InferenceApiDbContext db = NewDb();
        Guid keyId = Guid.NewGuid();
        db.ApiKeys.Add(new ApiKey { Id = keyId, Name = "k", Scopes = holdsScope ? [ApiScopes.RunsExecute, ApiScopes.MediaEgress] : [ApiScopes.RunsExecute] });
        await db.SaveChangesAsync();
        Guid projectId = Guid.NewGuid();
        DefaultHttpContext http = new();
        http.Request.Method = "POST";
        http.Request.Path = "/api/public/v1" + string.Format(route, projectId);
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthClaims.ApiKeyId, keyId.ToString())], "ApiKey"));
        MediaEgressCallPermission permission = new(db, new HttpContextAccessor { HttpContext = http });
        AssistantToolContext context = new(Guid.NewGuid(), projectId, Initiator: ExecutionInitiator.Api);

        MediaEgressCall call = MediaEgressCall.FromTool(MediaEgressSurface.ObjectExtraction, context, projectId);
        string? grantor = await permission.GrantorAsync(call, CancellationToken.None);

        call.Via.Should().Be(MediaEgressVia.PublicApi);
        (grantor == MediaEgressPermission.ByApiKey).Should().Be(granted);
    }

    [Fact]
    public async Task An_api_tool_call_with_no_request_or_no_key_is_never_granted_and_mcp_and_chat_keep_their_ways()
    {
        InferenceApiDbContext db = NewDb();
        Guid projectId = Guid.NewGuid();
        AssistantToolContext api = new(Guid.NewGuid(), projectId, Initiator: ExecutionInitiator.Api);
        MediaEgressCall call = MediaEgressCall.FromTool(MediaEgressSurface.SubjectClip, api, projectId);

        (await new MediaEgressCallPermission(db).GrantorAsync(call, CancellationToken.None)).Should().BeNull();

        DefaultHttpContext session = new();
        session.Request.Method = "POST";
        session.Request.Path = $"/api/public/v1/projects/{projectId}/subject-clips";
        session.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Bearer"));
        (await new MediaEgressCallPermission(db, new HttpContextAccessor { HttpContext = session }).GrantorAsync(call, CancellationToken.None))
            .Should().BeNull("only an API key holding the scope counts for a public call");

        MediaEgressCall.FromTool(MediaEgressSurface.SubjectClip, api with { Initiator = ExecutionInitiator.Mcp }, projectId).Via.Should().Be(MediaEgressVia.Mcp);
        MediaEgressCall.FromTool(MediaEgressSurface.SubjectClip, api with { Initiator = ExecutionInitiator.Assistant }, projectId).Via.Should().Be(MediaEgressVia.AssistantChat);
    }

    private static readonly Type[] AssetControllers =
    [
        typeof(PublicVoicesController), typeof(PublicAvatarsController), typeof(PublicSubjectClipsController), typeof(PublicMediaActionsController)
    ];

    private static IEnumerable<MethodInfo> Operations() => AssetControllers
        .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        .Where(m => m.GetCustomAttributes().Any(a => a is Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute));

    [Fact]
    public void Every_asset_operation_carries_an_operation_id_and_the_mapped_ones_use_their_mapping_name()
    {
        List<MethodInfo> operations = [.. Operations()];
        operations.Should().HaveCountGreaterThan(20);
        operations.Should().OnlyContain(m => m.GetCustomAttribute<PublicOperationIdAttribute>() != null && m.GetCustomAttribute<PublicApiExampleAttribute>() != null);

        HashSet<string> ids = [.. operations.Select(m => m.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId)];
        ids.Should().HaveCount(operations.Count, "operation ids are unique");
        string[] tools =
        [
            "ListProjectVoices", "SearchVoiceLibrary", "AddLibraryVoice", "ListProjectAvatars", "ListAvatarLibrary", "CreateObjectAvatar",
            "ExtractObjectFromVideo", "CreateAvatarVariant", "ImportLibraryAvatar", "GenerateSubjectClip", "CleanAudio", "EnhanceVideo",
            "ObjectEffect", "SetMediaOverlay"
        ];
        foreach (string tool in tools)
        {
            PublicApiToolMapping row = PublicApiToolMap.For(tool)!;
            ids.Should().Contain($"{row.Entity}.{row.Operation}", $"{tool} is served and named by its mapping");
            row.Route.Should().NotBeNull();
        }
    }

    [Fact]
    public void The_committed_spec_names_every_asset_operation_by_its_operation_id()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "docs", "public-api", "openapi-v1.json")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull();
        JsonElement doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!, "docs", "public-api", "openapi-v1.json"))).RootElement;
        HashSet<string> specIds = [.. doc.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(op => op.Value.ValueKind == JsonValueKind.Object && op.Value.TryGetProperty("operationId", out _))
            .Select(op => op.Value.GetProperty("operationId").GetString()!)];

        foreach (MethodInfo operation in Operations())
            specIds.Should().Contain(operation.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId);
    }

    [Fact]
    public void The_avatar_tools_never_put_a_status_in_what_an_assistant_or_mcp_caller_reads()
    {
        string root = AppContext.BaseDirectory;
        while (root is not null && !Directory.Exists(Path.Combine(root, "inference", "src")))
            root = Path.GetDirectoryName(root)!;
        string[] files = Directory.GetFiles(Path.Combine(root, "inference", "src", "ReelBolt.Inference.Api", "Agents", "Tools"), "AssistantAvatarTools*.cs");
        files.Where(f => File.ReadAllText(f).Contains("httpStatus", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_avatar_tool_call_answers_the_same_words_for_mcp_and_reports_its_status_only_to_the_public_scope()
    {
        Rig rig = new();
        Mock<IFileStorageService> storage = new();
        AssistantAvatarTools tools = new(
            rig.Db, rig.Access, storage.Object, new ConfigurationBuilder().Build(),
            NullLogger<AssistantAvatarTools>.Instance, currentUser: rig.User);
        Microsoft.Extensions.AI.AIFunction propose = tools
            .GetTools(new AssistantToolContext(rig.UserId, rig.Project.Id, Initiator: ExecutionInitiator.Mcp))
            .Single(t => t.Name == "ProposeCreateObjectAvatar");
        Microsoft.Extensions.AI.AIFunctionArguments arguments = new() { ["name"] = "Kettle", ["files"] = JsonSerializer.SerializeToElement(Array.Empty<object>()) };

        ToolRefusalStatus.Report(418);
        ToolRefusalStatus scope = ToolRefusalStatus.Begin();
        object? raw = await propose.InvokeAsync(arguments);
        string text = raw is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString()! : raw!.ToString()!;

        JsonObject answer = (JsonObject)JsonNode.Parse(text)!;
        answer.Select(p => p.Key).Should().BeSubsetOf(["error", "code"]);
        answer["code"]!.GetValue<string>().Should().Be("AVATARS_NOT_AVAILABLE");
        scope.Status.Should().Be(404, "the real tool reports the status of its own refusal");
    }

    [Fact]
    public async Task A_project_restricted_key_reaches_only_its_listed_projects_on_every_media_action_route()
    {
        Rig rig = new();
        Project unlisted = new() { Id = Guid.NewGuid(), Name = "Unlisted", OwnerId = rig.UserId, OrganizationId = rig.OrgId, Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        EditTimelineEntity foreignTimeline = new() { Id = Guid.NewGuid(), ProjectId = unlisted.Id, Name = "Main" };
        WorkflowDefinition foreignWorkflow = new() { Id = Guid.NewGuid(), Name = "W", ProjectId = unlisted.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        rig.Db.Projects.Add(unlisted);
        rig.Db.EditTimelines.Add(foreignTimeline);
        rig.Db.WorkflowDefinitions.Add(foreignWorkflow);
        await rig.Db.SaveChangesAsync();
        IProjectAccessService restricted = new ProjectAccessService(rig.Db, rig.User, new FakeKeyContext(Guid.NewGuid(), [rig.Project.Id]));
        FakeInvoker invoker = new((_, _) => Json("""{"error":"x"}"""));
        PublicMediaActionsController controller = rig.Wire(new PublicMediaActionsController(rig.Db, restricted, invoker));
        string media = $"file:{Guid.NewGuid()}";

        ErrorCode(Body(await controller.EstimateCleanup(unlisted.Id, media, new PublicAudioCleanupRequest("Hum", null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.Cleanup(unlisted.Id, media, new PublicAudioCleanupRequest("Hum", null, "t"), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.EstimateEnhance(unlisted.Id, media, new PublicVideoEnhanceRequest(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.Enhance(unlisted.Id, media, new PublicVideoEnhanceRequest(null, null, null, null, null, null, null, null, null, null, null, null, null, null, "t"), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.EstimateObjectEffect(unlisted.Id, foreignTimeline.Id, new PublicObjectEffectRequest(null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.CreateObjectEffect(unlisted.Id, foreignTimeline.Id, new PublicObjectEffectRequest(null, null, null, null, null, "t"), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.SetMediaOverlay(unlisted.Id, foreignWorkflow.Id, 1, new PublicMediaOverlayRequest(Guid.NewGuid(), null, null, null, null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.EstimateObjectEffect(rig.Project.Id, foreignTimeline.Id, new PublicObjectEffectRequest(null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        ErrorCode(Body(await controller.SetMediaOverlay(rig.Project.Id, foreignWorkflow.Id, 1, new PublicMediaOverlayRequest(Guid.NewGuid(), null, null, null, null, null, null, null, null, null), CancellationToken.None), 404)).Should().Be("not_found");
        invoker.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_paid_media_action_states_its_price_then_needs_the_token_and_every_refusal_is_named()
    {
        Rig rig = new();
        EditTimelineEntity timeline = new() { Id = Guid.NewGuid(), ProjectId = rig.Project.Id, Name = "Main cut" };
        rig.Db.EditTimelines.Add(timeline);
        await rig.Db.SaveChangesAsync();
        FakeInvoker invoker = new((tool, _) => tool switch
        {
            "ProposeCleanAudio" => Json("""{"operation":"CleanAudio","confirmationToken":"tok","summary":"Free","source":"a.mp4","credits":"Free"}"""),
            "ApplyCleanAudio" => Json("""{"executionId":"e1","target":"Hum","state":"queued","credits":"Free"}"""),
            "ProposeEnhanceVideo" => Json("""{"error":"needs the customer's OK","code":"NEEDS_CUSTOMER_OK"}"""),
            "ProposeObjectEffect" => Json("""{"error":"This project has not yet allowed its video frames to be sent.","code":"OBJECT_CONSENT_REQUIRED"}"""),
            "ApplyObjectEffect" => Json("""{"error":"Not enough credits.","code":"INSUFFICIENT_CREDITS"}"""),
            "ApplySetMediaOverlay" => Json("""{"workflowId":"w","stepOrder":2,"stepLabel":"Compile","mediaFileName":"logo.png","form":"Inset"}"""),
            _ => Json("""{"confirmationToken":"tok2"}""")
        });
        PublicMediaActionsController controller = rig.Wire(new PublicMediaActionsController(rig.Db, rig.Access, invoker));
        string media = $"file:{Guid.NewGuid()}";

        ErrorCode(Body(await controller.Cleanup(rig.Project.Id, media, new PublicAudioCleanupRequest("Hum", null, null), CancellationToken.None), 400)).Should().Be(PublicToolControllerBase.EstimateRequiredCode);
        ErrorCode(Body(await controller.EstimateCleanup(rig.Project.Id, "bogus", new PublicAudioCleanupRequest("Hum", null, null), CancellationToken.None), 400)).Should().Be("invalid_request");
        invoker.Calls.Should().BeEmpty();

        PublicMediaEstimateView estimate = (await controller.EstimateCleanup(rig.Project.Id, media, new PublicAudioCleanupRequest("Hum", null, null), CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PublicMediaEstimateView>().Subject;
        estimate.Should().Match<PublicMediaEstimateView>(e => e.ConfirmationToken == "tok" && e.Free);
        ObjectResult accepted = (await controller.Cleanup(rig.Project.Id, media, new PublicAudioCleanupRequest("Hum", null, "tok"), CancellationToken.None)).Should().BeAssignableTo<ObjectResult>().Subject;
        accepted.StatusCode.Should().Be(202);
        invoker.Calls.Last().Arguments.Should().ContainKey("fileId");

        ErrorCode(Body(await controller.EstimateEnhance(rig.Project.Id, media, new PublicVideoEnhanceRequest("Upscale", "Hosted", 2, null, null, null, null, null, null, null, null, null, null, null, null), CancellationToken.None), 409)).Should().Be("NEEDS_CUSTOMER_OK");
        ErrorCode(Body(await controller.EstimateObjectEffect(rig.Project.Id, timeline.Id, new PublicObjectEffectRequest("plate", "Blur", "a.mp4", null, null, null), CancellationToken.None), 409)).Should().Be("OBJECT_CONSENT_REQUIRED");
        invoker.Calls.Last().Arguments["timelineName"].Should().Be("Main cut");
        ErrorCode(Body(await controller.CreateObjectEffect(rig.Project.Id, timeline.Id, new PublicObjectEffectRequest("plate", "Blur", "a.mp4", null, null, "tok"), CancellationToken.None), 402)).Should().Be("INSUFFICIENT_CREDITS");

        Guid workflowId = Guid.NewGuid();
        rig.Db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, Name = "W", ProjectId = rig.Project.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await rig.Db.SaveChangesAsync();
        (await controller.SetMediaOverlay(rig.Project.Id, workflowId, 2, new PublicMediaOverlayRequest(Guid.NewGuid(), "Inset", null, null, null, null, null, null, null, null), CancellationToken.None))
            .Should().BeOfType<OkObjectResult>();
        invoker.Calls.Select(c => c.Tool).TakeLast(2).Should().Equal("ProposeSetMediaOverlay", "ApplySetMediaOverlay");
    }

    private static T Value<T>(ActionResult result, int status) where T : class
    {
        ObjectResult objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return objectResult.Value.Should().BeOfType<T>().Subject;
    }

    [Fact]
    public async Task The_voice_library_search_returns_the_vendors_page_for_the_project()
    {
        Rig rig = new();
        PublicVoicesController controller = rig.Wire(new PublicVoicesController(rig.Db, rig.User, rig.Access, WithLibrary(rig.Db)));

        PublicVoiceLibraryView view = Value<PublicVoiceLibraryView>(await controller.SearchLibrary(rig.Project.Id, "aria", "en", 1, CancellationToken.None), 200);

        view.Should().Match<PublicVoiceLibraryView>(v => v.Total == 1 && v.Page == 1);
        view.Items.Should().ContainSingle().Which.Should().Match<PublicLibraryVoiceView>(v => v.VoiceId == "fish-aria" && v.Name == "Aria" && v.PreviewAvailable);
        ErrorCode(Body(await controller.SearchLibrary(rig.Project.Id, null, "not a language!!", 1, CancellationToken.None), 400)).Should().Be("invalid_request");
        ErrorCode(Body(await rig.Wire(new PublicVoicesController(rig.Db, rig.User, rig.Access, NoLibrary(rig.Db))).SearchLibrary(rig.Project.Id, null, null, 1, CancellationToken.None), 404))
            .Should().Be(PublicVoicesController.LibraryNotSupportedCode);
    }

    [Fact]
    public async Task The_avatar_library_maps_the_workspace_items_with_whether_the_project_has_them()
    {
        Rig rig = new();
        FakeInvoker invoker = new((_, _) => Json("""
            {"available":true,"items":[{"name":"Brand mug","kind":"object","description":"d","usable":true,"references":{"images":4,"videos":1,"audio":0},"usedInProjects":2,"inThisProject":false,"variants":3}]}
            """));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        PublicAvatarLibraryView view = Value<PublicAvatarLibraryView>(await controller.Library(rig.Project.Id, CancellationToken.None), 200);

        view.Items.Should().ContainSingle().Which.Should().Match<PublicLibraryAvatarView>(
            i => i.Name == "Brand mug" && i.Usable && i.UsedInProjects == 2 && i.InThisProject == false && i.Variants == 3 && i.References!.Images == 4);
        invoker.Calls.Single().Tool.Should().Be("ListAvatarLibrary");
    }

    [Fact]
    public async Task Importing_brings_the_item_in_with_201_answers_200_when_already_there_and_never_reports_an_unprepared_action_as_created()
    {
        Rig rig = new();
        PublicAvatarsController imported = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, new FakeInvoker((tool, _) => tool == "ProposeImportLibraryAvatar"
            ? Json("""{"confirmationToken":"t"}""") : Json("""{"imported":true,"name":"Brand mug","kind":"object","fromLibrary":true}"""))));
        Value<PublicAvatarOutcomeView>(await imported.Import(rig.Project.Id, new PublicImportLibraryAvatarRequest("Brand mug"), CancellationToken.None), 201)
            .Should().Match<PublicAvatarOutcomeView>(v => v.Imported && v.Name == "Brand mug" && v.FromLibrary == true);

        PublicAvatarsController already = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access,
            new FakeInvoker((_, _) => Json("""{"alreadyImported":true,"name":"Brand mug","kind":"object"}"""))));
        Value<PublicAvatarOutcomeView>(await already.Import(rig.Project.Id, new PublicImportLibraryAvatarRequest("Brand mug"), CancellationToken.None), 200)
            .AlreadyImported.Should().BeTrue();

        FakeInvoker silent = new((_, _) => Json("""{"summary":"nothing"}"""));
        PublicAvatarsController unprepared = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, silent));
        ErrorCode(Body(await unprepared.CreateObject(rig.Project.Id, new PublicCreateObjectAvatarRequest("Kettle", [], null, null, null), CancellationToken.None), 409))
            .Should().Be("confirmation_unavailable");
        ErrorCode(Body(await unprepared.Import(rig.Project.Id, new PublicImportLibraryAvatarRequest("Brand mug"), CancellationToken.None), 409))
            .Should().Be("confirmation_unavailable");
        silent.Calls.Select(c => c.Tool).Should().Equal("ProposeCreateObjectAvatar", "ProposeImportLibraryAvatar");
    }

    [Fact]
    public async Task Extracting_an_object_starts_the_background_build_with_202_and_passes_the_media_word_and_statement()
    {
        Rig rig = new();
        FakeInvoker invoker = new((_, _) => Json("""{"started":true,"name":"Kettle","state":"queued"}"""));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        PublicAvatarOutcomeView view = Value<PublicAvatarOutcomeView>(await controller.Extract(
            rig.Project.Id, new PublicExtractObjectRequest("clips/k.mp4", "the red kettle", "Kettle", null, [1.5], "en", "stmt", true, "tok"), CancellationToken.None), 202);

        view.Should().Match<PublicAvatarOutcomeView>(v => v.Started && v.Name == "Kettle" && v.State == "queued");
        (string tool, IReadOnlyDictionary<string, object?> arguments) = invoker.Calls.Single();
        tool.Should().Be("ApplyExtractObjectFromVideo");
        arguments["confirmationToken"].Should().Be("tok");
        arguments["allowMediaEgress"].Should().Be(true);
        arguments["statement"].Should().Be("stmt");
        arguments["video"].Should().Be("clips/k.mp4");
    }

    [Fact]
    public async Task A_variant_estimate_states_the_price_for_the_original_by_name()
    {
        Rig rig = new();
        Guid original = Guid.NewGuid();
        rig.Db.ProjectAvatars.Add(new ProjectAvatar { Id = original, ProjectId = rig.Project.Id, Name = "Car", SubjectKind = AvatarSubjectKind.Object, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = rig.UserId });
        await rig.Db.SaveChangesAsync();
        FakeInvoker invoker = new((_, _) => Json("""{"confirmationToken":"tok-v","summary":"Make Car Red","credits":0.8,"name":"Car Red"}"""));
        PublicAvatarsController controller = rig.Wire(new PublicAvatarsController(rig.Db, rig.Access, invoker));

        PublicAvatarEstimateView view = Value<PublicAvatarEstimateView>(await controller.EstimateVariant(
            rig.Project.Id, original, new PublicAvatarVariantRequest("Red", "red", null, "paint it", false, "en", "s", null, null), CancellationToken.None), 200);

        view.Should().Match<PublicAvatarEstimateView>(v => v.ConfirmationToken == "tok-v" && !v.Free && v.Credits == 0.8 && v.Name == "Car Red");
        (string tool, IReadOnlyDictionary<string, object?> arguments) = invoker.Calls.Single();
        tool.Should().Be("ProposeCreateAvatarVariant");
        arguments["original"].Should().Be("Car");
        arguments["label"].Should().Be("Red");
    }

    [Fact]
    public async Task A_subject_clip_start_answers_202_with_the_run_and_get_reads_its_status()
    {
        Rig rig = new();
        Guid execution = Guid.NewGuid();
        Guid output = Guid.NewGuid();
        Mock<ISubjectClipService> clips = new();
        clips.Setup(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.IsAny<SubjectClipRequest>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubjectClipOutcome<SubjectClipStarted>.Of(new SubjectClipStarted(execution, "queued", 1.5)));
        clips.Setup(c => c.GetAsync(rig.Project.Id, execution, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectClipStatus(execution, "ready", [output], null, null, [new SubjectClipSubjectName("Kettle", "Object")]));
        PublicSubjectClipsController controller = rig.Wire(new PublicSubjectClipsController(
            rig.User, rig.Access, clips.Object, Options.Create(new AvatarOptions { Enabled = true }), new Mock<IMediaEgressCallPermission>().Object));
        Guid avatar = Guid.NewGuid();

        PublicSubjectClipStartedView started = Value<PublicSubjectClipStartedView>(await controller.Start(
            rig.Project.Id, new PublicSubjectClipRequest([new PublicSubjectClipSubject(avatar.ToString("D"))], "steam", null, 5, null, null, 1, null, null, null), CancellationToken.None), 202);
        started.Should().Match<PublicSubjectClipStartedView>(v => v.ExecutionId == execution.ToString("D") && v.State == "queued" && v.Credits == 1.5);
        clips.Verify(c => c.StartAsync(It.IsAny<Project>(), It.IsAny<SubjectClipActor>(), It.Is<SubjectClipRequest>(r => r.SubjectIds!.Single() == avatar && r.Prompt == "steam"), false, It.IsAny<CancellationToken>()), Times.Once);

        PublicSubjectClipStatusView status = Value<PublicSubjectClipStatusView>(await controller.Get(rig.Project.Id, execution, CancellationToken.None), 200);
        status.Should().Match<PublicSubjectClipStatusView>(v => v.State == "ready" && v.OutputFileIds.Single() == output.ToString("D") && v.Subjects.Single().Name == "Kettle");
    }

    [Fact]
    public async Task Enhancing_a_video_states_the_price_then_starts_with_202_and_passes_the_source_and_options()
    {
        Rig rig = new();
        Guid file = Guid.NewGuid();
        FakeInvoker invoker = new((tool, _) => tool == "ProposeEnhanceVideo"
            ? Json("""{"confirmationToken":"tok","summary":"Upscale","source":"clip.mp4","seconds":12,"hosted":true,"credits":1.2}""")
            : Json("""{"executionId":"e1","op":"Upscale","engine":"Hosted","hosted":true,"state":"queued","credits":1.2}"""));
        PublicMediaActionsController controller = rig.Wire(new PublicMediaActionsController(rig.Db, rig.Access, invoker));
        PublicVideoEnhanceRequest request = new("Upscale", "Hosted", 2, null, null, null, null, null, null, null, null, null, null, null, null);

        PublicMediaEstimateView estimate = Value<PublicMediaEstimateView>(await controller.EstimateEnhance(rig.Project.Id, $"file:{file}", request, CancellationToken.None), 200);
        estimate.Should().Match<PublicMediaEstimateView>(e => e.ConfirmationToken == "tok" && !e.Free && e.Credits == 1.2 && e.Hosted == true && e.Seconds == 12 && e.Source == "clip.mp4");

        PublicMediaStartedView started = Value<PublicMediaStartedView>(await controller.Enhance(rig.Project.Id, $"file:{file}", request with { ConfirmationToken = "tok" }, CancellationToken.None), 202);
        started.Should().Match<PublicMediaStartedView>(v => v.ExecutionId == "e1" && v.State == "queued" && v.Hosted == true && v.Credits == 1.2);
        (string tool, IReadOnlyDictionary<string, object?> arguments) = invoker.Calls.Last();
        tool.Should().Be("ApplyEnhanceVideo");
        arguments.Should().Contain(new KeyValuePair<string, object?>("fileId", file)).And.Contain(new KeyValuePair<string, object?>("confirmationToken", "tok"));
        arguments["op"].Should().Be("Upscale");
    }

    [Fact]
    public async Task An_object_effect_states_the_price_then_is_accepted_with_its_queued_status()
    {
        Rig rig = new();
        EditTimelineEntity timeline = new() { Id = Guid.NewGuid(), ProjectId = rig.Project.Id, Name = "Main cut" };
        rig.Db.EditTimelines.Add(timeline);
        await rig.Db.SaveChangesAsync();
        FakeInvoker invoker = new((tool, _) => tool == "ProposeObjectEffect"
            ? Json("""{"confirmationToken":"tok","summary":"Blur the plate","fileName":"street.mp4","estimate":{"credits":0.6,"cached":false,"billingEnabled":true}}""")
            : Json("""{"status":"queued","summary":"Started looking for the plate."}"""));
        PublicMediaActionsController controller = rig.Wire(new PublicMediaActionsController(rig.Db, rig.Access, invoker));
        PublicObjectEffectRequest request = new("the plate", "Blur", "street.mp4", 0.5, false, null);

        PublicMediaEstimateView estimate = Value<PublicMediaEstimateView>(await controller.EstimateObjectEffect(rig.Project.Id, timeline.Id, request, CancellationToken.None), 200);
        estimate.Should().Match<PublicMediaEstimateView>(e => e.ConfirmationToken == "tok" && !e.Free && e.Credits == 0.6 && e.Source == "street.mp4");

        PublicMediaStartedView started = Value<PublicMediaStartedView>(await controller.CreateObjectEffect(rig.Project.Id, timeline.Id, request with { ConfirmationToken = "tok" }, CancellationToken.None), 202);
        started.Status.Should().Be("queued");
        (string tool, IReadOnlyDictionary<string, object?> arguments) = invoker.Calls.Last();
        tool.Should().Be("ApplyObjectEffect");
        arguments["timelineName"].Should().Be("Main cut");
        arguments["objectDescription"].Should().Be("the plate");
        arguments["confirmationToken"].Should().Be("tok");
    }
}
