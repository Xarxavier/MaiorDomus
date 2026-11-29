using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Features.Invitations.CreateInvitation;

public sealed class CreateInvitationHandler(
    IMaiordomusDb db,
    ISecretGenerator secrets,
    IOptions<AuthOptions> authOptions,
    TimeProvider time) : ICreateInvitationHandler
{
    public const int MaxNoteLength = 500;

    public async Task<CreateInvitationResponse> ExecuteAsync(CancellationToken ct, CreateInvitationRequest request)
    {
        string? email = null;
        if (!string.IsNullOrWhiteSpace(request.Email) && !EmailAddresses.TryNormalize(request.Email, out email))
        {
            throw new BusinessException(ErrorCodes.InvalidEmail);
        }

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > MaxNoteLength })
        {
            throw new BusinessException(ErrorCodes.InvitationNoteTooLong);
        }

        var now = time.GetUtcNow();
        var code = secrets.NewInvitationCode();
        var invitation = new Invitation
        {
            Id = Guid.CreateVersion7(now),
            Code = code,
            Email = email,
            Note = note,
            CreatedByUserId = request.AdminUserId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(authOptions.Value.InvitationDays)
        };
        db.Set<Invitation>().Add(invitation);
        await db.SaveChangesAsync(ct);

        return new CreateInvitationResponse(code, invitation.ExpiresAt);
    }
}
