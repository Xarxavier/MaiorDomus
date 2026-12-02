using System.Security.Cryptography;

namespace Maiordomus.Agent.Infrastructure.Vault;

/// <summary>No vault is stored for this user yet.</summary>
internal sealed class VaultNotFoundException()
    : VaultException("No vault yet. Add a mail account to create it: maiordomus-agent mail add");

/// <summary>A vault exists but this machine has no key for it.</summary>
internal sealed class VaultLockedException()
    : VaultException("The vault is locked on this machine. Run: maiordomus-agent vault unlock");

/// <summary>The server returned an older revision than this machine already opened: possibly a rollback.</summary>
internal sealed class VaultRollbackException(int served, int highest)
    : VaultException($"The server returned an older vault (revision {served}) than this machine already opened (revision {highest}). "
        + "Refusing it: the server may be replaying old data. If you reset the vault on purpose, run 'maiordomus-agent vault unlock' with the new passphrase.");

internal enum VaultState
{
    /// <summary>The user has no vault yet.</summary>
    None,

    /// <summary>A vault exists; this machine has no key.</summary>
    Locked,

    /// <summary>This machine has a key, but it does not open the stored vault (re-created or modified).</summary>
    KeyMismatch,
    Unlocked,
}

internal sealed record VaultStatus(VaultState State, int MailAccounts = 0);

/// <summary>
/// The vault workflow on this machine: read and decrypt with the cached key, unlock (derive and cache the key from the
/// passphrase), and read-modify-write with optimistic concurrency. Every write re-encrypts with the same key (same salt
/// and iterations, fresh nonce), so keys cached on the user's other machines stay valid. Each ciphertext is bound to the
/// revision it is stored under, and this machine refuses a revision lower than the highest it has opened (rollback).
/// </summary>
/// <param name="iterations">PBKDF2 iterations for a new vault; tests lower it, production uses the default.</param>
internal sealed class VaultRepository(IVaultRemote remote, IVaultKeyStore keys, int iterations = VaultCrypto.DefaultIterations)
{
    public async Task<VaultStatus> StatusAsync(CancellationToken ct)
    {
        var stored = await remote.GetAsync(ct);
        if (stored is null)
        {
            return new VaultStatus(VaultState.None);
        }

        if (keys.Load() is not { } key)
        {
            return new VaultStatus(VaultState.Locked);
        }

        try
        {
            return new VaultStatus(VaultState.Unlocked, Open(stored, key).MailAccounts.Count);
        }
        catch (VaultKeyMismatchException)
        {
            return new VaultStatus(VaultState.KeyMismatch);
        }
    }

    /// <summary>
    /// The decrypted vault. Throws <see cref="VaultNotFoundException"/>, <see cref="VaultLockedException"/>,
    /// <see cref="VaultKeyMismatchException"/> or <see cref="VaultRollbackException"/>.
    /// </summary>
    public async Task<VaultDocument> ReadAsync(CancellationToken ct)
    {
        var stored = await remote.GetAsync(ct) ?? throw new VaultNotFoundException();
        var key = keys.Load() ?? throw new VaultLockedException();
        return Open(stored, key);
    }

    /// <summary>
    /// Derives the key from <paramref name="passphrase"/>, checks it opens the stored vault and caches it on this
    /// machine. Nothing is cached when the passphrase is wrong.
    /// </summary>
    public async Task<VaultDocument> UnlockAsync(string passphrase, CancellationToken ct)
    {
        var stored = await remote.GetAsync(ct) ?? throw new VaultNotFoundException();
        var key = VaultCrypto.Unlock(stored.Blob, passphrase, stored.Revision);
        var document = Open(stored, key);
        keys.Save(key);
        return document;
    }

    public bool Lock() => keys.Delete();

    /// <summary>True when the user has a vault on the server (whether or not this machine can open it).</summary>
    public async Task<bool> ExistsAsync(CancellationToken ct) => await remote.GetAsync(ct) is not null;

    /// <summary>
    /// Creates the vault with a new key from <paramref name="passphrase"/> and caches the key. Fails when another
    /// machine created one meanwhile, because that one has another salt (and maybe another passphrase).
    /// </summary>
    public async Task<VaultDocument> CreateAsync(string passphrase, Func<VaultDocument, VaultDocument> change, CancellationToken ct)
    {
        var key = VaultCrypto.CreateKey(passphrase, iterations);
        var document = change(VaultDocument.Empty());
        if (!await WriteAsync(0, document, key, ct))
        {
            throw new VaultException("Another machine created the vault meanwhile. Run 'maiordomus-agent vault unlock' with its passphrase, then try again.");
        }

        keys.Save(key);
        return document;
    }

    /// <summary>
    /// Replaces whatever vault is stored (even one nobody can open any more) with an empty one under a new key from
    /// <paramref name="passphrase"/>, and caches that key. The way out of a forgotten passphrase: the old accounts are
    /// gone and every other machine must unlock again with the new passphrase.
    /// </summary>
    public async Task ResetAsync(string passphrase, CancellationToken ct)
    {
        var key = VaultCrypto.CreateKey(passphrase, iterations);
        var current = await remote.GetAsync(ct);
        if (!await WriteAsync(current?.Revision ?? 0, VaultDocument.Empty(), key, ct))
        {
            throw new VaultException("Another machine changed the vault at the same time; nothing was reset. Try again.");
        }

        keys.Save(key);
    }

    /// <summary>
    /// Fetches the latest vault, applies <paramref name="change"/> to it and writes it back on that revision. When another
    /// machine wrote first it re-reads and applies the change once more on the newer content; a second conflict gives up.
    /// </summary>
    public async Task<VaultDocument> UpdateAsync(Func<VaultDocument, VaultDocument> change, CancellationToken ct)
    {
        var key = keys.Load() ?? throw new VaultLockedException();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var stored = await remote.GetAsync(ct) ?? throw new VaultNotFoundException();
            var document = change(Open(stored, key));
            if (await WriteAsync(stored.Revision, document, key, ct))
            {
                return document;
            }
        }

        throw new VaultException("Another machine kept changing the vault at the same time. Try again.");
    }

    private VaultDocument Open(RemoteVault stored, VaultKey key)
    {
        var highest = keys.HighestRevision(key);
        if (stored.Revision < highest)
        {
            throw new VaultRollbackException(stored.Revision, highest);
        }

        var document = VaultDocument.FromUtf8(VaultCrypto.Decrypt(stored.Blob, key, stored.Revision));
        keys.RecordRevision(key, stored.Revision);
        return document;
    }

    /// <summary>Encrypts for the revision this write creates (expected + 1) and stores it; false on a conflict.</summary>
    private async Task<bool> WriteAsync(int expectedRevision, VaultDocument document, VaultKey key, CancellationToken ct)
    {
        var revision = expectedRevision + 1;
        var plaintext = document.ToUtf8();
        string envelope;
        try
        {
            envelope = VaultCrypto.Encrypt(plaintext, key, revision);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (await remote.PutAsync(expectedRevision, envelope, ct) is null)
        {
            return false;
        }

        keys.RecordRevision(key, revision);
        return true;
    }
}
