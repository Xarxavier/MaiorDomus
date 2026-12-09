using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Auth.GetMe;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Data.Common;

namespace Maiordomus.Application.Features.Auth.VerifyLoginCode;

public sealed class VerifyLoginCodeHandler(
    IMaiordomusDb db,
    ILoginCodeAttempts attempts,
    IOptions<AuthOptions> authOptions,
    TimeProvider time,
    ILogger<VerifyLoginCodeHandler> logger) : IVerifyLoginCodeHandler
{
    // Postgres unique_violation: a parallel sign-up of the same address won.
    private const string UniqueViolation = "23505";

    // Codes are 6 digits; anything this long is not worth a database round trip.
    private const int MaxSubmittedCodeLength = 16;

    public async Task<VerifyLoginCodeResponse> ExecuteAsync(CancellationToken ct, VerifyLoginCodeRequest request)
    {
        var submitted = request.Code?.Trim() ?? string.Empty;
        if (!EmailAddresses.TryNormalize(request.Email, out var email)
            || submitted.Length is 0 or > MaxSubmittedCodeLength)
        {
            throw Rejected();
        }

        var now = time.GetUtcNow();
        var options = authOptions.Value;

        var candidate = await db.Set<LoginCode>()
            .Where(c => c.Email == email && c.ConsumedAt == null && c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (candidate is null)
        {
            throw Rejected();
        }

        // Every submission, right or wrong, is counted atomically before the comparison. Counting only
        // wrong guesses with a read-modify-save let parallel guesses overwrite each other's count.
        if (!await attempts.TryCountAsync(ct, candidate.Id, options.MaxCodeAttempts))
        {
            throw Rejected();
        }

        if (!TokenHash.FixedTimeEquals(candidate.CodeHash, TokenHash.LoginCode(email, submitted)))
        {
            throw Rejected();
        }

        // Re-read after counting: the count changed the row (and its concurrency token), and another
        // request may have consumed the code since the first read.
        var stored = await db.Set<LoginCode>()
            .AsTracking()
            .SingleOrDefaultAsync(c => c.Id == candidate.Id && c.ConsumedAt == null, ct)
            ?? throw Rejected();

        var user = await db.Set<User>().AsTracking().SingleOrDefaultAsync(u => u.Email == email, ct)
            ?? await CreateUserAsync(email, stored.InvitationId, now, ct);

        if (authOptions.Value.IsBootstrapAdmin(email))
        {
            user.IsAdmin = true;
        }

        user.LastLoginAt = now;
        stored.ConsumedAt = now;

        // The concurrency tokens on the code and the invitation make parallel verifies of the same code,
        // or parallel sign-ups through one invitation, end with exactly one success. A parallel count
        // also changes the token, which can only turn this success into the same rejection.
        await SaveOrRejectAsync(ct);

        var telegramLinked = await db.Set<TelegramLink>().AnyAsync(l => l.UserId == user.Id, ct);
        return new VerifyLoginCodeResponse(GetMeHandler.ToMe(user, telegramLinked));
    }

    /// <summary>
    /// First sign-in. The bootstrap admin needs nothing else; anybody else needs the invitation the code
    /// was issued through to still be open (and, when addressed, addressed to them).
    /// </summary>
    private async Task<User> CreateUserAsync(string email, Guid? invitationId, DateTimeOffset now, CancellationToken ct)
    {
        Invitation? invitation = null;
        if (!authOptions.Value.IsBootstrapAdmin(email))
        {
            invitation = invitationId is null
                ? null
                : await db.Set<Invitation>()
                    .AsTracking()
                    .SingleOrDefaultAsync(i => i.Id == invitationId && i.UsedAt == null && i.ExpiresAt > now, ct);
            if (invitation is null || (invitation.Email is not null && invitation.Email != email))
            {
                throw Rejected();
            }
        }

        var user = new User
        {
            Id = Guid.CreateVersion7(now),
            Email = email,
            CreatedAt = now
        };
        db.Set<User>().Add(user);

        if (invitation is not null)
        {
            invitation.UsedAt = now;
            invitation.UsedByUserId = user.Id;
        }

        return user;
    }

    /// <summary>
    /// A lost race (concurrency token) or a duplicate address (unique index) means somebody else used the
    /// code or the invitation first. Saying so would leak state, so it is the same rejection.
    /// </summary>
    private async Task SaveOrRejectAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Rejected();
        }
        catch (DbUpdateException ex) when (ex.InnerException is DbException { SqlState: UniqueViolation })
        {
            throw Rejected();
        }
        catch (DbUpdateException ex)
        {
            // Not a lost race: a bug or a broken database. The user still gets the same rejection, but it
            // must not vanish silently. No address or code in the log: only the exception type and SQL state,
            // never the exception itself, since its message can carry row values if provider error detail
            // (e.g. Npgsql "Include Error Detail") is ever enabled. Keep that setting disabled.
            logger.LogError(
                "Sign-in save failed unexpectedly ({ExceptionType}, SQL state {SqlState}).",
                (ex.InnerException ?? ex).GetType().Name,
                (ex.InnerException as DbException)?.SqlState);
            throw Rejected();
        }
    }

    private static BusinessException Rejected() => new(ErrorCodes.InvalidCode);
}
