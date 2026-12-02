using System.Text;

namespace Maiordomus.Agent.Cli;

/// <summary>Interactive questions for CLI commands; a fake answers them in tests.</summary>
internal interface IPrompt
{
    /// <summary>The trimmed answer, <paramref name="defaultValue"/> when it is blank, or null at end of input.</summary>
    string? Ask(string question, string? defaultValue = null);

    /// <summary>A secret typed without echo (passwords, the vault passphrase); null at end of input.</summary>
    string? AskSecret(string question);
}

/// <summary>Questions on the console. Secrets are read key by key without echo; redirected input is read as lines.</summary>
internal sealed class ConsolePrompt : IPrompt
{
    public string? Ask(string question, string? defaultValue = null)
    {
        Console.Write(defaultValue is null ? $"{question}: " : $"{question} [{defaultValue}]: ");
        var answer = Console.ReadLine();
        if (answer is null)
        {
            return null;
        }

        answer = answer.Trim();
        return answer.Length == 0 ? defaultValue ?? string.Empty : answer;
    }

    public string? AskSecret(string question)
    {
        Console.Write($"{question}: ");
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }

        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return secret.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                {
                    secret.Length--;
                }
            }
            else if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
            {
                Console.WriteLine();
                return null;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }
    }
}
