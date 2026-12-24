using System.Security.Cryptography;
using System.Text;
using AiReap.Application.Artifacts;
using AiReap.Application.Persistence;
using AiReap.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace AiReap.Application.Common;

public enum IdempotencyClaimState
{
    // The caller owns the key and does the work (the record is tracked; complete it in the work's own save, or mark it failed).
    Acquired,

    // Another request completed the work: its stored outcome is the answer.
    Completed,

    // Another request is doing the work now (its lease has not expired).
    InProgress
}

public sealed record IdempotencyClaim(IdempotencyClaimState State, IdempotencyRecord Record);

// Persistent, database-backed idempotency (ADR-004 phase 5). A request claims (Scope, Key) by INSERTING a row under a unique
// index before doing any work, so exactly one of several identical requests - simultaneous, retried, or handled by different
// API instances - wins; the others read the winner's stored outcome. No in-process state: the database is the arbiter.
//   - Same key, different request (RequestHash) -> refused; never answered with another request's result.
//   - A Failed claim, or an InProgress claim whose lease expired (its owner crashed), is taken over by the next request
//     through the Attempt concurrency token, so two requests taking over at once cannot both win.
public sealed class IdempotencyStore
{
    public const string UniqueIndex = "IX_IdempotencyRecords_Scope_Key";
    private const int MaxClaimAttempts = 5;

    private readonly IAiReapDbContext _db;
    private readonly Func<DateTime> _now;

    public IdempotencyStore(IAiReapDbContext db, Func<DateTime>? now = null)
    {
        _db = db;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public static string Hash(params object?[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f", parts.Select(p => p?.ToString() ?? "∅")))));

    public async Task<IdempotencyClaim> ClaimAsync(
        Guid projectId, string scope, string key, string requestHash, string userId, TimeSpan lease, string reuseMessage,
        CancellationToken cancellationToken, bool lockOnly = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            var now = _now();
            var existing = await ReadAsync(scope, key, cancellationToken);
            if (existing is null)
            {
                var record = new IdempotencyRecord
                {
                    Id = Guid.NewGuid(), ProjectId = projectId, Scope = scope, Key = key, RequestHash = requestHash, UserId = userId,
                    Status = IdempotencyStatus.InProgress, Attempt = 1, CreatedAt = now, UpdatedAt = now, LeaseExpiresAt = now + lease
                };
                _db.IdempotencyRecords.Add(record);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    return new IdempotencyClaim(IdempotencyClaimState.Acquired, record);
                }
                catch (DbUpdateException ex) when (ArtifactPersistence.IsUniqueViolationOn(ex, UniqueIndex) && attempt < MaxClaimAttempts)
                {
                    // Another request inserted the same key first: read its claim.
                    Detach(record);
                    continue;
                }
            }

            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                throw new ConflictException(reuseMessage);
            }

            // lockOnly: the row is a mutex, not a result - a completed (released) lock is simply taken again.
            if (existing.Status == IdempotencyStatus.Completed && !lockOnly)
            {
                return new IdempotencyClaim(IdempotencyClaimState.Completed, existing);
            }

            if (existing.Status == IdempotencyStatus.InProgress && existing.LeaseExpiresAt > now)
            {
                return new IdempotencyClaim(IdempotencyClaimState.InProgress, existing);
            }

            // Failed (a later retry) or abandoned (lease expired): take it over under the Attempt token.
            Track(existing);
            existing.Status = IdempotencyStatus.InProgress;
            existing.Attempt++;
            existing.UserId = userId;
            existing.ErrorKind = null;
            existing.ErrorMessage = null;
            existing.UpdatedAt = now;
            existing.LeaseExpiresAt = now + lease;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return new IdempotencyClaim(IdempotencyClaimState.Acquired, existing);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxClaimAttempts)
            {
                // Another request took it over at the same moment: read again.
                Detach(existing);
            }
        }
    }

    // lockOnly claims (a mutex such as "one run of this step at a time"): ClaimAsync(..., lockOnly: true) treats a Completed
    // row as released. The same hash is used by every holder, so any request may take it.

    // Waits (polling the database, so it works across API instances) until the claim is no longer in progress, or the timeout.
    public async Task<IdempotencyRecord?> WaitAsync(string scope, string key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var record = await ReadAsync(scope, key, cancellationToken);
            if (record is null || record.Status != IdempotencyStatus.InProgress || DateTime.UtcNow >= until)
            {
                return record;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    // Marks an acquired claim completed WITHOUT saving: call it inside the work's own save, so the work and its record commit
    // together (a work save that is undone and prepared again must call it again).
    public void Complete(IdempotencyRecord record, string? resultJson)
    {
        record.Status = IdempotencyStatus.Completed;
        record.ResultJson = resultJson;
        record.ErrorKind = null;
        record.ErrorMessage = null;
        record.UpdatedAt = _now();
    }

    // Completes an acquired claim in its own save (for work that saved itself, e.g. AI generation).
    public async Task CompleteAsync(IdempotencyRecord record, string? resultJson, CancellationToken cancellationToken)
    {
        Complete(record, resultJson);
        await _db.SaveChangesAsync(cancellationToken);
    }

    // Records why the work did not complete, so duplicates waiting on it receive the same outcome. Best effort: if it cannot
    // be saved, the lease lets the next request take over.
    public async Task FailAsync(IdempotencyRecord record, Exception error)
    {
        ArtifactPersistence.Undo(_db);
        record.Status = IdempotencyStatus.Failed;
        record.ErrorKind = KindOf(error);
        var message = error.Message;
        record.ErrorMessage = message.Length <= 2000 ? message : message[..2000];
        record.UpdatedAt = _now();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            ArtifactPersistence.Undo(_db);
        }
    }

    // The exception a duplicate receives for a failed claim: the same kind and message as the request that did the work.
    public static Exception ToException(IdempotencyRecord record) => record.ErrorKind switch
    {
        "validation" => new RequestValidationException(record.ErrorMessage ?? "The request is not valid."),
        "forbidden" => new UnauthorizedAccessException(record.ErrorMessage ?? "You are not allowed to do this."),
        _ => new ConflictException(record.ErrorMessage ?? "The request could not be completed. Nothing was saved; try again.")
    };

    private static string KindOf(Exception error) => error switch
    {
        RequestValidationException => "validation",
        UnauthorizedAccessException => "forbidden",
        ConflictException or DbUpdateConcurrencyException => "conflict",
        _ => "error"
    };

    private Task<IdempotencyRecord?> ReadAsync(string scope, string key, CancellationToken cancellationToken) =>
        _db.IdempotencyRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Scope == scope && r.Key == key, cancellationToken);

    private void Track(IdempotencyRecord record)
    {
        if (_db is DbContext context && context.Entry(record).State == EntityState.Detached)
        {
            context.Attach(record);
        }
    }

    private void Detach(IdempotencyRecord record)
    {
        if (_db is DbContext context)
        {
            context.Entry(record).State = EntityState.Detached;
        }
    }
}
