using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Auth.GetMe;

public sealed class GetMeHandler(IMaiordomusDb db) : IGetMeHandler
{
    public async Task<GetMeResponse?> ExecuteAsync(CancellationToken ct, GetMeRequest request)
    {
        var user = await db.Set<User>().SingleOrDefaultAsync(u => u.Id == request.UserId, ct);
        if (user is null)
        {
            return null;
        }

        var telegramLinked = await db.Set<TelegramLink>().AnyAsync(l => l.UserId == user.Id, ct);
        return ToMe(user, telegramLinked);
    }

    /// <summary>
    /// Shared with the verify step so both answers have the same shape. Verify passes no link state:
    /// the panel reads <c>/api/me</c> right after signing in, which reports the real value.
    /// </summary>
    public static GetMeResponse ToMe(User user, bool telegramLinked = false) =>
        new(user.Id, user.Email, user.DisplayName, user.IsAdmin, telegramLinked, user.CreatedAt);
}
