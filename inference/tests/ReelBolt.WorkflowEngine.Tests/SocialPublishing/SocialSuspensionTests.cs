using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.SocialPublishing;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.SocialPublishing;

public sealed class SocialSuspensionTests
{
    [Fact]
    public async Task A_suspended_creator_with_many_due_posts_does_not_block_another_creators_post()
    {
        using EngineFixture f = new(o => o.ClaimBatchSize = 2);
        Guid suspended = Guid.NewGuid();
        f.Db.ApplicationUsers.Add(new ApplicationUser { Id = suspended, Email = "s@x.y", SuspendedAt = DateTime.UtcNow });
        f.Db.SaveChanges();
        for (int i = 0; i < 12; i++) f.AddPost(dueIn: TimeSpan.FromMinutes(-60 + i), createdBy: suspended);
        SocialPost healthy = f.AddPost(dueIn: TimeSpan.FromMinutes(-1));

        SocialSweepResult sweep = await f.NewEngine().ClaimDueAsync(CancellationToken.None);

        sweep.Claims.Select(c => c.PostId).Should().Equal(healthy.Id);
    }

    [Fact]
    public async Task A_suspended_organization_is_not_claimed_and_is_claimed_again_after_unsuspend()
    {
        using EngineFixture f = new();
        SocialPost post = f.AddPost();
        Organization org = f.Db.Organizations.Single(o => o.Id == f.OrganizationId);
        org.SuspendedAt = DateTime.UtcNow;
        f.Db.SaveChanges();

        (await f.NewEngine().ClaimDueAsync(CancellationToken.None)).Claims.Should().BeEmpty();
        (await f.ReloadAsync(post.Id)).Status.Should().Be(SocialPostStatus.Scheduled);

        org.SuspendedAt = null;
        f.Db.SaveChanges();
        (await f.NewEngine().ClaimDueAsync(CancellationToken.None)).Claims.Should().ContainSingle();
    }

    [Fact]
    public async Task A_claimed_post_whose_creator_is_suspended_before_publish_is_not_sent()
    {
        using EngineFixture f = new();
        f.Db.ApplicationUsers.Add(new ApplicationUser { Id = f.UserId, Email = "u@x.y" });
        f.Db.SaveChanges();
        SocialPost post = f.AddPost();
        SocialClaim claim = (await f.NewEngine().ClaimDueAsync(CancellationToken.None)).Claims.Single();
        ApplicationUser user = f.Db.ApplicationUsers.Single(u => u.Id == f.UserId);
        user.SuspendedAt = DateTime.UtcNow;
        f.Db.SaveChanges();

        await f.NewEngine().PublishClaimedAsync(claim, CancellationToken.None);

        f.Platform.Requests.Should().BeEmpty();
        (await f.ReloadAsync(post.Id)).Status.Should().NotBe(SocialPostStatus.Published);
    }
}
