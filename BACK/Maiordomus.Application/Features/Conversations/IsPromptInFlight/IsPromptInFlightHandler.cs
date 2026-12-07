using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.IsPromptInFlight;

public sealed class IsPromptInFlightHandler(IMaiordomusDb db) : IIsPromptInFlightHandler
{
    public async Task<IsPromptInFlightResponse> ExecuteAsync(CancellationToken ct, IsPromptInFlightRequest request) =>
        new(await db.Set<ConversationMessage>().AnyAsync(m => m.Id == request.PromptId
            && m.UserId == request.UserId
            && m.Direction == ConversationMessageDirection.Inbound
            && m.Status == ConversationMessageStatus.Delivered, ct));
}
