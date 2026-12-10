using Maiordomus.Application.Features.Conversations.BuildConversationContext;
using Maiordomus.Application.Features.Conversations.CancelPendingPrompts;
using Maiordomus.Application.Features.Conversations.GetConversationHistory;
using Maiordomus.Application.Features.Conversations.GetLastReply;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.RecordReplyDelivery;
using Maiordomus.Application.Features.Conversations.ReleasePrompt;
using Maiordomus.Application.Features.Conversations.RequeueMissingSession;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Conversations.SaveConversationSummary;
using Maiordomus.Application.Features.Conversations.SearchConversation;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Conversations;

public static class ServiceExtensions
{
    public static IServiceCollection AddConversationsFeature(this IServiceCollection services)
    {
        services.AddScoped<IReceiveInboundMessageHandler, ReceiveInboundMessageHandler>();
        services.AddScoped<IGetNextPendingPromptHandler, GetNextPendingPromptHandler>();
        services.AddScoped<IRecordAgentReplyHandler, RecordAgentReplyHandler>();
        services.AddScoped<IRecordAgentErrorHandler, RecordAgentErrorHandler>();
        services.AddScoped<IReleasePromptHandler, ReleasePromptHandler>();
        services.AddScoped<IResetConversationHandler, ResetConversationHandler>();
        services.AddScoped<IReactToCurrentMessageHandler, ReactToCurrentMessageHandler>();
        services.AddScoped<IGetLastReplyHandler, GetLastReplyHandler>();
        services.AddScoped<ICancelPendingPromptsHandler, CancelPendingPromptsHandler>();
        services.AddScoped<IIsPromptInFlightHandler, IsPromptInFlightHandler>();
        services.AddScoped<IRecordReplyDeliveryHandler, RecordReplyDeliveryHandler>();
        services.AddScoped<IGetUndeliveredRepliesHandler, GetUndeliveredRepliesHandler>();
        services.AddScoped<IBuildConversationContextHandler, BuildConversationContextHandler>();
        services.AddScoped<IRequeueMissingSessionHandler, RequeueMissingSessionHandler>();
        services.AddScoped<ISaveConversationSummaryHandler, SaveConversationSummaryHandler>();
        services.AddScoped<IGetConversationHistoryHandler, GetConversationHistoryHandler>();
        // The IMessageSearch port is registered by the persistence adapter.
        services.AddScoped<ISearchConversationHandler, SearchConversationHandler>();
        return services;
    }
}
