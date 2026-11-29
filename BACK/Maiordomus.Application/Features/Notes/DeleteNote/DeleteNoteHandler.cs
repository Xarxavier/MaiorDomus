using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Notes.DeleteNote;

public sealed class DeleteNoteHandler(IMaiordomusDb db) : IDeleteNoteHandler
{
    public async Task<DeleteNoteResponse> ExecuteAsync(CancellationToken ct, DeleteNoteRequest request)
    {
        var note = await db.Set<Note>()
            .AsTracking()
            .SingleOrDefaultAsync(n => n.Id == request.NoteId && n.UserId == request.UserId, ct)
            ?? throw new NotFoundException(ErrorCodes.NoteNotFound);

        db.Set<Note>().Remove(note);
        await db.SaveChangesAsync(ct);
        return new DeleteNoteResponse();
    }
}
