using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maiordomus.Agent.Infrastructure.Vault;

/// <summary>
/// A key derived from the user's vault passphrase, with the KDF parameters it was derived with. The salt and
/// iteration count travel in every envelope, so any machine holding the passphrase can derive the same key.
/// </summary>
internal sealed class VaultKey(byte[] key, byte[] salt, int iterations)
{
    public byte[] Key { get; } = key;

    public byte[] Salt { get; } = salt;

    public int Iterations { get; } = iterations;

    /// <summary>True when <paramref name="salt"/> and <paramref name="iterations"/> are the ones this key was derived with.</summary>
    public bool Matches(byte[] salt, int iterations) =>
        iterations == Iterations && CryptographicOperations.FixedTimeEquals(salt, Salt);

    /// <summary>Never print key material, even by accident in a log line.</summary>
    public override string ToString() => "VaultKey(***)";
}

/// <summary>A vault problem the user can act on; the message says what to do and never contains secrets.</summary>
internal class VaultException(string message) : Exception(message);

/// <summary>The key cannot open this envelope: wrong passphrase, a vault re-created elsewhere, or a modified blob.</summary>
internal sealed class VaultKeyMismatchException(string message) : VaultException(message);

/// <summary>
/// Client-side encryption of the vault document. Key: PBKDF2-HMAC-SHA256 (600,057 iterations for new vaults, 16-byte random salt,
/// 32-byte key) from the NFC-normalized passphrase. Cipher: AES-256-GCM with a fresh random 12-byte nonce per write, a
/// 16-byte tag and associated data <c>maiordomus-vault-v1|rev=&lt;n&gt;</c> binding the ciphertext to the server revision it
/// is stored under, so the server cannot replay an old blob under a newer revision number.
/// Only framework primitives; nothing here is home-made cryptography.
/// The envelope is JSON with base64 fields:
/// <c>{ "v": 1, "kdf": { "alg": "pbkdf2-sha256", "iterations": n, "salt": b64 }, "nonce": b64, "ciphertext": b64, "tag": b64 }</c>.
/// </summary>
internal static class VaultCrypto
{
    public const int Version = 1;
    public const string KdfAlgorithm = "pbkdf2-sha256";
    /// <summary>Iterations for a new vault. Existing vaults keep the count recorded in their envelope.</summary>
    public const int DefaultIterations = 600_057;

    /// <summary>
    /// Bounds accepted when reading an envelope (the count itself always comes from the envelope's <c>kdf.iterations</c>).
    /// The floor stops a tampered server blob from downgrading the KDF, i.e. making this machine derive a weak key from the
    /// passphrase; the ceiling stops one from freezing it for minutes.
    /// </summary>
    public const int MinIterations = 600_000;
    public const int MaxIterations = 3_000_000;

    public const int SaltBytes = 16;
    public const int KeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    /// <summary>The associated data for the ciphertext stored as <paramref name="revision"/>.</summary>
    public static byte[] AssociatedData(int revision) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"maiordomus-vault-v1|rev={revision}"));

    /// <summary>
    /// The passphrase in Unicode NFC, so the same typed text derives the same key whatever form the keyboard or OS produced
    /// (macOS input often yields decomposed NFD). ASCII is already NFC.
    /// </summary>
    public static string NormalizePassphrase(string passphrase)
    {
        try
        {
            return passphrase.Normalize(NormalizationForm.FormC);
        }
        catch (PlatformNotSupportedException) when (Ascii.IsValid(passphrase))
        {
            return passphrase;
        }
        catch (PlatformNotSupportedException)
        {
            throw new VaultException("This system cannot normalize Unicode text; use a passphrase of plain ASCII characters.");
        }
    }

    /// <summary>A key for a brand-new vault: fresh random salt.</summary>
    public static VaultKey CreateKey(string passphrase, int iterations = DefaultIterations) =>
        DeriveKey(passphrase, RandomNumberGenerator.GetBytes(SaltBytes), iterations);

    public static VaultKey DeriveKey(string passphrase, byte[] salt, int iterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        if (salt.Length != SaltBytes)
        {
            throw new ArgumentException($"The salt must be {SaltBytes} bytes.", nameof(salt));
        }

        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations));
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(NormalizePassphrase(passphrase), salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
        return new VaultKey(key, (byte[])salt.Clone(), iterations);
    }

    /// <summary>
    /// Derives the key for an existing vault from its envelope's KDF parameters and checks it really opens it as stored under
    /// <paramref name="revision"/>. Throws <see cref="VaultKeyMismatchException"/> for a wrong passphrase.
    /// </summary>
    public static VaultKey Unlock(string envelope, string passphrase, int revision)
    {
        var parsed = Parse(envelope);
        var key = DeriveKey(passphrase, parsed.Salt, parsed.Iterations);
        var plaintext = Decrypt(parsed, key, revision);
        CryptographicOperations.ZeroMemory(plaintext);
        return key;
    }

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> with a fresh nonce for storage as <paramref name="revision"/> (the revision the
    /// server assigns to this write: the expected revision + 1); the envelope carries the key's KDF parameters.
    /// </summary>
    public static string Encrypt(ReadOnlySpan<byte> plaintext, VaultKey key, int revision)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];
        using (var aes = new AesGcm(key.Key, TagBytes))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(revision));
        }

        var envelope = new JsonObject
        {
            ["v"] = Version,
            ["kdf"] = new JsonObject
            {
                ["alg"] = KdfAlgorithm,
                ["iterations"] = key.Iterations,
                ["salt"] = Convert.ToBase64String(key.Salt),
            },
            ["nonce"] = Convert.ToBase64String(nonce),
            ["ciphertext"] = Convert.ToBase64String(ciphertext),
            ["tag"] = Convert.ToBase64String(tag),
        };
        return envelope.ToJsonString();
    }

    /// <summary>
    /// The plaintext of <paramref name="envelope"/> stored as <paramref name="revision"/>. Throws
    /// <see cref="VaultKeyMismatchException"/> when the key was derived with other KDF parameters (the vault was re-created)
    /// or the tag does not verify (wrong key, tampering, or a blob replayed under another revision), and
    /// <see cref="VaultException"/> when the envelope is malformed. The caller should zero the result after use.
    /// </summary>
    public static byte[] Decrypt(string envelope, VaultKey key, int revision) => Decrypt(Parse(envelope), key, revision);

    /// <summary>The KDF parameters of an envelope, after validating its whole shape.</summary>
    public static VaultEnvelope Parse(string envelope)
    {
        try
        {
            using var document = JsonDocument.Parse(envelope);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version))
            {
                throw Malformed();
            }

            if (version != Version)
            {
                throw new VaultException($"The vault was written by a newer agent (format {version}). Update this agent: maiordomus-agent update");
            }

            if (!root.TryGetProperty("kdf", out var kdf) || kdf.ValueKind != JsonValueKind.Object
                || String(kdf, "alg") != KdfAlgorithm
                || !kdf.TryGetProperty("iterations", out var iterationsElement) || iterationsElement.ValueKind != JsonValueKind.Number
                || !iterationsElement.TryGetInt32(out var iterations) || iterations is < MinIterations or > MaxIterations)
            {
                throw Malformed();
            }

            var salt = Bytes(kdf, "salt", SaltBytes);
            var nonce = Bytes(root, "nonce", NonceBytes);
            var tag = Bytes(root, "tag", TagBytes);
            var ciphertext = Bytes(root, "ciphertext", expectedLength: null);
            return new VaultEnvelope(iterations, salt, nonce, ciphertext, tag);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw Malformed();
        }
    }

    private static byte[] Decrypt(VaultEnvelope envelope, VaultKey key, int revision)
    {
        if (!key.Matches(envelope.Salt, envelope.Iterations))
        {
            throw new VaultKeyMismatchException(
                "The vault was created again (with a new passphrase) since this machine was unlocked. Run: maiordomus-agent vault unlock");
        }

        var plaintext = new byte[envelope.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key.Key, TagBytes);
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, AssociatedData(revision));
            return plaintext;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new VaultKeyMismatchException(
                "The vault cannot be decrypted: wrong passphrase, or the stored vault was modified or replayed under another revision.");
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[] Bytes(JsonElement element, string name, int? expectedLength)
    {
        var bytes = Convert.FromBase64String(String(element, name) ?? throw Malformed());
        return expectedLength is { } length && bytes.Length != length ? throw Malformed() : bytes;
    }

    private static VaultException Malformed() => new("The stored vault is not a valid vault envelope.");
}

internal sealed record VaultEnvelope(int Iterations, byte[] Salt, byte[] Nonce, byte[] Ciphertext, byte[] Tag);
