using AiReap.Application.Artifacts;
using AiReap.Infrastructure.Persistence;
using Xunit;

namespace AiReap.Tests;

// The SQL Server half of the generation lock (AiReapDbContext.BeginGenerationLockAsync, sp_getapplock owned by the
// save's transaction): two connections - two API instances - for the same target exclude each other, and the lock is
// released by a commit, by a rollback (a failed save) and never leaks. Needs no schema: sp_getapplock is a system
// procedure. SQL-backed: runs only against the disposable test instance (TestSqlServer guard).
public class GenerationLockSqlTests
{
    [Fact]
    public async Task Two_connections_wait_for_each_other_and_the_lock_is_released_by_commit_and_by_rollback()
    {
        await using var database = await TestSqlServer.Default.CreateDatabaseAsync();
        await using var connA = await TestSqlServer.Default.OpenVerifiedAsync(database.Name);
        await using var connB = await TestSqlServer.Default.OpenVerifiedAsync(database.Name);
        await using var instanceA = new AiReapDbContext(connA.CreateMigrationOptions());
        await using var instanceB = new AiReapDbContext(connB.CreateMigrationOptions());
        var resource = GenerationLocks.UserStoriesFor(Guid.NewGuid());

        // A holds it; B waits.
        var heldByA = (await instanceA.BeginGenerationLockAsync([resource]))!;
        Assert.NotNull(heldByA);
        var waitingB = instanceB.BeginGenerationLockAsync([resource]);
        await Task.Delay(750);
        Assert.False(waitingB.IsCompleted);

        // A's save fails: disposing without commit rolls back and releases; B gets it.
        await heldByA.DisposeAsync();
        var heldByB = (await waitingB.WaitAsync(TimeSpan.FromSeconds(10)))!;

        // Another target is never blocked by B.
        var other = (await instanceA.BeginGenerationLockAsync([GenerationLocks.AcceptanceCriteriaFor(Guid.NewGuid())]).WaitAsync(TimeSpan.FromSeconds(5)))!;
        await other.CommitAsync();
        await other.DisposeAsync();

        // B commits: released again, A takes it at once.
        await heldByB.CommitAsync();
        await heldByB.DisposeAsync();
        var again = (await instanceA.BeginGenerationLockAsync([resource]).WaitAsync(TimeSpan.FromSeconds(5)))!;
        await again.CommitAsync();
        await again.DisposeAsync();
        Assert.Null(instanceA.Database.CurrentTransaction);
        Assert.Null(instanceB.Database.CurrentTransaction);
    }

    [Fact]
    public async Task A_whole_source_save_holds_every_requirement_lock_so_a_card_save_for_any_of_them_waits()
    {
        await using var database = await TestSqlServer.Default.CreateDatabaseAsync();
        await using var connA = await TestSqlServer.Default.OpenVerifiedAsync(database.Name);
        await using var connB = await TestSqlServer.Default.OpenVerifiedAsync(database.Name);
        await using var connC = await TestSqlServer.Default.OpenVerifiedAsync(database.Name);
        await using var wholeSource = new AiReapDbContext(connA.CreateMigrationOptions());
        await using var card = new AiReapDbContext(connB.CreateMigrationOptions());
        await using var otherSource = new AiReapDbContext(connC.CreateMigrationOptions());
        var fr1 = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        var fr2 = GenerationLocks.UserStoriesFor(Guid.NewGuid());
        var fr3 = GenerationLocks.UserStoriesFor(Guid.NewGuid());

        // A whole-source save takes FR-1 and FR-2 in one transaction.
        var held = (await wholeSource.BeginGenerationLockAsync(GenerationLocks.Ordered([fr2, fr1])))!;

        // A card save for FR-2 waits; another whole-source save for FR-2 and FR-3 (same order rule) waits too.
        var cardWaits = card.BeginGenerationLockAsync([fr2]);
        var otherWaits = otherSource.BeginGenerationLockAsync(GenerationLocks.Ordered([fr3, fr2]));
        await Task.Delay(750);
        Assert.False(cardWaits.IsCompleted);
        Assert.False(otherWaits.IsCompleted);

        // Committed: every lock released at once; both proceed in turn (no deadlock).
        await held.CommitAsync();
        await held.DisposeAsync();
        var first = await Task.WhenAny(cardWaits, otherWaits).WaitAsync(TimeSpan.FromSeconds(10));
        var firstLock = (await first)!;
        await firstLock.CommitAsync();
        await firstLock.DisposeAsync();
        var second = (await (first == cardWaits ? otherWaits : cardWaits).WaitAsync(TimeSpan.FromSeconds(10)))!;
        await second.CommitAsync();
        await second.DisposeAsync();
    }
}
