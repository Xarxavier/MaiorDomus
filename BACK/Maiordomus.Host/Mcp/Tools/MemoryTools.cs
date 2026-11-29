using System.ComponentModel;
using Maiordomus.Application.Features.Memory.DeleteObservation;
using Maiordomus.Application.Features.Memory.GetContext;
using Maiordomus.Application.Features.Memory.GetObservation;
using Maiordomus.Application.Features.Memory.PinObservation;
using Maiordomus.Application.Features.Memory.SaveObservation;
using Maiordomus.Application.Features.Memory.SearchObservations;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>
/// Persistent memory of the calling user. The descriptions are the protocol the model follows, so they
/// say when to save, how to word a memory, and when to reuse a topic key.
/// </summary>
[McpServerToolType]
public sealed class MemoryTools(
    IHttpContextAccessor accessor,
    ISaveObservationHandler save,
    ISearchObservationsHandler search,
    IGetObservationHandler get,
    IGetContextHandler context,
    IDeleteObservationHandler delete,
    IPinObservationHandler pin)
{
    [McpServerTool(Name = "mem_save", Idempotent = false)]
    [Description("""
        Save something worth remembering about the user across conversations. Save proactively, without
        being asked, right after you learn: a decision the user made, a stable preference, a fact about
        their life or a person in it, a financial commitment, a task they care about, or a lesson learned.
        Do not save small talk, one-off requests or things already saved (search first when unsure).
        Write content as "What: <the fact, in one or two sentences>. Why: <the reason or context>."
        Use a short, specific title. For a topic that evolves (a budget, a plan, a relationship) pass a
        stable topic_key such as "finance/monthly-budget" and reuse the same key every time: the memory is
        updated in place and its previous text is kept as history. Wrap secrets (passwords, card or account
        numbers, codes) in <private>...</private>; they are stored as [REDACTED].
        Returns { id, action: created|updated|deduplicated, revisionCount, duplicateCount, truncated }.
        """)]
    public Task<string> Save(
        [Description("One of: decision, preference, fact, person, finance, task, learning, other.")] string type,
        [Description("Short, specific title (max 200 characters).")] string title,
        [Description("\"What: ... Why: ...\". Max 50 000 characters; longer content is cut.")] string content,
        [Description("Optional stable key of an evolving topic, e.g. \"health/allergies\". Reuse it to update.")] string? topic_key = null,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(() => save.ExecuteAsync(ct, new SaveObservationRequest(McpCaller.UserId(accessor), type, title, content, topic_key)));

    [McpServerTool(Name = "mem_search", ReadOnly = true)]
    [Description("""
        Search the user's memories by keywords before answering anything that depends on their past
        decisions, preferences, people, money or plans, and before saving to avoid duplicates. Returns up to
        20 matches, best first, with 300-character previews; call mem_get with an id for the full text.
        """)]
    public Task<string> Search(
        [Description("Keywords, e.g. \"dentist appointment\". Accents and case are ignored.")] string query,
        [Description("Optional type filter (decision, preference, fact, person, finance, task, learning, other).")] string? type = null,
        [Description("Maximum results, 1-20 (default 10).")] int? limit = null,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(async () => (await search.ExecuteAsync(ct, new SearchObservationsRequest(McpCaller.UserId(accessor), query, type, limit))).Items);

    [McpServerTool(Name = "mem_get", ReadOnly = true)]
    [Description("Full text of one memory by id (from mem_search or mem_context). Set include_history to also get its earlier versions, newest first.")]
    public Task<string> Get(
        [Description("Memory id.")] Guid id,
        [Description("Also return earlier versions of a topic memory.")] bool include_history = false,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(() => get.ExecuteAsync(ct, new GetObservationRequest(McpCaller.UserId(accessor), id, include_history)));

    [McpServerTool(Name = "mem_context", ReadOnly = true)]
    [Description("""
        Call once at the start of a conversation: returns the user's pinned memories, then the most recently
        updated ones, as previews within a small budget. hasMore means older memories exist; use mem_search.
        """)]
    public Task<string> Context(
        [Description("Maximum items, 1-20 (default 20).")] int? limit = null,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(() => context.ExecuteAsync(ct, new GetContextRequest(McpCaller.UserId(accessor), limit)));

    [McpServerTool(Name = "mem_delete", Destructive = true)]
    [Description("Delete a memory that is wrong or that the user asked you to forget. To correct a topic memory, save it again with the same topic_key instead.")]
    public Task<string> Delete(
        [Description("Memory id.")] Guid id,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(() => delete.ExecuteAsync(ct, new DeleteObservationRequest(McpCaller.UserId(accessor), id)));

    [McpServerTool(Name = "mem_pin", Idempotent = true)]
    [Description("Pin a memory that must always be at hand (allergies, key people, standing rules); pinned memories lead mem_context. Pass pinned=false to unpin.")]
    public Task<string> Pin(
        [Description("Memory id.")] Guid id,
        [Description("True to pin (default), false to unpin.")] bool pinned = true,
        CancellationToken ct = default) =>
        McpCaller.RunAsync(() => pin.ExecuteAsync(ct, new PinObservationRequest(McpCaller.UserId(accessor), id, pinned)));
}
