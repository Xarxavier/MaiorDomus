using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Shared;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.GetConversationHistory;

public sealed class GetConversationHistoryHandler(IMaiordomusDb db) : IGetConversationHistoryHandler
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;

    /// <summary>Characters of one message returned; the rest is cut (<c>cut: true</c>).</summary>
    public const int MaxTextLength = 4000;

    /// <summary>Messages created in the same instant as the cursor's that are read past to find it.</summary>
    private const int MaxTies = 20;

    public async Task<GetConversationHistoryResponse> ExecuteAsync(CancellationToken ct, GetConversationHistoryRequest request)
    {
        var cursor = request.Before is null ? null : Cursor.Parse(request.Before) ?? throw new BusinessException(ErrorCodes.ConversationQueryInvalid);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var conversation = await AssistantConversation.FindAsync(db, request.UserId, ct);
        if (conversation is null)
        {
            return new GetConversationHistoryResponse([], null);
        }

        var after = request.IncludeEarlier ? null : conversation.ResetAt;
        var query = ConversationMessages.Said(db, request.UserId, conversation.Id, after);
        if (cursor is not null)
        {
            query = query.Where(m => m.CreatedAt <= cursor.At);
        }

        var rows = await query
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(limit + 1 + (cursor is null ? 0 : MaxTies))
            .ToListAsync(ct);
        if (cursor is not null)
        {
            // The database's own order decides which messages of the cursor's instant were on the previous page.
            var index = rows.FindIndex(m => m.Id == cursor.Id);
            rows = index >= 0 ? rows[(index + 1)..] : [.. rows.SkipWhile(m => m.CreatedAt == cursor.At)];
        }

        var page = rows.Take(limit).ToList();
        var next = rows.Count > limit ? Cursor.Format(page[^1]) : null;
        return new GetConversationHistoryResponse([.. page.Select(ToItem)], next);
    }

    private static ConversationHistoryItem ToItem(ConversationMessage m)
    {
        var fromUser = m.Direction == ConversationMessageDirection.Inbound;
        if (ConversationMessages.IsWithheld(m))
        {
            return new ConversationHistoryItem(m.Id, "assistant", m.CreatedAt, null, false, "email", null);
        }

        var text = InvisibleText.Strip(m.Text);
        var cut = text.Length > MaxTextLength;
        if (cut)
        {
            text = text[..(char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength)];
        }

        return new ConversationHistoryItem(m.Id, fromUser ? "user" : "assistant", m.CreatedAt, text, cut, null,
            fromUser ? m.Status != ConversationMessageStatus.Failed : null);
    }

    /// <summary>Opaque to the model: base64url of the last item's time (UTC ticks) and id.</summary>
    private sealed record Cursor(DateTimeOffset At, Guid Id)
    {
        public static string Format(ConversationMessage last) =>
            Base64Url.EncodeToString(Encoding.ASCII.GetBytes($"{last.CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}:{last.Id:N}"));

        public static Cursor? Parse(string text)
        {
            try
            {
                var parts = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(text)).Split(':');
                return parts.Length == 2
                    && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                    && ticks is > 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks
                    && Guid.TryParseExact(parts[1], "N", out var id)
                    ? new Cursor(new DateTimeOffset(ticks, TimeSpan.Zero), id)
                    : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
