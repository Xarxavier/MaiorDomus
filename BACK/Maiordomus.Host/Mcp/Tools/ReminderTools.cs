using System.ComponentModel;
using Maiordomus.Application.Features.Reminders.CompleteReminder;
using Maiordomus.Application.Features.Reminders.CreateReminder;
using Maiordomus.Application.Features.Reminders.ListReminders;
using Maiordomus.Host.Security;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>Reminder tools; the server pushes due reminders to the user's chat by itself.</summary>
[McpServerToolType]
public sealed class ReminderTools(
    ICreateReminderHandler create,
    IListRemindersHandler list,
    ICompleteReminderHandler complete,
    IHttpContextAccessor http)
{
    private Guid UserId => (http.HttpContext ?? throw new InvalidOperationException("MCP tools run inside an HTTP request.")).User.GetUserId();

    [McpServerTool(Name = "reminder_create")]
    [Description("Schedule a reminder. Maiordomus sends it to the user's chat at dueAt by itself. "
        + "Resolve relative times (\"tomorrow at 9\") in the user's time zone first. "
        + "A dueAt more than one minute in the past fails with msnReminderInPast. The reply's dueAt is in UTC.")]
    public Task<CreateReminderResponse> CreateAsync(
        [Description("What to remind, as the user should read it; at most 1000 characters.")] string text,
        [Description("Exact moment as an ISO 8601 timestamp with offset, e.g. 2026-12-06T09:00:00+01:00.")] DateTimeOffset dueAt,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => create.ExecuteAsync(ct, new CreateReminderRequest(UserId, text, dueAt)));

    [McpServerTool(Name = "reminder_list", ReadOnly = true)]
    [Description("List the user's pending (not completed) reminders, soonest first, with due times in UTC. "
        + "notifiedAt is set when the reminder was already sent to the chat.")]
    public Task<ListRemindersResponse> ListAsync(CancellationToken ct = default) =>
        ToolErrors.Run(() => list.ExecuteAsync(ct, new ListRemindersRequest(UserId)));

    [McpServerTool(Name = "reminder_complete")]
    [Description("Mark a pending reminder as done; it is no longer listed or sent.")]
    public Task<CompleteReminderResponse> CompleteAsync(
        [Description("Id of the reminder, from reminder_list or reminder_create.")] Guid id,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => complete.ExecuteAsync(ct, new CompleteReminderRequest(UserId, id)));
}
