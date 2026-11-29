using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Maiordomus.Application.Tests.Features.McpTools;

/// <summary>An HTTP context accessor carrying an authenticated user, as the MCP endpoint provides it to tools.</summary>
public static class ToolUser
{
    public static IHttpContextAccessor For(Guid userId) => new HttpContextAccessor
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"))
        }
    };
}
