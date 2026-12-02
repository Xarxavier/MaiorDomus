using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Infrastructure.Vault;

public class VaultCryptoTests
{
    private static readonly byte[] Plaintext = Encoding.UTF8.GetBytes("""{"mailAccounts":[{"password":"hunter2-very-secret"}]}""");

    private const int Revision = 3;

    private static VaultKey NewKey(string passphrase = VaultTestData.Passphrase) => VaultCrypto.CreateKey(passphrase, VaultTestData.Iterations);

    [Fact]
    public void Encrypt_then_decrypt_returns_the_plaintext()
    {
        var key = NewKey();

        var envelope = VaultCrypto.Encrypt(Plaintext, key, Revision);

        Assert.Equal(Plaintext, VaultCrypto.Decrypt(envelope, key, Revision));
    }

    [Fact]
    public void The_envelope_has_the_documented_shape_and_no_plaintext()
    {
        var key = NewKey();

        var envelope = VaultCrypto.Encrypt(Plaintext, key, Revision);

        var root = JsonDocument.Parse(envelope).RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("pbkdf2-sha256", root.GetProperty("kdf").GetProperty("alg").GetString());
        Assert.Equal(VaultTestData.Iterations, root.GetProperty("kdf").GetProperty("iterations").GetInt32());
        Assert.Equal(16, Convert.FromBase64String(root.GetProperty("kdf").GetProperty("salt").GetString()!).Length);
        Assert.Equal(12, Convert.FromBase64String(root.GetProperty("nonce").GetString()!).Length);
        Assert.Equal(16, Convert.FromBase64String(root.GetProperty("tag").GetString()!).Length);
        Assert.Equal(Plaintext.Length, Convert.FromBase64String(root.GetProperty("ciphertext").GetString()!).Length);
        Assert.DoesNotContain("hunter2", envelope);
        Assert.DoesNotContain(Convert.ToBase64String(key.Key), envelope);
    }

    [Fact]
    public void A_new_key_uses_600057_iterations_by_default_and_a_random_salt()
    {
        var first = VaultCrypto.CreateKey(VaultTestData.Passphrase);
        var second = VaultCrypto.CreateKey(VaultTestData.Passphrase);

        Assert.Equal(600_057, first.Iterations);
        Assert.Equal(32, first.Key.Length);
        Assert.NotEqual(first.Salt, second.Salt);
        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public void Every_write_uses_a_fresh_nonce_and_keeps_the_salt()
    {
        var key = NewKey();

        var first = JsonNode.Parse(VaultCrypto.Encrypt(Plaintext, key, Revision))!;
        var second = JsonNode.Parse(VaultCrypto.Encrypt(Plaintext, key, Revision))!;

        Assert.NotEqual(first["nonce"]!.GetValue<string>(), second["nonce"]!.GetValue<string>());
        Assert.NotEqual(first["ciphertext"]!.GetValue<string>(), second["ciphertext"]!.GetValue<string>());
        Assert.Equal(first["kdf"]!["salt"]!.GetValue<string>(), second["kdf"]!["salt"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(key.Salt), first["kdf"]!["salt"]!.GetValue<string>());
    }

    [Fact]
    public void Unlock_derives_the_same_key_from_the_passphrase_and_the_envelope()
    {
        var key = NewKey();
        var envelope = VaultCrypto.Encrypt(Plaintext, key, Revision);

        var unlocked = VaultCrypto.Unlock(envelope, VaultTestData.Passphrase, Revision);

        Assert.Equal(key.Key, unlocked.Key);
        Assert.Equal(key.Salt, unlocked.Salt);
        Assert.Equal(Plaintext, VaultCrypto.Decrypt(envelope, unlocked, Revision));
    }

    [Fact]
    public void A_wrong_passphrase_fails_cleanly()
    {
        var envelope = VaultCrypto.Encrypt(Plaintext, NewKey(), Revision);

        var error = Assert.Throws<VaultKeyMismatchException>(() => VaultCrypto.Unlock(envelope, "not the passphrase", Revision));

        Assert.Contains("wrong passphrase", error.Message);
    }

    [Theory]
    [InlineData("ciphertext")]
    [InlineData("tag")]
    [InlineData("nonce")]
    public void A_modified_envelope_fails_cleanly(string field)
    {
        var key = NewKey();
        var envelope = JsonNode.Parse(VaultCrypto.Encrypt(Plaintext, key, Revision))!;
        var bytes = Convert.FromBase64String(envelope[field]!.GetValue<string>());
        bytes[0] ^= 0x01;
        envelope[field] = Convert.ToBase64String(bytes);

        Assert.Throws<VaultKeyMismatchException>(() => VaultCrypto.Decrypt(envelope.ToJsonString(), key, Revision));
    }

    [Fact]
    public void A_key_from_another_salt_is_reported_as_a_re_created_vault()
    {
        var envelope = VaultCrypto.Encrypt(Plaintext, NewKey(), Revision);

        var error = Assert.Throws<VaultKeyMismatchException>(() => VaultCrypto.Decrypt(envelope, NewKey(), Revision));

        Assert.Contains("vault unlock", error.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"v":1}""")]
    [InlineData("""{"v":1,"kdf":{"alg":"pbkdf2-sha1","iterations":600000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"nonce":"AAAAAAAAAAAAAAAA","ciphertext":"","tag":"AAAAAAAAAAAAAAAAAAAAAA=="}""")]
    [InlineData("""{"v":1,"kdf":{"alg":"pbkdf2-sha256","iterations":1000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"nonce":"AAAAAAAAAAAAAAAA","ciphertext":"","tag":"AAAAAAAAAAAAAAAAAAAAAA=="}""")]
    [InlineData("""{"v":1,"kdf":{"alg":"pbkdf2-sha256","iterations":600000,"salt":"AAAA"},"nonce":"AAAAAAAAAAAAAAAA","ciphertext":"","tag":"AAAAAAAAAAAAAAAAAAAAAA=="}""")]
    [InlineData("""{"v":1,"kdf":{"alg":"pbkdf2-sha256","iterations":600000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"nonce":"AAAA","ciphertext":"","tag":"AAAAAAAAAAAAAAAAAAAAAA=="}""")]
    [InlineData("""{"v":1,"kdf":{"alg":"pbkdf2-sha256","iterations":600000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"nonce":"AAAAAAAAAAAAAAAA","ciphertext":"!!","tag":"AAAAAAAAAAAAAAAAAAAAAA=="}""")]
    public void Malformed_or_weakened_envelopes_are_refused_before_any_key_derivation(string envelope)
    {
        var error = Assert.Throws<VaultException>(() => VaultCrypto.Parse(envelope));

        Assert.IsNotType<VaultKeyMismatchException>(error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100_000)]
    [InlineData(599_999)]
    public void A_downgraded_iteration_count_is_refused_even_with_valid_ciphertext(int iterations)
    {
        // A tampered blob that lowers kdf.iterations must never make this machine derive a weak key.
        var envelope = JsonNode.Parse(VaultCrypto.Encrypt(Plaintext, NewKey(), Revision))!;
        envelope["kdf"]!["iterations"] = iterations;

        Assert.Throws<VaultException>(() => VaultCrypto.Parse(envelope.ToJsonString()));
        Assert.Throws<VaultException>(() => VaultCrypto.Unlock(envelope.ToJsonString(), VaultTestData.Passphrase, Revision));
    }

    [Fact]
    public void Decryption_uses_the_iteration_count_recorded_in_the_envelope()
    {
        // A vault written with another (valid) count, e.g. by an older or newer agent, still opens.
        var key = VaultCrypto.CreateKey(VaultTestData.Passphrase, 700_000);
        var envelope = VaultCrypto.Encrypt(Plaintext, key, Revision);

        var unlocked = VaultCrypto.Unlock(envelope, VaultTestData.Passphrase, Revision);

        Assert.Equal(700_000, VaultCrypto.Parse(envelope).Iterations);
        Assert.Equal(700_000, unlocked.Iterations);
        Assert.Equal(Plaintext, VaultCrypto.Decrypt(envelope, unlocked, Revision));
    }

    [Fact]
    public void A_newer_format_asks_to_update_the_agent()
    {
        var error = Assert.Throws<VaultException>(() => VaultCrypto.Parse("""{"v":2}"""));

        Assert.Contains("maiordomus-agent update", error.Message);
    }

    [Fact]
    public void A_blob_replayed_under_another_revision_fails()
    {
        var key = NewKey();
        var envelope = VaultCrypto.Encrypt(Plaintext, key, 2);

        Assert.Throws<VaultKeyMismatchException>(() => VaultCrypto.Decrypt(envelope, key, 5));
        Assert.Equal(Plaintext, VaultCrypto.Decrypt(envelope, key, 2));
    }

    [Fact]
    public void The_associated_data_binds_the_revision()
    {
        Assert.Equal("maiordomus-vault-v1|rev=7"u8.ToArray(), VaultCrypto.AssociatedData(7));
    }

    [Fact]
    public void Nfc_and_nfd_spellings_of_a_passphrase_derive_the_same_key()
    {
        var salt = new byte[VaultCrypto.SaltBytes];
        const string composed = "caf\u00E9 cr\u00E8me br\u00FBl\u00E9e";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        Assert.NotEqual(composed, decomposed);

        var fromNfc = VaultCrypto.DeriveKey(composed, salt, VaultTestData.Iterations);
        var fromNfd = VaultCrypto.DeriveKey(decomposed, salt, VaultTestData.Iterations);

        Assert.Equal(fromNfc.Key, fromNfd.Key);
    }

    [Theory]
    [InlineData(3_000_001)]
    [InlineData(10_000_000)]
    public void Iteration_counts_above_the_ceiling_are_refused(int iterations)
    {
        var envelope = JsonNode.Parse(VaultCrypto.Encrypt(Plaintext, NewKey(), Revision))!;
        envelope["kdf"]!["iterations"] = iterations;

        Assert.Throws<VaultException>(() => VaultCrypto.Parse(envelope.ToJsonString()));
    }

    [Fact]
    public void The_key_never_prints_its_material()
    {
        var key = NewKey();

        Assert.Equal("VaultKey(***)", key.ToString());
    }
}
