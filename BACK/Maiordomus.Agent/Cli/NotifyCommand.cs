using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Cli;

/// <summary><c>maiordomus-agent notify "&lt;text&gt;"</c>: sends a short text to the user's chat. Exit 0 only when it was delivered.</summary>
internal static class NotifyCommand
{
    public static async Task<int> RunAsync(string text, AgentConfigStore store, CancellationToken ct)
    {
        var config = store.Load();
        if (config.ServerUrl is null || config.Token is null)
        {
            Console.Error.WriteLine("Config incomplete (serverUrl, token). Use: maiordomus-agent config set <key> <value>");
            return 2;
        }

        if (AgentEndpoints.ServerUrlProblem(config.ServerUrl) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 2;
        }

        var outcome = await NotifyClient.SendAsync(config.ServerUrl, config.Token, text, handler: null, ct);
        Console.Error.WriteLine(outcome switch
        {
            NotifyOutcome.Delivered => "Sent.",
            NotifyOutcome.NoChat => "The server has no chat linked to your account; link Telegram in the panel.",
            NotifyOutcome.RateLimited => "Too many notifications this hour; try again later.",
            NotifyOutcome.Rejected => "The server refused the notification (check the token).",
            NotifyOutcome.InvalidText => $"The text must be 1-{NotifyClient.MaxTextLength} characters.",
            _ => "The server could not be reached.",
        });
        return outcome == NotifyOutcome.Delivered ? 0 : 1;
    }
}
