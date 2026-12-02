using System.Globalization;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Mail;
using Maiordomus.Agent.Infrastructure.Vault;

namespace Maiordomus.Agent.Cli;

internal abstract record MailAction
{
    public sealed record Add : MailAction;

    public sealed record List : MailAction;

    public sealed record Remove(string Name) : MailAction;

    public sealed record Test(string Name) : MailAction;
}

/// <summary>
/// <c>maiordomus-agent mail add | list | remove &lt;name&gt; | test &lt;name&gt;</c>: manages the IMAP accounts kept in the
/// user's encrypted vault. Every change re-reads the latest vault, applies the change and writes it back on that
/// revision (retrying once when another machine wrote first). The first <c>add</c> creates the vault.
/// </summary>
internal sealed class MailCommand(VaultRepository vault, IMailConnector connector, IPrompt prompt, TextWriter output, TextWriter error)
{
    public const string Usage = "Usage: maiordomus-agent mail <add | list | remove <name> | test <name>>";

    public static MailAction? Parse(string[] args) => args switch
    {
        ["add"] => new MailAction.Add(),
        ["list"] => new MailAction.List(),
        ["remove", var name] when MailAccounts.IsValidName(name) => new MailAction.Remove(name),
        ["test", var name] when MailAccounts.IsValidName(name) => new MailAction.Test(name),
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

        return await new MailCommand(repository, new ImapMailConnector(), new ConsolePrompt(), Console.Out, Console.Error).RunAsync(action, ct);
    }

    public async Task<int> RunAsync(MailAction action, CancellationToken ct)
    {
        try
        {
            return action switch
            {
                MailAction.Add => await AddAsync(ct),
                MailAction.List => await ListAsync(ct),
                MailAction.Remove remove => await RemoveAsync(remove.Name, ct),
                MailAction.Test test => await TestAsync(test.Name, ct),
                _ => 2,
            };
        }
        catch (VaultException ex)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
    }

    private async Task<int> AddAsync(CancellationToken ct)
    {
        // Check the vault first, so the user does not type a whole account to learn this machine is locked.
        var status = await vault.StatusAsync(ct);
        switch (status.State)
        {
            case VaultState.Locked:
                throw new VaultLockedException();
            case VaultState.KeyMismatch:
                error.WriteLine("This machine's vault key does not open the stored vault. Run: maiordomus-agent vault unlock");
                return 1;
        }

        var existing = status.State == VaultState.Unlocked ? await vault.ReadAsync(ct) : VaultDocument.Empty();
        if (AskAccount(existing) is not { } account)
        {
            return 1;
        }

        if (status.State == VaultState.None)
        {
            output.WriteLine("This is your first mail account: a vault will be created. Its passphrase encrypts your mail passwords");
            output.WriteLine("before they leave this machine; you need it to unlock the vault on your other computers. It cannot be recovered.");
            if (VaultCommand.NewPassphrase(prompt, error) is not { } passphrase)
            {
                return 1;
            }

            await vault.CreateAsync(passphrase, document => WithAccount(document, account), ct);
        }
        else
        {
            await vault.UpdateAsync(document => WithAccount(document, account), ct);
        }

        output.WriteLine($"Added mail account '{account.Name}'. Check it with: maiordomus-agent mail test {account.Name}");
        return 0;
    }

    private MailAccount? AskAccount(VaultDocument existing)
    {
        var name = prompt.Ask("Account name (e.g. work)");
        if (!MailAccounts.IsValidName(name))
        {
            return Fail("The account name must be 1-64 characters of A-Z a-z 0-9 . _ -");
        }

        if (existing.FindMailAccount(name!) is not null)
        {
            return Fail($"A mail account named '{name}' already exists. Remove it first: maiordomus-agent mail remove {name}");
        }

        var host = prompt.Ask("IMAP server (e.g. imap.example.com)");
        var portText = prompt.Ask("Port", MailAccounts.DefaultSslPort.ToString(CultureInfo.InvariantCulture));
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return Fail("The port must be a number between 1 and 65535.");
        }

        var security = prompt.Ask(
            $"Security ({MailAccounts.Ssl} or {MailAccounts.StartTls})",
            port == MailAccounts.DefaultStartTlsPort ? MailAccounts.StartTls : MailAccounts.Ssl)?.ToLowerInvariant();
        var username = prompt.Ask("Username (usually the email address)");
        var password = prompt.AskSecret("Password (an app password where the provider requires one)");
        if (host is null || security is null || username is null || password is null)
        {
            return Fail("Input ended; nothing was saved.");
        }

        var account = new MailAccount(name!, host, port, security, username, password);
        return MailAccounts.Problem(account) is { } problem ? Fail(problem) : account;
    }

    private async Task<int> ListAsync(CancellationToken ct)
    {
        if (!await vault.ExistsAsync(ct))
        {
            output.WriteLine("No mail accounts yet. Add one with: maiordomus-agent mail add");
            return 0;
        }

        var document = await vault.ReadAsync(ct);
        if (document.MailAccounts.Count == 0)
        {
            output.WriteLine("No mail accounts. Add one with: maiordomus-agent mail add");
            return 0;
        }

        foreach (var account in document.MailAccounts)
        {
            output.WriteLine($"{account.Name}: {account.Username} at {account.Host}:{account.Port} ({account.Security})");
        }

        return 0;
    }

    private async Task<int> RemoveAsync(string name, CancellationToken ct)
    {
        string? removed = null;
        await vault.UpdateAsync(document =>
        {
            var account = document.FindMailAccount(name) ?? throw new VaultException($"No mail account named '{name}'.");
            document.MailAccounts.Remove(account);
            removed = account.Name;
            return document;
        }, ct);
        output.WriteLine($"Removed mail account '{removed}'.");
        return 0;
    }

    private async Task<int> TestAsync(string name, CancellationToken ct)
    {
        var account = (await vault.ReadAsync(ct)).FindMailAccount(name)
            ?? throw new VaultException($"No mail account named '{name}'.");
        output.WriteLine($"Connecting to {account.Host}:{account.Port} ({account.Security}) as {account.Username}...");
        try
        {
            await using var session = await connector.ConnectAsync(account, ct);
            var folders = await session.ListFoldersAsync(ct);
            output.WriteLine($"OK: logged in, {folders.Count} folder(s): {string.Join(", ", folders.Take(10))}{(folders.Count > 10 ? ", ..." : string.Empty)}");
            return 0;
        }
        catch (MailAccessException ex)
        {
            error.WriteLine($"Failed: {ex.Message}");
            return 1;
        }
    }

    private static VaultDocument WithAccount(VaultDocument document, MailAccount account)
    {
        // Applied to the latest vault, which may have changed since the questions were asked.
        if (document.FindMailAccount(account.Name) is not null)
        {
            throw new VaultException($"A mail account named '{account.Name}' already exists.");
        }

        document.MailAccounts.Add(account);
        return document;
    }

    private MailAccount? Fail(string message)
    {
        error.WriteLine(message);
        return null;
    }
}
