using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Shared;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.SearchConversation;

public sealed class SearchConversationHandler(IMaiordomusDb db, IMessageSearch search) : ISearchConversationHandler
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 20;
    public const int PreviewLength = 300;

    /// <summary>Longest query accepted, in characters; checked before it is parsed.</summary>
    public const int MaxQueryLength = 500;

    /// <summary>Longest word accepted: real words are far shorter, and a huge term only costs the database work.</summary>
    public const int MaxTermLength = 64;

    public async Task<SearchConversationResponse> ExecuteAsync(CancellationToken ct, SearchConversationRequest request)
    {
        if (request.Query is null || request.Query.Length > MaxQueryLength)
        {
            throw new BusinessException(ErrorCodes.ConversationQueryInvalid);
        }

        var terms = SearchTerms.Parse(request.Query);
        if (terms.Count == 0 || terms.Any(t => t.Length > MaxTermLength))
        {
            throw new BusinessException(ErrorCodes.ConversationQueryInvalid);
        }

        var conversation = await AssistantConversation.FindAsync(db, request.UserId, ct);
        if (conversation is null)
        {
            return new SearchConversationResponse([]);
        }

        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var after = request.IncludeEarlier ? null : conversation.ResetAt;
        var ids = await search.SearchAsync(ct, new MessageSearchQuery(request.UserId, conversation.Id, terms, after, limit));
        if (ids.Count == 0)
        {
            return new SearchConversationResponse([]);
        }

        // The port promises the owner and taint filters; applying them again here keeps a faulty adapter from leaking rows.
        var rows = await ConversationMessages.Said(db, request.UserId, conversation.Id, after)
            .Where(m => ids.Contains(m.Id) && !m.Tainted)
            .ToDictionaryAsync(m => m.Id, ct);
        foreach (var withheld in rows.Values.Where(ConversationMessages.IsWithheld).ToList())
        {
            rows.Remove(withheld.Id);
        }

        return new SearchConversationResponse([.. ids
            .Where(rows.ContainsKey)
            .Take(limit)
            .Select(id => rows[id])
            .Select(m => new ConversationSearchItem(
                m.Id,
                m.Direction == ConversationMessageDirection.Inbound ? "user" : "assistant",
                m.CreatedAt,
                Preview(m.Text)))]);
    }

    private static string Preview(string text)
    {
        var visible = InvisibleText.Strip(text).ReplaceLineEndings(" ").Trim();
        if (visible.Length <= PreviewLength)
        {
            return visible;
        }

        // One character is left for the ellipsis, and a character is never split.
        var end = PreviewLength - 1;
        end = char.IsHighSurrogate(visible[end - 1]) ? end - 1 : end;
        return visible[..end] + "…";
    }
}
