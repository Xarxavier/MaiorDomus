using System.ComponentModel;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Notes.SaveNote;
using Maiordomus.Application.Features.Notes.SearchNotes;
using Maiordomus.Host.Security;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>
/// Notes tools. The user is always the token owner of the current request, never a tool argument, so
/// the model cannot reach another user's notes whatever the chat text says.
/// </summary>
[McpServerToolType]
public sealed class NoteTools(ISaveNoteHandler save, ISearchNotesHandler search, IHttpContextAccessor http)
{
    private Guid UserId => (http.HttpContext ?? throw new InvalidOperationException("MCP tools run inside an HTTP request.")).User.GetUserId();

    [McpServerTool(Name = "note_save")]
    [Description("Save a free-form note the user wants written down (lists, ideas, addresses, instructions). "
        + "Pass id to replace an existing note's title and content; omit it to create a new note.")]
    public Task<SaveNoteResponse> SaveAsync(
        [Description("Short title, at most 200 characters.")] string title,
        [Description("The note text, at most 50000 characters.")] string content,
        [Description("Id of an existing note to replace (from note_search); omit to create.")] Guid? id = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => save.ExecuteAsync(ct, new SaveNoteRequest(UserId, id, title, content)));

    [McpServerTool(Name = "note_search", ReadOnly = true)]
    [Description("Find the user's notes whose title or content contains the text, ignoring case. "
        + "Returns at most 20, newest first, with a preview of up to 500 characters; truncated=true means the preview is only the start.")]
    public Task<SearchNotesResponse> SearchAsync(
        [Description("Text to look for; omit or leave empty to list the newest notes.")] string? query = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => search.ExecuteAsync(ct, new SearchNotesRequest(UserId, query)));
}

/// <summary>
/// The SDK hides the message of ordinary exceptions from the client; business rule codes are what the
/// model needs to correct its call, so they travel as <see cref="McpException"/> messages.
/// </summary>
internal static class ToolErrors
{
    public static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BusinessException ex)
        {
            throw new McpException(ex.Code, ex);
        }
    }
}
