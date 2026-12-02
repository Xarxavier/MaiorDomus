using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Infrastructure.Vault;

/// <summary>Where this machine keeps the derived vault key after <c>vault unlock</c>.</summary>
internal interface IVaultKeyStore
{
    /// <summary>The cached key, or null when this machine is locked (or the cache cannot be read any more).</summary>
    VaultKey? Load();

    void Save(VaultKey key);

    /// <summary>Forgets the key; true when there was one.</summary>
    bool Delete();

    /// <summary>
    /// The highest vault revision this machine has opened with <paramref name="key"/> (0 when none). Tracked per key salt,
    /// so a reset vault (new salt) starts over. It survives <see cref="Delete"/>: locking does not reopen a rollback.
    /// </summary>
    int HighestRevision(VaultKey key);

    /// <summary>Raises <see cref="HighestRevision"/> to <paramref name="revision"/>; never lowers it.</summary>
    void RecordRevision(VaultKey key, int revision);
}

/// <summary>
/// The derived key (never the passphrase) in <c>vault-key.json</c> next to the agent configuration. On Windows the key
/// material is encrypted with DPAPI for the current user, so another account or a copy of the file on another machine
/// cannot use it; elsewhere the file is created owner-only (0600) like the configuration that holds the token.
/// </summary>
internal sealed class FileVaultKeyStore(string path) : IVaultKeyStore
{
    public const string FileName = "vault-key.json";
    public const string StateFileName = "vault-state.json";

    private const string Dpapi = "dpapi-currentuser";
    private const string None = "file-permissions";

    /// <summary>Binds DPAPI blobs to this purpose, so another program's protected data is never mistaken for a key.</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("maiordomus-vault-key-v1");

    public string Path { get; } = path;

    /// <summary>Not secret (a salt and a number), kept apart from the key so locking keeps it.</summary>
    public string StatePath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, StateFileName);

    public static FileVaultKeyStore For(AgentConfigStore store) => new(System.IO.Path.Combine(store.Directory, FileName));

    public VaultKey? Load()
    {
        if (!File.Exists(Path))
        {
            return null;
        }

        byte[]? material = null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path));
            var root = document.RootElement;
            var protection = root.GetProperty("protection").GetString();
            var data = Convert.FromBase64String(root.GetProperty("key").GetString() ?? string.Empty);
            material = protection switch
            {
                Dpapi when OperatingSystem.IsWindows() => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser),
                None when !OperatingSystem.IsWindows() => data,
                _ => null,
            };
            if (material is not { Length: VaultCrypto.KeyBytes })
            {
                return null;
            }

            var salt = Convert.FromBase64String(root.GetProperty("salt").GetString() ?? string.Empty);
            var iterations = root.GetProperty("iterations").GetInt32();
            return salt.Length == VaultCrypto.SaltBytes ? new VaultKey((byte[])material.Clone(), salt, iterations) : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or CryptographicException or IOException)
        {
            // Unreadable cache (another Windows user, a profile restore, a hand edit): treated as locked.
            return null;
        }
        finally
        {
            if (material is not null)
            {
                CryptographicOperations.ZeroMemory(material);
            }
        }
    }

    public void Save(VaultKey key)
    {
        var (protection, data) = OperatingSystem.IsWindows()
            ? (Dpapi, ProtectedData.Protect(key.Key, Entropy, DataProtectionScope.CurrentUser))
            : (None, key.Key);
        var json = new JsonObject
        {
            ["v"] = 1,
            ["protection"] = protection,
            ["salt"] = Convert.ToBase64String(key.Salt),
            ["iterations"] = key.Iterations,
            ["key"] = Convert.ToBase64String(data),
        }.ToJsonString();

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        // Write then move, like the config file: never a half-written key file, and the temp file is created owner-only.
        var temp = Path + ".tmp";
        File.Delete(temp);
        PrivateFile.Write(temp, json);
        File.Move(temp, Path, overwrite: true);
    }

    public int HighestRevision(VaultKey key)
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return 0;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(StatePath));
            var root = document.RootElement;
            return root.GetProperty("salt").GetString() == Convert.ToBase64String(key.Salt)
                ? root.GetProperty("highestRevision").GetInt32()
                : 0;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
        {
            // An unreadable state file only loses rollback protection until the next successful read rewrites it.
            return 0;
        }
    }

    /// <summary>How long a writer waits for the state lock (the hooks server and a CLI command can write at once).</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private static readonly object LocalLock = new();

    /// <summary>
    /// Raises the recorded revision, never lowers it. Serialized within the process and across processes (a lock file next
    /// to the state), re-read under the lock, written to a unique temporary file and moved into place atomically.
    /// Throws <see cref="IOException"/> when the lock cannot be obtained.
    /// </summary>
    public void RecordRevision(VaultKey key, int revision)
    {
        if (revision <= HighestRevision(key))
        {
            return;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StatePath)!);
        lock (LocalLock)
        {
            using var _ = AcquireStateLock();
            if (revision <= HighestRevision(key))
            {
                return;
            }

            var json = new JsonObject
            {
                ["v"] = 1,
                ["salt"] = Convert.ToBase64String(key.Salt),
                ["highestRevision"] = revision,
            }.ToJsonString();
            var temp = $"{StatePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                PrivateFile.Write(temp, json);
                File.Move(temp, StatePath, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }

    private FileStream AcquireStateLock()
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            try
            {
                return new FileStream(StatePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException("The vault state lock could not be obtained.", ex);
            }
        }
    }

    public bool Delete()
    {
        if (!File.Exists(Path))
        {
            return false;
        }

        File.Delete(Path);
        return true;
    }
}
