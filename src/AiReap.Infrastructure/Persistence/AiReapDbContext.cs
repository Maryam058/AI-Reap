using System.Data.Common;
using AiReap.Application.Artifacts;
using AiReap.Application.Common;
using AiReap.Application.Persistence;
using AiReap.Application.RequirementSources;
using AiReap.Domain.Entities;
using AiReap.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AiReap.Infrastructure.Persistence;

public class AiReapDbContext : IdentityDbContext<ApplicationUser>, IAiReapDbContext
{
    public AiReapDbContext(DbContextOptions<AiReapDbContext> options) : base(options)
    {
    }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectStakeholder> ProjectStakeholders => Set<ProjectStakeholder>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<RequirementSource> RequirementSources => Set<RequirementSource>();
    public DbSet<RequirementSourceFile> RequirementSourceFiles => Set<RequirementSourceFile>();
    public DbSet<Artifact> Artifacts => Set<Artifact>();
    public DbSet<ArtifactVersion> ArtifactVersions => Set<ArtifactVersion>();
    public DbSet<ArtifactRelationship> ArtifactRelationships => Set<ArtifactRelationship>();
    public DbSet<ArtifactReview> ArtifactReviews => Set<ArtifactReview>();
    public DbSet<ArtifactImpactNotice> ArtifactImpactNotices => Set<ArtifactImpactNotice>();
    public DbSet<AIExecution> AIExecutions => Set<AIExecution>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<AgentStageRun> AgentStageRuns => Set<AgentStageRun>();
    public DbSet<ProjectStageTransition> ProjectStageTransitions => Set<ProjectStageTransition>();
    public DbSet<ProjectStageReview> ProjectStageReviews => Set<ProjectStageReview>();
    public DbSet<ProjectNotification> ProjectNotifications => Set<ProjectNotification>();
    public DbSet<ArtifactWorkRecord> ArtifactWorkRecords => Set<ArtifactWorkRecord>();
    public DbSet<ArtifactFingerprint> ArtifactFingerprints => Set<ArtifactFingerprint>();
    public DbSet<AiChunkRun> AiChunkRuns => Set<AiChunkRun>();
    public DbSet<AiChunkRunPart> AiChunkRunParts => Set<AiChunkRunPart>();
    public DbSet<SrsStagedRequirement> SrsStagedRequirements => Set<SrsStagedRequirement>();
    public DbSet<SrsRequirementChange> SrsRequirementChanges => Set<SrsRequirementChange>();
    public DbSet<SrsChangeDecision> SrsChangeDecisions => Set<SrsChangeDecision>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    // S1 - see IAiReapDbContext. Marking CurrentVersion modified (with its own value) makes EF issue
    // UPDATE [Artifacts] SET [CurrentVersion] = @v WHERE [Id] = @id AND [CurrentVersion] = @v AND
    // [RowVersion] = @rv: no content, status or UpdatedAt change, but a real UPDATE, so the token
    // check runs and SQL Server moves RowVersion on. An artifact already being updated is marked the
    // same way (harmless); a new or deleted one needs nothing (its INSERT/DELETE is the write).
    // Generation lock - see IAiReapDbContext and GenerationLocks. sp_getapplock with a Transaction owner: SQL Server
    // releases it when the transaction commits or rolls back (and when the connection drops), so it can never be left
    // held. Inside a transaction the caller already opened, that transaction owns it and nothing new is begun. Not on a
    // non-relational provider (none is configured; kept so the context still works on one).
    private const string GenerationLockTimeoutMarker = "AIREAP_GENERATION_LOCK_TIMEOUT";

    public async Task<IGenerationSaveLock?> BeginGenerationLockAsync(IReadOnlyList<string> resources, CancellationToken cancellationToken = default)
    {
        if (!Database.IsRelational() || resources.Count == 0)
        {
            return null;
        }

        var transaction = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            // One at a time, in the caller's order. A timeout, or SQL Server choosing this request as a deadlock
            // victim (-3), raises the marker; the transaction is then rolled back, releasing the locks already taken.
            foreach (var resource in resources)
            {
                await Database.ExecuteSqlRawAsync(
                    "DECLARE @result int; " +
                    "EXEC @result = sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = {1}; " +
                    $"IF @result < 0 THROW 51000, '{GenerationLockTimeoutMarker}', 1;",
                    [resource, (int)GenerationLocks.WaitTimeout.TotalMilliseconds],
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            if (ex is DbException && ex.Message.Contains(GenerationLockTimeoutMarker, StringComparison.Ordinal))
            {
                throw new ConflictException(GenerationLocks.BusyMessage);
            }

            throw;
        }

        return new GenerationSaveLock(transaction);
    }

    private sealed class GenerationSaveLock(IDbContextTransaction? owned) : IGenerationSaveLock
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            owned?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

        public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    public void MarkArtifactForConcurrencyCheck(Artifact artifact)
    {
        var entry = Entry(artifact);
        switch (entry.State)
        {
            case EntityState.Unchanged:
            case EntityState.Modified:
                entry.Property(a => a.CurrentVersion).IsModified = true;
                break;
            case EntityState.Detached:
                throw new InvalidOperationException(
                    $"Artifact {artifact.Id} is not tracked by this context, so its concurrency check would not run.");
        }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Project>(b =>
        {
            b.Property(p => p.Name).IsRequired().HasMaxLength(200);
            b.HasMany(p => p.Stakeholders)
                .WithOne(s => s.Project)
                .HasForeignKey(s => s.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProjectMember>(b =>
        {
            // Restrict, same reason as RequirementSource/AgentRun: Project already reaches other
            // tables through a cascade path (Stakeholders), and a second cascade path to a
            // different table is fine, but membership rows are removed explicitly, not as a
            // side effect of some other delete.
            b.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(m => new { m.ProjectId, m.UserId }).IsUnique();
        });

        builder.Entity<RequirementSource>(b =>
        {
            // Restrict rather than Cascade: Project -> Artifact is already a cascade path,
            // and Project -> RequirementSource -> Artifact would be a second one to the same
            // table, which SQL Server rejects. Deleting a project's requirement sources is
            // an explicit, separate operation.
            b.HasOne(s => s.Project)
                .WithMany()
                .HasForeignKey(s => s.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);

            // SRS versions: a later version points at its document's version-1 source. Restrict (a self-
            // reference cannot cascade on SQL Server, and an earlier version is never deleted under a later
            // one). Version numbers are unique per document and never reused (a withdrawn number stays taken),
            // and a document has at most one version waiting to be processed (Uploaded = 0, Processing = 1),
            // so two concurrent uploads cannot both become V2. Version 1 has no row in either index (null).
            b.HasOne<RequirementSource>().WithMany().HasForeignKey(s => s.DocumentGroupId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(s => new { s.DocumentGroupId, s.VersionNumber })
                .IsUnique()
                .HasFilter("[DocumentGroupId] IS NOT NULL")
                .HasDatabaseName(SrsVersionIndexes.VersionNumber);
            b.HasIndex(s => s.DocumentGroupId)
                .IsUnique()
                .HasFilter("[DocumentGroupId] IS NOT NULL AND [ProcessingStatus] IN (0, 1)")
                .HasDatabaseName(SrsVersionIndexes.OnePending);
            b.Property(s => s.ProcessingError).HasMaxLength(2000);
            b.Property(s => s.ProcessingStatusChangedByUserId).HasMaxLength(450);
            // A status change is made from the status the caller read: a withdrawal and the start of processing
            // cannot both succeed. No schema effect (a concurrency token is checked in the UPDATE's WHERE).
            b.Property(s => s.ProcessingStatus).IsConcurrencyToken();
            // Version 1 has none of the version columns; a later version has all of them, numbered from 2.
            // Every existing row has none, so the constraint holds for them unchanged.
            b.ToTable(t => t.HasCheckConstraint(
                "CK_RequirementSources_Version",
                "([DocumentGroupId] IS NULL AND [VersionNumber] IS NULL AND [ProcessingStatus] IS NULL) OR " +
                "([DocumentGroupId] IS NOT NULL AND [VersionNumber] >= 2 AND [ProcessingStatus] IS NOT NULL)"));
        });

        builder.Entity<RequirementSourceFile>(b =>
        {
            // One original per source, keyed by the source. Cascade: the row means nothing without its
            // source, and nothing else reaches this table. The stored bytes are removed separately
            // (ProjectService.DeleteAsync, OriginalDocumentJanitor) - a database delete cannot reach them.
            b.HasKey(f => f.RequirementSourceId);
            b.HasOne<RequirementSource>().WithOne().HasForeignKey<RequirementSourceFile>(f => f.RequirementSourceId).OnDelete(DeleteBehavior.Cascade);
            b.Property(f => f.StorageKey).IsRequired().HasMaxLength(64);
            b.HasIndex(f => f.StorageKey).IsUnique();
            b.Property(f => f.Format).IsRequired().HasMaxLength(16);
            b.Property(f => f.Sha256).IsRequired().HasMaxLength(64);
            b.Property(f => f.PageLineStartsJson).HasColumnType("nvarchar(max)");
        });

        builder.Entity<Artifact>(b =>
        {
            b.Property(a => a.Code).IsRequired().HasMaxLength(50);
            b.Property(a => a.Title).IsRequired().HasMaxLength(300);
            // S1 - an update is made against the row as it was read; a concurrent change to the same
            // artifact fails it (ArtifactConcurrency -> 409) instead of overwriting or duplicating a
            // version. Two tokens: CurrentVersion, the application's version number (moves only on
            // content changes), and RowVersion, SQL Server's rowversion (moves on every UPDATE, so it
            // also catches status-only changes and MarkArtifactForConcurrencyCheck touches).
            b.Property(a => a.CurrentVersion).IsConcurrencyToken();
            b.Property(a => a.RowVersion).IsRowVersion();
            b.Property(a => a.DataJson).HasColumnType("nvarchar(max)");
            // §9 etc.: artifact codes (FR-001, TC-014, ...) are unique within a project+type.
            b.HasIndex(a => new { a.ProjectId, a.ArtifactType, a.Code }).IsUnique();

            b.HasMany(a => a.Versions)
                .WithOne(v => v.Artifact)
                .HasForeignKey(v => v.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(a => a.Reviews)
                .WithOne(r => r.Artifact)
                .HasForeignKey(r => r.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(a => a.RequirementSource)
                .WithMany()
                .HasForeignKey(a => a.RequirementSourceId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ArtifactVersion>(b => b.Property(v => v.Title).HasMaxLength(300));

        builder.Entity<ArtifactImpactNotice>(b =>
        {
            b.Property(n => n.Path).IsRequired().HasMaxLength(1000);
            b.Property(n => n.AcknowledgementNote).HasMaxLength(2000);
            // Restrict everywhere (like AgentRuns): avoids SQL Server multiple-cascade-path errors, and a
            // notice is audit history, deleted explicitly rather than as a side effect.
            b.HasOne<Project>().WithMany().HasForeignKey(n => n.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Artifact>().WithMany().HasForeignKey(n => n.SourceArtifactId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<Artifact>().WithMany().HasForeignKey(n => n.AffectedArtifactId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(n => new { n.AffectedArtifactId, n.AcknowledgedAt });
            b.HasIndex(n => new { n.ProjectId, n.AcknowledgedAt });
        });

        builder.Entity<ArtifactRelationship>(b =>
        {
            // Restrict, not Cascade: deleting one side of a relationship must not
            // silently cascade-delete the other artifact it's linked to (§22).
            b.HasOne(r => r.SourceArtifact)
                .WithMany()
                .HasForeignKey(r => r.SourceArtifactId)
                .OnDelete(DeleteBehavior.Restrict);

            b.HasOne(r => r.TargetArtifact)
                .WithMany()
                .HasForeignKey(r => r.TargetArtifactId)
                .OnDelete(DeleteBehavior.Restrict);

            b.HasIndex(r => new { r.SourceArtifactId, r.RelationshipType, r.TargetArtifactId }).IsUnique();
        });

        builder.Entity<AgentRun>(b =>
        {
            // Restrict, same reason as RequirementSource: Project already reaches other tables
            // through cascade paths, and runs are deleted explicitly, not as a side effect.
            b.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<RequirementSource>().WithMany().HasForeignKey(r => r.RequirementSourceId).OnDelete(DeleteBehavior.Restrict);
            b.HasMany(r => r.Stages)
                .WithOne(s => s.AgentRun)
                .HasForeignKey(s => s.AgentRunId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(r => r.ProjectId);
            // One active run per requirement source, enforced by the database, not just by a
            // check-then-insert in the orchestrator. Active = Running(0), AwaitingApproval(1), Failed(4).
            b.HasIndex(r => r.RequirementSourceId).IsUnique().HasFilter("[Status] IN (0, 1, 4)");
        });

        builder.Entity<AgentStageRun>(b =>
        {
            b.Property(s => s.RowVersion).IsRowVersion();
            b.Property(s => s.OutputJson).HasColumnType("nvarchar(max)");
            b.Property(s => s.Error).HasMaxLength(2000);
            b.Property(s => s.DecisionComment).HasMaxLength(2000);
            b.HasIndex(s => new { s.AgentRunId, s.Order }).IsUnique();
        });

        builder.Entity<ArtifactReview>(b => b.Property(r => r.ReviewerRole).HasMaxLength(64));

        // §5 lifecycle audit/request rows. Restrict to Projects, like every other project-owned
        // history table: they are audit history, never deleted as a side effect.
        builder.Entity<ProjectStageTransition>(b =>
        {
            b.HasOne<Project>().WithMany().HasForeignKey(t => t.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.Property(t => t.RowVersion).IsRowVersion();
            b.Property(t => t.RequestedByUserId).IsRequired().HasMaxLength(450);
            b.Property(t => t.DecidedByUserId).HasMaxLength(450);
            b.Property(t => t.RequestedByRole).HasMaxLength(64);
            b.Property(t => t.DecidedByRole).HasMaxLength(64);
            b.Property(t => t.RequestNote).HasMaxLength(2000);
            b.Property(t => t.DecisionReason).HasMaxLength(2000);
            b.Property(t => t.OverrideReason).HasMaxLength(2000);
            b.Property(t => t.EvidenceSnapshotJson).HasColumnType("nvarchar(max)");
            b.Property(t => t.DecisionEvidenceSnapshotJson).HasColumnType("nvarchar(max)");
            b.HasIndex(t => new { t.ProjectId, t.Sequence }).IsUnique();
            // At most one pending (gated) request per project. Pending = 0 (StageTransitionState).
            b.HasIndex(t => t.ProjectId).IsUnique().HasFilter("[State] = 0").HasDatabaseName("IX_ProjectStageTransitions_ProjectId_Pending");
            b.HasMany(t => t.Reviews)
                .WithOne(r => r.Transition)
                .HasForeignKey(r => r.TransitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProjectStageReview>(b =>
        {
            b.Property(r => r.ReviewerUserId).IsRequired().HasMaxLength(450);
            b.Property(r => r.ReviewerRole).HasMaxLength(64);
            b.Property(r => r.Comment).HasMaxLength(2000);
        });

        builder.Entity<ProjectNotification>(b =>
        {
            b.HasOne<Project>().WithMany().HasForeignKey(n => n.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<ProjectStageTransition>().WithMany().HasForeignKey(n => n.TransitionId).OnDelete(DeleteBehavior.Restrict);
            b.Property(n => n.RecipientUserId).IsRequired().HasMaxLength(450);
            b.Property(n => n.Message).IsRequired().HasMaxLength(500);
            // One-time delivery: a transition notifies each recipient at most once per kind.
            b.HasIndex(n => new { n.TransitionId, n.RecipientUserId, n.Kind }).IsUnique();
            b.HasIndex(n => new { n.RecipientUserId, n.AcknowledgedAt });
        });

        builder.Entity<ArtifactWorkRecord>(b =>
        {
            // Cascade like ArtifactReview/ArtifactVersion: work records are part of the artifact's history.
            b.HasOne<Artifact>().WithMany().HasForeignKey(w => w.ArtifactId).OnDelete(DeleteBehavior.Cascade);
            b.Property(w => w.RecordedByUserId).IsRequired().HasMaxLength(450);
            b.Property(w => w.RecordedByRole).HasMaxLength(64);
            b.Property(w => w.Note).HasMaxLength(2000);
            b.HasIndex(w => new { w.ArtifactId, w.RecordedAt });
        });

        // Database-level duplicate guard for AI-created requirements and clarification questions:
        // one artifact per (source, type, normalized content). Only artifacts created after this
        // table exists have a row, so existing artifacts - including earlier duplicates - are never
        // rejected. Deleting the artifact deletes its fingerprint.
        builder.Entity<ArtifactFingerprint>(b =>
        {
            b.HasKey(f => f.ArtifactId);
            b.HasOne<Artifact>().WithOne().HasForeignKey<ArtifactFingerprint>(f => f.ArtifactId).OnDelete(DeleteBehavior.Cascade);
            b.Property(f => f.Fingerprint).IsRequired().HasMaxLength(64);
            b.HasIndex(f => new { f.RequirementSourceId, f.ArtifactType, f.Fingerprint }).IsUnique();
        });

        // Batched AI runs (AiChunkRunService). A run is working state of its requirement source, so
        // it goes with the source (ProjectService.DeleteAsync deletes sources before the project,
        // with no need to know about runs); Restrict to Projects, the only other path.
        builder.Entity<AiChunkRun>(b =>
        {
            b.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<RequirementSource>().WithMany().HasForeignKey(r => r.RequirementSourceId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(r => r.Parts).WithOne(p => p.AiChunkRun).HasForeignKey(p => p.AiChunkRunId).OnDelete(DeleteBehavior.Cascade);
            b.Property(r => r.RowVersion).IsRowVersion();
            b.Property(r => r.PromptTemplateVersion).IsRequired().HasMaxLength(100);
            b.Property(r => r.SystemPrompt).IsRequired().HasColumnType("nvarchar(max)");
            b.Property(r => r.SourceHash).IsRequired().HasMaxLength(64);
            b.Property(r => r.ContextHash).IsRequired().HasMaxLength(64);
            b.Property(r => r.PlanHash).IsRequired().HasMaxLength(64);
            b.Property(r => r.FixedContext).IsRequired().HasColumnType("nvarchar(max)");
            b.Property(r => r.PlanJson).IsRequired().HasColumnType("nvarchar(max)");
            b.Property(r => r.LastError).HasMaxLength(2000);
            b.Property(r => r.ResultJson).HasColumnType("nvarchar(max)");
            b.Property(r => r.StartedByUserId).IsRequired().HasMaxLength(450);
            b.HasIndex(r => r.ProjectId);
            // One active run (Running 0, Staged 1) per source and operation, enforced by the database.
            b.HasIndex(r => new { r.RequirementSourceId, r.Operation }).IsUnique().HasFilter("[Status] IN (0, 1)");
        });

        builder.Entity<AiChunkRunPart>(b =>
        {
            b.Property(p => p.RowVersion).IsRowVersion();
            b.Property(p => p.ChunkHash).IsRequired().HasMaxLength(64);
            b.Property(p => p.SectionPath).HasMaxLength(500);
            b.Property(p => p.SourceIdsJson).IsRequired().HasColumnType("nvarchar(max)");
            b.Property(p => p.PromptText).HasColumnType("nvarchar(max)");
            b.Property(p => p.Model).HasMaxLength(200);
            b.Property(p => p.RawResponse).HasColumnType("nvarchar(max)");
            b.Property(p => p.ParsedJson).HasColumnType("nvarchar(max)");
            b.Property(p => p.LastError).HasMaxLength(2000);
            b.HasIndex(p => new { p.AiChunkRunId, p.PartNumber }).IsUnique();
        });

        // SRS version staging (ADR-004, phase 2). Rows belong to a later version and go with it: cascade from the
        // version's source (deleting a project deletes its sources explicitly). The change -> staged item reference
        // does not cascade (a second cascade path to the same table is refused by SQL Server); both rows are removed by
        // the cascade from the source. The existing artifact is referenced by id without a foreign key (as
        // ArtifactFingerprint references its source), so a change record never blocks deleting an artifact or project.
        builder.Entity<SrsStagedRequirement>(b =>
        {
            b.HasOne<RequirementSource>().WithMany().HasForeignKey(s => s.VersionSourceId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(s => new { s.VersionSourceId, s.StagingKey }).IsUnique();
            b.HasIndex(s => s.ProjectId);
            b.Property(s => s.StagingKey).IsRequired().HasMaxLength(200);
            b.Property(s => s.OriginalId).HasMaxLength(100);
            b.Property(s => s.Title).IsRequired().HasMaxLength(300);
            b.Property(s => s.OriginalText).HasColumnType("nvarchar(max)");
            b.Property(s => s.OriginalPriority).HasMaxLength(50);
            b.Property(s => s.Category).HasMaxLength(100);
            b.Property(s => s.SourceSection).HasMaxLength(500);
            b.Property(s => s.PayloadJson).IsRequired().HasColumnType("nvarchar(max)");
            b.Property(s => s.EvidenceStatus).HasMaxLength(32);
            b.Property(s => s.ExtrasJson).HasColumnType("nvarchar(max)");
        });

        builder.Entity<SrsRequirementChange>(b =>
        {
            b.HasOne<RequirementSource>().WithMany().HasForeignKey(c => c.VersionSourceId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<SrsStagedRequirement>().WithMany().HasForeignKey(c => c.StagedRequirementId).OnDelete(DeleteBehavior.NoAction);
            // One change per staged item, and at most one change per existing artifact, per version: a retry can never
            // add a second record, and no artifact is matched twice.
            b.HasIndex(c => new { c.VersionSourceId, c.StagedRequirementId }).IsUnique().HasFilter("[StagedRequirementId] IS NOT NULL");
            b.HasIndex(c => new { c.VersionSourceId, c.ExistingArtifactId }).IsUnique().HasFilter("[ExistingArtifactId] IS NOT NULL");
            b.HasIndex(c => c.ProjectId);
            b.Property(c => c.ExistingCode).HasMaxLength(50);
            b.Property(c => c.MatchBasis).IsRequired().HasMaxLength(20);
            b.Property(c => c.PreviousOriginalId).HasMaxLength(100);
            b.Property(c => c.LatestOriginalId).HasMaxLength(100);
            b.Property(c => c.PreviousText).HasColumnType("nvarchar(max)");
            b.Property(c => c.LatestText).HasColumnType("nvarchar(max)");
            b.Property(c => c.Explanation).IsRequired().HasMaxLength(2000);
            b.Property(c => c.CandidatesJson).HasColumnType("nvarchar(max)");

            // Phase 3: decisions are saved from the review status they were made on (single winner, no schema change).
            b.Property(c => c.ReviewStatus).IsConcurrencyToken();
            b.Property(c => c.DecidedByUserId).HasMaxLength(450);
            b.Property(c => c.ResultArtifactCode).HasMaxLength(50);
        });

        // ADR-004 phase 3 - the review audit trail. Cascades from its change only (a second cascade path from the source
        // would be refused by SQL Server; the version reaches it through the change). RequestId is unique so a repeated
        // request finds the decision it already made instead of deciding again.
        builder.Entity<SrsChangeDecision>(b =>
        {
            b.HasOne<SrsRequirementChange>().WithMany().HasForeignKey(d => d.ChangeId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(d => d.ChangeId);
            b.HasIndex(d => d.VersionSourceId);
            b.HasIndex(d => d.RequestId).IsUnique().HasFilter("[RequestId] IS NOT NULL").HasDatabaseName(SrsChangeDecisionIndexes.RequestId);
            b.Property(d => d.ReviewerUserId).IsRequired().HasMaxLength(450);
            b.Property(d => d.ReviewerRole).IsRequired().HasMaxLength(50);
            b.Property(d => d.Comment).HasMaxLength(2000);
            b.Property(d => d.ResultArtifactCode).HasMaxLength(50);
        });

        // ADR-004 phase 5: persistent idempotency claims. The unique (Scope, Key) index makes a claim single-winner across
        // requests and API instances; Attempt is the token for taking over a failed or expired claim.
        builder.Entity<IdempotencyRecord>(b =>
        {
            b.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(r => new { r.Scope, r.Key }).IsUnique().HasDatabaseName(AiReap.Application.Common.IdempotencyStore.UniqueIndex);
            b.HasIndex(r => r.ProjectId);
            b.Property(r => r.Scope).IsRequired().HasMaxLength(64);
            b.Property(r => r.Key).IsRequired().HasMaxLength(300);
            b.Property(r => r.RequestHash).IsRequired().HasMaxLength(64);
            b.Property(r => r.UserId).IsRequired().HasMaxLength(450);
            b.Property(r => r.ErrorKind).HasMaxLength(32);
            b.Property(r => r.ErrorMessage).HasMaxLength(2000);
            b.Property(r => r.Attempt).IsConcurrencyToken();
        });

        builder.Entity<Document>(b =>
        {
            b.HasMany(d => d.Chunks)
                .WithOne(c => c.Document)
                .HasForeignKey(c => c.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
