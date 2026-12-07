using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing.ReviewLinks;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.ReviewLinks;

public sealed class ReviewLinkSuspensionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_of_a_suspended_organization_or_creator_does_not_resolve_and_resolves_again_after_unsuspend(bool suspendUser)
    {
        using ReviewWorld w = new();
        (_, string token) = await w.CreateLinkAsync();
        async Task<int> Status() => (await w.Public().Controller.Get(token, CancellationToken.None) as Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)?.StatusCode ?? 200;
        (await Status()).Should().Be(200);

        InferenceApiDbContext admin = w.NewDb(new TestTenancy.MutableTenant());
        SetSuspended(admin, w, suspendUser, DateTime.UtcNow);
        (await Status()).Should().Be(404);

        SetSuspended(admin, w, suspendUser, null);
        (await Status()).Should().Be(200);
    }

    private static void SetSuspended(InferenceApiDbContext db, ReviewWorld w, bool user, DateTime? at)
    {
        if (user) db.ApplicationUsers.IgnoreQueryFilters().Single(u => u.Id == w.UserId).SuspendedAt = at;
        else db.Organizations.IgnoreQueryFilters().Single(o => o.Id == w.OrgId).SuspendedAt = at;
        db.SaveChanges();
    }
}
