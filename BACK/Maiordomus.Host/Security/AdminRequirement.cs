using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Host.Security;

/// <summary>The caller is an admin.</summary>
public sealed class AdminRequirement : IAuthorizationRequirement;

/// <summary>
/// Reads is_admin from the database on every check rather than from a claim, so removing the flag
/// takes effect at once instead of when a 14-day session cookie expires.
/// </summary>
public sealed class AdminRequirementHandler(IMaiordomusDb db) : AuthorizationHandler<AdminRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        var userId = context.User.GetUserId();
        if (await db.Set<User>().AnyAsync(u => u.Id == userId && u.IsAdmin))
        {
            context.Succeed(requirement);
        }
    }
}
