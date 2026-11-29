using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Invitations.ListInvitations;

public sealed class ListInvitationsHandler(IMaiordomusDb db) : IListInvitationsHandler
{
    public async Task<ListInvitationsResponse> ExecuteAsync(CancellationToken ct, ListInvitationsRequest request)
    {
        var items = await db.Set<Invitation>()
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new InvitationItem(i.Code, i.Email, i.Note, i.CreatedAt, i.ExpiresAt, i.UsedAt))
            .ToListAsync(ct);

        return new ListInvitationsResponse(items);
    }
}
