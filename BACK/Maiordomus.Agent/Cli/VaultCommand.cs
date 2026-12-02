using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Vault;

namespace Maiordomus.Agent.Cli;

internal enum VaultAction
{
    Unlock,
    Lock,
    Status,
    Reset,
}

/// <summary>
/// <c>maiordomus-agent vault unlock | lock | status | reset</c>. Unlock asks for the passphrase, checks it opens the vault
/// stored on the server and caches the derived key on this machine (DPAPI on Windows, an owner-only file elsewhere); lock
/// forgets it. Reset replaces the vault with an empty one under a new passphrase (the way out of a forgotten one).
/// The passphrase itself is never stored or sent anywhere.
/// </summary>
internal sealed class VaultCommand(VaultRepository vault, IPrompt prompt, TextWriter output, TextWriter error)
{
    public const string Usage = "Usage: maiordomus-agent vault <unlock | lock | status | reset>";

    public static VaultAction? Parse(string[] args) => args switch
    {
        ["unlock"] => VaultAction.Unlock,
        ["lock"] => VaultAction.Lock,
        ["status"] => VaultAction.Status,
        ["reset"] => VaultAction.Reset,
        _ => null,
    };

    public static async Task<int> RunAsync(string[] args, AgentConfigStore store, CancellationToken ct)
    {
        if (Parse(args) is not { } action)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        using var http = HttpVaultRemote.CreateHttpClient();
        if (VaultSetup.Repository(store, http, Console.Error) is not { } repository)
        {
            return 2;
        }

        return await new VaultCommand(repository, new ConsolePrompt(), Console.Out, Console.Error).RunAsync(action, ct);
    }

    public async Task<int> RunAsync(VaultAction action, CancellationToken ct)
    {
        try
        {
            switch (action)
            {
                case VaultAction.Lock:
                    output.WriteLine(vault.Lock()
                        ? "Locked: the vault key was removed from this machine. Mail tools stop working here until 'vault unlock'."
                        : "Already locked: this machine had no vault key.");
                    return 0;
                case VaultAction.Status:
                    output.WriteLine(VaultSetup.Describe(await vault.StatusAsync(ct)));
                    return 0;
                case VaultAction.Reset:
                    return await ResetAsync(ct);
                default:
                    return await UnlockAsync(ct);
            }
        }
        catch (VaultException ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
    }

    private async Task<int> ResetAsync(CancellationToken ct)
    {
        output.WriteLine("This deletes every mail account in your vault and creates an empty one with a new passphrase.");
        output.WriteLine("Your other computers must run 'maiordomus-agent vault unlock' with the new passphrase afterwards.");
        if (!string.Equals(prompt.Ask("Type 'reset' to continue"), "reset", StringComparison.Ordinal))
        {
            output.WriteLine("Nothing changed.");
            return 1;
        }

        if (NewPassphrase(prompt, error) is not { } passphrase)
        {
            return 1;
        }

        await vault.ResetAsync(passphrase, ct);
        output.WriteLine("The vault was reset. Add your mail accounts again with: maiordomus-agent mail add");
        return 0;
    }

    /// <summary>The passphrase guards every mail password against whoever holds the server database: no short ones.</summary>
    public const int MinPassphraseLength = 12;

    /// <summary>Asks a new passphrase twice; null (after saying why) when it is too short or mistyped.</summary>
    public static string? NewPassphrase(IPrompt prompt, TextWriter error)
    {
        var passphrase = prompt.AskSecret($"New vault passphrase (at least {MinPassphraseLength} characters)");
        if (passphrase is null || passphrase.Length < MinPassphraseLength)
        {
            error.WriteLine($"The passphrase must have at least {MinPassphraseLength} characters; nothing was saved.");
            return null;
        }

        if (prompt.AskSecret("Repeat the passphrase") != passphrase)
        {
            error.WriteLine("The passphrases do not match; nothing was saved.");
            return null;
        }

        return passphrase;
    }

    private async Task<int> UnlockAsync(CancellationToken ct)
    {
        if (!await vault.ExistsAsync(ct))
        {
            error.WriteLine(new VaultNotFoundException().Message);
            return 1;
        }

        var passphrase = prompt.AskSecret("Vault passphrase");
        if (string.IsNullOrEmpty(passphrase))
        {
            error.WriteLine("No passphrase given; nothing changed.");
            return 1;
        }

        try
        {
            var document = await vault.UnlockAsync(passphrase, ct);
            output.WriteLine($"Unlocked on this machine: {document.MailAccounts.Count} mail account(s).");
            return 0;
        }
        catch (VaultKeyMismatchException)
        {
            error.WriteLine("Wrong passphrase: the vault did not open. Nothing was stored on this machine.");
            return 1;
        }
    }
}

/// <summary>Shared wiring of the vault commands and <c>doctor</c>.</summary>
internal static class VaultSetup
{
    /// <summary>A repository over the configured server, or null (after printing why) when the config is incomplete.</summary>
    public static VaultRepository? Repository(AgentConfigStore store, HttpClient http, TextWriter error)
    {
        var config = store.Load();
        if (config.ServerUrl is null || config.Token is null)
        {
            error.WriteLine("Config incomplete (serverUrl, token). Use: maiordomus-agent config set <key> <value>");
            return null;
        }

        if (AgentEndpoints.ServerUrlProblem(config.ServerUrl) is { } problem)
        {
            error.WriteLine(problem);
            return null;
        }

        return new VaultRepository(new HttpVaultRemote(http, config.ServerUrl, config.Token), FileVaultKeyStore.For(store));
    }

    public static string Describe(VaultStatus status) => status.State switch
    {
        VaultState.None => "vault: none yet (created by the first 'maiordomus-agent mail add')",
        VaultState.Locked => "vault: locked on this machine (run 'maiordomus-agent vault unlock')",
        VaultState.KeyMismatch => "vault: this machine's key does not open it (reset or modified; run 'maiordomus-agent vault unlock')",
        _ => $"vault: unlocked, {status.MailAccounts} mail account(s)",
    };
}
