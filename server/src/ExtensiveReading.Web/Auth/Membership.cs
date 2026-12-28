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
    public bool IsLoaded => member is not null;
    public bool IsOperator { get; set; }
}

public sealed class ActiveMemberRequirement : IAuthorizationRequirement;

public sealed class OperatorRequirement : IAuthorizationRequirement;

/// <summary>Asked on every request, so someone who leaves the group or stops being an operator loses access at once.</summary>
public sealed class ActiveMemberHandler(ClubStore store, Viewer viewer, AppSettings settings) : IAuthorizationHandler
{
    public async Task HandleAsync(AuthorizationHandlerContext context)
    {
        if (context.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } id) return;
        if (!viewer.IsLoaded)
        {
            var (member, isOperator) = (store.FindActiveMemberAsync(id), store.IsOperatorAsync(id));
            await Task.WhenAll(member, isOperator);
            if (await member is not { } found) return;
            viewer.Member = found;
            viewer.IsOperator = await isOperator || settings.OperatorIds.Contains(id);
        }

        foreach (var requirement in context.PendingRequirements.ToList())
        {
            if (requirement is ActiveMemberRequirement || (requirement is OperatorRequirement && viewer.IsOperator)) context.Succeed(requirement);
        }
    }
}
