using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Mail;
using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Cli;

public class MailCommandTests
{
    private readonly InMemoryVaultRemote _server = new();
    private readonly InMemoryKeyStore _keys = new();
    private readonly FakeMailConnector _mail = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VaultRepository Vault => new(_server, _keys, VaultTestData.Iterations);

    private Task<int> RunAsync(MailAction action, params string?[] answers) =>
        new MailCommand(Vault, _mail, new ScriptedPrompt(answers), _output, _error).RunAsync(action, Ct);

    /// <summary>name, host, port (default), security (default), username, password.</summary>
    private static string?[] Account(string name, string password = "s3cret-pass") =>
        [name, "imap.example.com", "", "", "ana@example.com", password];

    private async Task SeedAsync(params string[] names)
    {
        await Vault.CreateAsync(VaultTestData.Passphrase, d =>
        {
            foreach (var name in names)
            {
                d.MailAccounts.Add(VaultTestData.Work() with { Name = name });
            }

            return d;
        }, Ct);
    }

    [Theory]
    [InlineData("add", "Add", null)]
    [InlineData("list", "List", null)]
    [InlineData("remove work", "Remove", "work")]
    [InlineData("test work.2", "Test", "work.2")]
    public void Parses_the_mail_subcommands(string args, string kind, string? name)
    {
        var action = MailCommand.Parse(Split(args));

        Assert.NotNull(action);
        Assert.Equal(kind, action.GetType().Name);
        Assert.Equal(name, action switch { MailAction.Remove r => r.Name, MailAction.Test t => t.Name, _ => null });
    }

    [Theory]
    [InlineData("")]
    [InlineData("add|work")]
    [InlineData("remove")]
    [InlineData("remove|bad name")]
    [InlineData("test|a|b")]
    [InlineData("send|work")]
    public void Anything_else_is_a_usage_error(string args)
    {
        Assert.Null(MailCommand.Parse(args.Split('|', StringSplitOptions.RemoveEmptyEntries)));
    }

    private static string[] Split(string args) => args.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task The_first_add_creates_the_vault_after_asking_the_passphrase_twice()
    {
        var exit = await RunAsync(new MailAction.Add(), [.. Account("work"), VaultTestData.Passphrase, VaultTestData.Passphrase]);

        Assert.Equal(0, exit);
        Assert.NotNull(_keys.Key);
        var account = Assert.Single((await Vault.ReadAsync(Ct)).MailAccounts);
        Assert.Equal(VaultTestData.Work(), account);
        Assert.DoesNotContain("s3cret-pass", _server.Stored!.Blob);
        Assert.Contains("mail test work", _output.ToString());
    }

    [Fact]
    public async Task Passwords_and_passphrases_are_asked_without_echo()
    {
        var prompt = new ScriptedPrompt([.. Account("work"), VaultTestData.Passphrase, VaultTestData.Passphrase]);

        await new MailCommand(Vault, _mail, prompt, _output, _error).RunAsync(new MailAction.Add(), Ct);

        Assert.Equal(3, prompt.SecretQuestions.Count);
        Assert.StartsWith("Password", prompt.SecretQuestions[0]);
    }

    [Fact]
    public async Task Port_143_defaults_to_starttls()
    {
        await RunAsync(new MailAction.Add(), "work", "imap.example.com", "143", "", "ana@example.com", "pw", VaultTestData.Passphrase, VaultTestData.Passphrase);

        var account = Assert.Single((await Vault.ReadAsync(Ct)).MailAccounts);
        Assert.Equal((143, MailAccounts.StartTls), (account.Port, account.Security));
    }

    [Theory]
    [InlineData("short", "short")]
    [InlineData(VaultTestData.Passphrase, "a different passphrase")]
    public async Task A_short_or_mistyped_passphrase_creates_nothing(string passphrase, string repeat)
    {
        var exit = await RunAsync(new MailAction.Add(), [.. Account("work"), passphrase, repeat]);

        Assert.Equal(1, exit);
        Assert.Null(_server.Stored);
        Assert.Null(_keys.Key);
    }

    [Fact]
    public async Task Adding_to_an_existing_vault_asks_no_passphrase()
    {
        await SeedAsync("work");
        var prompt = new ScriptedPrompt(Account("personal"));

        var exit = await new MailCommand(Vault, _mail, prompt, _output, _error).RunAsync(new MailAction.Add(), Ct);

        Assert.Equal(0, exit);
        Assert.Single(prompt.SecretQuestions);
        Assert.Equal(["work", "personal"], (await Vault.ReadAsync(Ct)).MailAccounts.Select(a => a.Name));
    }

    [Fact]
    public async Task Adding_on_a_locked_machine_says_to_unlock_before_asking_anything()
    {
        await SeedAsync("work");
        _keys.Key = null;
        var prompt = new ScriptedPrompt(Account("personal"));

        var exit = await new MailCommand(Vault, _mail, prompt, _output, _error).RunAsync(new MailAction.Add(), Ct);

        Assert.Equal(1, exit);
        Assert.Empty(prompt.Questions);
        Assert.Contains("vault unlock", _error.ToString());
    }

    [Theory]
    [InlineData("work", "already exists")]
    [InlineData("bad name", "account name")]
    public async Task Duplicate_or_invalid_names_save_nothing(string name, string mentions)
    {
        await SeedAsync("work");

        var exit = await RunAsync(new MailAction.Add(), Account(name));

        Assert.Equal(1, exit);
        Assert.Contains(mentions, _error.ToString());
        Assert.Equal(1, _server.Stored!.Revision);
    }

    [Fact]
    public async Task An_invalid_host_saves_nothing()
    {
        var exit = await RunAsync(new MailAction.Add(), "work", "imap example com", "", "", "ana@example.com", "pw");

        Assert.Equal(1, exit);
        Assert.Contains("host", _error.ToString());
        Assert.Null(_server.Stored);
    }

    [Fact]
    public async Task List_shows_accounts_without_passwords()
    {
        await SeedAsync("work", "personal");

        var exit = await RunAsync(new MailAction.List());

        Assert.Equal(0, exit);
        Assert.Contains("work: ana@example.com at imap.example.com:993 (ssl)", _output.ToString());
        Assert.Contains("personal:", _output.ToString());
        Assert.DoesNotContain("s3cret-pass", _output.ToString() + _error.ToString());
    }

    [Fact]
    public async Task List_without_a_vault_explains_how_to_start()
    {
        Assert.Equal(0, await RunAsync(new MailAction.List()));
        Assert.Contains("mail add", _output.ToString());
    }

    [Fact]
    public async Task Remove_deletes_the_account_by_name_case_insensitively()
    {
        await SeedAsync("work", "personal");

        var exit = await RunAsync(new MailAction.Remove("WORK"));

        Assert.Equal(0, exit);
        Assert.Equal(["personal"], (await Vault.ReadAsync(Ct)).MailAccounts.Select(a => a.Name));
        Assert.Contains("Removed mail account 'work'", _output.ToString());
    }

    [Fact]
    public async Task Removing_an_unknown_account_writes_nothing()
    {
        await SeedAsync("work");

        Assert.Equal(1, await RunAsync(new MailAction.Remove("other")));
        Assert.Equal(1, _server.Stored!.Revision);
    }

    [Fact]
    public async Task Test_logs_in_and_lists_folders()
    {
        await SeedAsync("work");

        var exit = await RunAsync(new MailAction.Test("work"));

        Assert.Equal(0, exit);
        Assert.Equal("work", Assert.Single(_mail.Connected).Name);
        Assert.Contains("OK: logged in, 2 folder(s): INBOX, Sent", _output.ToString());
        Assert.DoesNotContain("s3cret-pass", _output.ToString());
    }

    [Fact]
    public async Task Test_reports_a_login_failure()
    {
        await SeedAsync("work");
        _mail.ConnectError = new MailAccessException("The mail server refused the login for account 'work'.");

        Assert.Equal(1, await RunAsync(new MailAction.Test("work")));
        Assert.Contains("refused the login", _error.ToString());
    }
}
