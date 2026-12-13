using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ChangeSetServeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-cs-" + Guid.NewGuid().ToString("N"));
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;
    private string _projectId = null!;
    private Guid _fileId;

    private string Timelines => $"/api/public/v1/projects/{_projectId}/timelines";

    private LocalStore Local => new(_root);

    private TimelineStore TimelineRows => new(Local);

    private ChangeSetStore Sets => new(Local, TimelineRows);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None);
        _client = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = await ReadAsync(await _client.GetAsync("/api/public/v1/projects"));
        _projectId = projects.GetProperty("data")[0].GetProperty("id").GetString()!;
        var files = await ReadAsync(await _client.GetAsync($"/api/public/v1/projects/{_projectId}/files"));
        _fileId = Guid.Parse(files.GetProperty("data")[0].GetProperty("id").GetString()!);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_staged_set_is_listed_with_the_hosted_changes_shape_and_does_not_touch_the_timeline()
    {
        // Given a timeline with a staged marker
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));

        // When listing the changes
        var response = await _client.GetAsync($"{Timelines}/{timeline}/changes");

        // Then the hosted fields are present and the pending set is named
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("revision").GetInt32().Should().Be(1);
        body.GetProperty("changes").GetArrayLength().Should().Be(0);
        body.GetProperty("diff").GetProperty("fromRevision").GetInt32().Should().Be(1);
        body.GetProperty("unplacedAnchors").GetArrayLength().Should().Be(0);
        body.GetProperty("pending")[0].GetProperty("change").GetString().Should().Be("<untrusted>1 edit op(s)</untrusted>");
        var listed = body.GetProperty("changeSets").EnumerateArray().Single();
        listed.GetProperty("id").GetString().Should().Be(set.ToString());
        listed.GetProperty("status").GetString().Should().Be("pending");
        listed.GetProperty("baseRevision").GetInt32().Should().Be(1);
        listed.GetProperty("opCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Accepting_lands_the_ops_as_the_next_revision_in_one_transaction()
    {
        // Given a staged marker
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));

        // When accepting it at revision 1
        var response = await AcceptAsync(timeline, set, 1);

        // Then the hosted apply answer is returned
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("editTimelineId").GetString().Should().Be(timeline.ToString());
        body.GetProperty("changeSetId").GetString().Should().Be(set.ToString());
        body.GetProperty("revision").GetInt32().Should().Be(2);
        body.GetProperty("applied").GetBoolean().Should().BeTrue();
        body.GetProperty("appliedCount").GetInt32().Should().Be(1);
        body.GetProperty("dropped").GetArrayLength().Should().Be(0);

        // And the document, the ops log and the set agree
        var read = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}"));
        read.GetProperty("revision").GetInt32().Should().Be(2);
        read.GetProperty("document").GetProperty("markers").GetArrayLength().Should().Be(1);
        var log = TimelineRows.Ops(timeline).Single();
        log.Revision.Should().Be(2);
        log.Author.Should().Be("api");
        log.OpsJson.Should().Contain("addMarker");
        var stored = Sets.Find(timeline, set)!;
        stored.Status.Should().Be("accepted");
        stored.DecidedBy.Should().Be("api");
        stored.DecidedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Accepting_without_a_change_set_id_takes_the_open_set()
    {
        // Given a staged set
        var timeline = await CreateAsync();
        await StageAsync(timeline, 1, Marker("Beat"));

        // When accepting with no id
        var response = await PostAsync($"{Timelines}/{timeline}/changes/apply", "{\"baseRevision\":1}");

        // Then it lands
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(response)).GetProperty("revision").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Accepting_a_set_whose_timeline_moved_is_409_and_keeps_it_pending()
    {
        // Given a set staged at revision 1 and a timeline that moved to revision 2
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));
        var other = await StageAs(timeline, "mcp", 1, Marker("Other"));
        (await AcceptAsync(timeline, other, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // When accepting from the old and from the new revision
        var stale = await AcceptAsync(timeline, set, 1);
        var behind = await AcceptAsync(timeline, set, 2);

        // Then the hosted conflicts are answered and nothing changed
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var staleError = (await ReadAsync(stale)).GetProperty("error");
        staleError.GetProperty("code").GetString().Should().Be("STALE_BASE");
        staleError.GetProperty("currentRevision").GetInt32().Should().Be(2);
        staleError.GetProperty("baseRevision").GetInt32().Should().Be(1);
        behind.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertErrorAsync(behind, "CHANGE_SET_STALE");
        Sets.Find(timeline, set)!.Status.Should().Be("pending");
        TimelineRows.Ops(timeline).Should().ContainSingle();
    }

    [Fact]
    public async Task A_decided_set_cannot_be_accepted_again()
    {
        // Given an accepted set
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));
        (await AcceptAsync(timeline, set, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // When accepting it again
        var again = await AcceptAsync(timeline, set, 2);

        // Then it is a 409 that names its state
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = (await ReadAsync(again)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("CHANGE_SET_NOT_PENDING");
        error.GetProperty("state").GetString().Should().Be("accepted");
        TimelineRows.Ops(timeline).Should().ContainSingle();
    }

    [Fact]
    public async Task Rejecting_marks_the_set_and_never_touches_the_timeline()
    {
        // Given a staged set
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));

        // When rejecting it twice and then accepting it
        var first = await ReadAsync(await RejectAsync(timeline, set));
        var second = await ReadAsync(await RejectAsync(timeline, set));
        var accept = await AcceptAsync(timeline, set, 1);

        // Then the hosted decision view is answered, the repeat is already, and accepting is refused
        first.GetProperty("changeSetId").GetString().Should().Be(set.ToString());
        first.GetProperty("state").GetString().Should().Be("rejected");
        first.GetProperty("already").GetBoolean().Should().BeFalse();
        second.GetProperty("already").GetBoolean().Should().BeTrue();
        accept.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(accept)).GetProperty("error").GetProperty("state").GetString().Should().Be("rejected");
        TimelineRows.Find(Guid.Parse(_projectId), timeline)!.Revision.Should().Be(1);
        TimelineRows.Ops(timeline).Should().BeEmpty();
        Sets.Find(timeline, set)!.DecidedBy.Should().Be("api");
    }

    [Fact]
    public async Task Two_accepts_of_the_same_set_commit_once()
    {
        // Given a staged set
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));

        // When two callers accept it at the same time
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => AcceptAsync(timeline, set, 1))));

        // Then exactly one wins, the other is a 409, and one revision and one log row exist
        results.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 409);
        TimelineRows.Find(Guid.Parse(_projectId), timeline)!.Revision.Should().Be(2);
        TimelineRows.Ops(timeline).Should().ContainSingle();
        Sets.Find(timeline, set)!.Status.Should().Be("accepted");
    }

    [Fact]
    public async Task Two_sets_on_one_base_revision_accepted_together_land_once()
    {
        // Given two sets from different authors on revision 1
        var timeline = await CreateAsync();
        var first = await StageAsync(timeline, 1, Marker("A"));
        var second = await StageAs(timeline, "mcp", 1, Marker("B"));

        // When both are accepted at the same time
        var results = await Task.WhenAll(
            Task.Run(() => AcceptAsync(timeline, first, 1)),
            Task.Run(() => AcceptAsync(timeline, second, 1)));

        // Then one lands and the other conflicts and stays pending
        results.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 409);
        TimelineRows.Ops(timeline).Should().ContainSingle();
        new[] { first, second }.Select(id => Sets.Find(timeline, id)!.Status).Order().Should().Equal("accepted", "pending");
    }

    [Fact]
    public async Task Staging_refuses_ops_the_validator_refuses_and_stores_nothing()
    {
        // Given an insert of a clip of a file that does not exist
        var timeline = await CreateAsync();
        var trackId = (await TrackIdAsync(timeline));
        var insert = $"{{\"type\":\"insert\",\"trackId\":\"{trackId}\",\"index\":0,\"item\":{Clip(Guid.NewGuid()).ToJsonString()}}}";

        // When staging it
        var response = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":1,\"ops\":[{insert}]}}");

        // Then it is a 422 VALIDATOR_VIOLATION and no set exists
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        await AssertErrorAsync(response, "VALIDATOR_VIOLATION");
        Sets.Pending(timeline).Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_set_from_the_same_author_waits_for_the_first_to_be_decided()
    {
        // Given a pending set
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("A"));

        // When staging another before and after rejecting the first
        var blocked = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":1,\"ops\":[{Marker("B")}]}}");
        (await RejectAsync(timeline, set)).StatusCode.Should().Be(HttpStatusCode.OK);
        var allowed = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":1,\"ops\":[{Marker("B")}]}}");

        // Then the first is a 400 CHANGE_SET_HAS_OPS and the second stages
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(blocked, "CHANGE_SET_HAS_OPS");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void The_staging_api_refuses_what_does_not_apply_and_names_the_author()
    {
        // Given a timeline and the staging interface the agent tools use
        var timelineId = Guid.NewGuid();
        var created = TimelineRows.Insert(new TimelineRecord(timelineId, Guid.Parse(_projectId), "Cut", JsonSerializer.Serialize(TimelineDocuments.Blank(Guid.Parse(_projectId), timelineId, "Cut"), EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        IChangeSetStore staging = Sets;
        var stale = staging.Stage(created.Id, [MarkerOp("A")], "mcp", "why", expectedRevision: 9);
        var unknown = staging.Stage(Guid.NewGuid(), [MarkerOp("A")], "mcp", null);
        var refused = staging.Stage(created.Id, [new JsonObject { ["type"] = "removeMarker", ["id"] = Guid.NewGuid().ToString() }], "mcp", null);
        var staged = staging.Stage(created.Id, [MarkerOp("A")], "mcp", "because");

        // Then each refusal is named and only the last stages, with its author and rationale
        stale.Failure.Should().Be(ChangeSetFailure.Stale);
        stale.Revision.Should().Be(1);
        unknown.Failure.Should().Be(ChangeSetFailure.NotFound);
        refused.Failure.Should().Be(ChangeSetFailure.OpRefused);
        staged.Ok.Should().BeTrue();
        staged.ChangeSet!.Author.Should().Be("mcp");
        staged.ChangeSet.Rationale.Should().Be("because");
        staged.ChangeSet.BaseRevision.Should().Be(1);
        Sets.Pending(created.Id).Should().ContainSingle();
    }

    [Fact]
    public async Task A_pending_set_expires_and_can_no_longer_be_accepted()
    {
        // Given a set staged at a fixed time
        var clock = new SteppingClock(DateTimeOffset.UtcNow);
        var sets = new ChangeSetStore(Local, TimelineRows, clock);
        var created = await CreateAsync();
        var staged = sets.Stage(created, [MarkerOp("A")], "mcp", null);
        staged.Ok.Should().BeTrue();

        // When the pending window passes
        clock.Advance(ChangeSetStore.PendingFor + TimeSpan.FromMinutes(1));
        var accepted = sets.Accept(created, staged.ChangeSet!.Id, 1, null, "api");

        // Then it is expired, not pending, and the timeline is untouched
        accepted.Failure.Should().Be(ChangeSetFailure.NotPending);
        accepted.State.Should().Be("expired");
        sets.Pending(created).Should().BeEmpty();
        TimelineRows.Ops(created).Should().BeEmpty();
        sets.Stage(created, [MarkerOp("B")], "mcp", null).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task An_accepted_set_can_be_undone_once_with_its_stored_inverse()
    {
        // Given an accepted marker
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));
        (await AcceptAsync(timeline, set, 1)).StatusCode.Should().Be(HttpStatusCode.OK);
        var pending = await StageAsync(timeline, 2, Marker("Later"));

        // When undoing the accepted set, the pending one and the accepted one again
        var undone = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":2,\"undo\":true,\"changeSetId\":\"{set}\"}}");
        var notApplied = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":3,\"undo\":true,\"changeSetId\":\"{pending}\"}}");
        var again = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":3,\"undo\":true,\"changeSetId\":\"{set}\"}}");

        // Then the marker is gone at revision 3 and the others are the hosted refusals
        undone.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(undone)).GetProperty("revision").GetInt32().Should().Be(3);
        (await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}"))).GetProperty("document").GetProperty("markers").GetArrayLength().Should().Be(0);
        notApplied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(notApplied, "CHANGE_SET_NOT_APPLIED");
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertErrorAsync(again, "CHANGE_SET_ALREADY_UNDONE");
        TimelineRows.Ops(timeline).Should().HaveCount(2);
    }

    [Fact]
    public async Task Accept_and_reject_refuse_unusable_requests_with_the_hosted_codes()
    {
        // Given a staged set
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("Beat"));
        var missingBase = await PostAsync($"{Timelines}/{timeline}/changes/apply", $"{{\"changeSetId\":\"{set}\"}}");
        var seen = await PostAsync($"{Timelines}/{timeline}/changes/apply", $"{{\"changeSetId\":\"{set}\",\"baseRevision\":1,\"changeSetSeen\":5}}");
        var unknownSet = await PostAsync($"{Timelines}/{timeline}/changes/apply", $"{{\"changeSetId\":\"{Guid.NewGuid()}\",\"baseRevision\":1}}");
        var badId = await PostAsync($"{Timelines}/{timeline}/changes/reject", "{\"changeSetId\":\"nope\"}");
        var noTimeline = await PostAsync($"{Timelines}/{Guid.NewGuid()}/changes/reject", "{}");
        var noProject = await _client.GetAsync($"/api/public/v1/projects/{Guid.NewGuid()}/timelines/{timeline}/changes");

        // Then each is the hosted status and code
        missingBase.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(missingBase, "BASE_REVISION_REQUIRED");
        seen.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var seenError = (await ReadAsync(seen)).GetProperty("error");
        seenError.GetProperty("code").GetString().Should().Be("CHANGE_SET_SEEN_MISMATCH");
        seenError.GetProperty("stagedActions").GetInt32().Should().Be(1);
        seenError.GetProperty("changeSetSeen").GetInt32().Should().Be(5);
        unknownSet.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(unknownSet, "NOT_FOUND");
        badId.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(badId, "invalid_request");
        noTimeline.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(noTimeline, "NOT_FOUND");
        await AssertErrorAsync(noProject, "not_found");
        Sets.Find(timeline, set)!.Status.Should().Be("pending");
    }

    [Fact]
    public async Task Listing_diffs_the_timeline_from_a_revision_and_logs_the_changes()
    {
        // Given an accepted clip insert
        var timeline = await CreateAsync();
        var trackId = await TrackIdAsync(timeline);
        var insert = $"{{\"type\":\"insert\",\"trackId\":\"{trackId}\",\"index\":0,\"item\":{Clip(_fileId).ToJsonString()}}}";
        var set = await StageAsync(timeline, 1, insert);
        (await AcceptAsync(timeline, set, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // When listing from revision 1 and from a revision that does not exist
        var body = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=1"));
        var invalid = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=9"));

        // Then the clip is added, the change is logged, and the bad revision is named
        var diff = body.GetProperty("diff");
        diff.GetProperty("fromRevision").GetInt32().Should().Be(1);
        diff.GetProperty("toRevision").GetInt32().Should().Be(2);
        diff.GetProperty("added").EnumerateArray().Single().GetProperty("track").GetString().Should().Be("video");
        var change = body.GetProperty("changes").EnumerateArray().Single();
        change.GetProperty("revision").GetInt32().Should().Be(2);
        change.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).Should().Equal("insert");
        invalid.GetProperty("diff").GetProperty("fromRevision").GetInt32().Should().Be(0);
    }

    [Fact]
    public void The_change_sets_table_only_holds_the_four_states()
    {
        // Given a timeline
        var projectId = Guid.Parse(_projectId);
        var created = TimelineRows.Create(projectId, "Cut", "{}", DateTimeOffset.UtcNow);

        // When writing an unknown state
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO change_sets (id, timeline_id, status, ops_json, undo_json, author, base_revision, created_at, expires_at) VALUES ($id, $timeline, 'running', '[]', '[]', 'api', 1, 'a', 'b')";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$timeline", created.Id.ToString());

        // Then the database refuses it
        command.Invoking(c => c.ExecuteNonQuery()).Should().Throw<SqliteException>().WithMessage("*CHECK*");
    }

    [Fact]
    public async Task Change_set_routes_need_the_token()
    {
        // Given a timeline
        var timeline = await CreateAsync();

        // When calling without it
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };
        var list = await anonymous.GetAsync($"{Timelines}/{timeline}/changes");
        var apply = await anonymous.PostAsync($"{Timelines}/{timeline}/changes/apply", new StringContent("{}", Encoding.UTF8, "application/json"));

        // Then both are 401
        list.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        apply.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_set_rejected_between_the_checks_and_the_write_is_not_accepted()
    {
        // Given a set that another caller rejects right after accept has read it as pending
        var created = await CreateAsync();
        var staged = Sets.Stage(created, [MarkerOp("A")], "mcp", null);
        var sets = Hooked(ChangeSetStore.AcceptBeforeWrite, () => Sets.Reject(created, staged.ChangeSet!.Id, "other").Ok.Should().BeTrue());

        // When accepting it
        var accepted = sets.Accept(created, staged.ChangeSet!.Id, 1, null, "api");

        // Then it is refused, stays rejected, and the timeline did not move
        accepted.Failure.Should().Be(ChangeSetFailure.NotAccepted);
        accepted.State.Should().Be("rejected");
        Sets.Find(created, staged.ChangeSet.Id)!.Status.Should().Be("rejected");
        TimelineRows.Ops(created).Should().BeEmpty();
        TimelineRows.FindById(created)!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task A_set_that_expires_between_the_checks_and_the_write_is_not_accepted()
    {
        // Given a set whose expiry passes right after accept has read it as pending
        var created = await CreateAsync();
        var start = DateTimeOffset.UtcNow;
        var clock = new SteppingClock(start);
        var sets = Hooked(ChangeSetStore.AcceptBeforeWrite, () => clock.Advance(ChangeSetStore.PendingFor + TimeSpan.FromMinutes(1)), clock);
        var staged = sets.Stage(created, [MarkerOp("A")], "mcp", null);

        // When accepting it
        var accepted = sets.Accept(created, staged.ChangeSet!.Id, 1, null, "api");

        // Then it is refused and nothing is written
        accepted.Failure.Should().Be(ChangeSetFailure.NotAccepted);
        TimelineRows.Ops(created).Should().BeEmpty();
        TimelineRows.FindById(created)!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Pending_sets_are_listed_newest_first()
    {
        // Given three sets staged by different authors at increasing times
        var created = await CreateAsync();
        var clock = new SteppingClock(DateTimeOffset.UtcNow);
        var sets = new ChangeSetStore(Local, TimelineRows, clock);
        var first = sets.Stage(created, [MarkerOp("A")], "one", null).ChangeSet!.Id;
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = sets.Stage(created, [MarkerOp("B")], "two", null).ChangeSet!.Id;
        clock.Advance(TimeSpan.FromMinutes(1));
        var third = sets.Stage(created, [MarkerOp("C")], "three", null).ChangeSet!.Id;

        // When listing the pending sets
        var listed = sets.Pending(created).Select(s => s.Id);

        // Then the newest comes first
        listed.Should().Equal(third, second, first);
    }

    [Fact]
    public async Task A_due_set_still_marked_pending_is_answered_expired_when_accepted_or_rejected()
    {
        // Given two staged sets whose expiry has passed while their rows still read pending
        var timeline = await CreateAsync();
        var toAccept = await StageAsync(timeline, 1, Marker("A"));
        var toReject = await StageAs(timeline, "mcp", 1, Marker("B"));
        using (var connection = Local.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE change_sets SET expires_at = '2000-01-01T00:00:00.0000000+00:00' WHERE status = 'pending'";
            command.ExecuteNonQuery().Should().Be(2);
        }

        // When accepting one and rejecting the other
        var accepted = await AcceptAsync(timeline, toAccept, 1);
        var rejected = await RejectAsync(timeline, toReject);

        // Then both are 409 CHANGE_SET_NOT_PENDING naming the state expired
        foreach (var response in new[] { accepted, rejected })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var error = (await ReadAsync(response)).GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("CHANGE_SET_NOT_PENDING");
            error.GetProperty("state").GetString().Should().Be("expired");
        }

        TimelineRows.Ops(timeline).Should().BeEmpty();
    }

    [Fact]
    public async Task Deciding_an_already_decided_or_expired_set_changes_nothing()
    {
        // Given an accepted, a rejected and an expired set
        var created = await CreateAsync();
        var accepted = Sets.Stage(created, [MarkerOp("A")], "a", null).ChangeSet!;
        Sets.Accept(created, accepted.Id, 1, null, "api").Ok.Should().BeTrue();
        var rejected = Sets.Stage(created, [MarkerOp("B")], "b", null).ChangeSet!;
        Sets.Reject(created, rejected.Id, "api").Ok.Should().BeTrue();
        var clock = new SteppingClock(DateTimeOffset.UtcNow);
        var aging = new ChangeSetStore(Local, TimelineRows, clock);
        var expired = aging.Stage(created, [MarkerOp("C")], "c", null).ChangeSet!;
        clock.Advance(ChangeSetStore.PendingFor + TimeSpan.FromMinutes(1));

        // When accepting and rejecting each
        var outcomes = new[] { accepted.Id, rejected.Id, expired.Id }
            .SelectMany(id => new[] { aging.Accept(created, id, 2, null, "api"), aging.Reject(created, id, "api") })
            .ToList();

        // Then none is decided, the accepted one can only be rejected as not pending, and a repeat reject of the rejected one is already
        outcomes.Select(o => o.Failure).Should().Equal(
            ChangeSetFailure.NotPending, ChangeSetFailure.NotPending,
            ChangeSetFailure.NotPending, ChangeSetFailure.None,
            ChangeSetFailure.NotPending, ChangeSetFailure.NotPending);
        outcomes[3].Already.Should().BeTrue();
        Sets.Find(created, accepted.Id)!.Status.Should().Be("accepted");
        Sets.Find(created, rejected.Id)!.Status.Should().Be("rejected");
        Sets.Find(created, expired.Id)!.Status.Should().Be("expired");
        TimelineRows.Ops(created).Should().ContainSingle();
    }

    [Fact]
    public async Task A_set_accepted_between_the_checks_and_a_reject_is_not_overwritten()
    {
        // Given a set that another caller accepts right after reject read it as pending
        var created = await CreateAsync();
        var set = Sets.Stage(created, [MarkerOp("A")], "a", null).ChangeSet!;
        var sets = Hooked(ChangeSetStore.RejectBeforeWrite, () => Sets.Accept(created, set.Id, 1, null, "other").Ok.Should().BeTrue());

        // When rejecting it
        var rejected = sets.Reject(created, set.Id, "api");

        // Then the reject is refused as not pending and the accept stands
        rejected.Failure.Should().Be(ChangeSetFailure.NotPending);
        rejected.State.Should().Be("accepted");
        Sets.Find(created, set.Id)!.Status.Should().Be("accepted");
        Sets.Find(created, set.Id)!.DecidedBy.Should().Be("other");
    }

    [Fact]
    public async Task A_set_rejected_between_the_checks_and_a_reject_answers_already()
    {
        // Given a set that another caller rejects right after reject read it as pending
        var created = await CreateAsync();
        var set = Sets.Stage(created, [MarkerOp("A")], "a", null).ChangeSet!;
        var sets = Hooked(ChangeSetStore.RejectBeforeWrite, () => Sets.Reject(created, set.Id, "other").Ok.Should().BeTrue());

        // When rejecting it
        var rejected = sets.Reject(created, set.Id, "api");

        // Then the answer is ok and already, and the first decider is kept
        rejected.Ok.Should().BeTrue();
        rejected.Already.Should().BeTrue();
        rejected.State.Should().Be("rejected");
        Sets.Find(created, set.Id)!.DecidedBy.Should().Be("other");
    }

    [Fact]
    public async Task A_set_that_expires_between_the_checks_and_a_reject_is_not_rejected()
    {
        // Given a set whose expiry passes right after reject read it as pending
        var created = await CreateAsync();
        var clock = new SteppingClock(DateTimeOffset.UtcNow);
        var sets = Hooked(ChangeSetStore.RejectBeforeWrite, () => clock.Advance(ChangeSetStore.PendingFor + TimeSpan.FromMinutes(1)), clock);
        var set = sets.Stage(created, [MarkerOp("A")], "a", null).ChangeSet!;

        // When rejecting it
        var rejected = sets.Reject(created, set.Id, "api");

        // Then it is not pending and was never decided
        rejected.Failure.Should().Be(ChangeSetFailure.NotPending);
        sets.Find(created, set.Id)!.DecidedBy.Should().BeNull();
    }

    [Fact]
    public async Task The_last_fifty_log_rows_are_the_only_ones_read()
    {
        // Given 120 logged revisions
        var created = await CreateAsync();
        var document = TimelineRows.FindById(created)!.DocumentJson;
        for (var revision = 1; revision <= 120; revision++)
        {
            TimelineRows.Commit(created, revision, document, "[]", "api", false, DateTimeOffset.UtcNow).Status.Should().Be(TimelineCommitStatus.Committed);
        }

        // When reading the recent ones
        var recent = TimelineRows.RecentOps(created, ChangeSetStore.MaxListed);

        // Then exactly the last 50 come back, oldest first
        recent.Select(o => o.Revision).Should().Equal(Enumerable.Range(72, 50));
        TimelineRows.RecentOps(created, 1000).Should().HaveCount(120);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("reject")]
    public async Task Change_set_decisions_refuse_a_body_over_the_cap_with_413_and_write_nothing(string route)
    {
        // Given a staged set and bodies over the cap, one with a length and one chunked
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("A"));
        var pad = new string('x', TimelineLimits.MaxRequestBodyBytes + 1000);
        var text = $"{{\"changeSetId\":\"{set}\",\"baseRevision\":1,\"pad\":\"{pad}\"}}";
        var chunked = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Post, $"{Timelines}/{timeline}/changes/{route}") { Content = chunked };
        chunkedRequest.Headers.TransferEncodingChunked = true;

        // When posting them
        var sized = await SendRefusedAsync(() => PostAsync($"{Timelines}/{timeline}/changes/{route}", text));
        var streamed = await SendRefusedAsync(() => _client.SendAsync(chunkedRequest));

        // Then each is a 413 payload_too_large, or the connection was reset after it, and the set is still pending
        foreach (var response in new[] { sized, streamed }.OfType<HttpResponseMessage>())
        {
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            await AssertErrorAsync(response, "payload_too_large");
        }

        Sets.Find(timeline, set)!.Status.Should().Be("pending");
        TimelineRows.Ops(timeline).Should().BeEmpty();
    }

    [Fact]
    public async Task A_malformed_change_set_id_is_a_400_like_hosted()
    {
        // Given a timeline
        var timeline = await CreateAsync();

        // When naming a change set that is not a GUID
        var apply = await PostAsync($"{Timelines}/{timeline}/changes/apply", "{\"changeSetId\":\"nope\",\"baseRevision\":1}");
        var reject = await PostAsync($"{Timelines}/{timeline}/changes/reject", "{\"changeSetId\":\"nope\"}");
        var undo = await PostAsync($"{Timelines}/{timeline}/ops", "{\"baseRevision\":1,\"undo\":true,\"changeSetId\":\"nope\"}");

        // Then each is 400 invalid_request
        foreach (var response in new[] { apply, reject, undo })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await AssertErrorAsync(response, "invalid_request");
        }
    }

    [Fact]
    public async Task A_refused_diff_is_answered_through_the_public_view_like_hosted()
    {
        // Given a timeline at revision 2 whose snapshot of revision 2 does not exist
        var timeline = await CreateAsync();
        var set = await StageAsync(timeline, 1, Marker("A"));
        (await AcceptAsync(timeline, set, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // When asking from revision 0, a revision above the head, and the head itself
        var zero = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=0"));
        var above = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=3"));
        var head = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=2"));

        // Then the refusals carry the view's zero revisions and the head answers an empty diff
        foreach (var refused in new[] { zero, above })
        {
            refused.GetProperty("diff").GetProperty("fromRevision").GetInt32().Should().Be(0);
            refused.GetProperty("diff").GetProperty("toRevision").GetInt32().Should().Be(0);
            refused.GetProperty("diff").TryGetProperty("error", out _).Should().BeFalse();
        }

        head.GetProperty("diff").GetProperty("fromRevision").GetInt32().Should().Be(2);
        head.GetProperty("diff").GetProperty("toRevision").GetInt32().Should().Be(2);
        head.GetProperty("diff").GetProperty("added").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_revision_without_a_snapshot_cannot_be_diffed()
    {
        // Given a timeline at revision 3 with snapshots only at revision 1
        var timeline = await CreateAsync();
        for (var revision = 1; revision <= 2; revision++)
        {
            var set = await StageAsync(timeline, revision, Marker("M" + revision));
            (await AcceptAsync(timeline, set, revision)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // When diffing from revision 2
        var body = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes?sinceRevision=2"));

        // Then the refusal is answered through the public view
        body.GetProperty("diff").GetProperty("fromRevision").GetInt32().Should().Be(0);
        TimelineRows.SnapshotDocument(timeline, 2).Should().BeNull();
    }

    [Fact]
    public async Task Listing_reads_only_the_last_fifty_log_rows()
    {
        // Given a timeline with 55 logged revisions
        var timeline = await CreateAsync();
        var document = TimelineRows.FindById(timeline)!.DocumentJson;
        for (var revision = 1; revision <= 55; revision++)
        {
            TimelineRows.Commit(timeline, revision, document, "[{\"type\":\"t" + revision + "\"}]", "api", false, DateTimeOffset.UtcNow).Status.Should().Be(TimelineCommitStatus.Committed);
        }

        // When listing the changes
        var body = await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}/changes"));

        // Then only the last 50 are listed, oldest first
        var revisions = body.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("revision").GetInt32()).ToList();
        revisions.Should().HaveCount(50);
        revisions.Should().BeInAscendingOrder();
        revisions[^1].Should().Be(56);
        TimelineRows.RecentOps(timeline, 3).Select(o => o.Revision).Should().Equal(54, 55, 56);
    }

    private ChangeSetStore Hooked(string point, Action action, TimeProvider? clock = null)
    {
        var fired = false;
        return new ChangeSetStore(Local, TimelineRows, clock, name =>
        {
            if (name == point && !fired)
            {
                fired = true;
                action();
            }
        });
    }

    private static async Task<HttpResponseMessage?> SendRefusedAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return null;
        }
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private async Task<Guid> CreateAsync()
    {
        var response = await _client.PostAsJsonAsync(Timelines, new { name = "Cut" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return Guid.Parse((await ReadAsync(response)).GetProperty("id").GetString()!);
    }

    private async Task<string> TrackIdAsync(Guid timeline) =>
        (await ReadAsync(await _client.GetAsync($"{Timelines}/{timeline}"))).GetProperty("document").GetProperty("tracks")[0].GetProperty("id").GetString()!;

    private async Task<Guid> StageAsync(Guid timeline, int baseRevision, string op)
    {
        var response = await PostAsync($"{Timelines}/{timeline}/ops", $"{{\"baseRevision\":{baseRevision},\"ops\":[{op}]}}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return Guid.Parse((await ReadAsync(response)).GetProperty("changeSetId").GetString()!);
    }

    private Task<Guid> StageAs(Guid timeline, string author, int baseRevision, string op)
    {
        var outcome = Sets.Stage(timeline, [JsonNode.Parse(op)!.AsObject()], author, null, baseRevision);
        outcome.Ok.Should().BeTrue();
        return Task.FromResult(outcome.ChangeSet!.Id);
    }

    private Task<HttpResponseMessage> AcceptAsync(Guid timeline, Guid set, int baseRevision) =>
        PostAsync($"{Timelines}/{timeline}/changes/apply", $"{{\"changeSetId\":\"{set}\",\"baseRevision\":{baseRevision}}}");

    private Task<HttpResponseMessage> RejectAsync(Guid timeline, Guid set) =>
        PostAsync($"{Timelines}/{timeline}/changes/reject", $"{{\"changeSetId\":\"{set}\"}}");

    private Task<HttpResponseMessage> PostAsync(string url, string body) =>
        _client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

    private static string Marker(string name) => MarkerOp(name).ToJsonString();

    private static JsonObject MarkerOp(string name) => new()
    {
        ["type"] = "addMarker",
        ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 10, ["name"] = name },
    };

    private static JsonObject Clip(Guid fileId) => new()
    {
        ["id"] = Guid.NewGuid().ToString(),
        ["type"] = "mediaClip",
        ["name"] = "Clip",
        ["recordIn"] = 0,
        ["recordOut"] = 30,
        ["assetRef"] = new JsonObject { ["kind"] = "projectFile", ["projectFileId"] = fileId.ToString() },
        ["sourceIn"] = 0,
        ["playbackRate"] = 1,
        ["enabled"] = true,
    };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task AssertErrorAsync(HttpResponseMessage response, string code) =>
        (await ReadAsync(response)).GetProperty("error").GetProperty("code").GetString().Should().Be(code);
}
