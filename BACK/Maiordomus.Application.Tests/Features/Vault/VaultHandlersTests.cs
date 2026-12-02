using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Vault.GetVault;
using Maiordomus.Application.Features.Vault.SaveVault;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Tests.Features.Vault;

public class VaultHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SaveVaultResponse> SaveAsync(Guid user, int expected, string? blob, MaiordomusDbContext? db = null) =>
        new SaveVaultHandler(db ?? _db.New(), _clock).ExecuteAsync(Ct, new SaveVaultRequest(user, expected, blob));

    private Task<GetVaultResponse> GetAsync(Guid user) => new GetVaultHandler(_db.New()).ExecuteAsync(Ct, new GetVaultRequest(user));

    [Fact]
    public async Task A_user_without_a_vault_gets_not_found()
    {
        var error = await Assert.ThrowsAsync<NotFoundException>(() => GetAsync(Ana));

        Assert.Equal(ErrorCodes.VaultNotFound, error.Code);
    }

    [Fact]
    public async Task The_first_write_expects_revision_0_and_creates_revision_1()
    {
        var saved = await SaveAsync(Ana, 0, "blob-1");

        Assert.Equal(1, saved.Revision);
        Assert.Equal(new GetVaultResponse(1, "blob-1"), await GetAsync(Ana));
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<AgentVault>()).UpdatedAt);
    }

    [Fact]
    public async Task Each_write_on_the_current_revision_replaces_the_blob_and_bumps_the_revision()
    {
        await SaveAsync(Ana, 0, "blob-1");
        _clock.Advance(TimeSpan.FromMinutes(5));

        var saved = await SaveAsync(Ana, 1, "blob-2");

        Assert.Equal(2, saved.Revision);
        Assert.Equal(new GetVaultResponse(2, "blob-2"), await GetAsync(Ana));
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<AgentVault>()).UpdatedAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(7)]
    public async Task A_stale_or_future_revision_is_a_conflict_and_keeps_the_stored_blob(int expected)
    {
        await SaveAsync(Ana, 0, "blob-1");

        var error = await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(Ana, expected, "other"));

        Assert.Equal(ErrorCodes.VaultRevisionConflict, error.Code);
        Assert.Equal(new GetVaultResponse(1, "blob-1"), await GetAsync(Ana));
    }

    [Fact]
    public async Task Creating_over_nothing_with_a_non_zero_revision_is_a_conflict()
    {
        await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(Ana, 3, "blob"));

        Assert.Empty(await _db.AllAsync<AgentVault>());
    }

    [Fact]
    public async Task Vaults_are_isolated_per_user()
    {
        await SaveAsync(Ana, 0, "ana-blob");
        await SaveAsync(Bob, 0, "bob-blob");
        await SaveAsync(Bob, 1, "bob-blob-2");

        Assert.Equal(new GetVaultResponse(1, "ana-blob"), await GetAsync(Ana));
        Assert.Equal(new GetVaultResponse(2, "bob-blob-2"), await GetAsync(Bob));
        // A revision that is current for another user does not let this user write.
        await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(Ana, 2, "ana-over-bob"));
        Assert.Equal(new GetVaultResponse(1, "ana-blob"), await GetAsync(Ana));
        Assert.Equal(new GetVaultResponse(2, "bob-blob-2"), await GetAsync(Bob));
    }

    [Theory]
    [InlineData(null, "msnVaultBlobRequired")]
    [InlineData("", "msnVaultBlobRequired")]
    [InlineData("   ", "msnVaultBlobRequired")]
    [InlineData("too-long", "msnVaultBlobTooLarge")]
    public async Task Empty_or_oversized_blobs_are_refused(string? blob, string code)
    {
        var sent = blob == "too-long" ? new string('x', SaveVaultHandler.MaxBlobLength + 1) : blob;

        var error = await Assert.ThrowsAsync<BusinessException>(() => SaveAsync(Ana, 0, sent));

        Assert.Equal(code, error.Code);
        Assert.Empty(await _db.AllAsync<AgentVault>());
    }

    [Fact]
    public async Task A_blob_at_the_size_cap_is_accepted()
    {
        var saved = await SaveAsync(Ana, 0, new string('x', SaveVaultHandler.MaxBlobLength));

        Assert.Equal(1, saved.Revision);
    }

    [Fact]
    public async Task A_negative_revision_is_a_bad_request()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => SaveAsync(Ana, -1, "blob"));

        Assert.Equal(ErrorCodes.BadRequest, error.Code);
    }

    [Fact]
    public async Task Two_machines_writing_on_the_same_revision_cannot_both_win()
    {
        await SaveAsync(Ana, 0, "blob-1");

        // Both read revision 1 before either writes, like two machines saving at the same moment.
        using var barrier = new Barrier(2);
        var open = _db.With(new FirstReadBarrier<AgentVault>(barrier));
        var results = await Task.WhenAll(
            Task.Factory.StartNew(() => TrySave(open(), "from-desk"), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap(),
            Task.Factory.StartNew(() => TrySave(open(), "from-laptop"), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap());

        Assert.Single(results, r => r is null);
        Assert.Equal(ErrorCodes.VaultRevisionConflict, Assert.IsType<ConflictException>(Assert.Single(results, r => r is not null)).Code);
        var stored = await GetAsync(Ana);
        Assert.Equal(2, stored.Revision);
        Assert.Contains(stored.Blob, new[] { "from-desk", "from-laptop" });
    }

    [Fact]
    public async Task Two_machines_creating_the_vault_at_once_cannot_both_win()
    {
        // Both see no vault before either inserts: the loser hits the primary key and must get a conflict, not an error.
        using var barrier = new Barrier(2);
        var open = _db.With(new FirstReadBarrier<User>(barrier));
        await _db.AddAsync(new User { Id = Ana, Email = "ana@example.com", CreatedAt = _clock.GetUtcNow() });
        var results = await Task.WhenAll(
            Task.Factory.StartNew(() => TryCreate(open(), "from-desk", barrier), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap(),
            Task.Factory.StartNew(() => TryCreate(open(), "from-laptop", barrier), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap());

        Assert.Single(results, r => r is null);
        Assert.Equal(ErrorCodes.VaultRevisionConflict, Assert.IsType<ConflictException>(Assert.Single(results, r => r is not null)).Code);
        Assert.Equal(1, (await GetAsync(Ana)).Revision);
    }

    [Fact]
    public void Only_concurrency_and_unique_violations_are_treated_as_conflicts()
    {
        using var db = _db.New();

        // The in-memory provider's duplicate-key signal counts; other failures never become a 409.
        Assert.True(db.IsUniqueViolation(new ArgumentException("An item with the same key has already been added.")));
        Assert.False(db.IsUniqueViolation(new DbUpdateException("other failure", new InvalidOperationException("disk full"))));
        Assert.False(db.IsUniqueViolation(new InvalidOperationException("disk full")));
    }

    /// <summary>Waits until both callers have looked for the vault (and found none) before saving.</summary>
    private async Task<Exception?> TryCreate(MaiordomusDbContext db, string blob, Barrier barrier)
    {
        await using (db)
        {
            try
            {
                // Reading the user row through this context trips the barrier: both requests are past their reads.
                _ = await db.Set<User>().FirstAsync(u => u.Id == Ana, Ct);
                await SaveAsync(Ana, 0, blob, db);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }

    private async Task<Exception?> TrySave(MaiordomusDbContext db, string blob)
    {
        await using (db)
        {
            try
            {
                await SaveAsync(Ana, 1, blob, db);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }
}
