#pragma warning disable EF1001 // IMigrationsModelDiffer / IModelRuntimeInitializer are EF's design-time seams; used here only to compare models.
using AiReap.Application.RequirementSources;
using AiReap.Domain.Entities;
using AiReap.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace AiReap.Tests;

// AddSrsDocumentVersions, statically: what the migration does (and does not do) to the schema, and the SQL EF would
// generate for it - generated as text only. No connection is opened and nothing is applied to any database.
[Trait("Category", "SrsVersions")]
public class SrsVersionModelTests
{
    private const string Migration = "20261202104258_AddSrsDocumentVersions";

    private static AiReapDbContext Context() =>
        new(new DbContextOptionsBuilder<AiReapDbContext>()
            .UseSqlServer("Server=offline-model-check;Database=none;Integrated Security=true;Connect Timeout=1")
            .Options);

    private static Migration Create(DbContext context)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        return assembly.CreateMigration(assembly.Migrations[Migration], context.Database.ProviderName!);
    }

    [Fact]
    public void The_migration_only_adds_nullable_columns_two_filtered_unique_indexes_a_check_and_a_restrict_foreign_key()
    {
        using var context = Context();
        var up = Create(context).UpOperations;

        // Nothing is dropped, renamed, altered or updated; no data is touched (no SQL or update operations).
        Assert.All(up, op => Assert.True(
            op is AddColumnOperation or CreateIndexOperation or AddForeignKeyOperation or AddCheckConstraintOperation, op.GetType().Name));
        Assert.All(up, op => Assert.Equal("RequirementSources", op switch
        {
            AddColumnOperation c => c.Table,
            CreateIndexOperation i => i.Table,
            AddForeignKeyOperation f => f.Table,
            AddCheckConstraintOperation k => k.Table,
            _ => "?"
        }));

        var columns = up.OfType<AddColumnOperation>().ToList();
        Assert.Equal(
            new[]
            {
                nameof(RequirementSource.DocumentGroupId), nameof(RequirementSource.ProcessingError), nameof(RequirementSource.ProcessingStatus),
                nameof(RequirementSource.ProcessingStatusChangedAt), nameof(RequirementSource.ProcessingStatusChangedByUserId), nameof(RequirementSource.VersionNumber)
            },
            columns.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.All(columns, c => Assert.True(c.IsNullable, c.Name));
        Assert.All(columns, c => Assert.Null(c.DefaultValue));

        var indexes = up.OfType<CreateIndexOperation>().ToDictionary(i => i.Name);
        Assert.True(indexes[SrsVersionIndexes.VersionNumber].IsUnique);
        Assert.Equal(new[] { "DocumentGroupId", "VersionNumber" }, indexes[SrsVersionIndexes.VersionNumber].Columns);
        Assert.Equal("[DocumentGroupId] IS NOT NULL", indexes[SrsVersionIndexes.VersionNumber].Filter);
        Assert.True(indexes[SrsVersionIndexes.OnePending].IsUnique);
        Assert.Equal(new[] { "DocumentGroupId" }, indexes[SrsVersionIndexes.OnePending].Columns);
        Assert.Equal("[DocumentGroupId] IS NOT NULL AND [ProcessingStatus] IN (0, 1)", indexes[SrsVersionIndexes.OnePending].Filter);

        var foreignKey = Assert.Single(up.OfType<AddForeignKeyOperation>());
        Assert.Equal(("RequirementSources", "Id", ReferentialAction.Restrict), (foreignKey.PrincipalTable, foreignKey.PrincipalColumns!.Single(), foreignKey.OnDelete));

        var check = Assert.Single(up.OfType<AddCheckConstraintOperation>());
        Assert.Equal("CK_RequirementSources_Version", check.Name);
        Assert.Contains("[DocumentGroupId] IS NULL AND [VersionNumber] IS NULL AND [ProcessingStatus] IS NULL", check.Sql);
        Assert.Contains("[VersionNumber] >= 2", check.Sql);
    }

    [Fact]
    public void Down_removes_exactly_what_Up_added()
    {
        using var context = Context();
        var migration = Create(context);

        Assert.Equal(
            migration.UpOperations.OfType<AddColumnOperation>().Select(c => c.Name).Order(StringComparer.Ordinal),
            migration.DownOperations.OfType<DropColumnOperation>().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            migration.UpOperations.OfType<CreateIndexOperation>().Select(i => i.Name).Order(StringComparer.Ordinal),
            migration.DownOperations.OfType<DropIndexOperation>().Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Single(migration.DownOperations.OfType<DropForeignKeyOperation>());
        Assert.Single(migration.DownOperations.OfType<DropCheckConstraintOperation>());
    }

    [Fact]
    public void The_generated_sql_adds_columns_and_constraints_and_never_updates_or_deletes_rows()
    {
        using var context = Context();
        var migration = Create(context);
        var target = migration.TargetModel is IMutableModel mutable ? mutable.FinalizeModel() : migration.TargetModel!;
        target = context.GetService<IModelRuntimeInitializer>().Initialize(target, designTime: true, validationLogger: null);

        var sql = string.Join("\n", context.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, target).Select(c => c.CommandText));

        Assert.Contains("ALTER TABLE [RequirementSources] ADD [DocumentGroupId] uniqueidentifier NULL", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_RequirementSources_DocumentGroupId_Pending]", sql);
        Assert.DoesNotMatch(@"(?im)^\s*UPDATE\s", sql);
        Assert.DoesNotMatch(@"(?im)^\s*DELETE\s", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DROP|TRUNCATE)\s", sql);
        Assert.Contains("ON DELETE NO ACTION", sql); // the self-reference never cascades
        Assert.DoesNotContain("ON DELETE CASCADE", sql, StringComparison.OrdinalIgnoreCase);
    }

    // Phase 2: two new staging tables and one nullable column; nothing existing is altered, dropped or updated.
    [Fact]
    public void AddSrsVersionStaging_only_adds_the_staging_tables_their_indexes_and_a_nullable_summary_column()
    {
        using var context = Context();
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261202120124_AddSrsVersionStaging"], context.Database.ProviderName!);
        var up = migration.UpOperations;

        Assert.All(up, op => Assert.True(op is CreateTableOperation or CreateIndexOperation or AddColumnOperation, op.GetType().Name));
        Assert.Equal(new[] { "SrsRequirementChanges", "SrsStagedRequirements" },
            up.OfType<CreateTableOperation>().Select(t => t.Name).Order(StringComparer.Ordinal));
        var column = Assert.Single(up.OfType<AddColumnOperation>());
        Assert.Equal(("RequirementSources", "ProcessingSummaryJson", true), (column.Table, column.Name, column.IsNullable));

        var staged = up.OfType<CreateTableOperation>().Single(t => t.Name == "SrsStagedRequirements");
        Assert.Equal(ReferentialAction.Cascade, Assert.Single(staged.ForeignKeys).OnDelete);
        var changes = up.OfType<CreateTableOperation>().Single(t => t.Name == "SrsRequirementChanges");
        Assert.Equal(
            new[] { ("RequirementSources", ReferentialAction.Cascade), ("SrsStagedRequirements", ReferentialAction.NoAction) },
            changes.ForeignKeys.Select(f => (f.PrincipalTable, f.OnDelete)).OrderBy(f => f.PrincipalTable));
        Assert.DoesNotContain(changes.ForeignKeys, f => f.PrincipalTable == "Artifacts"); // never blocks deleting an artifact

        var unique = up.OfType<CreateIndexOperation>().Where(i => i.IsUnique).Select(i => i.Name).Order(StringComparer.Ordinal);
        Assert.Equal(new[]
        {
            "IX_SrsRequirementChanges_VersionSourceId_ExistingArtifactId",
            "IX_SrsRequirementChanges_VersionSourceId_StagedRequirementId",
            "IX_SrsStagedRequirements_VersionSourceId_StagingKey"
        }, unique);
    }

    // Phase 3: the decision audit table and six nullable columns on the change table; nothing existing is altered, dropped
    // or updated, and no artifact is referenced by a foreign key.
    [Fact]
    public void AddSrsChangeReview_only_adds_the_decision_table_its_indexes_and_nullable_change_columns()
    {
        using var context = Context();
        var assembly = context.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261202125129_AddSrsChangeReview"], context.Database.ProviderName!);
        var up = migration.UpOperations;

        Assert.All(up, op => Assert.True(op is CreateTableOperation or CreateIndexOperation or AddColumnOperation, op.GetType().Name));
        var table = Assert.Single(up.OfType<CreateTableOperation>());
        Assert.Equal("SrsChangeDecisions", table.Name);
        var fk = Assert.Single(table.ForeignKeys);
        Assert.Equal(("SrsRequirementChanges", ReferentialAction.Cascade), (fk.PrincipalTable, fk.OnDelete));

        var columns = up.OfType<AddColumnOperation>().ToList();
        Assert.All(columns, c => Assert.Equal(("SrsRequirementChanges", true), (c.Table, c.IsNullable)));
        Assert.Equal(
            new[] { "DecidedAt", "DecidedByUserId", "ExistingArtifactVersion", "ResultArtifactCode", "ResultArtifactId", "ResultVersion" },
            columns.Select(c => c.Name).Order(StringComparer.Ordinal));

        var unique = Assert.Single(up.OfType<CreateIndexOperation>().Where(i => i.IsUnique));
        Assert.Equal(("IX_SrsChangeDecisions_RequestId", "[RequestId] IS NOT NULL"), (unique.Name, unique.Filter));

        var target = migration.TargetModel is IMutableModel mutable ? mutable.FinalizeModel() : migration.TargetModel!;
        target = context.GetService<IModelRuntimeInitializer>().Initialize(target, designTime: true, validationLogger: null);
        var sql = string.Join("\n", context.GetService<IMigrationsSqlGenerator>().Generate(up, target).Select(c => c.CommandText));
        Assert.Contains("CREATE TABLE [SrsChangeDecisions]", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(UPDATE|DELETE|DROP|TRUNCATE)\s", sql);
    }

    [Fact]
    public void A_change_review_status_is_a_concurrency_token_in_the_model_and_the_snapshot()
    {
        using var context = Context();
        var assembly = context.GetService<IMigrationsAssembly>();

        foreach (var model in new IReadOnlyModel[] { context.GetService<IDesignTimeModel>().Model, assembly.ModelSnapshot!.Model })
        {
            var property = model.FindEntityType(typeof(SrsRequirementChange).FullName!)!.FindProperty(nameof(SrsRequirementChange.ReviewStatus))!;
            Assert.True(property.IsConcurrencyToken);
        }
    }

    [Fact]
    public void ProcessingStatus_is_a_concurrency_token_in_the_model_and_the_snapshot()
    {
        using var context = Context();
        var assembly = context.GetService<IMigrationsAssembly>();

        foreach (var model in new IReadOnlyModel[] { context.GetService<IDesignTimeModel>().Model, assembly.ModelSnapshot!.Model })
        {
            var property = model.FindEntityType(typeof(RequirementSource).FullName!)!.FindProperty(nameof(RequirementSource.ProcessingStatus))!;
            Assert.True(property.IsConcurrencyToken);
        }
    }
}
