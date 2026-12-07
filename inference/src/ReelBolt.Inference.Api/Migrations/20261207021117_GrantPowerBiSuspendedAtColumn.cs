using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <summary>
    /// Grants the <c>powerbi_ro</c> role <c>SELECT</c> on <c>application_users.suspended_at</c>, a column
    /// listed in the registry but added after the grant migrations ran. Grant only, guarded on the role
    /// existing. <c>signup_invites</c> stays excluded (invite codes are credentials), so nothing is
    /// granted on it. <c>organizations</c> already carries a table-wide grant that covers its new column.
    /// </summary>
    /// <inheritdoc />
    public partial class GrantPowerBiSuspendedAtColumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                @"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='powerbi_ro') THEN GRANT SELECT (suspended_at) ON application_users TO powerbi_ro; END IF; END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
