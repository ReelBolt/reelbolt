using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Migrations;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The DPA bump (Terms + Privacy 2026-11-27, Terms = re-acceptance so the DPA is accepted for real, not
/// merely acknowledged) moves each row only while it holds the previously shipped default.
/// </summary>
public class DpaLegalVersionsMigrationTests
{
    private static string[] Sql(IReadOnlyList<MigrationOperation> ops) =>
        ops.OfType<SqlOperation>().Select(o => o.Sql).ToArray();

    [Theory]
    [InlineData("Terms")]
    [InlineData("Privacy")]
    public void Up_MovesBothDocuments_FromTheLiveDefault_OnlyWhenNotOperatorPublished(string document)
    {
        string sql = Sql(new DpaLegalVersions().UpOperations).Single(s => s.Contains($"document = '{document}'"));

        sql.Should().Contain("SET version = '2026-11-27'");
        sql.Should().Contain("version = '2026-11-17'");
        sql.Should().Contain("updated_by IN ('config', 'migration:AvatarLibraryLegalVersions')");
    }

    [Fact]
    public void Down_RestoresBothVersions_OnlyForRowsThisMigrationMoved()
    {
        string[] down = Sql(new DpaLegalVersions().DownOperations);

        down.Should().HaveCount(2);
        down.Should().OnlyContain(s => s.Contains("updated_by = 'migration:DpaLegalVersions'")
            && s.Contains("version = '2026-11-27'") && s.Contains("SET version = '2026-11-17'"));
    }

    [Fact]
    public void FreshInstalls_StartAtTheSameVersions_AndTermsMoveWithPrivacy()
    {
        LegalDocumentSeeder.DefaultTermsVersion.Should().Be("2026-11-27");
        LegalDocumentSeeder.DefaultPrivacyVersion.Should().Be("2026-11-30");
    }
}
