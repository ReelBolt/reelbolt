#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Team;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.TeamSteering;

public class TeamMessageReaderTests
{
    private sealed class Factory(DbContextOptions<WorkflowEngineDbContext> options) : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() => new(options);
    }

    private static readonly Guid Org = Guid.NewGuid(), Project = Guid.NewGuid(), Run = Guid.NewGuid();

    private static (TeamMessageReader Reader, DbContextOptions<WorkflowEngineDbContext> Options) Rig()
    {
        DbContextOptions<WorkflowEngineDbContext> options = new DbContextOptionsBuilder<WorkflowEngineDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using WorkflowEngineDbContext db = new(options);
        void Add(long seq, string kind, string text, Guid? org = null, Guid? project = null, Guid? run = null) =>
            db.TeamMessages.Add(new TeamMessage
            {
                Id = Guid.NewGuid(),
                OrganizationId = org ?? Org,
                ProjectId = project ?? Project,
                ExecutionId = run ?? Run,
                Sequence = seq,
                Kind = kind,
                Text = text,
                UserId = Guid.NewGuid()
            });
        Add(1, TeamMessage.DirectionKind, "warmer");
        Add(2, TeamMessage.ControlKind, TeamMessage.PauseControl);
        Add(3, TeamMessage.AnswerKind, "cooler");
        Add(4, TeamMessage.DirectionKind, "another org", org: Guid.NewGuid());
        Add(5, TeamMessage.DirectionKind, "another project", project: Guid.NewGuid());
        Add(1, TeamMessage.DirectionKind, "another run", run: Guid.NewGuid());
        db.SaveChanges();
        return (new TeamMessageReader(new Factory(options)), options);
    }

    [Fact]
    public async Task Messages_are_directions_and_answers_after_a_sequence_and_never_controls()
    {
        var (reader, _) = Rig();
        var all = await reader.ReadMessagesAsync(Org, Project, Run, 0, 50, CancellationToken.None);
        all.Select(m => m.Sequence).Should().Equal(1, 3);
        all.Select(m => m.Kind).Should().OnlyContain(k => k != TeamMessage.ControlKind);
        (await reader.ReadMessagesAsync(Org, Project, Run, 1, 50, CancellationToken.None)).Select(m => m.Text).Should().Equal("cooler");
        (await reader.ReadMessagesAsync(Org, Project, Run, 3, 50, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Controls_have_their_own_method()
    {
        var (reader, _) = Rig();
        var controls = await reader.ReadControlsAsync(Org, Project, Run, 0, 50, CancellationToken.None);
        controls.Should().ContainSingle().Which.Control.Should().Be(TeamMessage.PauseControl);
        (await reader.ReadControlsAsync(Org, Project, Run, 2, 50, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_read_filters_on_organization_project_and_execution()
    {
        var (reader, _) = Rig();
        (await reader.ReadMessagesAsync(Guid.NewGuid(), Project, Run, 0, 50, CancellationToken.None)).Should().BeEmpty();
        (await reader.ReadMessagesAsync(Org, Guid.NewGuid(), Run, 0, 50, CancellationToken.None)).Should().BeEmpty();
        (await reader.ReadMessagesAsync(Org, Project, Guid.NewGuid(), 0, 50, CancellationToken.None)).Should().BeEmpty();
        (await reader.ReadControlsAsync(Guid.NewGuid(), Project, Run, 0, 50, CancellationToken.None)).Should().BeEmpty();
    }
}
