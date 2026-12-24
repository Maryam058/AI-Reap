namespace AiReap.Domain.Entities;

// A persistent idempotency claim (ADR-004 phase 5): one row per (Scope, Key), unique in the database, so that of several
// identical requests - at the same moment, retried, or handled by different API instances - exactly one does the work and
// the others receive its stored outcome. Written by IdempotencyStore only.
//   InProgress - claimed; LeaseExpiresAt bounds how long a crashed owner can hold it (then the next request takes over).
//   Completed  - the work and the record were saved; ResultJson (or the work's own rows) is the original result.
//   Failed     - the work was refused or failed; Error* is the outcome waiting duplicates receive. A later retry re-claims it.
public class IdempotencyRecord
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    // What the key belongs to ("srs-change-decision", "srs-incremental-step") and the key itself (a request id, or a step
    // key with its token). Unique together (IX_IdempotencyRecords_Scope_Key).
    public string Scope { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;

    // A hash of what was asked (and by whom): the same key with a different request is refused, never answered with another
    // request's result.
    public string RequestHash { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    public IdempotencyStatus Status { get; set; }

    // Moves on every claim and takeover; a concurrency token, so two requests taking over the same failed or expired claim
    // cannot both win.
    public int Attempt { get; set; }

    public string? ResultJson { get; set; }
    public string? ErrorKind { get; set; }
    public string? ErrorMessage { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime LeaseExpiresAt { get; set; }
}

public enum IdempotencyStatus
{
    InProgress = 0,
    Completed = 1,
    Failed = 2
}
