using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>
/// The <c>payloadFileId</c> argument: the reader's gates, the decorator's merge rules and digests, and
/// the plain-text body of the file-write pair.
/// </summary>
public sealed class PayloadFileFunctionTests
{
    private const string NotFound = "PAYLOAD_FILE_NOT_FOUND";
    private const string Unavailable = "PAYLOAD_FILE_UNAVAILABLE";
    private const string NotText = "PAYLOAD_FILE_NOT_TEXT";
    private const string TooLarge = "PAYLOAD_FILE_TOO_LARGE";
    private const string InvalidJson = "PAYLOAD_FILE_INVALID_JSON";
    private const string Conflict = "PAYLOAD_KEY_CONFLICT";
    private const string NotAllowed = "PAYLOAD_KEY_NOT_ALLOWED";

    private sealed class Harness : IDisposable
    {
        public readonly InferenceApiDbContext Db;
        public readonly Guid Owner = Guid.NewGuid();
        public readonly Project Project;
        public readonly FakeFileStorage Storage = new();
        public readonly AssistantToolContext Context;

        public Harness()
        {
            Db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Project = SeedProject(Owner, "Payload project");
            Context = new AssistantToolContext(Owner, Project.Id);
        }

        public Project SeedProject(Guid owner, string name)
        {
            Project project = new()
            {
                Id = Guid.NewGuid(),
                Name = name,
                Description = name,
                OwnerId = owner,
                OrganizationId = TestTenancy.OrgOf(owner),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(project);
            Db.SaveChanges();
            return project;
        }

        public AssistantToolProvider Provider(ICurrentUser? user = null)
        {
            ICurrentUser caller = user ?? new FakeCurrentUser(Owner);
            IPayloadFileReader reader = new PayloadFileReader(Db, TestTenancy.Access(Db, caller), Storage);
            return AssistantToolTestFactory.CreateProvider(Db, caller, Storage, payloadFiles: reader);
        }

        public ProjectFile SeedFile(string name, string body, string mime = "application/json", Project? project = null) =>
            SeedBytes(name, Encoding.UTF8.GetBytes(body), mime, project);

        public ProjectFile SeedBytes(string name, byte[] bytes, string mime = "application/json", Project? project = null)
        {
            Guid projectId = (project ?? Project).Id;
            string key = $"projects/{projectId}/userFiles/{Guid.NewGuid()}";
            Storage.Objects[key] = bytes;

            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                OriginalFileName = name,
                OriginalPath = name,
                StorageKey = key,
                StorageBucket = "bucket",
                MimeType = mime,
                SizeBytes = bytes.Length,
                UploadedAt = DateTime.UtcNow,
                Category = "userFiles"
            };
            Db.ProjectFiles.Add(file);
            Db.SaveChanges();
            return file;
        }

        public void Dispose() => Db.Dispose();
    }

    private static string AsText(object? raw) => raw switch
    {
        null => string.Empty,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
        JsonElement element => element.GetRawText(),
        _ => raw.ToString()!
    };

    private static async Task<string> InvokeTextAsync(
        AssistantToolProvider provider,
        AssistantToolContext context,
        string name,
        params (string Key, object? Value)[] args)
    {
        AIFunction tool = provider.GetTools(context).Single(t => t.Name == name);
        AIFunctionArguments arguments = new();
        foreach ((string key, object? value) in args)
            arguments[key] = value;

        return AsText(await tool.InvokeAsync(arguments));
    }

    private static async Task<JsonElement> InvokeAsync(
        AssistantToolProvider provider,
        AssistantToolContext context,
        string name,
        params (string Key, object? Value)[] args) =>
        JsonDocument.Parse(await InvokeTextAsync(provider, context, name, args)).RootElement.Clone();

    private static string? ErrorCode(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object
        && result.TryGetProperty("code", out JsonElement code)
        && code.ValueKind == JsonValueKind.String
            ? code.GetString()
            : null;

    private static JsonElement Prop(JsonElement element, string name) =>
        element.EnumerateObject().First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string Token(JsonElement proposal) => Prop(proposal, "confirmationToken").GetString()!;

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public void PayloadFileId_is_declared_only_on_the_registered_payload_tools()
    {
        using Harness h = new();
        Dictionary<string, AIFunction> wrapped = h.Provider().GetTools(h.Context).ToDictionary(t => t.Name);
        Dictionary<string, AIFunction> plain = AssistantToolTestFactory
            .CreateProvider(h.Db, new FakeCurrentUser(h.Owner), h.Storage)
            .GetTools(h.Context)
            .ToDictionary(t => t.Name);

        PayloadFileTools.Names.Should().OnlyContain(name => plain.ContainsKey(name));

        foreach ((string name, AIFunction tool) in wrapped)
        {
            JsonObject schema = JsonNode.Parse(tool.JsonSchema.GetRawText())!.AsObject();
            JsonObject? properties = schema["properties"] as JsonObject;

            if (PayloadFileTools.Names.Contains(name))
            {
                properties.Should().ContainKey("payloadFileId", $"'{name}' accepts a payload file");
                properties!["payloadFileId"]!["format"]!.GetValue<string>().Should().Be("uuid");

                properties.Remove("payloadFileId");
                JsonNode.DeepEquals(schema, JsonNode.Parse(plain[name].JsonSchema.GetRawText()))
                    .Should().BeTrue($"'{name}' changes only by the added property");
            }
            else
            {
                properties?.ContainsKey("payloadFileId").Should().NotBe(true, $"'{name}' does not take a payload file");
                JsonNode.DeepEquals(schema, JsonNode.Parse(plain[name].JsonSchema.GetRawText()))
                    .Should().BeTrue($"'{name}' is unchanged");
            }
        }
    }

    [Fact]
    public async Task A_payload_resolves_and_ApplyWorkflow_saves_a_workflow_from_a_file()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("workflow.json", """{"name":"Payload cut","steps":[]}""");
        AssistantToolProvider provider = h.Provider();

        JsonElement proposal = await InvokeAsync(provider, h.Context, "ProposeWorkflow",
            ("payloadFileId", file.Id.ToString()));
        proposal.TryGetProperty("error", out _).Should().BeFalse(proposal.ToString());

        JsonElement applied = await InvokeAsync(provider, h.Context, "ApplyWorkflow",
            ("payloadFileId", file.Id.ToString()), ("confirmationToken", Token(proposal)));

        applied.TryGetProperty("error", out JsonElement error).Should().BeFalse(error.ToString());
        h.Db.WorkflowDefinitions.AsNoTracking().Single().Name.Should().Be("Payload cut");
    }

    [Fact]
    public async Task A_payload_id_arriving_as_a_JsonElement_resolves_like_the_same_id_as_text()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("workflow.json", """{"name":"Element id","steps":[]}""");
        AssistantToolProvider provider = h.Provider();

        JsonElement proposal = await InvokeAsync(provider, h.Context, "ProposeWorkflow",
            ("payloadFileId", JsonSerializer.SerializeToElement(file.Id.ToString())));
        proposal.TryGetProperty("error", out JsonElement error).Should().BeFalse(error.ToString());

        JsonElement applied = await InvokeAsync(provider, h.Context, "ApplyWorkflow",
            ("payloadFileId", JsonSerializer.SerializeToElement(file.Id.ToString())),
            ("confirmationToken", JsonSerializer.SerializeToElement(Token(proposal))));

        applied.TryGetProperty("error", out error).Should().BeFalse(error.ToString());
        h.Db.WorkflowDefinitions.AsNoTracking().Single().Name.Should().Be("Element id");
    }

    [Fact]
    public async Task ProposeWorkflow_and_ApplyWorkflow_with_the_same_payload_verify_the_same_token()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("workflow.json", """{"name":"Same token","steps":[]}""");
        AssistantToolProvider provider = h.Provider();

        JsonElement proposal = await InvokeAsync(provider, h.Context, "ProposeWorkflow",
            ("payloadFileId", file.Id.ToString()));
        JsonElement applied = await InvokeAsync(provider, h.Context, "ApplyWorkflow",
            ("payloadFileId", file.Id.ToString()), ("confirmationToken", Token(proposal)));

        applied.TryGetProperty("error", out _).Should().BeFalse("the resolved steps are identical across both calls");
        h.Db.WorkflowDefinitions.AsNoTracking().Single().Name.Should().Be("Same token");
    }

    [Fact]
    public async Task A_payload_from_a_file_resolves_the_same_as_the_same_members_inline()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("workflow.json", """{"steps":[]}""");
        AssistantToolProvider provider = h.Provider();
        JsonElement steps = JsonSerializer.SerializeToElement(Array.Empty<object>());

        JsonElement fromFile = await InvokeAsync(provider, h.Context, "ValidateWorkflow",
            ("payloadFileId", file.Id.ToString()));
        JsonElement inline = await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("steps", steps));

        fromFile.GetProperty("valid").GetBoolean().Should().Be(inline.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task The_result_carries_the_payload_digest_and_the_argument_names_it_supplied()
    {
        using Harness h = new();
        const string body = """{"name":"Digest","steps":[]}""";
        ProjectFile file = h.SeedFile("workflow.json", body);
        AssistantToolProvider provider = h.Provider();

        JsonElement result = await InvokeAsync(provider, h.Context, "ProposeWorkflow",
            ("payloadFileId", file.Id.ToString()));

        JsonElement payload = result.GetProperty("payload");
        payload.GetProperty("fileId").GetString().Should().Be(file.Id.ToString());
        payload.GetProperty("sha256").GetString().Should().Be(Hash(body));
        payload.GetProperty("bytes").GetInt32().Should().Be(Encoding.UTF8.GetByteCount(body));
        payload.GetProperty("arguments").EnumerateArray().Select(a => a.GetString())
            .Should().Equal(["name", "steps"]);
    }

    [Fact]
    public async Task A_member_passed_inline_and_in_the_payload_is_a_conflict()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("workflow.json", """{"name":"Payload","steps":[]}""");

        JsonElement result = await InvokeAsync(h.Provider(), h.Context, "ProposeWorkflow",
            ("payloadFileId", file.Id.ToString()), ("name", "Inline"));

        ErrorCode(result).Should().Be(Conflict);
    }

    [Fact]
    public async Task An_unknown_or_denylisted_member_is_refused()
    {
        using Harness h = new();
        AssistantToolProvider provider = h.Provider();
        ProjectFile unknown = h.SeedFile("unknown.json", """{"bogus":1,"steps":[]}""");
        ProjectFile denied = h.SeedFile("denied.json", """{"confirmationToken":"x","steps":[]}""");

        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", unknown.Id.ToString())))
            .Should().Be(NotAllowed);
        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", denied.Id.ToString())))
            .Should().Be(NotAllowed);
        ErrorCode(await InvokeAsync(provider, h.Context, "ApplyWorkflow",
                ("payloadFileId", denied.Id.ToString()), ("confirmationToken", "inline")))
            .Should().Be(NotAllowed, "the denylist is answered before the inline-conflict rule, on every surface");
    }

    [Fact]
    public async Task A_bad_id_and_a_foreign_file_read_as_not_found()
    {
        using Harness h = new();
        Project theirs = h.SeedProject(Guid.NewGuid(), "Theirs");
        ProjectFile foreign = h.SeedFile("secret.json", """{"steps":[]}""", project: theirs);

        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", "not-a-guid")))
            .Should().Be(NotFound);
        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", Guid.NewGuid().ToString())))
            .Should().Be(NotFound);
        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", foreign.Id.ToString())))
            .Should().Be(NotFound);
    }

    [Fact]
    public async Task A_caller_without_view_on_the_file_project_is_refused_and_the_tool_never_runs()
    {
        using Harness h = new();
        Project theirs = h.SeedProject(Guid.NewGuid(), "Theirs");
        ProjectFile foreign = h.SeedFile("payload.json", """{"name":"Theirs","steps":[]}""", project: theirs);
        AssistantToolProvider provider = h.Provider();

        JsonElement result = await InvokeAsync(provider, h.Context, "ApplyWorkflow",
            ("payloadFileId", foreign.Id.ToString()), ("confirmationToken", "forged"));

        ErrorCode(result).Should().Be(NotFound);
        h.Db.WorkflowDefinitions.AsNoTracking().Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_text_file_a_non_object_and_an_oversized_file_are_refused()
    {
        using Harness h = new();
        AssistantToolProvider provider = h.Provider();
        ProjectFile video = h.SeedFile("clip.mp4", """{"steps":[]}""", "video/mp4");
        ProjectFile array = h.SeedFile("array.json", "[]");
        ProjectFile garbage = h.SeedFile("garbage.json", "not json");
        ProjectFile huge = h.SeedBytes("huge.json", Encoding.UTF8.GetBytes(
            "{\"steps\":[],\"pad\":\"" + new string('x', (1024 * 1024) + 1) + "\"}"));

        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", video.Id.ToString())))
            .Should().Be(NotText);
        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", array.Id.ToString())))
            .Should().Be(InvalidJson);
        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", garbage.Id.ToString())))
            .Should().Be(InvalidJson);
        ErrorCode(await InvokeAsync(provider, h.Context, "ValidateWorkflow", ("payloadFileId", huge.Id.ToString())))
            .Should().Be(TooLarge);
    }

    [Fact]
    public async Task A_quarantined_file_is_unavailable()
    {
        using Harness h = new();
        ProjectFile file = h.SeedFile("quarantined.json", """{"steps":[]}""");
        file.CsamStatus = CsamScanStatus.Quarantined;
        h.Db.SaveChanges();

        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", file.Id.ToString())))
            .Should().Be(Unavailable);
    }

    [Fact]
    public async Task A_moderation_quarantined_or_pre_marker_file_is_unavailable()
    {
        using Harness h = new();
        ProjectFile moderated = h.SeedFile("moderated.json", """{"steps":[]}""");
        moderated.ModerationStatus = FileModerationStatus.Quarantined;
        h.Db.SaveChanges();

        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", moderated.Id.ToString())))
            .Should().Be(Unavailable);

        ProjectFile produced = h.SeedFile("produced.json", """{"steps":[]}""");
        produced.OutputProducedAt = DateTime.UtcNow.AddMinutes(-10);
        h.Db.Projects.Single().ContentQuarantinedAt = DateTime.UtcNow;
        h.Db.SaveChanges();

        ErrorCode(await InvokeAsync(h.Provider(), h.Context, "ValidateWorkflow", ("payloadFileId", produced.Id.ToString())))
            .Should().Be(Unavailable);
    }

    [Fact]
    public async Task ProposeWriteProjectFile_with_content_writes_utf8_bytes_and_its_token_verifies()
    {
        using Harness h = new();
        AssistantToolProvider provider = h.Provider();
        const string body = "# plain text payload";

        JsonElement proposal = await InvokeAsync(provider, h.Context, "ProposeWriteProjectFile",
            ("fileName", "notes.md"), ("mimeType", "text/markdown"), ("content", body));
        JsonElement duplicate = await InvokeAsync(provider, h.Context, "ProposeWriteProjectFile",
            ("fileName", "notes.md"), ("mimeType", "text/markdown"), ("content", body),
            ("contentBase64", Convert.ToBase64String(Encoding.UTF8.GetBytes(body))));

        duplicate.GetProperty("code").GetString().Should().Be("WRITE_CONTENT_REQUIRED");

        JsonElement applied = await InvokeAsync(provider, h.Context, "ApplyWriteProjectFile",
            ("fileName", "notes.md"), ("mimeType", "text/markdown"), ("content", body),
            ("confirmationToken", Token(proposal)));

        applied.TryGetProperty("error", out JsonElement error).Should().BeFalse(error.ToString());
        ProjectFile written = h.Db.ProjectFiles.AsNoTracking().Single(f => f.OriginalFileName == "notes.md");
        h.Storage.Objects[written.StorageKey].Should().Equal(Encoding.UTF8.GetBytes(body));
    }
}
