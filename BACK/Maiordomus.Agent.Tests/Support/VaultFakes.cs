using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Mail;
using Maiordomus.Agent.Infrastructure.Vault;

namespace Maiordomus.Agent.Tests.Support;

/// <summary>The server's vault endpoints in memory: one blob with a revision, optimistic concurrency like the real one.</summary>
internal sealed class InMemoryVaultRemote : IVaultRemote
{
    public RemoteVault? Stored { get; set; }

    public List<int> PutRevisions { get; } = [];

    /// <summary>Runs before a write is checked, to simulate another machine writing in between.</summary>
    public Action<InMemoryVaultRemote>? BeforePut { get; set; }

    public Task<RemoteVault?> GetAsync(CancellationToken ct) => Task.FromResult(Stored);

    public Task<int?> PutAsync(int expectedRevision, string blob, CancellationToken ct)
    {
        PutRevisions.Add(expectedRevision);
        BeforePut?.Invoke(this);
        if ((Stored?.Revision ?? 0) != expectedRevision)
        {
            return Task.FromResult<int?>(null);
        }

        Stored = new RemoteVault(expectedRevision + 1, blob);
        return Task.FromResult<int?>(Stored.Revision);
    }
}

/// <summary>One machine's key cache, in memory.</summary>
internal sealed class InMemoryKeyStore : IVaultKeyStore
{
    private readonly Dictionary<string, int> _highest = [];

    public VaultKey? Key { get; set; }

    public int HighestRevision(VaultKey key) => _highest.GetValueOrDefault(Convert.ToBase64String(key.Salt));

    public void RecordRevision(VaultKey key, int revision)
    {
        var salt = Convert.ToBase64String(key.Salt);
        _highest[salt] = Math.Max(revision, _highest.GetValueOrDefault(salt));
    }

    public VaultKey? Load() => Key;

    public void Save(VaultKey key) => Key = key;

    public bool Delete()
    {
        var had = Key is not null;
        Key = null;
        return had;
    }
}

/// <summary>Answers questions from a script, in order, and records which ones were secret.</summary>
internal sealed class ScriptedPrompt(params string?[] answers) : IPrompt
{
    private readonly Queue<string?> _answers = new(answers);

    public List<string> Questions { get; } = [];

    public List<string> SecretQuestions { get; } = [];

    public string? Ask(string question, string? defaultValue = null)
    {
        Questions.Add(question);
        var answer = _answers.Count > 0 ? _answers.Dequeue() : null;
        return answer is "" ? defaultValue ?? string.Empty : answer;
    }

    public string? AskSecret(string question)
    {
        Questions.Add(question);
        SecretQuestions.Add(question);
        return _answers.Count > 0 ? _answers.Dequeue() : null;
    }
}

/// <summary>A mailbox in memory; records what was asked and never changes anything (there is nothing to change).</summary>
internal sealed class FakeMailConnector : IMailConnector
{
    public List<string> Folders { get; set; } = ["INBOX", "Sent"];

    public List<MailSummary> Messages { get; set; } = [];

    public MailMessageView? Message { get; set; }

    public MailAccessException? ConnectError { get; set; }

    public List<MailAccount> Connected { get; } = [];

    public List<(string Folder, MailSearchCriteria Criteria, int Limit)> Searches { get; } = [];

    public List<(string Folder, uint Uid)> Reads { get; } = [];

    public int Disposed { get; private set; }

    /// <summary>Runs when a connection is opened, before any mail content exists (to observe what happened first).</summary>
    public Action? OnConnect { get; set; }

    public Task<IMailSession> ConnectAsync(MailAccount account, CancellationToken ct)
    {
        OnConnect?.Invoke();
        if (ConnectError is not null)
        {
            throw ConnectError;
        }

        Connected.Add(account);
        return Task.FromResult<IMailSession>(new Session(this));
    }

    private sealed class Session(FakeMailConnector owner) : IMailSession
    {
        public Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(owner.Folders);

        public Task<IReadOnlyList<MailSummary>> SearchAsync(string folder, MailSearchCriteria criteria, int limit, CancellationToken ct)
        {
            owner.Searches.Add((folder, criteria, limit));
            return Task.FromResult<IReadOnlyList<MailSummary>>(owner.Messages);
        }

        public Task<MailMessageView?> ReadAsync(string folder, uint uid, CancellationToken ct)
        {
            owner.Reads.Add((folder, uid));
            return Task.FromResult(owner.Message?.Uid == uid ? owner.Message : null);
        }

        public ValueTask DisposeAsync()
        {
            owner.Disposed++;
            return ValueTask.CompletedTask;
        }
    }
}

internal static class VaultTestData
{
    /// <summary>The lowest iteration count the envelope accepts, to keep key derivation fast in tests.</summary>
    public const int Iterations = VaultCrypto.MinIterations;

    public const string Passphrase = "correct horse battery staple";

    public static MailAccount Work(string password = "s3cret-pass") =>
        new("work", "imap.example.com", 993, MailAccounts.Ssl, "ana@example.com", password);
}
