namespace Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;

public interface IReceiveInboundMessageHandler
{
    /// <summary>Queues a chat message for the user's agent as <c>pending</c>; a message already stored is reported as a duplicate.</summary>
    Task<ReceiveInboundMessageResponse> ExecuteAsync(CancellationToken ct, ReceiveInboundMessageRequest request);
}
