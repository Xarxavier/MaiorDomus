using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Infrastructure.Vault;

public class VaultRepositoryTests
{
    private readonly InMemoryVaultRemote _server = new();
    private readonly InMemoryKeyStore _desk = new();
    private readonly InMemoryKeyStore _laptop = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VaultRepository On(InMemoryKeyStore machine) => new(_server, machine, VaultTestData.Iterations);

    private static VaultDocument Add(VaultDocument document, string name)
    {
        document.MailAccounts.Add(VaultTestData.Work() with { Name = name });
        return document;
    }

    private static string Salt(string envelope) => JsonNode.Parse(envelope)!["kdf"]!["salt"]!.GetValue<string>();

    [Fact]
    public async Task Without_a_vault_the_status_is_none_and_reading_says_how_to_create_one()
    {
        Assert.Equal(VaultState.None, (await On(_desk).StatusAsync(Ct)).State);
        var error = await Assert.ThrowsAsync<VaultNotFoundException>(() => On(_desk).ReadAsync(Ct));
        Assert.Contains("mail add", error.Message);
    }

    [Fact]
    public async Task Creating_stores_only_ciphertext_and_caches_the_key_on_this_machine()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);

        Assert.NotNull(_desk.Key);
        Assert.Equal(1, _server.Stored!.Revision);
        Assert.DoesNotContain("s3cret-pass", _server.Stored.Blob);
        Assert.DoesNotContain("imap.example.com", _server.Stored.Blob);
        Assert.Equal(new VaultStatus(VaultState.Unlocked, 1), await On(_desk).StatusAsync(Ct));
    }

    [Fact]
    public async Task Another_machine_is_locked_until_it_unlocks_with_the_passphrase()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);

        Assert.Equal(VaultState.Locked, (await On(_laptop).StatusAsync(Ct)).State);
        var locked = await Assert.ThrowsAsync<VaultLockedException>(() => On(_laptop).ReadAsync(Ct));
        Assert.Contains("vault unlock", locked.Message);

        var unlocked = await On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct);

        Assert.Equal("work", Assert.Single(unlocked.MailAccounts).Name);
        Assert.Equal("s3cret-pass", (await On(_laptop).ReadAsync(Ct)).MailAccounts[0].Password);
    }

    [Fact]
    public async Task A_wrong_passphrase_caches_nothing()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);

        await Assert.ThrowsAsync<VaultKeyMismatchException>(() => On(_laptop).UnlockAsync("wrong passphrase!", Ct));

        Assert.Null(_laptop.Key);
    }

    [Fact]
    public async Task Writes_keep_the_salt_so_keys_cached_on_other_machines_stay_valid()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        await On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct);
        var firstSalt = Salt(_server.Stored!.Blob);

        await On(_desk).UpdateAsync(d => Add(d, "personal"), Ct);

        Assert.Equal(firstSalt, Salt(_server.Stored!.Blob));
        Assert.Equal(2, _server.Stored.Revision);
        Assert.Equal(["work", "personal"], (await On(_laptop).ReadAsync(Ct)).MailAccounts.Select(a => a.Name));
    }

    [Fact]
    public async Task A_conflict_re_reads_and_applies_the_change_on_the_newer_vault()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        await On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct);
        var interfered = false;
        _server.BeforePut = server =>
        {
            if (interfered)
            {
                return;
            }

            // The laptop writes between the desk's read and its write.
            interfered = true;
            server.BeforePut = null;
            On(_laptop).UpdateAsync(d => Add(d, "laptop"), CancellationToken.None).GetAwaiter().GetResult();
        };

        await On(_desk).UpdateAsync(d => Add(d, "desk"), Ct);

        Assert.Equal(["work", "laptop", "desk"], (await On(_desk).ReadAsync(Ct)).MailAccounts.Select(a => a.Name));
        Assert.Equal(3, _server.Stored!.Revision);
    }

    [Fact]
    public async Task A_second_conflict_gives_up_without_writing()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        await On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct);
        // The laptop always wins the race with a genuine write just before each of the desk's writes.
        var laptopWrites = 0;
        void Interfere(InMemoryVaultRemote server)
        {
            server.BeforePut = null;
            On(_laptop).UpdateAsync(d => Add(d, $"laptop{++laptopWrites}"), CancellationToken.None).GetAwaiter().GetResult();
            server.BeforePut = Interfere;
        }

        _server.BeforePut = Interfere;

        await Assert.ThrowsAsync<VaultException>(() => On(_desk).UpdateAsync(d => Add(d, "desk"), Ct));

        _server.BeforePut = null;
        Assert.Equal(2, laptopWrites);
        Assert.Equal(["work", "laptop1", "laptop2"], (await On(_desk).ReadAsync(Ct)).MailAccounts.Select(a => a.Name));
    }

    [Fact]
    public async Task Creating_when_another_machine_created_first_fails_and_caches_nothing()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);

        var error = await Assert.ThrowsAsync<VaultException>(() => On(_laptop).CreateAsync("another passphrase", d => Add(d, "x"), Ct));

        Assert.Contains("vault unlock", error.Message);
        Assert.Null(_laptop.Key);
        Assert.Equal(1, _server.Stored!.Revision);
    }

    [Fact]
    public async Task A_vault_re_created_elsewhere_is_a_key_mismatch_here()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        _server.Stored = null;
        await On(_laptop).CreateAsync("a brand new passphrase", d => Add(d, "laptop"), Ct);

        Assert.Equal(VaultState.KeyMismatch, (await On(_desk).StatusAsync(Ct)).State);
        await Assert.ThrowsAsync<VaultKeyMismatchException>(() => On(_desk).ReadAsync(Ct));
    }

    [Fact]
    public async Task An_old_blob_replayed_under_the_current_revision_does_not_decrypt()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        var first = _server.Stored!.Blob;
        await On(_desk).UpdateAsync(d => Add(d, "personal"), Ct);

        // The server swaps in the revision-1 ciphertext but reports the current revision.
        _server.Stored = _server.Stored! with { Blob = first };

        await Assert.ThrowsAsync<VaultKeyMismatchException>(() => On(_desk).ReadAsync(Ct));
        await Assert.ThrowsAsync<VaultKeyMismatchException>(() => On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct));
    }

    [Fact]
    public async Task A_lower_revision_than_this_machine_already_opened_is_refused()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        var old = _server.Stored!;
        await On(_desk).UpdateAsync(d => Add(d, "personal"), Ct);
        await On(_desk).ReadAsync(Ct);

        // The server rolls back to the genuine revision-1 vault (its ciphertext is valid for revision 1).
        _server.Stored = old;

        var error = await Assert.ThrowsAsync<VaultRollbackException>(() => On(_desk).ReadAsync(Ct));
        Assert.Contains("older vault (revision 1)", error.Message);
        await Assert.ThrowsAsync<VaultRollbackException>(() => On(_desk).UpdateAsync(d => Add(d, "x"), Ct));
        // Locking does not reset the high-water mark.
        On(_desk).Lock();
        await Assert.ThrowsAsync<VaultRollbackException>(() => On(_desk).UnlockAsync(VaultTestData.Passphrase, Ct));
    }

    [Fact]
    public async Task A_machine_that_never_saw_a_newer_revision_accepts_the_current_one()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);
        await On(_desk).UpdateAsync(d => Add(d, "personal"), Ct);

        var unlocked = await On(_laptop).UnlockAsync(VaultTestData.Passphrase, Ct);

        Assert.Equal(2, unlocked.MailAccounts.Count);
        Assert.Equal(2, _laptop.HighestRevision(_laptop.Key!));
    }

    [Fact]
    public async Task Lock_forgets_the_key()
    {
        await On(_desk).CreateAsync(VaultTestData.Passphrase, d => Add(d, "work"), Ct);

        Assert.True(On(_desk).Lock());
        Assert.False(On(_desk).Lock());
        Assert.Equal(VaultState.Locked, (await On(_desk).StatusAsync(Ct)).State);
    }

    [Fact]
    public async Task Unknown_top_level_fields_written_by_a_newer_agent_survive_an_edit()
    {
        var key = VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations);
        var plaintext = """{"v":1,"mailAccounts":[],"calendars":[{"name":"home"}]}"""u8.ToArray();
        _server.Stored = new RemoteVault(1, VaultCrypto.Encrypt(plaintext, key, 1));
        _desk.Key = key;

        await On(_desk).UpdateAsync(d => Add(d, "work"), Ct);

        var decrypted = JsonNode.Parse(VaultCrypto.Decrypt(_server.Stored.Blob, key, _server.Stored.Revision))!;
        Assert.Equal("home", decrypted["calendars"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("work", decrypted["mailAccounts"]![0]!["name"]!.GetValue<string>());
    }
}
