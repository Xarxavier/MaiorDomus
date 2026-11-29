using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Features.Tokens.CreateToken;

public sealed class CreateTokenHandler(IMaiordomusDb db, ISecretGenerator secrets, TimeProvider time) : ICreateTokenHandler
{
    public const int MaxNameLength = 100;

    public async Task<CreateTokenResponse> ExecuteAsync(CancellationToken ct, CreateTokenRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new BusinessException(ErrorCodes.TokenNameRequired);
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException(ErrorCodes.TokenNameTooLong);
        }

        var now = time.GetUtcNow();
        var token = secrets.NewAccessToken();
        var row = new PersonalAccessToken
        {
            Id = Guid.CreateVersion7(now),
            UserId = request.UserId,
            Name = name,
            TokenHash = TokenHash.Sha256(token),
            CreatedAt = now
        };
        db.Set<PersonalAccessToken>().Add(row);
        await db.SaveChangesAsync(ct);

        return new CreateTokenResponse(row.Id, row.Name, token, row.CreatedAt);
    }
}
