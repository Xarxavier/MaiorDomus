using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Notes.SaveNote;

public sealed class SaveNoteHandler(IMaiordomusDb db, TimeProvider time) : ISaveNoteHandler
{
    public const int MaxTitleLength = 200;

    /// <summary>Same cap as memory observations: enough for long lists, small enough for a chat reply.</summary>
    public const int MaxContentLength = 50_000;

    public async Task<SaveNoteResponse> ExecuteAsync(CancellationToken ct, SaveNoteRequest request)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            throw new BusinessException(ErrorCodes.NoteTitleRequired);
        }

        if (title.Length > MaxTitleLength)
        {
            throw new BusinessException(ErrorCodes.NoteTitleTooLong);
        }

        var content = request.Content?.Trim();
        if (string.IsNullOrEmpty(content))
        {
            throw new BusinessException(ErrorCodes.NoteContentRequired);
        }

        if (content.Length > MaxContentLength)
        {
            throw new BusinessException(ErrorCodes.NoteContentTooLong);
        }

        var now = time.GetUtcNow();
        Note note;
        var created = request.Id is null;
        if (created)
        {
            note = new Note { Id = Guid.CreateVersion7(now), UserId = request.UserId, CreatedAt = now };
            db.Set<Note>().Add(note);
        }
        else
        {
            note = await db.Set<Note>()
                .AsTracking()
                .SingleOrDefaultAsync(n => n.Id == request.Id && n.UserId == request.UserId, ct)
                ?? throw new NotFoundException(ErrorCodes.NoteNotFound);
        }

        note.Title = title;
        note.Content = content;
        note.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return new SaveNoteResponse(note.Id, note.Title, note.Content, note.UpdatedAt, created);
    }
}
