using System.ComponentModel;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Host.Security;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>
/// Terminal tabs and repositories on the user's own machines, through their Maiordomus agents. The acting
/// tools never act on their own: the user confirms each request with a button in their chat, because what
/// reaches Claude from chat is untrusted. Machines and tabs are always the token owner's.
/// </summary>
[McpServerToolType]
public sealed class TerminalTools(TerminalActions actions, IHttpContextAccessor http)
{
    private const string ConfirmNote = " Returns status=awaiting_confirmation and an id: the user gets a message in their chat with "
        + "[✅ Hacer] and [❌ Cancelar] buttons and nothing happens until they press ✅ (the request expires in 10 minutes). "
        + "Tell the user to confirm it in the chat; the result is posted there.";

    private const string TextNote = " The user sees the whole prompt or text in the confirmation, so it is at most 3 000 characters and must fit "
        + "in one chat message with the rest of the request (many short lines cost more): msnTerminalRequestTooLong otherwise. "
        + "No line may start with ! (msnTerminalShellModeNotAllowed) and no invisible format character such as U+202E is allowed (msnTerminalTextInvalid).";

    private const string WorkNote = " Fails with msnWorkDisabled while the user has Work turned off (/workoff in the chat): tell them to send /workon.";

    private const string MachineNote = "Machine name from terminal_tabs; omit to use the user's selected machine, or the only one with a terminal. "
        + "Fails with msnTerminalNoMachine when that is ambiguous.";

    private Guid UserId => (http.HttpContext ?? throw new InvalidOperationException("MCP tools run inside an HTTP request.")).User.GetUserId();

    [McpServerTool(Name = "terminal_tabs", ReadOnly = true)]
    [Description("List the user's machines (online, selected, whether a terminal is running) and their terminal tabs: id, title, "
        + "Claude state (none, idle, working, waiting), working directory (cwd) and whether remote control is on. "
        + "Use it before terminal_open_tab or terminal_send, and to find a tab already open in a repository." + WorkNote)]
    public Task<TerminalTabsResponse> TabsAsync(
        [Description("Only this machine; omit for all.")] string? machine = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => actions.ListAsync(UserId, machine, ct));

    [McpServerTool(Name = "repo_clone")]
    [Description("Clone a git repository onto one of the user's machines, into the agent's projects folder "
        + "(by default <projects root>/github/<owner>/<repo> for github.com, <projects root>/<host>/<path> otherwise). "
        + "Only plain https URLs (no credentials, query or fragment): msnRepoUrlInvalid otherwise. When the folder already exists the "
        + "answer is status=already_exists with code msnRepoAlreadyExists and its path, and nothing is cloned: open it with terminal_open_tab instead. "
        + "With open=true a terminal tab with Claude opens in the clone afterwards, starting with prompt (one confirmation for both)."
        + TextNote + ConfirmNote + WorkNote)]
    public Task<TerminalActionResponse> CloneAsync(
        [Description("https URL of the repository, e.g. https://github.com/owner/repo.")] string url,
        [Description(MachineNote)] string? machine = null,
        [Description("Open a terminal tab with Claude in the clone once it is done.")] bool open = false,
        [Description("With open=true: first prompt for that Claude, e.g. \"/init\" then, on the next lines, a short brief of what the user wants to build.")]
        string? prompt = null,
        [Description("With open=true: tab title, at most 64 characters.")] string? title = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => actions.RequestCloneAsync(UserId, url, machine, open, prompt, title, ct));

    [McpServerTool(Name = "terminal_open_tab")]
    [Description("Open a new terminal tab with Claude Code started in a folder of one of the user's machines, optionally typing a first prompt. "
        + "The prompt may start with a slash command such as /init, followed by context on the next lines. "
        + "The machine needs a running terminal (msnTerminalNoTerminal)."
        + TextNote + ConfirmNote + WorkNote)]
    public Task<TerminalActionResponse> OpenTabAsync(
        [Description("Absolute local folder on that machine (/... or X:\\...; no network share, device or relative path: msnTerminalPathInvalid), "
            + "e.g. a cwd from terminal_tabs or the path from repo_clone.")] string path,
        [Description("First prompt for Claude in the new tab.")] string? prompt = null,
        [Description(MachineNote)] string? machine = null,
        [Description("Tab title, at most 64 characters.")] string? title = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => actions.RequestOpenTabAsync(UserId, path, prompt, machine, title, ct));

    [McpServerTool(Name = "terminal_update")]
    [Description("Update the terminal of one of the user's machines to its latest version, only when the user asks for it "
        + "(e.g. \"update the terminal\"). The terminal restarts and resumes its tabs and Claude sessions; when processes are running "
        + "it waits for the user to confirm the restart on that PC. The result is posted to the chat: updating (and later the new version), "
        + "already up to date, an update already in progress, or the update check or the install failed. The confirmation names the terminal "
        + "and window that will be updated. Fails with msnTerminalUpdateUnsupported when the installed terminal is too old to be updated "
        + "from chat (tell the user to update it once by hand), msnTerminalUpdateAgentTooOld when that PC's Maiordomus agent is too old "
        + "to update the terminal remotely (tell the user to run `maiordomus-agent update` on that PC) and msnTerminalNoTerminal when "
        + "the machine has no running terminal."
        + ConfirmNote + WorkNote)]
    public Task<TerminalActionResponse> UpdateAsync(
        [Description(MachineNote)] string? machine = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => actions.RequestUpdateAsync(UserId, machine, ct));

    [McpServerTool(Name = "terminal_send")]
    [Description("Type text into an existing terminal tab of one of the user's machines and press Enter, as if the user typed it "
        + "(the same rules as Work mode). Fails with msnTerminalTabNotFound for an unknown tab."
        + TextNote + ConfirmNote + WorkNote)]
    public Task<TerminalActionResponse> SendAsync(
        [Description("tabId from terminal_tabs.")] string tabId,
        [Description("Text to type.")] string text,
        [Description(MachineNote)] string? machine = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => actions.RequestSendAsync(UserId, tabId, text, machine, ct));
}
