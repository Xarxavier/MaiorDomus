using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Vault.GetVault;
using Maiordomus.Application.Features.Vault.SaveVault;
using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Maiordomus.Host.Endpoints.Agent;

/// <summary>
/// <c>/api/agent/vault</c>: the user's client-side encrypted vault, shared by all their machines.
/// <c>GET</c> answers <c>{ "revision": int, "blob": string }</c> or 404 (<c>msnVaultNotFound</c>) when there is none;
/// <c>PUT { "expectedRevision": int, "blob": string }</c> answers <c>{ "revision": int }</c>, or 409
/// (<c>msnVaultRevisionConflict</c>) when another machine wrote first. The blob is opaque here: the server cannot
/// decrypt it and never inspects it beyond its size.
/// </summary>
public static class AgentVaultEndpoint
{
    public const string WriteRatePolicy = "agent-vault-writes-per-user";

    /// <summary>Plenty for adding and removing accounts by hand from several machines; a runaway client cannot hammer the table.</summary>
    public const int WritesPerHour = 60;

    /// <summary>
    /// The request body is read up to this size and refused beyond it (413) before any parsing: the 64 KB blob cap is
    /// checked after deserialization, so without this bound a client could make the server buffer Kestrel's 30 MB default.
    /// </summary>
    public const int MaxRequestBytes = 128 * 1024;

    /// <summary>Personal access token only, like the agent socket: it is the agent asking, not a browser.</summary>
    private static readonly AuthorizeAttribute TokenOnly = new() { AuthenticationSchemes = AuthSchemes.Token };

    public sealed record Body(int ExpectedRevision, string? Blob);

    public static IServiceCollection AddAgentVaultRateLimit(this IServiceCollection services) =>
        // Partitioned by user, like notify: all of a user's machines share the budget.
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(WriteRatePolicy, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = WritesPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })));

    public static RouteGroupBuilder MapAgentVault(this RouteGroupBuilder api)
    {
        api.MapGet("/agent/vault", async (ClaimsPrincipal user, IGetVaultHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ExecuteAsync(ct, new GetVaultRequest(user.GetUserId()))))
            .RequireAuthorization(TokenOnly);
        api.MapPut("/agent/vault", async Task<IResult> (HttpContext context, ClaimsPrincipal user, ISaveVaultHandler handler, IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, CancellationToken ct) =>
            {
                if (await ReadBoundedAsync(context, ct) is not { } bytes)
                {
                    return TypedResults.Json(ErrorResponse.Business(ErrorCodes.VaultBlobTooLarge), statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                Body body;
                try
                {
                    body = JsonSerializer.Deserialize<Body>(bytes, json.Value.SerializerOptions) ?? throw new JsonException();
                }
                catch (JsonException)
                {
                    throw new BusinessException(ErrorCodes.BadRequest);
                }

                return TypedResults.Ok(await handler.ExecuteAsync(ct, new SaveVaultRequest(user.GetUserId(), body.ExpectedRevision, body.Blob)));
            })
            .RequireAuthorization(TokenOnly)
            .RequireRateLimiting(WriteRatePolicy);
        return api;
    }

    /// <summary>The body, or null when it is larger than <see cref="MaxRequestBytes"/> (declared or actually sent).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContext context, CancellationToken ct)
    {
        if (context.Request.ContentLength > MaxRequestBytes)
        {
            return null;
        }

        // Let the server itself stop a chunked body early where it supports it (Kestrel).
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxRequestBytes;
        }

        var buffer = new byte[MaxRequestBytes + 1];
        var total = 0;
        try
        {
            int read;
            while (total < buffer.Length && (read = await context.Request.Body.ReadAsync(buffer.AsMemory(total), ct)) > 0)
            {
                total += read;
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }

        return total > MaxRequestBytes ? null : buffer[..total];
    }
}
