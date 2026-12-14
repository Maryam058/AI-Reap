using AiReap.Application.Common;

namespace AiReap.Application.Artifacts;

// Names of the generation locks (ArtifactPersistence.SaveAsync with a lock name) and the in-process half of them.
//
// "Only if missing" generation checks before its AI call, but the call takes seconds, so two requests for the same
// target (two browser tabs, two analysts, a bulk run beside a card) could both pass that check and both save. Under the
// lock the save checks again: the first request saves, the second finds the artifact there and saves nothing. The lock
// is held only for that check and the save, never during the AI call.
//
// The in-process lock serialises requests in one API instance (and in tests over InMemoryAiReapDb); the database lock
// (IAiReapDbContext.BeginGenerationLockAsync, sp_getapplock on SQL Server) does the same across API instances.
public static class GenerationLocks
{
    // How long a save waits for another save of the same target before giving up (409, nothing saved).
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    public const string BusyMessage =
        "Another request is saving generated artifacts for the same item right now. Nothing from this run was saved; try again.";

    // User stories for one functional requirement: per-requirement generation (Analysis card, SRS V2 step-by-step) takes
    // it for its requirement; source-level generation (and the agent run that calls it) for every requirement of the source.
    public static string UserStoriesFor(Guid functionalRequirementId) => $"aireap:user-stories-for:{functionalRequirementId:N}";

    // Acceptance criteria for one user story (Analysis card and bulk run, SRS V2 step-by-step, agent runs).
    public static string AcceptanceCriteriaFor(Guid userStoryId) => $"aireap:acceptance-criteria-for:{userStoryId:N}";

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    // One gate per name while anyone holds or waits for it; removed with its last user, so names never accumulate.
    private static readonly Dictionary<string, Gate> Gates = new(StringComparer.Ordinal);

    // Waits for the in-process lock named `resource`; disposing the result releases it.
    public static async Task<IDisposable> EnterAsync(string resource, CancellationToken cancellationToken)
    {
        Gate gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(resource, out gate!))
            {
                Gates[resource] = gate = new Gate();
            }

            gate.Users++;
        }

        bool entered;
        try
        {
            entered = await gate.Semaphore.WaitAsync(WaitTimeout, cancellationToken);
        }
        catch
        {
            Leave(resource, gate, entered: false);
            throw;
        }

        if (!entered)
        {
            Leave(resource, gate, entered: false);
            throw new ConflictException(BusyMessage);
        }

        return new Releaser(resource, gate);
    }

    // Several locks (source-level story generation: one per requirement of the source), taken one after another in
    // `resources` order - callers pass them sorted (Ordered), so two requests never wait for each other in a cycle.
    // Disposing the result releases all of them; a failure part-way releases the ones already taken.
    public static async Task<IDisposable> EnterAllAsync(IReadOnlyList<string> resources, CancellationToken cancellationToken)
    {
        var held = new List<IDisposable>(resources.Count);
        try
        {
            foreach (var resource in resources)
            {
                held.Add(await EnterAsync(resource, cancellationToken));
            }
        }
        catch
        {
            ReleaseAll(held);
            throw;
        }

        return new AllReleaser(held);
    }

    // The one order every lock set is taken in: distinct names, ordinal order.
    public static IReadOnlyList<string> Ordered(IEnumerable<string> resources) =>
        resources.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private static void ReleaseAll(List<IDisposable> held)
    {
        for (var i = held.Count - 1; i >= 0; i--)
        {
            held[i].Dispose();
        }
    }

    private sealed class AllReleaser(List<IDisposable> held) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseAll(held);
            }
        }
    }

    // Whether anyone holds or waits for the lock (tests: proves it is released).
    public static bool IsInUse(string resource)
    {
        lock (Gates)
        {
            return Gates.ContainsKey(resource);
        }
    }

    private static void Leave(string resource, Gate gate, bool entered)
    {
        if (entered)
        {
            gate.Semaphore.Release();
        }

        lock (Gates)
        {
            if (--gate.Users == 0)
            {
                Gates.Remove(resource);
            }
        }
    }

    private sealed class Releaser(string resource, Gate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Leave(resource, gate, entered: true);
            }
        }
    }
}
