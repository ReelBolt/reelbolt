using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicOAuthSecurityTests
{
    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private const string Verification = "https://reelbolt.example/api/public/v1/oauth/device";

    private sealed class Rig(InferenceApiDbContext db, PublicOAuthService oauth, ApplicationUser user, Organization org)
    {
        public InferenceApiDbContext Db { get; } = db;
        public PublicOAuthService OAuth { get; } = oauth;
        public ApplicationUser User { get; } = user;
        public Organization Org { get; } = org;
    }

    private static async Task<Rig> NewRigAsync(OrganizationRole role = OrganizationRole.Owner)
    {
        InferenceApiDbContext db = NewDb();
        (ApplicationUser user, Organization org) = await SeedCreatorAsync(db, role);
        return new Rig(db, new PublicOAuthService(db, TimeProvider.System), user, org);
    }

    private static PublicOAuthAuthorizeValidation Authorize(Rig rig, string scope) => rig.OAuth.ValidateAuthorize(
        new PublicOAuthAuthorizeRequest("code", PublicOAuthTokenCodec.ClientId, Redirect, scope, "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256"));

    private static async Task<(string Code, PublicOAuthConsentResult Consent)> ConsentAsync(Rig rig, string scope)
    {
        PublicOAuthAuthorizeValidation validation = await rig.OAuth.BeginConsentAsync(Authorize(rig, scope), rig.User.Id, rig.Org.Id, default);
        PublicOAuthConsentResult consent = await rig.OAuth.DecideConsentAsync(validation.RequestId, rig.User.Id, true, default);
        string code = consent.RedirectUri!.Contains("code=")
            ? Uri.UnescapeDataString(consent.RedirectUri.Split("code=")[1].Split('&')[0])
            : "";
        return (code, consent);
    }

    [Fact]
    public async Task Media_egress_is_not_a_grantable_oauth_scope_at_authorize_device_and_refresh()
    {
        Rig rig = await NewRigAsync();

        PublicOAuthAuthorizeValidation validation = Authorize(rig, "projects.read media.egress");
        validation.IsValid.Should().BeFalse();
        validation.Error!.Code.Should().Be("invalid_scope");

        (_, PublicOAuthError? deviceError) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read media.egress", Verification, default);
        deviceError!.Code.Should().Be("invalid_scope");

        (string code, _) = await ConsentAsync(rig, "projects.read");
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        (_, PublicOAuthError? refreshError) = await rig.OAuth.RefreshAsync(
            tokens!.RefreshToken, PublicOAuthTokenCodec.ClientId, "projects.read media.egress", default);
        refreshError!.Code.Should().Be("invalid_scope");
    }

    [Fact]
    public async Task A_second_device_decision_on_one_code_fails()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", Verification, default);

        (await rig.OAuth.DecideDeviceAsync(device!.UserCode, rig.User.Id, rig.Org.Id, true, default)).Should().BeTrue();
        (await rig.OAuth.DecideDeviceAsync(device.UserCode, rig.User.Id, rig.Org.Id, false, default)).Should().BeFalse();
        rig.Db.PublicOAuthDeviceCodes.Single().Status.Should().Be("approved");
    }

    [Theory]
    [InlineData(OrganizationRole.Member, false)]
    [InlineData(OrganizationRole.Admin, true)]
    [InlineData(OrganizationRole.Owner, true)]
    public async Task Webhook_administration_is_granted_at_consent_only_to_an_owner_or_admin(OrganizationRole role, bool granted)
    {
        Rig rig = await NewRigAsync(role);

        (_, PublicOAuthConsentResult consent) = await ConsentAsync(rig, "projects.read webhooks.manage");

        consent.RedirectUri!.Contains("code=").Should().Be(granted);
        if (!granted) consent.RedirectUri.Should().Contain("error=access_denied");
    }

    [Fact]
    public async Task Webhook_administration_is_not_granted_to_a_member_by_device_approval()
    {
        Rig rig = await NewRigAsync(OrganizationRole.Member);
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read webhooks.manage", Verification, default);

        (await rig.OAuth.DecideDeviceAsync(device!.UserCode, rig.User.Id, rig.Org.Id, true, default)).Should().BeFalse();
        rig.Db.PublicOAuthDeviceCodes.Single().Status.Should().Be("pending");
    }

    [Fact]
    public async Task A_reused_authorization_code_revokes_the_tokens_it_issued()
    {
        Rig rig = await NewRigAsync();
        (string code, _) = await ConsentAsync(rig, "projects.read");
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        tokens.Should().NotBeNull();

        (PublicOAuthTokenSet? second, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);

        second.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
        rig.Db.PublicOAuthTokens.AsNoTracking().All(t => t.RevokedAt != null).Should().BeTrue();
        (await rig.OAuth.RefreshAsync(tokens!.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default)).Error!.Code
            .Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_refresh_after_the_user_left_the_organization_revokes_the_family_for_good()
    {
        Rig rig = await NewRigAsync();
        (string code, _) = await ConsentAsync(rig, "projects.read");
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        OrganizationMembership membership = rig.Db.OrganizationMemberships.Single(m => m.UserId == rig.User.Id && m.OrganizationId == rig.Org.Id);
        rig.Db.OrganizationMemberships.Remove(membership);
        await rig.Db.SaveChangesAsync();

        (await rig.OAuth.RefreshAsync(tokens!.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default)).Tokens.Should().BeNull();
        rig.Db.PublicOAuthTokens.AsNoTracking().All(t => t.RevokedAt != null).Should().BeTrue();

        rig.Db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = rig.Org.Id, UserId = rig.User.Id, Role = OrganizationRole.Owner });
        await rig.Db.SaveChangesAsync();
        (await rig.OAuth.RefreshAsync(tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default)).Tokens
            .Should().BeNull("re-adding the user must not revive the grant");
    }
}
