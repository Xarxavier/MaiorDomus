using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Auth.GetMe;

public sealed class GetMeHandler(IMaiordomusDb db) : IGetMeHandler
{
    public async Task<GetMeResponse?> ExecuteAsync(CancellationToken ct, GetMeRequest request)
    {
        var user = await db.Set<User>().SingleOrDefaultAsync(u => u.Id == request.UserId, ct);
        return user is null ? null : ToMe(user);
    }

    /// <summary>
    /// Shared with the verify step so both answers have the same shape. TelegramLinked stays false until
    /// the Telegram feature stores chat links; the field ships now so the contract does not change later.
    /// </summary>
    public static GetMeResponse ToMe(User user) =>
        new(user.Id, user.Email, user.DisplayName, user.IsAdmin, TelegramLinked: false, user.CreatedAt);
}
