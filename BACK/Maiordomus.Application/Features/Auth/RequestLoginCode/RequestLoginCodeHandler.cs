using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Features.Auth.RequestLoginCode;

public sealed class RequestLoginCodeHandler(
    IMaiordomusDb db,
    ISecretGenerator secrets,
    IOptions<AuthOptions> authOptions,
    IOptions<AppOptions> appOptions,
    TimeProvider time) : IRequestLoginCodeHandler
{
    private const int MaxIpLength = 64;

    public async Task<RequestLoginCodeResponse> ExecuteAsync(CancellationToken ct, RequestLoginCodeRequest request)
    {
        if (!EmailAddresses.TryNormalize(request.Email, out var email))
        {
            throw new BusinessException(ErrorCodes.InvalidEmail);
        }

        var now = time.GetUtcNow();
        var (allowed, invitationId) = await MayReceiveCodeAsync(email, request.InvitationCode, now, ct);
        if (!allowed)
        {
            return new RequestLoginCodeResponse();
        }

        // Only one live code per address: older ones stop working as soon as a new one is issued.
        var live = await db.Set<LoginCode>()
            .AsTracking()
            .Where(c => c.Email == email && c.ConsumedAt == null)
            .ToListAsync(ct);
        foreach (var old in live)
        {
            old.ConsumedAt = now;
        }

        var minutes = authOptions.Value.CodeMinutes;
        var code = secrets.NewLoginCode();
        db.Set<LoginCode>().Add(new LoginCode
        {
            Id = Guid.CreateVersion7(now),
            Email = email,
            CodeHash = TokenHash.LoginCode(email, code),
            InvitationId = invitationId,
            ExpiresAt = now.AddMinutes(minutes),
            RequestedFromIp = request.Ip is { Length: > MaxIpLength } ip ? ip[..MaxIpLength] : request.Ip,
            CreatedAt = now
        });

        // Queued in the same save as the code: either both exist or neither does.
        var message = LoginCodeEmail.Create(email, code, minutes, appOptions.Value.PublicBaseUrl);
        db.Set<EmailOutboxMessage>().Add(new EmailOutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            ToAddress = message.To,
            Subject = message.Subject,
            TextBody = message.TextBody,
            HtmlBody = message.HtmlBody,
            NextAttemptAt = now,
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);
        return new RequestLoginCodeResponse();
    }

    private async Task<(bool Allowed, Guid? InvitationId)> MayReceiveCodeAsync(
        string email, string? invitationCode, DateTimeOffset now, CancellationToken ct)
    {
        if (authOptions.Value.IsBootstrapAdmin(email) || await db.Set<User>().AnyAsync(u => u.Email == email, ct))
        {
            return (true, null);
        }

        if (!InvitationCodes.TryNormalize(invitationCode, out var code))
        {
            return (false, null);
        }

        var invitation = await db.Set<Invitation>()
            .Where(i => i.Code == code && i.UsedAt == null && i.ExpiresAt > now)
            .Select(i => new { i.Id, i.Email })
            .SingleOrDefaultAsync(ct);

        // An invitation addressed to someone else is as good as no invitation.
        return invitation is not null && (invitation.Email is null || invitation.Email == email)
            ? (true, invitation.Id)
            : (false, null);
    }
}
