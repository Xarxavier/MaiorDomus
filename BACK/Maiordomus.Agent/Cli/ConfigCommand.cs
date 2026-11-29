using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Cli;

internal static class ConfigCommand
{
    public static int Run(string[] args, AgentConfigStore store)
    {
        switch (args)
        {
            case ["path"]:
                Console.WriteLine(store.ConfigPath);
                return 0;
            case ["show"]:
                foreach (var line in AgentConfigStore.Show(store.Load()))
                {
                    Console.WriteLine(line);
                }

                return 0;
            case ["set", var key, var value]:
                store.Set(key, value);
                Console.WriteLine(key == "token" ? "token: saved" : $"{key}: saved");
                return 0;
            default:
                Console.Error.WriteLine("Usage: maiordomus-agent config path | show | set <key> <value>");
                Console.Error.WriteLine($"Keys: {string.Join(", ", AgentConfigStore.Keys)}");
                return 2;
        }
    }
}
