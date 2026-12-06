#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public class PublicOAuthPostgresTests
{
    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";

    [PostgresFact]
    public async Task A_refresh_racing_a_revoke_never_leaves_a_live_token_pair()
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string dbName = "reelbolt_oauth_lock_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {dbName}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            string connection = PostgresTestEnvironment.ForDatabase(baseConnection, dbName, maxPoolSize: 20);
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseNpgsql(connection).Options;
            Guid userId;
            Guid orgId;
            await using (InferenceApiDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync();
                (ApplicationUser user, Organization org) = await SeedCreatorAsync(setup, OrganizationRole.Owner);
                (userId, orgId) = (user.Id, org.Id);
            }

            for (int round = 0; round < 25; round++)
            {
                string refreshToken = await SignInAsync(options, userId, orgId);

                await using InferenceApiDbContext refreshDb = new(options);
                await using InferenceApiDbContext revokeDb = new(options);
                PublicOAuthService refresher = new(refreshDb, TimeProvider.System);
                PublicOAuthService revoker = new(revokeDb, TimeProvider.System);
                await Task.WhenAll(
                    refresher.RefreshAsync(refreshToken, PublicOAuthTokenCodec.ClientId, null, default),
                    revoker.RevokeAsync(refreshToken, PublicOAuthTokenCodec.ClientId, default));

                await using InferenceApiDbContext check = new(options);
                (await check.PublicOAuthTokens.AsNoTracking().CountAsync(t => t.RevokedAt == null))
                    .Should().Be(0, $"round {round}: the revoke ends the whole family, including a pair minted by a racing refresh");
                await check.Database.ExecuteSqlRawAsync("DELETE FROM public_oauth_tokens");
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using NpgsqlCommand drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string> SignInAsync(DbContextOptions<InferenceApiDbContext> options, Guid userId, Guid orgId)
    {
        await using InferenceApiDbContext db = new(options);
        PublicOAuthService oauth = new(db, TimeProvider.System);
        PublicOAuthAuthorizeValidation validation = oauth.ValidateAuthorize(new PublicOAuthAuthorizeRequest(
            "code", PublicOAuthTokenCodec.ClientId, Redirect, "projects.read", "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256"));
        validation = await oauth.BeginConsentAsync(validation, userId, orgId, default);
        PublicOAuthConsentResult consent = await oauth.DecideConsentAsync(validation.RequestId, userId, true, default);
        string code = Uri.UnescapeDataString(consent.RedirectUri!.Split("code=")[1].Split('&')[0]);
        (PublicOAuthTokenSet? tokens, _) = await oauth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        return tokens!.RefreshToken;
    }
}
