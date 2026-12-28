using System.Security.Claims;
using ExtensiveReading.Core;
using ExtensiveReading.Data;
using Microsoft.AspNetCore.Authorization;

namespace ExtensiveReading.Web.Auth;

/// <summary>Who is looking at the page. Filled in by <see cref="ActiveMemberHandler"/> before any page or action runs.</summary>
public sealed class Viewer
{
    private Member? member;
    public Member Member { get => member ?? throw new InvalidOperationException("The request was not authorized."); set => member = value; }
}

public sealed class ActiveMemberRequirement : IAuthorizationRequirement;

/// <summary>Asked on every request, so someone who leaves the group loses access at once.</summary>
public sealed class ActiveMemberHandler(ClubStore store, Viewer viewer) : AuthorizationHandler<ActiveMemberRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveMemberRequirement requirement)
    {
        if (context.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } id) return;
        if (await store.FindActiveMemberAsync(id) is not { } member) return;
        viewer.Member = member;
        context.Succeed(requirement);
    }
}
