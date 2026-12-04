#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The database backstop for "a team station use is bought at most once" (skipped unless <c>REELBOLT_TEST_PG</c> is set):
/// the partial unique index <c>ux_workflow_step_results_station_use</c> covers live station rows only.
/// </summary>
[Collection("Postgres")]
public class TeamStationUseIndexPostgresTests
{
    private static readonly Guid Exec = Guid.NewGuid();
    private static readonly Guid Step = Guid.NewGuid();

    private static async Task InsertAsync(NpgsqlConnection conn, int? iteration, int? stationUse, bool superseded)
    {
        // Every other NOT NULL column without a default gets a neutral value by type.
        List<(string Name, string Value)> fill = [];
        await using (NpgsqlCommand cols = new(
            "SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'workflow_step_results' AND is_nullable = 'NO' AND column_default IS NULL AND is_identity = 'NO' " +
            "AND column_name NOT IN ('id','workflow_execution_id','workflow_step_id','output','status','executed_at')", conn))
        await using (NpgsqlDataReader r = await cols.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                string value = r.GetString(1) switch
                {
                    "uuid" => "gen_random_uuid()",
                    "boolean" => "false",
                    "integer" or "bigint" or "smallint" or "numeric" or "double precision" => "0",
                    "timestamp with time zone" or "timestamp without time zone" => "now()",
                    "jsonb" or "json" => "'{}'",
                    _ => "''"
                };
                fill.Add(($"\"{r.GetString(0)}\"", value));
            }
        }

        string names = string.Concat(fill.Select(f => ", " + f.Name));
        string exprs = string.Concat(fill.Select(f => ", " + f.Value));

        await using NpgsqlCommand cmd = new(
            "INSERT INTO workflow_step_results (id, workflow_execution_id, workflow_step_id, iteration_number, station_use_index, superseded_at, output, status, executed_at" + names + ") " +
            "VALUES (gen_random_uuid(), @e, @s, @i, @u, @sup, '', 'Completed', now()" + exprs + ")", conn);
        cmd.Parameters.AddWithValue("e", Exec);
        cmd.Parameters.AddWithValue("s", Step);
        cmd.Parameters.AddWithValue("i", (object?)iteration ?? DBNull.Value);
        cmd.Parameters.AddWithValue("u", (object?)stationUse ?? DBNull.Value);
        cmd.Parameters.AddWithValue("sup", superseded ? DateTime.UtcNow : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task One_live_row_per_station_use_superseded_rows_and_loop_rows_are_free()
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string name = "reelbolt_station_use_" + Guid.NewGuid().ToString("N")[..12];
        await using (NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection))
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
            await create.ExecuteNonQueryAsync();
        try
        {
            string connection = PostgresTestEnvironment.ForDatabase(baseConnection, name);
            await using (InferenceApiDbContext api = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options))
                await api.GetService<IMigrator>().MigrateAsync();
            await using (WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options))
                await engine.GetService<IMigrator>().MigrateAsync();

            await using NpgsqlConnection conn = new(connection);
            await conn.OpenAsync();
            await using (NpgsqlCommand role = new("SET session_replication_role = replica", conn))
                await role.ExecuteNonQueryAsync();

            // A superseded station row (a Retry kept it) plus a live one for the same use is fine.
            await InsertAsync(conn, 0, 0, superseded: true);
            await InsertAsync(conn, 0, 0, superseded: false);

            // The second live row for the same use is refused by the database.
            PostgresException ex = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(conn, 0, 0, superseded: false));
            ex.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
            ex.ConstraintName.Should().Be("ux_workflow_step_results_station_use");

            // A different use of the same station is fine.
            await InsertAsync(conn, 1, 1, superseded: false);

            // Loop rows (no station_use_index) repeating the same iteration are unaffected.
            await InsertAsync(conn, 2, null, superseded: false);
            await InsertAsync(conn, 2, null, superseded: false);
        }
        finally
        {
            await using NpgsqlDataSource cleanup = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using NpgsqlCommand drop = cleanup.CreateCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
