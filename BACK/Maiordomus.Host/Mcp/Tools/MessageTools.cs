using System.ComponentModel;
using Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;
using Maiordomus.Host.Security;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>
/// Tools acting on the chat itself. They take no chat or message id: the target is always the token
/// owner's current message, so chat text cannot steer them at anyone else's conversation.
/// </summary>
[McpServerToolType]
public sealed class MessageTools(IReactToCurrentMessageHandler react, IHttpContextAccessor http)
{
    private Guid UserId => (http.HttpContext ?? throw new InvalidOperationException("MCP tools run inside an HTTP request.")).User.GetUserId();

    [McpServerTool(Name = "message_react")]
    [Description("React to the user's current chat message with one emoji, as a chat app reaction. Use sparingly, "
        + "at most once per message and never instead of answering. Only Telegram's standard reactions are allowed, "
        + "e.g. 👍 ❤ 🔥 🎉 🙏 👌 🤔 😁 😢 👀 🤝 💯 🏆; any other emoji fails with msnReactionEmojiNotAllowed. "
        + "Fails with msnReactionNoMessage when there is no recent message to react to. reacted=false means the chat "
        + "app refused it; just carry on with the reply.")]
    public Task<ReactToCurrentMessageResponse> ReactAsync(
        [Description("One standard reaction emoji, e.g. 👍.")] string emoji,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => react.ExecuteAsync(ct, new ReactToCurrentMessageRequest(UserId, emoji)));
}
