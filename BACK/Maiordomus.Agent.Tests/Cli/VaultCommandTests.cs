using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Cli;

public class VaultCommandTests
{
    private readonly InMemoryVaultRemote _server = new();
    private readonly InMemoryKeyStore _desk = new();
    private readonly InMemoryKeyStore _laptop = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VaultRepository On(InMemoryKeyStore machine) => new(_server, machine, VaultTestData.Iterations);

    private Task<int> RunAsync(InMemoryKeyStore machine, VaultAction action, params string?[] answers) =>
        new VaultCommand(On(machine), new ScriptedPrompt(answers), _output, _error).RunAsync(action, Ct);

    private Task SeedAsync() => On(_desk).CreateAsync(VaultTestData.Passphrase, d =>
    {
        d.MailAccounts.Add(VaultTestData.Work());
        return d;
    }, Ct);

    [Theory]
    [InlineData("unlock", "Unlock")]
    [InlineData("lock", "Lock")]
    [InlineData("status", "Status")]
    [InlineData("reset", "Reset")]
    public void Parses_the_vault_subcommands(string args, string expected)
    {
        Assert.Equal(Enum.Parse<VaultAction>(expected), VaultCommand.Parse([args]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("unlock|my passphrase")]
    [InlineData("open")]
    public void Anything_else_is_a_usage_error(string args)
    {
        Assert.Null(VaultCommand.Parse(args.Split('|', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public async Task Unlock_with_the_passphrase_caches_the_key_on_this_machine()
    {
        await SeedAsync();

        var exit = await RunAsync(_laptop, VaultAction.Unlock, VaultTestData.Passphrase);

        Assert.Equal(0, exit);
        Assert.NotNull(_laptop.Key);
        Assert.Contains("1 mail account(s)", _output.ToString());
    }

    [Fact]
    public async Task A_wrong_passphrase_fails_and_caches_nothing()
    {
        await SeedAsync();

        var exit = await RunAsync(_laptop, VaultAction.Unlock, "not the passphrase");

        Assert.Equal(1, exit);
        Assert.Null(_laptop.Key);
        Assert.Contains("Wrong passphrase", _error.ToString());
    }

    [Fact]
    public async Task Unlock_without_a_vault_points_to_mail_add_and_asks_nothing()
    {
        var prompt = new ScriptedPrompt(VaultTestData.Passphrase);

        var exit = await new VaultCommand(On(_laptop), prompt, _output, _error).RunAsync(VaultAction.Unlock, Ct);

        Assert.Equal(1, exit);
        Assert.Empty(prompt.Questions);
        Assert.Contains("mail add", _error.ToString());
    }

    [Fact]
    public async Task Lock_removes_the_cached_key()
    {
        await SeedAsync();

        Assert.Equal(0, await RunAsync(_desk, VaultAction.Lock));
        Assert.Null(_desk.Key);
        Assert.Contains("Locked", _output.ToString());
    }

    [Fact]
    public async Task Reset_replaces_a_vault_nobody_can_open_with_an_empty_one_under_a_new_passphrase()
    {
        await SeedAsync();
        const string newPassphrase = "a brand new long passphrase";

        var exit = await RunAsync(_laptop, VaultAction.Reset, "reset", newPassphrase, newPassphrase);

        Assert.Equal(0, exit);
        Assert.Equal(2, _server.Stored!.Revision);
        Assert.Empty((await On(_laptop).ReadAsync(Ct)).MailAccounts);
        // The other machine's old key no longer opens it, and only the new passphrase unlocks it.
        Assert.Equal(VaultState.KeyMismatch, (await On(_desk).StatusAsync(Ct)).State);
        await Assert.ThrowsAsync<VaultKeyMismatchException>(() => On(_desk).UnlockAsync(VaultTestData.Passphrase, Ct));
        await On(_desk).UnlockAsync(newPassphrase, Ct);
    }

    [Fact]
    public async Task Reset_needs_the_typed_confirmation()
    {
        await SeedAsync();

        var exit = await RunAsync(_laptop, VaultAction.Reset, "yes", "a brand new long passphrase", "a brand new long passphrase");

        Assert.Equal(1, exit);
        Assert.Equal(1, _server.Stored!.Revision);
        Assert.Null(_laptop.Key);
    }

    [Fact]
    public async Task Status_reports_the_state_without_secrets()
    {
        await SeedAsync();

        await RunAsync(_desk, VaultAction.Status);
        await RunAsync(_laptop, VaultAction.Status);

        var text = _output.ToString();
        Assert.Contains("vault: unlocked, 1 mail account(s)", text);
        Assert.Contains("vault: locked on this machine", text);
        Assert.DoesNotContain("s3cret-pass", text);
    }
}
