namespace AiReap.Application.Persistence;

// A database lock held for one save of generated artifacts (IAiReapDbContext.BeginGenerationLockAsync): taken before
// the "is it still missing?" check and released when the save commits, or when it is disposed without committing
// (the save failed or was abandoned) - so the check and the save are one step for every request, browser tab and API
// instance that generates the same thing.
public interface IGenerationSaveLock : IAsyncDisposable
{
    // Commits the save's transaction, which releases the lock. Without it, disposing rolls the save back.
    Task CommitAsync(CancellationToken cancellationToken = default);
}
