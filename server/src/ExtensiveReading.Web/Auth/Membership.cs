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

    /// <summary>What the person may do now. False while an operator views the app as a member.</summary>
    public bool IsOperator { get; set; }

    /// <summary>An operator, whichever view they chose.</summary>
    public bool CanSwitchView { get; set; }
}

/// <summary>Lets an operator see and use the app exactly as a member would. The cookie only takes rights away, so it needs no protection.</summary>
public static class MemberView
{
    private const string Name = "view-as-member";

    public static bool IsOn(HttpContext? context) => context?.Request.Cookies.ContainsKey(Name) == true;

    public static void Set(HttpContext context, bool on, CookieBuilder like)
    {
        var options = like.Build(context);
        options.Expires = null;
        if (on) context.Response.Cookies.Append(Name, "1", options);
        else context.Response.Cookies.Delete(Name, options);
    }
}

public sealed class ActiveMemberRequirement : IAuthorizationRequirement;

public sealed class OperatorRequirement : IAuthorizationRequirement;

/// <summary>Asked on every request, so someone who leaves the group or stops being an operator loses access at once.</summary>
public sealed class ActiveMemberHandler(ClubStore store, Viewer viewer, AppSettings settings, IHttpContextAccessor http) : IAuthorizationHandler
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
            viewer.CanSwitchView = await isOperator || settings.OperatorIds.Contains(id);
            viewer.IsOperator = viewer.CanSwitchView && !MemberView.IsOn(http.HttpContext);
        }

        foreach (var requirement in context.PendingRequirements.ToList())
        {
            if (requirement is ActiveMemberRequirement || (requirement is OperatorRequirement && viewer.IsOperator)) context.Succeed(requirement);
        }
    }
}
