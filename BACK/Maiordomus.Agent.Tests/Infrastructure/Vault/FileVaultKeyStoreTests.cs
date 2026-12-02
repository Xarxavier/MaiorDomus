using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Infrastructure.Vault;

public sealed class FileVaultKeyStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "maiordomus-vault-tests-" + Guid.NewGuid().ToString("N"));

    private FileVaultKeyStore Store => new(Path.Combine(_directory, FileVaultKeyStore.FileName));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Without_a_file_the_machine_is_locked()
    {
        Assert.Null(Store.Load());
        Assert.False(Store.Delete());
    }

    [Fact]
    public void A_saved_key_loads_back_with_its_kdf_parameters()
    {
        var key = VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations);

        Store.Save(key);
        var loaded = Store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(key.Key, loaded.Key);
        Assert.Equal(key.Salt, loaded.Salt);
        Assert.Equal(key.Iterations, loaded.Iterations);
    }

    [Fact]
    public void The_file_never_holds_the_raw_key_on_windows_and_is_owner_only_elsewhere()
    {
        var key = VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations);

        Store.Save(key);

        var text = File.ReadAllText(Store.Path);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("dpapi-currentuser", text);
            Assert.DoesNotContain(Convert.ToBase64String(key.Key), text);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Store.Path));
        }

        Assert.DoesNotContain(VaultTestData.Passphrase, text);
    }

    [Fact]
    public void The_highest_revision_is_kept_per_salt_never_lowered_and_survives_delete()
    {
        var key = VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations);
        var other = VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations);
        Store.Save(key);

        Store.RecordRevision(key, 4);
        Store.RecordRevision(key, 2);
        Store.Delete();

        Assert.Equal(4, Store.HighestRevision(key));
        Assert.Equal(0, Store.HighestRevision(other));
    }

    [Fact]
    public void Delete_removes_the_key()
    {
        Store.Save(VaultCrypto.CreateKey(VaultTestData.Passphrase, VaultTestData.Iterations));

        Assert.True(Store.Delete());
        Assert.Null(Store.Load());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"v":1,"protection":"something-else","salt":"AAAAAAAAAAAAAAAAAAAAAA==","iterations":600000,"key":"AAAA"}""")]
    public void An_unreadable_cache_counts_as_locked(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store.Path, content);

        Assert.Null(Store.Load());
    }
}
