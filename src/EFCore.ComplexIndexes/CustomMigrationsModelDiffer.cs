using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update.Internal;

namespace EFCore.ComplexIndexes;

#pragma warning disable EF1001

/// <summary>
/// Replaces EF Core's <see cref="MigrationsModelDiffer"/> at design time so that indexes declared on
/// complex-type properties produce <c>CreateIndexOperation</c>/<c>DropIndexOperation</c>. EF Core can
/// model complex properties but does not diff indexes over their nested columns; this fills that gap.
/// </summary>
/// <remarks>
/// Registered through <see cref="CustomDesignTimeServices"/>, which the packaged <c>.targets</c> file
/// wires up automatically — consumers do not construct this type. Providers extend it by overriding
/// <c>IsForwardedIndexAnnotation</c>, <c>IndexNameScope</c>, <c>ValidateCreateIndexOperation</c>,
/// <c>ResolveUnmappedPart</c> and <c>ResolveTemplatePart</c>.
/// </remarks>
/// <param name="typeMappingSource">EF Core relational type mapping source.</param>
/// <param name="migrationsAnnotationProvider">EF Core migrations annotation provider.</param>
/// <param name="relationalAnnotationProvider">EF Core relational annotation provider.</param>
/// <param name="rowIdentityMapFactory">EF Core row identity map factory.</param>
/// <param name="commandBatchPreparerDependencies">EF Core command batch preparer dependencies.</param>
public class CustomMigrationsModelDiffer(
    IRelationalTypeMappingSource     typeMappingSource,
    IMigrationsAnnotationProvider    migrationsAnnotationProvider,
    IRelationalAnnotationProvider    relationalAnnotationProvider,
    IRowIdentityMapFactory           rowIdentityMapFactory,
    CommandBatchPreparerDependencies commandBatchPreparerDependencies
)
    : MigrationsModelDiffer(
        // The EF Core major check, for an application that registers this differ (or a
        // satellite's, which constructs this one) by hand rather than through an entry point.
        EfCoreVersionGuard.Guarded(typeMappingSource),
        migrationsAnnotationProvider,
        relationalAnnotationProvider,
        rowIdentityMapFactory,
        commandBatchPreparerDependencies
    )
{
    /// <summary>
    /// Appended as a fake trailing column when an index requires the package's custom SQL generator
    /// (expression parts or NULLS ordering). The custom generator renders from the parts annotation
    /// and ignores <c>Columns</c>; if the stock generator gets the operation instead — i.e. the
    /// runtime wiring is missing — <c>CREATE INDEX</c> fails loudly with this name in the error
    /// message rather than applying a silently wrong index.
    /// </summary>
    public const string RuntimeWiringSentinel = "__requires_UseNpgsqlComplexIndexes__";

    /// <summary>
    /// Constructs the differ with the context it diffs for, which on SQLite decides whether a table
    /// rebuild may drop and re-create the complex indexes on that table.
    /// </summary>
    /// <remarks>
    /// The differ asks the context which migrations SQL generator would apply the migration. Only the
    /// one <c>UseComplexIndexes()</c> registers runs the re-creates after SQLite's rebuild; with any
    /// other, a migration that rebuilds a table carrying a complex index is refused.
    /// </remarks>
    /// <param name="typeMappingSource">EF Core relational type mapping source.</param>
    /// <param name="migrationsAnnotationProvider">EF Core migrations annotation provider.</param>
    /// <param name="relationalAnnotationProvider">EF Core relational annotation provider.</param>
    /// <param name="rowIdentityMapFactory">EF Core row identity map factory.</param>
    /// <param name="commandBatchPreparerDependencies">EF Core command batch preparer dependencies.</param>
    /// <param name="currentContext">The context the migration is diffed for.</param>
    public CustomMigrationsModelDiffer(
        IRelationalTypeMappingSource     typeMappingSource,
        IMigrationsAnnotationProvider    migrationsAnnotationProvider,
        IRelationalAnnotationProvider    relationalAnnotationProvider,
        IRowIdentityMapFactory           rowIdentityMapFactory,
        CommandBatchPreparerDependencies commandBatchPreparerDependencies,
        ICurrentDbContext                currentContext
    )
        : this(typeMappingSource, migrationsAnnotationProvider, relationalAnnotationProvider, rowIdentityMapFactory,
               commandBatchPreparerDependencies)
        => _currentContext = currentContext;

    private readonly ICurrentDbContext? _currentContext;

    /// <summary>
    /// Whether <paramref name="model"/> is one a project has stored: its snapshot, or the target
    /// model of a migration. A stored model is read and never refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What a differ refuses of a model it refuses of the one being built, so that the declaration
    /// can be changed. EF Core hands it a stored model on either side: the snapshot is the source of
    /// Up and the <em>target</em> of Down (<c>MigrationsScaffolder.ScaffoldMigration</c>), and
    /// <c>migrations remove</c> compares two stored models. Until 5.7.0 every "target only" check ran
    /// on whatever stood as the target, so a project whose snapshot held something a later version
    /// refuses could not scaffold the migration that takes it out: Up passed and Down threw the
    /// refusal whose advice had just been followed (#220).
    /// </para>
    /// <para>
    /// Told by shape: a snapshot rebuilds every entity type as a property bag, which is what
    /// <see cref="FindConvertedMember"/> relies on already. A model with one CLR entity type is
    /// never taken for stored, so a mistake here refuses too much, which is loud, and not too
    /// little. The one model the shape could excuse wrongly, a context of nothing but property
    /// bags, is told by reference where the differ knows its context: the context's own model is
    /// held to every check, whatever its shape.
    /// </para>
    /// </remarks>
    private protected bool IsStoredModel(IRelationalModel? model)
        => model is not null && IsStoredModel(model.Model);

    /// <summary>
    /// <see cref="IsStoredModel(IRelationalModel?)"/> for a check that runs while one part is
    /// resolved, where the entity type is at hand and the relational model is not.
    /// </summary>
    private protected bool IsStoredModel(IModel model)
    {
        if (_currentContext is not null
         && ReferenceEquals(model, _currentContext.Context.GetService<IDesignTimeModel>().Model))
            return false;

        var any = false;
        foreach (var entityType in model.GetEntityTypes())
        {
            if (!entityType.IsPropertyBag)
                return false;

            any = true;
        }

        return any;
    }

    // Read from the type mapping source because the differ has no other view of the provider; the
    // core serves SQLite without a satellite.
    private readonly bool _rebuildsTablesLikeSqlite =
        typeMappingSource.GetType().Namespace?.StartsWith("Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal) == true;

    // For messages: the provider's assembly, which is what a consumer installed.
    private readonly string _provider =
        typeMappingSource.GetType().Namespace?.StartsWith("Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal) == true
            ? "SQLite"
            : typeMappingSource.GetType().Assembly.GetName().Name ?? typeMappingSource.GetType().Name;

    // The satellite whose differ this provider's models need, when one exists.
    private readonly Satellite? _satellite =
        Satellites.FirstOrDefault(s => typeMappingSource.GetType().Namespace?.StartsWith(s.ProviderNamespace, StringComparison.Ordinal) == true);

    // The columns the base operations rename, by source table and source column name. Set only
    // while ResolveSource runs, so that RenderedColumn is the identity for the target model.
    private Dictionary<(string Table, string? Schema, string Column), string>? _sourceColumnRenames;

    /// <summary>
    /// Resolves the source model under the column names the base operations rename its columns to.
    /// </summary>
    /// <remarks>
    /// PostgreSQL, SQL Server and SQLite keep an index or constraint when a column it reads is
    /// renamed, and EF Core emits only the <c>RenameColumnOperation</c> for its own indexes. The
    /// descriptors compare the SQL they would render, so a source resolved under its own column
    /// names never matched the target, and every declaration on a renamed column was dropped and
    /// created again: a full rebuild under an exclusive lock (#182). Only what this package renders
    /// from a column takes the new name (column parts, placeholders, JSON extractions, INCLUDE
    /// entries, implicit filters). Names keep the source's own columns, so a default name that
    /// follows the column is a rename, as EF Core's are, and verbatim SQL is compared as written.
    /// </remarks>
    private protected T ResolveSource<T>(IReadOnlyList<MigrationOperation> operations, Func<T> resolve)
    {
        _sourceColumnRenames = SourceColumnRenames(operations);
        try
        {
            return resolve();
        }
        finally
        {
            _sourceColumnRenames = null;
        }
    }

    // EF Core names the table of a RenameColumnOperation as the target has it, and renames a
    // table before its columns; the key is the source's name for the table. NewSchema is the
    // target's schema, null for the default one (#185).
    private static Dictionary<(string Table, string? Schema, string Column), string>? SourceColumnRenames(
        IReadOnlyList<MigrationOperation> operations)
    {
        var sourceTables = new Dictionary<(string Name, string? Schema), (string Name, string? Schema)>();
        foreach (var rename in operations.OfType<RenameTableOperation>())
            sourceTables[(rename.NewName ?? rename.Name, rename.NewSchema)] = (rename.Name, rename.Schema);

        Dictionary<(string Table, string? Schema, string Column), string>? renames = null;
        foreach (var rename in operations.OfType<RenameColumnOperation>())
        {
            var (table, schema) = sourceTables.GetValueOrDefault((rename.Table, rename.Schema), (rename.Table, rename.Schema));
            (renames ??= [])[(table, schema, rename.Name)] = rename.NewName;
        }

        return renames;
    }

    /// <summary>
    /// The name a column of <paramref name="storeObject"/> has after the base operations: renamed
    /// while the source model is resolved, unchanged otherwise.
    /// </summary>
    private protected string RenderedColumn(string column, StoreObjectIdentifier storeObject)
        => _sourceColumnRenames is { } renames && renames.TryGetValue((storeObject.Name, storeObject.Schema, column), out var renamed)
               ? renamed
               : column;

    /// <summary>
    /// What only each satellite's differ renders — the index options it forwards (its
    /// <c>IsForwardedIndexAnnotation</c> whitelist), the entity-type annotations that declare its
    /// constraints, and whether it filters a unique index's nullable columns — and the registration
    /// that selects that differ. <c>CoreDifferSatelliteOptionTests</c> holds the options to the
    /// satellites' builders and the annotation names to the satellites' own constants, so a
    /// declaration added there cannot be missing here.
    /// </summary>
    internal static readonly Satellite[] Satellites =
    [
        new("Microsoft.EntityFrameworkCore.SqlServer", "SQL Server", "EFCore.ComplexIndexes.SqlServer", "UseSqlServerComplexIndexes()",
            ["SqlServer:Clustered", "SqlServer:Include", "SqlServer:Online", "SqlServer:FillFactor", "SqlServer:SortInTempDb", "SqlServer:DataCompression"],
            OptionPrefix: null,
            Declarations: [],
            FiltersNullableUniqueIndexes: true,
            RendersIndexParts: false),
        new("Npgsql.EntityFrameworkCore.PostgreSQL", "PostgreSQL", "EFCore.ComplexIndexes.PostgreSQL", "UseNpgsqlComplexIndexes()",
            ["Npgsql:IndexMethod", "Npgsql:IndexOperators", "Npgsql:IndexInclude", "Npgsql:CreatedConcurrently", "Npgsql:NullsDistinct", "Npgsql:IndexCollation"],
            OptionPrefix: "Npgsql:StorageParameter:",
            Declarations:
            [
                ("CustomExclusion:Constraints", "exclusion constraint"),
                ("CustomTemporal:Constraints",  "temporal constraint"),
                ("CustomTemporal:ForeignKeys",  "temporal foreign key"),
            ],
            FiltersNullableUniqueIndexes: false,
            RendersIndexParts: true),
    ];

    internal sealed record Satellite(
        string                                          ProviderNamespace,
        string                                          Provider,
        string                                          Package,
        string                                          Registration,
        HashSet<string>                                 Options,
        string?                                         OptionPrefix,
        IReadOnlyList<(string Annotation, string Kind)> Declarations,
        bool                                            FiltersNullableUniqueIndexes,
        bool                                            RendersIndexParts)
    {
        public bool IsOption(string annotationName)
            => Options.Contains(annotationName)
            || OptionPrefix is not null && annotationName.StartsWith(OptionPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Runs EF Core's own diff, then adds the operations for complex-type indexes.
    /// </summary>
    /// <param name="source">The model migrated from — typically the snapshot.</param>
    /// <param name="target">The model migrated to — the current <c>OnModelCreating</c> result.</param>
    /// <returns>
    /// The base operations with this package's drops prepended and creates appended. The order is
    /// load-bearing: an index moving between a native <c>HasIndex</c> and a complex-index declaration
    /// yields a base create plus a same-named drop from here, and only drops-first avoids a collision
    /// at apply time.
    /// </returns>
    public override IReadOnlyList<MigrationOperation> GetDifferences(
        IRelationalModel? source,
        IRelationalModel? target
    )
    {
        ThrowIfSatelliteVersionDiffers(GetType());

        var operations = base.GetDifferences(source, target);

        var sourceIndexes = ResolveSource(operations, () => ExtractAllIndexDescriptors(source));
        var targetIndexes = ExtractAllIndexDescriptors(target);

        // The model being built only: the source is history, and so is a stored model that stands
        // as the target, which is what Down and migrations remove hand over (IsStoredModel). A
        // snapshot that already contains a collision must still be diffable, both ways, or the
        // model could never be fixed.
        var refuses = !IsStoredModel(target);
        if (refuses)
        {
            ValidateUniqueIndexNames(targetIndexes);
            ValidateNoNativeIndexNameCollision(target, targetIndexes);
            ValidateIndexNameLengths(target, targetIndexes);
            ValidateQueryUsableLeadingParts(targetIndexes);
            ValidateFilterComparisons(targetIndexes);
            ValidateRenderableParts(targetIndexes);
            ValidateNothingOnlyTheSatelliteRenders(target, targetIndexes);
            ValidateIncludedColumns(target, targetIndexes);
            if (target is not null)
                ValidateTargetIndexes(target, targetIndexes);
        }

        if (sourceIndexes.Count == 0 && targetIndexes.Count == 0)
            return operations;

        // SQLite rebuilds these tables after every other operation, and only the generator
        // UseComplexIndexes() registers runs anything after the rebuild.
        var rebuiltTables = _rebuildsTablesLikeSqlite
                                ? SqliteRebuiltTables(operations, targetIndexes)
                                : [];

        var droppedTables = operations
                           .OfType<DropTableOperation>()
                           .Select(o => (o.Name, o.Schema))
                           .ToHashSet();

        // Tables the base operations rename: compare source indexes under their *new* table
        // identity so a renamed table doesn't drop and recreate every index it carries. Drops still
        // execute against the old name — they run before the rename. EF Core writes the target's
        // schema into NewSchema, null for the default one, so null is a move there, not "unchanged"
        // (#185).
        var renamedTables = new Dictionary<(string Name, string? Schema), (string Name, string? Schema)>();
        foreach (var rename in operations.OfType<RenameTableOperation>())
            renamedTables[(rename.Name, rename.Schema)] = (rename.NewName ?? rename.Name, rename.NewSchema);

        // Normalized descriptor → the original (table, schema) a drop must target.
        var normalizedSource = new Dictionary<IndexDescriptor, (string Table, string? Schema)>();
        foreach (var src in sourceIndexes)
        {
            var normalized = renamedTables.TryGetValue((src.TableName, src.Schema), out var to)
                                 ? src with { TableName = to.Name, Schema = to.Schema }
                                 : src;
            normalizedSource.TryAdd(normalized, (src.TableName, src.Schema));
        }

        var pendingDrops = normalizedSource.Keys
                                           .Where(src => !targetIndexes.Contains(src)
                                                      && !droppedTables.Contains(normalizedSource[src]))
                                           .ToList();

        var pendingCreates = targetIndexes.Where(tgt => !normalizedSource.ContainsKey(tgt)).ToList();

        // A drop/create pair that differs only by name is a rename — cheap DDL instead of an index
        // rebuild — on providers whose generator can rename these indexes standalone.
        var renamePairs = new List<(IndexDescriptor From, IndexDescriptor To)>();
        if (CanRenameIndexes)
        {
            for (var i = pendingDrops.Count - 1; i >= 0; i--)
            {
                var dropped = pendingDrops[i];
                var renamed = pendingCreates.FirstOrDefault(c => (dropped with { IndexName = c.IndexName }).Equals(c));
                if (renamed is null)
                    continue;

                renamePairs.Add((dropped, renamed));
                pendingDrops.RemoveAt(i);
                pendingCreates.Remove(renamed);
            }
        }

        // An unchanged index can still be in the way of a base operation, because EF does not know
        // it exists and so never moves it: SQL Server refuses to alter a column an index uses. Such
        // an index is dropped before the base operations and created after them, like a changed one.
        bool InTheWay(IndexDescriptor current)
        {
            var columns       = ColumnsReadBy(target!, current);
            var filterColumns = ColumnsNamedIn(target!, current.TableName, current.Schema, current.Filter ?? "", IndexNameComparer);
            return operations.Any(o => o is ITableMigrationOperation table
                                    && table.Table  == current.TableName
                                    && table.Schema == current.Schema
                                    && RequiresIndexRecreation(o, current, columns, filterColumns));
        }

        if (target is not null)
        {
            foreach (var (kept, origin) in normalizedSource)
            {
                if (!targetIndexes.TryGetValue(kept, out var current) || droppedTables.Contains(origin) || !InTheWay(current))
                    continue;

                pendingDrops.Add(kept);
                pendingCreates.Add(current);
            }
        }

        // Renames run after the base operations, so a rename stays one only when nothing before it
        // needs its index gone: not a base operation the index is in the way of (#141), and not
        // anything the target model gives the old name to, which the base operations may create
        // first (#143) — a native index, a key, another complex index renamed into it. Otherwise the
        // pair is a drop under the old name before the base operations and a create after them.
        var renames = new List<MigrationOperation>();
        foreach (var (from, to) in renamePairs)
        {
            if (target is not null && (InTheWay(to) || IsIndexNameInUse(target, targetIndexes, to, from.IndexName)))
            {
                pendingDrops.Add(from);
                pendingCreates.Add(to);
                continue;
            }

            renames.Add(new RenameIndexOperation
                        {
                            Name    = from.IndexName,
                            NewName = to.IndexName,
                            Table   = to.TableName,
                            Schema  = to.Schema
                        });
        }

        // A rebuild drops every index on the table and re-creates only EF Core's. Each complex index
        // on it is dropped before the base operations, which the rebuild would do anyway, and created
        // after the rebuild, unchanged ones included.
        var afterRebuild = targetIndexes.Where(i => rebuiltTables.ContainsKey((i.TableName, i.Schema))).ToList();
        foreach (var index in afterRebuild)
        {
            pendingCreates.Remove(index);
            if (normalizedSource.ContainsKey(index) && !pendingDrops.Contains(index))
                pendingDrops.Add(index);
        }

        // Placed before the base operations: an index that moves between a native HasIndex and a
        // complex-index declaration surfaces as a base-emitted CreateIndex plus our DropIndex of the
        // same name, and a removed complex property surfaces as a base DropColumn that would take
        // the index down with it — in both cases the drop must run first.
        var drops = new List<MigrationOperation>();
        foreach (var src in pendingDrops)
        {
            var (table, schema) = normalizedSource[src];
            drops.Add(new DropIndexOperation
                      {
                          Name   = src.IndexName,
                          Table  = table,
                          Schema = schema
                      });
        }

        // Placed after the drops and before the base operations, under the table's name at that
        // point. The generator UseComplexIndexes() registers moves them behind SQLite's rebuild and
        // follows the table's renames; any other generator runs them where they stand and fails on
        // the filter's marker, before the rebuild has dropped anything. Further down, EF's SQLite
        // generator would hold back a create whose column the rebuild adds back, and lose it.
        var rebuildCreates = new List<CreateIndexOperation>();
        foreach (var tgt in afterRebuild)
        {
            var op = BuildCreateIndexOperation(tgt, refuses);
            (op.Table, op.Schema) = rebuiltTables[(tgt.TableName, tgt.Schema)];
            op.Filter = SqliteRebuildMigrationsSqlGenerator.Mark(op.Filter);
            op.AddAnnotation(ComplexIndexAnnotations.AfterTableRebuild, true);
            rebuildCreates.Add(op);
        }

        // Placed after the base operations, so newly added columns exist before their indexes.
        var creates = new List<CreateIndexOperation>();
        foreach (var tgt in pendingCreates)
            creates.Add(BuildCreateIndexOperation(tgt, refuses));

        if (refuses)
            ValidateCreatedIndexes([.. rebuildCreates, .. creates]);

        if (drops.Count == 0 && renames.Count == 0 && rebuildCreates.Count == 0 && creates.Count == 0)
            return operations;

        return [.. drops, .. rebuildCreates, .. operations, .. renames, .. creates];
    }

    // validate: false for a stored model's index, which Down creates again as it was scaffolded.
    private CreateIndexOperation BuildCreateIndexOperation(IndexDescriptor tgt, bool validate)
    {
        var op = new CreateIndexOperation
                 {
                     Name     = tgt.IndexName,
                     Table    = tgt.TableName,
                     Schema   = tgt.Schema,
                     // EF's MigrationBuilder.CreateIndex rejects an empty column list, so for
                     // expression indexes we fill Columns with the verbatim part values (the
                     // provider SQL generator renders from the IndexParts annotation instead).
                     // The sentinel makes a missing runtime wiring fail loudly at apply time.
                     Columns = tgt.RequiresPartsAnnotation
                                   ? [.. tgt.Parts.Select(p => p.Value), RuntimeWiringSentinel]
                                   : [.. tgt.Parts.Select(p => p.Value)],
                     IsUnique = tgt.IsUnique,
                     Filter   = tgt.Filter
                 };

        // null means all-ascending — leave it so existing ascending indexes don't churn.
        if (tgt.Parts.Any(p => p.Descending))
            op.IsDescending = tgt.RequiresPartsAnnotation
                                  ? [.. tgt.Parts.Select(p => p.Descending), false]
                                  : [.. tgt.Parts.Select(p => p.Descending)];

        // Forward the whitelisted provider annotations — provider SQL generators handle their own
        foreach (var (key, value) in tgt.ProviderAnnotations)
            op.AddAnnotation(ToOperationAnnotationName(key), value);

        // Ordered parts are needed when the stock generator can't render the index: expression
        // parts have no slot in Columns, and NULLS FIRST/LAST has no slot on the native
        // operation. Plain column indexes render from Columns and stay annotation-free.
        if (tgt.RequiresPartsAnnotation)
            op.AddAnnotation(ComplexIndexAnnotations.IndexParts, IndexPartsSerializer.Serialize(tgt.Parts));

        if (validate)
            ValidateCreateIndexOperation(op);

        return op;
    }

    /// <summary>
    /// The tables SQLite rebuilds for these operations that carry a complex index in the target
    /// model, each under its name after the migration, mapped to its name before the migration's
    /// renames. Fails when no generator that runs after the rebuild is registered.
    /// </summary>
    /// <remarks>
    /// SQLite runs an <c>ALTER COLUMN</c>, a <c>DROP COLUMN</c> and every key, foreign key, unique or
    /// check constraint change by rebuilding the table (<c>CREATE TABLE "ef_temp_…"</c>, copy, drop,
    /// rename), and EF Core re-creates only the indexes in its own model. Every complex index on the
    /// table vanished, unique ones included, the migration applied cleanly, and the snapshot still
    /// listed the index. Dropping it before and creating it after does not help here:
    /// <c>SqliteMigrationsSqlGenerator</c> emits every rebuild after all other operations of the
    /// migration, so any <c>CREATE INDEX</c> from this differ runs first and goes down with the old
    /// table. Only the generator <c>UseComplexIndexes()</c> registers can run one after the rebuild.
    /// The list mirrors that generator's <c>RewriteOperations</c> (EF Core 10).
    /// </remarks>
    private Dictionary<(string Name, string? Schema), (string Name, string? Schema)> SqliteRebuiltTables(
        IReadOnlyList<MigrationOperation> operations, HashSet<IndexDescriptor> targetIndexes)
    {
        var created = operations.OfType<CreateTableOperation>().Select(o => (o.Name, o.Schema)).ToHashSet();

        // Operations before a RenameTable name the old table; the rebuild runs under the new name.
        var renamed = new Dictionary<(string Name, string? Schema), (string Name, string? Schema)>();
        var rebuilt = new Dictionary<(string Name, string? Schema), MigrationOperation>();

        foreach (var operation in operations)
        {
            if (operation is RenameTableOperation rename)
            {
                var to = (rename.NewName ?? rename.Name, rename.NewSchema);
                foreach (var key in renamed.Where(r => r.Value == (rename.Name, rename.Schema)).Select(r => r.Key).ToList())
                    renamed[key] = to;
                renamed[(rename.Name, rename.Schema)] = to;
                if (rebuilt.Remove((rename.Name, rename.Schema), out var trigger))
                    rebuilt[to] = trigger;
                continue;
            }

            var rebuilds = operation switch
            {
                AddForeignKeyOperation foreignKey => !created.Contains((foreignKey.Table, foreignKey.Schema)),
                AddColumnOperation addColumn      => addColumn.Comment is not null,
                AlterColumnOperation or DropColumnOperation or AlterTableOperation
                    or AddPrimaryKeyOperation or DropPrimaryKeyOperation
                    or AddUniqueConstraintOperation or DropUniqueConstraintOperation
                    or AddCheckConstraintOperation or DropCheckConstraintOperation
                    or DropForeignKeyOperation => true,
                _ => false,
            };

            if (rebuilds && operation is ITableMigrationOperation table)
                rebuilt.TryAdd((table.Table, table.Schema), operation);
            else if (rebuilds && operation is AlterTableOperation alterTable)
                rebuilt.TryAdd((alterTable.Name, alterTable.Schema), operation);
        }

        var result = new Dictionary<(string Name, string? Schema), (string Name, string? Schema)>();
        foreach (var ((table, schema), trigger) in rebuilt)
        {
            var lost = targetIndexes.Where(i => i.TableName == table && i.Schema == schema)
                                    .Select(i => $"'{i.IndexName}'")
                                    .ToList();
            if (lost.Count == 0)
                continue;

            if (RefusesSqliteRebuild() is { } remedy)
            {
                var what = trigger switch
                {
                    AlterColumnOperation alter => $"altering column '{alter.Name}'",
                    DropColumnOperation drop   => $"dropping column '{drop.Name}'",
                    _                          => $"a {trigger.GetType().Name.Replace("Operation", "")}",
                };

                throw new InvalidOperationException(
                    $"SQLite rebuilds table '{table}' for this migration ({what}) and re-creates only the indexes EF Core "
                  + $"knows, so the complex index{(lost.Count == 1 ? "" : "es")} {string.Join(", ", lost)} on it would be dropped "
                  + "and not created again, while the migration applies cleanly. EF Core's SQLite generator runs every table "
                  + $"rebuild after all other operations, so only a generator wrapped around it can re-create them. {remedy} "
                  + "Or split the change into three migrations: remove the complex index declarations on "
                  + $"'{table}' and add a migration; make this change and add a migration; declare the indexes again and "
                  + "add a migration.");
            }

            result[(table, schema)] = renamed.Where(r => r.Value == (table, schema))
                                             .Select(r => r.Key)
                                             .DefaultIfEmpty((table, schema))
                                             .First();
        }

        return result;
    }

    /// <summary>
    /// Why a migration that rebuilds a table carrying a complex index cannot re-create it, and what
    /// to do about it; <c>null</c> when the generator in effect is the one that can.
    /// </summary>
    /// <remarks>
    /// Asked of the context rather than of the options, because the generator in effect is what EF
    /// Core resolves once every extension and every <c>ReplaceService</c> has had its turn: two
    /// packages replacing one service leave one of them, without a word.
    /// </remarks>
    private string? RefusesSqliteRebuild()
    {
        const string call = "Call UseComplexIndexes() after UseSqlite() on the context dotnet ef uses, and this package "
                          + "re-creates them after the rebuild.";
        if (_currentContext is null)
            return call;

        var context   = _currentContext.Context;
        var generator = context.GetService<IMigrationsSqlGenerator>();
        if (generator is SqliteRebuildMigrationsSqlGenerator)
            return null;

        var extensions = context.GetService<IDbContextOptions>().Extensions.ToList();
        var ours       = extensions.FindIndex(e => e is ComplexIndexOptionsExtension);
        if (ours < 0)
            return call;

        // EF Core applies the extensions in the order they were first added.
        if (extensions.Skip(ours).Any(e => e.Info.IsDatabaseProvider))
            return "UseComplexIndexes() was called before UseSqlite(), when there was no migrations SQL generator to wrap: "
                 + "call it after UseSqlite(), and this package re-creates them after the rebuild.";

        return $"UseComplexIndexes() wrapped the migrations SQL generator, but the one in effect is {generator.GetType().FullName}: "
             + "another registration replaces IMigrationsSqlGenerator, and EF Core keeps only one.";
    }

    /// <summary>
    /// Reports whether the two models differ, including in the declarations this package owns.
    /// </summary>
    /// <remarks>
    /// EF Core's implementation runs its protected <c>Diff</c> directly rather than the public
    /// <see cref="GetDifferences"/> this class overrides, so it never saw a complex index, exclusion
    /// constraint or temporal constraint change. Everything built on it then reported "no changes"
    /// for exactly those changes: <c>dotnet ef migrations has-pending-model-changes</c>, the
    /// pending-model-changes warning <c>Migrate()</c> raises, and the snapshot check in
    /// <c>migrations remove</c>. Routing through <see cref="GetDifferences"/> also picks up whatever
    /// a provider satellite adds in its own override.
    /// </remarks>
    /// <param name="source">The model migrated from — typically the snapshot.</param>
    /// <param name="target">The model migrated to — the current <c>OnModelCreating</c> result.</param>
    /// <returns><c>true</c> if migrating from <paramref name="source"/> to <paramref name="target"/> needs any operation.</returns>
    public override bool HasDifferences(IRelationalModel? source, IRelationalModel? target)
        => GetDifferences(source, target).Count > 0;

    /// <summary>
    /// Called for each <see cref="CreateIndexOperation"/> this differ emits, before it joins the
    /// operation list. Provider satellites override this to reject declarations their provider
    /// cannot express.
    /// </summary>
    /// <remarks>
    /// Only operations built from complex-index declarations reach this method. Satellites must not
    /// instead sweep the finished operation list: it also contains the operations the base EF differ
    /// emitted for native <c>HasIndex</c> declarations, which are none of this package's business —
    /// validating those turns any provider index option the satellite does not happen to know about
    /// into a hard failure of the consumer's whole <c>migrations add</c>, for a model that never
    /// touched this package.
    /// </remarks>
    protected virtual void ValidateCreateIndexOperation(CreateIndexOperation operation) { }

    /// <summary>
    /// Called once with every <see cref="CreateIndexOperation"/> this differ emitted, after they are
    /// all built. Satellites override this to reject combinations that are only visible across
    /// several indexes — for instance, a provider allowing at most one clustered index per table.
    /// </summary>
    /// <remarks>
    /// The list holds only this package's operations, for the same reason as
    /// <see cref="ValidateCreateIndexOperation"/>: the base EF differ's operations for native
    /// <c>HasIndex</c> declarations are not this package's to police.
    /// </remarks>
    protected virtual void ValidateCreatedIndexes(IReadOnlyList<CreateIndexOperation> operations) { }

    /// <summary>
    /// Called once with every complex index the <em>target</em> model declares, changed or not, for
    /// the checks that depend on what the table holds after the migration rather than on what the
    /// migration creates.
    /// </summary>
    /// <remarks>
    /// The SQL Server satellite counts clustered indexes here: a second clustered index added in a
    /// later migration is not among that migration's creates, and checking the source model as
    /// well would refuse the very migration that fixes a snapshot holding a conflict. Internal
    /// because the descriptor is; the satellites see it through <c>InternalsVisibleTo</c>.
    /// </remarks>
    internal virtual void ValidateTargetIndexes(IRelationalModel target, IReadOnlyCollection<IndexDescriptor> indexes) { }

    /// <summary>
    /// Whether a base operation on an index's table cannot run while the index exists, so that an
    /// unchanged complex index has to be dropped before the base operations and created again after
    /// them.
    /// </summary>
    /// <remarks>
    /// EF Core moves its own indexes out of the way of its operations, and a complex index is not
    /// one of them. Off in the core: SQLite's in-place operations and MySQL need nothing.
    /// The SQL Server satellite turns it on for <c>ALTER COLUMN</c>, which SQL Server refuses on a
    /// column an index uses. The PostgreSQL one turns it on for a column Npgsql drops and adds
    /// again (#184) and, through the internal overload that gets the index, for a type change
    /// under a filter or an expression (#221).
    /// </remarks>
    /// <param name="operation">A base operation on the index's table.</param>
    /// <param name="columns">Every column the index reads: its key columns, included columns, and the columns its filter or expressions name.</param>
    /// <returns><c>true</c> to drop the index before the base operations and create it after them.</returns>
    protected virtual bool RequiresIndexRecreation(MigrationOperation operation, IReadOnlySet<string> columns) => false;

    // RequiresIndexRecreation with the columns the index's filter names, for a provider that treats
    // those apart: SQL Server renames a key or included column under an index, and rejects renaming
    // one a filter reads (#182). Internal, since the descriptor's filter is.
    internal virtual bool RequiresIndexRecreation(MigrationOperation operation, IReadOnlySet<string> columns, IReadOnlySet<string> filterColumns)
        => RequiresIndexRecreation(operation, columns);

    // RequiresIndexRecreation with the index itself, for a provider whose answer depends on how the
    // index reads a column: PostgreSQL changes a type under a key column cleanly, and under a filter
    // or an expression it does not (#221). Internal, since the descriptor is.
    internal virtual bool RequiresIndexRecreation(
        MigrationOperation operation, IndexDescriptor index, IReadOnlySet<string> columns, IReadOnlySet<string> filterColumns)
        => RequiresIndexRecreation(operation, columns, filterColumns);

    // Key columns, every included column (an array-valued provider option), and the table's
    // columns that the filter or an expression part names. The text match over-approximates, which
    // costs at most a needless rebuild. Names compare as the provider compares identifiers
    // (IndexNameComparer): SQL Server reads a filter's [note] or an INCLUDE entry "note" as the
    // column Note, and ValidateIncludedColumns accepts that spelling, so an ordinal match missed
    // what the index reads and left it in the way of ALTER COLUMN (Msg 5074, #189).
    private HashSet<string> ColumnsReadBy(IRelationalModel target, IndexDescriptor index)
    {
        var columns = index.ColumnNames.ToHashSet(IndexNameComparer);

        foreach (var value in index.ProviderAnnotations.Values)
            if (value is string[] names)
                columns.UnionWith(names);

        var text = string.Join(" ", index.Parts.Where(p => p.IsExpression).Select(p => p.Value).Append(index.Filter ?? ""));
        columns.UnionWith(ColumnsNamedIn(target, index.TableName, index.Schema, text, IndexNameComparer));

        return columns;
    }

    // The table's columns whose names occur in the text: an over-approximation, like ColumnsReadBy,
    // under the provider's identifier comparison (ordinal unless given). Internal for the
    // PostgreSQL differ's constraints, which read columns the same way (#184).
    internal static HashSet<string> ColumnsNamedIn(
        IRelationalModel target, string tableName, string? schema, string text, StringComparer? comparer = null)
    {
        comparer ??= StringComparer.Ordinal;
        var comparison = comparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return text.Length > 0 && target.FindTable(tableName, schema) is { } table
                   ? table.Columns.Select(c => c.Name).Where(name => text.Contains(name, comparison)).ToHashSet(comparer)
                   : new HashSet<string>(comparer);
    }

    /// <summary>
    /// Whether name-only index changes are emitted as <see cref="RenameIndexOperation"/> instead of
    /// drop + create. Off in the core: not every provider can rename these indexes standalone
    /// (SQLite's generator recreates a renamed index from the relational model, where
    /// annotation-declared indexes don't exist). The PostgreSQL and SQL Server satellites enable it.
    /// </summary>
    protected virtual bool CanRenameIndexes => false;

    /// <summary>
    /// Where the provider requires index names to be unique, which decides what a complex index
    /// name is checked against at <c>migrations add</c>. The core default is
    /// <see cref="EFCore.ComplexIndexes.IndexNameScope.Database"/>, SQLite's rule: SQLite rejects a
    /// second <c>CREATE INDEX</c> under a name used on any other table, and ignores the schemas a
    /// model configures. The SQL Server satellite narrows it to
    /// <see cref="EFCore.ComplexIndexes.IndexNameScope.Table"/>, the PostgreSQL one to
    /// <see cref="EFCore.ComplexIndexes.IndexNameScope.Schema"/>.
    /// </summary>
    /// <remarks>
    /// The core also serves providers without a satellite, and the default is the widest scope on
    /// purpose: on a provider that scopes names more narrowly it costs a rename the database would
    /// not have needed, where a narrower default approves a migration that fails when applied.
    /// </remarks>
    protected virtual IndexNameScope IndexNameScope => IndexNameScope.Database;

    /// <summary>
    /// How the provider compares index names, which decides whether two names that differ only in
    /// case collide. The core default is <see cref="StringComparer.OrdinalIgnoreCase"/>: SQLite
    /// compares identifiers without regard to case even when they are quoted, and SQL Server does
    /// under its default collation. The PostgreSQL satellite compares ordinally, because EF Core
    /// quotes every identifier and PostgreSQL keeps the case of a quoted one.
    /// </summary>
    /// <remarks>
    /// Ignoring case is the default for the reason the widest <see cref="IndexNameScope"/> is: where
    /// the database tells the two names apart — a case-sensitive SQL Server collation, a letter
    /// outside ASCII on SQLite, which folds ASCII only — it costs a rename, where comparing
    /// ordinally approves a migration that fails when applied.
    /// </remarks>
    protected virtual StringComparer IndexNameComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Decides whether a property-level annotation is carried onto the emitted
    /// <see cref="CreateIndexOperation"/> as a provider index option. The core package forwards
    /// nothing; provider satellites override this to whitelist exactly the index-option keys their
    /// SQL generator renders (e.g. <c>Npgsql:IndexMethod</c>). A whitelist keeps EF column facets
    /// (<c>Relational:ColumnName</c>, <c>Relational:ColumnType</c>, …) from leaking into index
    /// operations, where snapshot/code-model asymmetries caused phantom drop/create churn.
    /// </summary>
    protected virtual bool IsForwardedIndexAnnotation(string annotationName) => false;

    /// <summary>
    /// Maps the key an index option is <em>stored</em> under to the key the provider's SQL generator
    /// <em>reads</em> from the operation, when the two differ. The default keeps the key.
    /// </summary>
    /// <remarks>
    /// Options are stored under provider model keys (<c>Npgsql:IndexCollation</c>) because the
    /// property-level API writes them onto the property, where an EF relational key such as
    /// <c>Relational:Collation</c> would be read as a <em>column</em> facet. Npgsql's generator,
    /// however, reads index collations from <c>Relational:Collation</c> on the operation — the model
    /// annotation provider does that mapping for native indexes, and this hook does it for ours.
    /// Comparison happens on the stored key, so the mapping never affects diffing.
    /// </remarks>
    protected virtual string ToOperationAnnotationName(string annotationName) => annotationName;

    /// <summary>
    /// The filter a provider gives an index declared without one, the way EF Core's conventions give
    /// it to the provider's own indexes. Null in the core.
    /// </summary>
    /// <remarks>
    /// Resolved on both sides of the diff, like every other part of the descriptor, so a provider that
    /// starts adding one must gate it on <see cref="ComplexIndexAnnotations.RenderingVersion"/>:
    /// otherwise the source would resolve alike and an existing index would never change.
    /// </remarks>
    /// <param name="entityType">The entity type that declares the index.</param>
    /// <param name="storeObject">The index's table.</param>
    /// <param name="columns">The index's key columns, expression parts left out.</param>
    /// <param name="isUnique">Whether the index is unique.</param>
    /// <param name="providerAnnotations">The index's forwarded provider options.</param>
    /// <returns>The filter, or null for none.</returns>
    protected virtual string? ImplicitFilter(
        IEntityType                           entityType,
        StoreObjectIdentifier                 storeObject,
        IReadOnlyList<string>                 columns,
        bool                                  isUnique,
        IReadOnlyDictionary<string, object?>  providerAnnotations
    ) => null;

    /// <summary>
    /// Transforms a forwarded provider-annotation value before it is compared and stamped onto the
    /// index operation. Satellites use this to resolve property paths inside their option values —
    /// e.g. INCLUDE lists — to column names. The default returns the value unchanged.
    /// </summary>
    protected virtual object? TransformIndexAnnotation(
        IEntityType           entityType,
        string                annotationName,
        object?               value,
        StoreObjectIdentifier storeObject
    ) => value;

    /// <summary>
    /// Resolves each entry of an INCLUDE-style column list: an entry that matches a property path
    /// (including complex members) becomes its mapped column name; anything else passes through
    /// verbatim as a column name, so pre-v5 declarations keep working. In the target model, an
    /// entry under <c>Npgsql:IndexInclude</c> or <c>SqlServer:Include</c> that names no column of
    /// the table fails at <c>migrations add</c>.
    /// </summary>
    protected static object? ResolveIncludeList(IEntityType entityType, object? value, StoreObjectIdentifier storeObject)
    {
        if (value is string || value is not System.Collections.IEnumerable enumerable)
            return value;

        return enumerable.Cast<object?>()
                         .Select(entry => entry?.ToString() ?? "")
                         .Select(entry => ResolveColumnName(entityType, entry, storeObject) ?? entry)
                         .ToArray();
    }

    // ResolveIncludeList under the source's column renames (ResolveSource). A verbatim entry is a
    // column name too, so it takes the new name as well; one the target model still spells the old
    // way is refused by ValidateIncludedColumns.
    private protected object? ResolveIncludeColumns(IEntityType entityType, object? value, StoreObjectIdentifier storeObject)
        => ResolveIncludeList(entityType, value, storeObject) is string[] columns
               ? Array.ConvertAll(columns, column => RenderedColumn(column, storeObject))
               : value;

    /// <summary>
    /// Called for an index part whose property path does not resolve to a table column — typically
    /// a member of a complex property mapped to JSON via <c>ToJson()</c>. Provider satellites can
    /// return an expression part (e.g. a PostgreSQL <c>-&gt;&gt;</c> extraction); the core returns
    /// null, which surfaces as a resolution error.
    /// </summary>
    protected virtual ResolvedIndexPart? ResolveUnmappedPart(
        IEntityType           entityType,
        IndexPartDefinition   part,
        StoreObjectIdentifier storeObject
    ) => null;

    /// <summary>
    /// Resolves a template part (<c>{Property.Path}</c> placeholders from a typed-expression
    /// translator) into a final SQL expression: each placeholder becomes a quoted column reference
    /// — or, through <see cref="ResolveUnmappedPart"/>, a parenthesized expression such as a JSON
    /// extraction — and <c>{{</c>/<c>}}</c> unescape to literal braces. Quoting goes through
    /// <see cref="QuoteIdentifier"/>, so a satellite normally has nothing to override here.
    /// </summary>
    protected virtual ResolvedIndexPart ResolveTemplatePart(
        IEntityType           entityType,
        IndexPartDefinition   part,
        StoreObjectIdentifier storeObject
    )
    {
        var template = part.Template!;
        var sql      = new StringBuilder(template.Length);

        // The default-name token is built alongside the SQL, from each placeholder's own token, so
        // that it depends on what the template names rather than on how a member is rendered.
        var token    = new StringBuilder(template.Length);

        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];

            if (ch == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sql.Append('{');
                    i++;
                    continue;
                }

                var end = template.IndexOf('}', i + 1);
                if (end < 0)
                    throw new InvalidOperationException($"Malformed index expression template '{template}' on entity '{entityType.Name}'.");

                var (placeholderSql, placeholderToken, _) =
                    ResolvePlaceholder(entityType, template[(i + 1)..end], storeObject, "an index expression", renderingVersion: null);
                sql.Append(placeholderSql);
                token.Append(placeholderToken);
                i = end;
                continue;
            }

            if (ch == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    sql.Append('}');
                    i++;
                    continue;
                }

                throw new InvalidOperationException($"Malformed index expression template '{template}' on entity '{entityType.Name}'.");
            }

            sql.Append(ch);
            token.Append(ch);
        }

        return new ResolvedIndexPart(true, sql.ToString(), part.Descending, part.NullSort) { NameToken = token.ToString() };
    }

    /// <summary>
    /// Resolves the <c>{Property.Path}</c> placeholders in a filter predicate to quoted column
    /// references — or parenthesized JSON extractions — the way <see cref="ResolveTemplatePart"/>
    /// does for expression parts, so a filter can name properties instead of column names. The
    /// resolved text is what the operation carries, rendered by the stock generator with no runtime
    /// wiring, and what source and target are compared on, so a filter written with placeholders
    /// diffs exactly like one written with column names.
    /// </summary>
    /// <remarks>
    /// Filters are existing SQL, so the rule is narrower than for templates: only a brace pair
    /// whose content is a dotted identifier path, outside a single-quoted string literal, is a
    /// placeholder. Everything else stays verbatim — <c>'{urgent}'</c> is a PostgreSQL array
    /// literal, <c>'{"a": 1}'</c> a JSON document, <c>'{{1,2},{3,4}}'</c> a two-dimensional array —
    /// which is also why there is no <c>{{</c> escape here. A placeholder that names no property
    /// throws: outside a literal, braces are never valid SQL, so it can only be a mistake.
    /// </remarks>
    /// <param name="entityType">The entity type the placeholders are resolved against.</param>
    /// <param name="filter">The filter as declared, or null.</param>
    /// <param name="storeObject">The table whose column names are used.</param>
    /// <returns>The filter with every placeholder replaced, or <paramref name="filter"/> unchanged when it has none.</returns>
    protected string? ResolveFilter(IEntityType entityType, string? filter, StoreObjectIdentifier storeObject)
    {
        var resolved = ResolveFilter(entityType, filter, storeObject, renderingVersion: null, out var refusal);
        return refusal is null ? resolved : throw new InvalidOperationException(refusal);
    }

    /// <inheritdoc cref="ResolveFilter(IEntityType, string?, StoreObjectIdentifier)"/>
    /// <param name="entityType">The entity type the placeholders are resolved against.</param>
    /// <param name="filter">The filter as declared, or null.</param>
    /// <param name="storeObject">The table whose column names are used.</param>
    /// <param name="renderingVersion">
    /// Renders JSON members under this <see cref="ComplexIndexAnnotations.RenderingVersion"/> instead of
    /// the model's; exclusion constraint filters pass 1 so that their DDL never changes.
    /// </param>
    /// <param name="refusal">
    /// The message to fail with when the filter compares a JSON member stored as text with a column,
    /// or null. Returned rather than thrown so that only the target model is refused: a snapshot
    /// holding such a filter must still diff, or the migration removing it could not be scaffolded.
    /// </param>
    internal string? ResolveFilter(
        IEntityType           entityType,
        string?               filter,
        StoreObjectIdentifier storeObject,
        int?                  renderingVersion,
        out string?           refusal)
    {
        refusal = null;
        if (filter is null || !filter.Contains('{'))
            return filter;

        var sql        = new StringBuilder(filter.Length);
        var inLiteral  = false;
        var fallbacks  = new List<(int Start, int End, string Path, string StoreType)>();
        var typedSpans = new List<(int Start, int End)>();

        for (var i = 0; i < filter.Length; i++)
        {
            var ch = filter[i];

            // A doubled quote inside a literal toggles twice and lands back inside it.
            if (ch == '\'')
                inLiteral = !inLiteral;

            if (ch == '{' && !inLiteral)
            {
                var end = filter.IndexOf('}', i + 1);
                if (end > i + 1 && IsPropertyPath(filter.AsSpan(i + 1, end - i - 1)))
                {
                    var (placeholderSql, _, fallback) = ResolvePlaceholder(entityType, filter[(i + 1)..end], storeObject, "a filter", renderingVersion);
                    var start = sql.Length;
                    sql.Append(placeholderSql);

                    if (fallback is { } member)
                        fallbacks.Add((start, sql.Length, member.Path, member.StoreType));
                    else
                        typedSpans.Add((start, sql.Length));

                    i = end;
                    continue;
                }
            }

            sql.Append(ch);
        }

        var resolved = sql.ToString();
        refusal = FallbackComparedWithColumn(entityType, resolved, fallbacks, typedSpans);
        return resolved;
    }

    // A JSON member whose type has no IMMUTABLE cast from text (a date or time on PostgreSQL)
    // resolves to its text. Compared with a column, which has its own type, the predicate is
    // refused at apply ("operator does not exist: text < timestamp with time zone"), and the cast
    // EF Core's queries use cannot appear in an index or constraint. The comparison is refused here,
    // at migrations add. A null test and a comparison with a string literal still apply, as before.
    private static string? FallbackComparedWithColumn(
        IEntityType                                                      entityType,
        string                                                           sql,
        IReadOnlyList<(int Start, int End, string Path, string StoreType)> fallbacks,
        IReadOnlyList<(int Start, int End)>                              typedSpans)
    {
        foreach (var fallback in fallbacks)
        {
            var after  = FilterComparisonAfter.Match(sql, fallback.End);
            var before = FilterComparisonBefore.Match(sql[..fallback.Start]);

            var withColumn = after.Success && (sql[(fallback.End + after.Length)..].StartsWith('"') || StartsTypedSpan(fallback.End + after.Length))
                          || before.Success && (sql[..before.Index].EndsWith('"') || EndsTypedSpan(before.Index));

            if (withColumn)
                return
                    $"A filter on entity '{entityType.DisplayName()}' compares the JSON member '{fallback.Path}' with a column. "
                  + $"The member is {fallback.StoreType} stored as text in its document, and PostgreSQL can neither compare that text "
                  + "with a typed column nor index the cast EF Core's queries use (it is not IMMUTABLE), so the migration would fail "
                  + "at apply. Test the member with IS NULL or compare it with a string literal in the string filter overload, or "
                  + "map it to a regular column.";
        }

        return null;

        bool StartsTypedSpan(int index) => typedSpans.Any(span => span.Start == index);
        bool EndsTypedSpan(int index) => typedSpans.Any(span => span.End == index);
    }

    private static readonly System.Text.RegularExpressions.Regex FilterComparisonAfter =
        new(@"\G\)*\s*(?:=|<>|!=|<=|>=|<|>)\s*\(*", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex FilterComparisonBefore =
        new(@"\)*\s*(?:=|<>|!=|<=|>=|<|>)\s*\(*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Dotted identifier segments: letters, digits and underscores, each starting with a letter or
    // an underscore. Anything else between braces is SQL text, not a placeholder.
    private static bool IsPropertyPath(ReadOnlySpan<char> text)
    {
        var segmentStart = true;

        foreach (var ch in text)
        {
            if (ch == '.')
            {
                if (segmentStart) return false;
                segmentStart = true;
                continue;
            }

            var valid = segmentStart ? char.IsLetter(ch) || ch == '_' : char.IsLetterOrDigit(ch) || ch == '_';
            if (!valid) return false;

            segmentStart = false;
        }

        return !segmentStart;
    }

    // Returns the SQL for the placeholder and the token it contributes to a default index name.
    private (string Sql, string Token, (string Path, string StoreType)? TextFallback) ResolvePlaceholder(
        IEntityType           entityType,
        string                path,
        StoreObjectIdentifier storeObject,
        string                usage,
        int?                  renderingVersion
    )
    {
        var column = ResolveColumnName(entityType, path, storeObject);
        if (column is not null)
            return (QuoteIdentifier(RenderedColumn(column, storeObject)), column, null);

        var part     = new IndexPartDefinition { PropertyPath = path, RenderingVersion = renderingVersion };
        var unmapped = ResolveUnmappedPart(entityType, part, storeObject);
        if (unmapped is not null)
            return (unmapped.IsExpression ? $"({unmapped.Value})" : QuoteIdentifier(unmapped.Value),
                    unmapped.NameToken ?? unmapped.Value,
                    unmapped.TextFallback);

        throw new InvalidOperationException(
            $"Could not resolve property path '{path}' referenced by {usage} on entity '{entityType.Name}'.");
    }

    /// <summary>
    /// Delimits an identifier for the SQL this differ renders itself: resolved template parts and
    /// filter placeholders. ANSI double quotes by default, which PostgreSQL and SQLite use; the SQL
    /// Server satellite overrides this with brackets.
    /// </summary>
    /// <param name="identifier">The raw column name.</param>
    /// <returns>The delimited identifier.</returns>
    protected virtual string QuoteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// Fails when two distinct declarations resolve to the same index name within the provider's
    /// <see cref="IndexNameScope"/>.
    /// </summary>
    /// <remarks>
    /// Such a pair emits two <c>CREATE INDEX</c> statements under one name — a migration that
    /// scaffolds happily and then fails at apply time (PostgreSQL 42P07; SQLite "index … already
    /// exists", even when the two sit on different tables). This is the first point where the
    /// collision is visible: the two stores (per-property annotations and the entity-level
    /// definition list) cannot see each other, and default names are only known once property paths
    /// have been resolved to real columns. Identical declarations are already collapsed by the
    /// descriptor set, so only genuinely different indexes reach this check.
    /// </remarks>
    private void ValidateUniqueIndexNames(HashSet<IndexDescriptor> descriptors)
    {
        var collision = descriptors
                       .GroupBy(d => NameKey(d.TableName, d.Schema, d.IndexName), NameKeys)
                       .FirstOrDefault(g => g.Count() > 1);

        if (collision is null)
            return;

        var members  = collision.ToList();
        var oneTable = members.All(d => d.TableName == members[0].TableName);
        var names   = members.Select(d => d.IndexName).Distinct(StringComparer.Ordinal).ToList();
        var named    = names.Count == 1
                           ? $"the name '{names[0]}'"
                           : $"the names {string.Join(" and ", names.Select(n => $"'{n}'"))}, which differ only in case";

        throw new InvalidOperationException(
            (oneTable
                 ? $"Two complex indexes on table '{members[0].TableName}' both resolve to {named}: "
                 + string.Join(" and ", members.Select(Describe))
                 : $"Two complex indexes both resolve to {named}: "
                 + string.Join(" and ", members.Select(d => $"{Describe(d)} on table '{d.TableName}'")))
          + $". {UniquenessRule(oneTable, ignoringCase: names.Count > 1)} — give each declaration an explicit, distinct name.");

        static string Describe(IndexDescriptor descriptor)
        {
            var parts = string.Join(", ", descriptor.Parts.Select(p => p.Value));
            var facets = descriptor.Filter is null ? "" : $" WHERE {descriptor.Filter}";
            return $"({parts}){(descriptor.IsUnique ? " UNIQUE" : "")}{facets}";
        }
    }

    /// <summary>
    /// True in the satellites' differs, which render what <see cref="Satellites"/> lists for their
    /// provider; false in the core differ, which does not.
    /// </summary>
    /// <remarks>
    /// A satellite of another version never reaches a check that reads this:
    /// <see cref="ThrowIfSatelliteVersionDiffers"/> refuses it first. A 5.4.x satellite predates the
    /// member and would otherwise be taken for the core differ.
    /// </remarks>
    internal virtual bool IsSatelliteDiffer => false;

    /// <summary>
    /// Fails when <paramref name="differ"/> is, or derives from, a satellite's differ built as
    /// another version than this core.
    /// </summary>
    /// <remarks>
    /// The satellites bind to the core's internals (<c>InternalsVisibleTo</c>) and the three
    /// packages ship together under one version, so a satellite only ever runs against the core it
    /// was built with. NuGet does not keep a mixed pair out: up to 5.4.1 the satellites declare
    /// <c>&gt;=</c> on the core, so updating a direct core reference alone runs a 5.4.1 satellite
    /// against this core without a warning, and from 5.5.0 the exact pin they declare is overridden
    /// by a direct reference with warning NU1608 only (#169). Such a pair was never built or tested,
    /// and it fails in ways that name neither package: a 5.4.1 satellite has no
    /// <see cref="IsSatelliteDiffer"/>, so it was refused as the core differ while its consumer did
    /// call the satellite's registration. Where the answers of a version are split between the core
    /// and a satellite, a mixed pair could give one half of them. A provider's own subclass of this
    /// differ, in an assembly that is no satellite, is not checked.
    /// </remarks>
    internal static void ThrowIfSatelliteVersionDiffers(Type differ)
    {
        var core = typeof(CustomMigrationsModelDiffer).Assembly;

        for (var type = differ; type is not null && type != typeof(CustomMigrationsModelDiffer); type = type.BaseType)
        {
            var assembly = type.Assembly;
            var name     = assembly.GetName().Name;
            if (assembly == core || !Satellites.Any(s => s.Package == name))
                continue;

            var satelliteVersion = PackageVersion(assembly);
            var coreVersion      = PackageVersion(core);
            if (satelliteVersion == coreVersion)
                return;

            throw new InvalidOperationException(
                $"{name} {satelliteVersion} is running against {core.GetName().Name} {coreVersion}. The satellite is built "
              + $"against the core's internals, and the packages are released together under one version: a mixed pair "
              + $"was never built or tested. Reference the same version of both, {name} {coreVersion} with this core.");
        }
    }

    // The package version an assembly was built as: its informational version without the commit.
    private static string PackageVersion(Assembly assembly)
        => assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? assembly.GetName().Version?.ToString(3)
        ?? "(unknown)";

    /// <summary>
    /// Fails, on a provider a satellite serves, when the target model declares something only the
    /// satellite's differ renders and the core differ is the one running: one of the satellite's
    /// index options, one of its constraints, or, on SQL Server, a unique index whose nullable
    /// columns the satellite filters.
    /// </summary>
    /// <remarks>
    /// That happens with <c>UseComplexIndexes()</c> instead of the satellite's registration at
    /// runtime, or without the satellite's <c>.targets</c> at design time. The core forwards no
    /// property-level option and has never heard of the satellites' constraints, so <c>INCLUDE</c>,
    /// <c>FILLFACTOR</c>, a GIN method, an exclusion or temporal constraint, a temporal foreign key
    /// and SQL Server's <c>IS NOT NULL</c> filter vanished from the DDL, and <c>EnsureCreated()</c>
    /// applied the rest cleanly (#92, #150); entity-level options went through unchecked and
    /// unresolved. Only the provider the differ serves is checked: a model shared between
    /// PostgreSQL and SQLite tests carries Npgsql declarations that SQLite rightly ignores. A
    /// provider no satellite serves is <see cref="ValidateRenderableParts"/>'s. Target only, like
    /// every check here, so that a snapshot holding such declarations stays diffable.
    /// </remarks>
    private void ValidateNothingOnlyTheSatelliteRenders(IRelationalModel? target, HashSet<IndexDescriptor> descriptors)
    {
        if (target is null || _satellite is null || IsSatelliteDiffer)
            return;

        foreach (var declaration in target.Model.GetComplexIndexes())
        {
            var options = declaration.Property is { } property
                              ? property.GetAnnotations().Select(a => a.Name)
                              : declaration.ProviderAnnotations.Keys;

            var option = options.FirstOrDefault(name => _satellite.IsOption(name) && !IsForwardedIndexAnnotation(name));
            if (option is null)
                continue;

            var index = declaration.Name is { } name ? $"'{name}'" : $"on ({string.Join(", ", declaration.Parts.Select(p => p.PropertyPath ?? p.Expression ?? p.Template))})";

            throw new InvalidOperationException(
                $"The complex index {index} on '{declaration.EntityType.DisplayName()}' declares the {_satellite.Provider} index option "
              + $"'{option}', but the model is diffed by the provider-agnostic core differ, which does not render it: the "
              + $"index would be created without it. {SatelliteRemedy(_satellite)}");
        }

        foreach (var entityType in target.Model.GetEntityTypes())
        {
            if (DeclarationTables(entityType).Count == 0)
                continue;

            foreach (var (annotation, kind) in _satellite.Declarations)
            {
                if (entityType.FindAnnotation(annotation)?.Value is not string json
                 || DeclaredNames(json) is not { } names)
                    continue;

                var which = names.Count == 0 ? "" : $" ({string.Join(", ", names.Select(n => $"'{n}'"))})";

                throw new InvalidOperationException(
                    $"'{entityType.DisplayName()}' declares a {_satellite.Provider} {kind}{which}, but the model is diffed by the "
                  + $"provider-agnostic core differ, which does not render it: the table would be created without the "
                  + $"{kind}, and nothing would enforce it. {SatelliteRemedy(_satellite)}");
            }
        }

        if (!_satellite.FiltersNullableUniqueIndexes || ComplexIndexStorage.GetRenderingVersion(target.Model) < 3)
            return;

        foreach (var descriptor in descriptors.Where(d => d.IsUnique && d.Filter is null))
        {
            var table    = target.FindTable(descriptor.TableName, descriptor.Schema);
            var nullable = descriptor.ColumnNames.Where(c => table?.FindColumn(c)?.IsNullable == true).ToList();
            if (nullable.Count == 0)
                continue;

            throw new InvalidOperationException(
                $"The unique complex index '{descriptor.IndexName}' on table '{descriptor.TableName}' covers the nullable "
              + $"column(s) {string.Join(", ", nullable.Select(c => $"'{c}'"))}, which the {_satellite.Provider} satellite "
              + "filters with IS NOT NULL, as EF Core does for its own unique indexes. The model is diffed by the "
              + "provider-agnostic core differ, which does not add that filter: the index would admit one row without "
              + $"a value and refuse the second. {SatelliteRemedy(_satellite)}");
        }
    }

    private static string SatelliteRemedy(Satellite satellite)
        => $"Use the {satellite.Package} satellite's differ: call {satellite.Registration} instead of UseComplexIndexes() "
         + "at runtime, and for `dotnet ef`, reference the satellite package so its .targets selects its differ.";

    // The names in a satellite's JSON-stored list of declarations, or null when the list is empty.
    private static List<string>? DeclaredNames(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            return null;

        return
        [
            .. document.RootElement.EnumerateArray()
                       .Select(e => e.ValueKind == System.Text.Json.JsonValueKind.Object
                                 && e.TryGetProperty("name", out var n)
                                 && n.ValueKind == System.Text.Json.JsonValueKind.String
                                        ? n.GetString()
                                        : null)
                       .OfType<string>()
        ];
    }

    /// <summary>
    /// Fails when a complex index resolves to the name of a native <c>HasIndex</c> within the
    /// provider's <see cref="IndexNameScope"/>.
    /// </summary>
    /// <remarks>
    /// The base differ emits the native index and this differ emits the complex one, neither seeing
    /// the other, so the migration scaffolded two <c>CREATE INDEX</c> statements under one name and
    /// failed at apply time (PostgreSQL 42P07). Only the target model's native indexes are consulted:
    /// an index <em>moving</em> between a native declaration and a complex one under the same name
    /// is a legitimate drop-and-create, not a collision, and must keep diffing. Two native indexes
    /// sharing a name are EF Core's to report, not this package's.
    /// </remarks>
    private void ValidateNoNativeIndexNameCollision(IRelationalModel? target, HashSet<IndexDescriptor> descriptors)
    {
        if (target is null || descriptors.Count == 0)
            return;

        var native = new Dictionary<(string? Schema, string? Table, string Name), (string Table, string Name, string Properties)>(NameKeys);

        foreach (var entityType in target.Model.GetEntityTypes())
        {
            var tableName = entityType.GetTableName();
            if (tableName is null) continue;

            var schema      = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);

            // GetIndexes includes inherited ones; under TPH the base and derived types share the table
            // and report the same index, which TryAdd collapses.
            foreach (var index in entityType.GetIndexes())
            {
                var name = index.GetDatabaseName(storeObject);
                if (name is null) continue;

                native.TryAdd(NameKey(tableName, schema, name), (tableName, name, string.Join(", ", index.Properties.Select(p => p.Name))));
            }
        }

        foreach (var descriptor in descriptors)
        {
            if (!native.TryGetValue(NameKey(descriptor.TableName, descriptor.Schema, descriptor.IndexName), out var other))
                continue;

            var where     = other.Table == descriptor.TableName ? "" : $" on table '{other.Table}'";
            var caseOnly  = !string.Equals(other.Name, descriptor.IndexName, StringComparison.Ordinal);
            var otherName = caseOnly ? $" '{other.Name}'" : "";

            throw new InvalidOperationException(
                $"The complex index '{descriptor.IndexName}' on table '{descriptor.TableName}' has the same name as "
              + $"the native index{otherName} on ({other.Properties}) declared with HasIndex{where}. {UniquenessRule(where == "", caseOnly)} — "
              + "the migration would scaffold two CREATE INDEX statements under one name and fail when applied. "
              + "Give one of them a different name.");
        }
    }

    // Two index names clash exactly when their keys are equal under NameKeys: the parts outside the
    // provider's scope are blanked out, and the name is compared as the provider compares it.
    private (string? Schema, string? Table, string Name) NameKey(string table, string? schema, string name)
        => IndexNameScope switch
           {
               IndexNameScope.Table  => (schema, table, name),
               IndexNameScope.Schema => (schema, null, name),
               _                     => (null, null, name)
           };

    private NameKeyComparer NameKeys => new(IndexNameComparer);

    /// <summary>
    /// Whether the target model gives an index name, within the provider's
    /// <see cref="IndexNameScope"/>, to a complex index, a native index or a key — so that a complex
    /// index renamed away from it cannot be renamed after the base operations, which may already
    /// have created the other object under it.
    /// </summary>
    /// <remarks>
    /// Over-approximates on purpose: an object created after the renames, such as another complex
    /// index, costs the renamed index a rebuild it did not need, where missing one fails the
    /// migration at apply. The PostgreSQL satellite adds the rest of its relation namespace.
    /// </remarks>
    /// <param name="target">The target model.</param>
    /// <param name="targetIndexes">The complex indexes of the target model.</param>
    /// <param name="renamed">The renamed index, under its new name. It never counts against itself,
    /// which a rename that changes only the case would under a comparer that ignores case.</param>
    /// <param name="name">The name it is renamed away from.</param>
    internal virtual bool IsIndexNameInUse(
        IRelationalModel target, IReadOnlyCollection<IndexDescriptor> targetIndexes, IndexDescriptor renamed, string name)
    {
        var key  = NameKey(renamed.TableName, renamed.Schema, name);
        var keys = NameKeys;

        return targetIndexes.Any(i => !ReferenceEquals(i, renamed) && keys.Equals(NameKey(i.TableName, i.Schema, i.IndexName), key))
            || target.Tables.Any(t => t.Indexes.Select(i => i.Name)
                                       .Concat(t.UniqueConstraints.Select(c => c.Name))
                                       .Any(n => keys.Equals(NameKey(t.Name, t.Schema, n), key)));
    }

    private string UniquenessRule(bool sameTable, bool ignoringCase)
        => (sameTable, IndexNameScope) switch
           {
               (true, _)                  => "Index names must be unique per table",
               (_, IndexNameScope.Schema) => "Index names must be unique per schema here, not just per table",
               _                          => "Index names must be unique across the database here, not just per table or schema"
           }
         + (ignoringCase ? ", whatever their case" : "");

    private sealed class NameKeyComparer(StringComparer names) : IEqualityComparer<(string? Schema, string? Table, string Name)>
    {
        public bool Equals((string? Schema, string? Table, string Name) x, (string? Schema, string? Table, string Name) y)
            => x.Schema == y.Schema && x.Table == y.Table && names.Equals(x.Name, y.Name);

        public int GetHashCode((string? Schema, string? Table, string Name) key)
            => HashCode.Combine(key.Schema, key.Table, names.GetHashCode(key.Name));
    }

    /// <summary>
    /// Fails when a non-unique index leads with a JSON member that had to fall back to text.
    /// </summary>
    /// <remarks>
    /// The provider's queries compare such a member through a cast PostgreSQL cannot index (text to
    /// <c>timestamptz</c>, <c>date</c>, … is not IMMUTABLE), so no query ever uses an index that
    /// starts with it: it scaffolds, applies, costs every write and speeds up nothing. A unique index
    /// is still allowed, since enforcing uniqueness on the stored text is its purpose; a member in a
    /// later position leaves the index usable through the parts before it.
    /// </remarks>
    private static void ValidateQueryUsableLeadingParts(HashSet<IndexDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.IsUnique || descriptor.Parts[0].TextFallback is not { } fallback)
                continue;

            throw new InvalidOperationException(
                $"The complex index '{descriptor.IndexName}' on table '{descriptor.TableName}' starts with the JSON member "
              + $"'{fallback.Path}', which EF Core's queries compare as {fallback.StoreType}. PostgreSQL cannot index that conversion from "
              + "the stored text (it is not IMMUTABLE), so no query would ever use this index. Declare it unique if it "
              + "exists to enforce uniqueness, put another part first, or map the member to a regular column.");
        }
    }

    // The refusal ResolveFilter recorded while building the descriptor. Target model only: a snapshot
    // scaffolded before the check existed must stay diffable, so that the filter can be removed.
    private static void ValidateFilterComparisons(HashSet<IndexDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.FilterRefusal is { } refusal)
                throw new InvalidOperationException(refusal);
        }
    }

    /// <summary>
    /// Fails, unless a satellite's differ is the one running, when an index has a part only the
    /// PostgreSQL satellite's generator renders: <c>NULLS FIRST</c>/<c>NULLS LAST</c> ordering or an
    /// expression.
    /// </summary>
    /// <remarks>
    /// Such an index goes through the parts annotation, which only that generator reads, with
    /// <see cref="RuntimeWiringSentinel"/> appended to its columns so that any other generator fails.
    /// On SQLite that held only while double-quoted string literals are off, as in the bundled
    /// build: with them on (<c>SQLITE_DBCONFIG_DQS_DDL</c>, on in a default build of SQLite) the
    /// sentinel is taken for a string, and the index applies with a constant column and without its
    /// ordering. On SQL Server and PostgreSQL the core differ runs in place of the satellite's under
    /// <c>UseComplexIndexes()</c> or without the satellite's <c>.targets</c>, and the sentinel then
    /// failed at apply, naming <c>UseNpgsqlComplexIndexes()</c> to a SQL Server consumer, while the
    /// packed README said <c>migrations add</c> fails (#172). A satellite's own differ rejects what
    /// its provider cannot express in its <c>ValidateCreateIndexOperation</c>. Target model only, so
    /// that a snapshot holding such an index stays diffable and the index can be fixed.
    /// </remarks>
    private void ValidateRenderableParts(HashSet<IndexDescriptor> descriptors)
    {
        if (_satellite is not null && IsSatelliteDiffer)
            return;

        foreach (var descriptor in descriptors.Where(d => d.RequiresPartsAnnotation))
        {
            var what = descriptor.HasExpression
                           ? "contains a SQL expression part"
                           : "declares NULLS FIRST/LAST ordering";
            var remedy = descriptor.HasExpression
                             ? "Index the column instead, or a computed column holding the expression."
                             : "Remove the DbOrder.NullsFirst/NullsLast marker.";
            var index = $"The complex index '{descriptor.IndexName}' on table '{descriptor.TableName}' {what}";

            throw new InvalidOperationException(_satellite switch
            {
                null => $"{index}, which this package renders only on PostgreSQL, through the EFCore.ComplexIndexes.PostgreSQL "
                      + $"satellite. {_provider} has no satellite, so the index would fail to apply or apply without it. {remedy}",
                { RendersIndexParts: true } =>
                    $"{index}, which only the {_satellite.Package} satellite renders, but the model is diffed by the "
                  + $"provider-agnostic core differ: the index would fail to apply. {SatelliteRemedy(_satellite)}",
                _ => $"{index}, which this package renders only on PostgreSQL. {_satellite.Provider} cannot express it, and "
                   + $"the {_satellite.Package} satellite refuses it as well, so the index would fail to apply. {remedy}",
            });
        }
    }

    // The INCLUDE lists ResolveIncludeList resolves, by the key the satellite stores them under.
    private static readonly HashSet<string> IncludeListAnnotations = ["Npgsql:IndexInclude", "SqlServer:Include"];

    /// <summary>
    /// Fails when an <c>INCLUDE</c> entry names no column of the index's table.
    /// </summary>
    /// <remarks>
    /// <see cref="ResolveIncludeList"/> passes an entry that names no property through verbatim, as a
    /// column name. When the property an entry named is removed, both sides of the diff resolve to
    /// the same text, no index operation is emitted, and the migration is a bare <c>DROP COLUMN</c>:
    /// PostgreSQL drops the index with the column and applies cleanly, SQL Server refuses the drop
    /// (Msg 5074). Names compare by <see cref="IndexNameComparer"/>, the provider's identifier rule.
    /// Only the list of the provider being diffed is checked, after <see cref="ValidateNothingOnlyTheSatelliteRenders"/>
    /// has made sure its satellite resolved it: a model shared with SQLite tests carries options SQLite
    /// ignores. Target model only, so that a snapshot holding such an entry stays diffable and the
    /// declaration can be fixed.
    /// </remarks>
    private void ValidateIncludedColumns(IRelationalModel? target, HashSet<IndexDescriptor> descriptors)
    {
        if (target is null || _satellite is null)
            return;

        foreach (var descriptor in descriptors)
        {
            if (target.FindTable(descriptor.TableName, descriptor.Schema) is not { } table)
                continue;

            foreach (var (key, value) in descriptor.ProviderAnnotations)
            {
                if (!IncludeListAnnotations.Contains(key) || !_satellite.IsOption(key) || value is not string[] entries)
                    continue;

                var missing = entries.FirstOrDefault(entry => !table.Columns.Any(c => IndexNameComparer.Equals(c.Name, entry)));
                if (missing is null)
                    continue;

                throw new InvalidOperationException(
                    $"The complex index '{descriptor.IndexName}' on table '{descriptor.TableName}' includes '{missing}', which is "
                  + "neither a property path of the entity nor a column of the table. An INCLUDE entry naming a removed property "
                  + "leaves the index unchanged in the migration, and dropping the column then drops the index on PostgreSQL "
                  + "and fails on SQL Server. Remove the entry from IncludeProperties, or name a mapped property or column.");
            }
        }
    }

    private void ValidateIndexNameLengths(IRelationalModel? target, HashSet<IndexDescriptor> descriptors)
    {
        if (target is null)
            return;

        foreach (var descriptor in descriptors)
            ThrowIfIdentifierTooLong(target.Model, descriptor.IndexName, "complex index", descriptor.TableName, "indexName");
    }

    /// <summary>
    /// Fails when <paramref name="name"/> is longer than the provider's identifier limit
    /// (<see cref="Microsoft.EntityFrameworkCore.RelationalModelExtensions.GetMaxIdentifierLength"/>). Satellites call it for the
    /// names of the constraints they emit; the core calls it for every complex index name.
    /// </summary>
    /// <remarks>
    /// The names this package derives are not truncated, unlike EF's own default names, but for the
    /// names it gives a TPC declaration's copies (<see cref="CopyName"/>). PostgreSQL
    /// cuts a longer identifier down to 63 bytes with a NOTICE and applies the migration cleanly, so
    /// the index exists under a name that neither the declaration nor a later constraint-violation
    /// error ever matches — a slice that dispatches on the constraint name falls through in silence.
    /// SQL Server rejects the statement instead. Both are caught here, at <c>migrations add</c>.
    /// Validate the <em>target</em> model only: a snapshot already carrying such a name has to stay
    /// diffable, or the model could never be fixed.
    /// </remarks>
    /// <param name="model">The target model, whose provider sets the identifier limit.</param>
    /// <param name="name">The resolved index or constraint name.</param>
    /// <param name="kind">What the name belongs to, for the message — <c>"complex index"</c>, <c>"exclusion constraint"</c>, …</param>
    /// <param name="table">The table the declaration targets, for the message.</param>
    /// <param name="parameter">The declaration parameter that sets an explicit name, for the message.</param>
    protected void ThrowIfIdentifierTooLong(IReadOnlyModel model, string name, string kind, string table, string parameter)
    {
        var limit            = model.GetMaxIdentifierLength();
        var (length, unit)   = MeasureIdentifier(name);

        if (length <= limit)
            return;

        throw new InvalidOperationException(
            $"The {kind} name '{name}' on table '{table}' is {length} {unit} long, but the provider allows at most {limit}. "
          + $"A longer name is truncated or rejected when the migration is applied, so the {kind} would exist under a "
          + "name that neither this declaration nor a constraint-violation error ever reports. "
          + $"Give the declaration an explicit, shorter name ({parameter}).");
    }

    /// <summary>
    /// Measures an identifier the way the provider does when enforcing
    /// <see cref="Microsoft.EntityFrameworkCore.RelationalModelExtensions.GetMaxIdentifierLength"/>. The core counts characters,
    /// which is what SQL Server's 128-character limit means; PostgreSQL's 63 is a byte count, so its
    /// satellite overrides this to measure UTF-8 bytes.
    /// </summary>
    /// <param name="identifier">The identifier to measure.</param>
    /// <returns>The length and the unit it is expressed in, for error messages.</returns>
    protected virtual (int Length, string Unit) MeasureIdentifier(string identifier)
        => (identifier.Length, "characters");

    // Declarations come from the same reader an application uses (ComplexIndexModelExtensions),
    // so the read model and the migration cannot disagree about what was declared.
    internal HashSet<IndexDescriptor> ExtractAllIndexDescriptors(IRelationalModel? relationalModel)
    {
        var result = new HashSet<IndexDescriptor>();
        if (relationalModel is null) return result;

        var longCopies = new HashSet<IndexDescriptor>();

        foreach (var entityType in relationalModel.Model.GetEntityTypes())
        {
            var declarations = entityType.GetDeclaredComplexIndexes();
            if (declarations.Count == 0)
                continue;

            var tables = DeclarationTables(entityType);
            if (tables.Count == 0)
            {
                // In a stored model it produced nothing when it was scaffolded, and is read as that.
                if (!IsStoredModel(relationalModel))
                    ThrowIfDeclaredOnUnmappedType(entityType, "complex indexes");
                continue;
            }

            foreach (var declaration in declarations)
            {
                foreach (var (tableType, storeObject) in tables)
                {
                    ThrowIfMissingFromDerivedTable(relationalModel, entityType, tableType, storeObject, PathsOf(declaration), "a complex index");

                    var descriptor = declaration.Property is { } property
                                         ? ResolvePropertyLevelIndex(tableType, declaration, property, storeObject.Name, storeObject.Schema, storeObject)
                                         : ResolveEntityLevelIndex(tableType, declaration, storeObject.Name, storeObject.Schema, storeObject);

                    var (name, generated) = CopyName(entityType, tables, tableType, storeObject, declaration.Name, descriptor.IndexName);
                    descriptor = descriptor with { IndexName = name };

                    if (generated && IsTooLong(relationalModel.Model, name))
                        longCopies.Add(descriptor);
                    else
                        result.Add(descriptor);
                }
            }
        }

        if (longCopies.Count > 0)
            ShortenIndexCopyNames(relationalModel, longCopies, result);

        return result;
    }

    /// <summary>
    /// The name one table's copy of a declaration takes, and whether this package made it up, which
    /// makes it the one kind of name <see cref="ShortenIdentifier"/> shortens where it runs past the
    /// provider's identifier limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A default name includes its table, so each copy of a declaration on a TPC type already has
    /// its own; it counts as made up when the declaration has more than one table. A derived
    /// table's name is often longer than its base's, and no explicit name helps there.
    /// </para>
    /// <para>
    /// An explicit name stays on the declaring type's own table. On every other table it stays too
    /// where the provider keeps index names per table (<see cref="EFCore.ComplexIndexes.IndexNameScope.Table"/>), as EF
    /// Core repeats the name of its own <c>HasIndex</c>. Where names are unique per schema or
    /// database, the copy takes the name followed by its table: EF Core repeats it there as well,
    /// and the migration fails at apply (PostgreSQL 42P07; SQLite "index … already exists"). Until
    /// the explicit name took its table, the name checks refused it, and two partial indexes over
    /// the same parts, which must both be named, could take no name that passed (#167).
    /// </para>
    /// <para>
    /// A snapshot scaffolded before rendering version 3 has the declaring type's table only, so the
    /// names it holds are those this keeps.
    /// </para>
    /// </remarks>
    /// <param name="declaredOn">The entity type the declaration is on.</param>
    /// <param name="tables">The declaration's <see cref="DeclarationTables"/>.</param>
    /// <param name="tableType">The entity type mapped to this copy's table.</param>
    /// <param name="table">This copy's table.</param>
    /// <param name="explicitName">The declaration's explicit name, or null.</param>
    /// <param name="resolvedName">The name the copy resolved to: the explicit name, or the default for its table.</param>
    internal (string Name, bool Generated) CopyName(
        IEntityType                                                          declaredOn,
        IReadOnlyList<(IEntityType EntityType, StoreObjectIdentifier Table)> tables,
        IEntityType                                                          tableType,
        StoreObjectIdentifier                                                table,
        string?                                                              explicitName,
        string                                                               resolvedName)
    {
        if (explicitName is null)
            return (resolvedName, tables.Count > 1);

        if (tableType == declaredOn || IndexNameScope == IndexNameScope.Table)
            return (explicitName, false);

        return ($"{explicitName}_{table.Name}", true);
    }

    /// <summary>True when <paramref name="name"/> runs past the provider's identifier limit.</summary>
    internal bool IsTooLong(IReadOnlyModel model, string name)
        => MeasureIdentifier(name).Length > model.GetMaxIdentifierLength();

    // Copies sharing a full name in one scope share the shortened name, so the name checks still
    // report two declarations that resolve alike. Sorted, so both sides of a diff assign alike.
    private void ShortenIndexCopyNames(IRelationalModel model, HashSet<IndexDescriptor> copies, HashSet<IndexDescriptor> result)
    {
        var taken = new HashSet<(string? Schema, string? Table, string Name)>(NameKeys);
        foreach (var descriptor in result)
            taken.Add(NameKey(descriptor.TableName, descriptor.Schema, descriptor.IndexName));

        // EF Core's own names, which it shortened the same way: a native index over the same
        // columns of the derived table ends in the same '~'.
        foreach (var table in model.Tables)
        {
            foreach (var index in table.Indexes)
                taken.Add(NameKey(table.Name, table.Schema, index.Name));

            foreach (var key in table.UniqueConstraints)
                taken.Add(NameKey(table.Name, table.Schema, key.Name));
        }

        var limit    = model.Model.GetMaxIdentifierLength();
        var assigned = new Dictionary<(string? Schema, string? Table, string Name), string>(NameKeys);

        foreach (var copy in copies.OrderBy(c => c.Schema, StringComparer.Ordinal)
                                   .ThenBy(c => c.TableName, StringComparer.Ordinal)
                                   .ThenBy(c => c.IndexName, StringComparer.Ordinal))
        {
            var full = NameKey(copy.TableName, copy.Schema, copy.IndexName);
            if (!assigned.TryGetValue(full, out var name))
            {
                name = ShortenIdentifier(copy.IndexName, limit, candidate => taken.Contains(NameKey(copy.TableName, copy.Schema, candidate)));
                assigned[full] = name;
                taken.Add(NameKey(copy.TableName, copy.Schema, name));
            }

            result.Add(copy with { IndexName = name });
        }
    }

    /// <summary>
    /// Shortens <paramref name="name"/> to <paramref name="limit"/> as EF Core 10's
    /// <c>Uniquifier.Uniquify</c> shortens its own default names: cut and marked <c>~</c>, then
    /// <c>~1</c>, <c>~2</c>, … in place of the last characters until <paramref name="isTaken"/>
    /// says no to it.
    /// </summary>
    /// <remarks>
    /// EF Core counts characters; this counts as <see cref="MeasureIdentifier"/> does, so on
    /// PostgreSQL a name with non-ASCII characters is cut to 63 bytes, at a whole character. For an
    /// ASCII name both give the same result.
    /// </remarks>
    internal string ShortenIdentifier(string name, int limit, Func<string, bool> isTaken)
    {
        var shortened = Truncate(null);
        for (var uniquifier = 1; isTaken(shortened); uniquifier++)
            shortened = Truncate(uniquifier);

        return shortened;

        string Truncate(int? uniquifier)
        {
            var suffix = uniquifier?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            if (MeasureIdentifier(name + suffix).Length <= limit)
                return name + suffix;

            var prefix = new StringBuilder();
            foreach (var rune in name.EnumerateRunes())
            {
                if (MeasureIdentifier($"{prefix}{rune}~{suffix}").Length > limit)
                    break;

                prefix.Append(rune.ToString());
            }

            return $"{prefix}~{suffix}";
        }
    }

    // Every property path a declaration reads: its parts, the placeholders of its templates and
    // filter, and its INCLUDE entries, which resolve as paths too.
    private static IEnumerable<string> PathsOf(ComplexIndexDeclaration declaration)
    {
        foreach (var part in declaration.Parts)
        {
            if (part.PropertyPath is { } path)
                yield return path;

            foreach (var placeholder in PlaceholderPaths(part.Template))
                yield return placeholder;
        }

        foreach (var placeholder in PlaceholderPaths(declaration.Filter))
            yield return placeholder;

        var options = declaration.Property?.GetAnnotations().Select(a => a.Value)
                   ?? declaration.ProviderAnnotations.Values;

        foreach (var value in options)
        {
            if (value is string || value is not System.Collections.IEnumerable entries)
                continue;

            foreach (var entry in entries.OfType<string>())
                yield return entry;
        }
    }

    /// <summary>
    /// The tables a declaration on <paramref name="entityType"/> is created on, each with the entity
    /// type mapped to it: the type's own table and, under TPC, the table of every type derived from
    /// it, which repeats the inherited columns. Empty when none of them is mapped to a table.
    /// </summary>
    /// <remarks>
    /// This is where EF Core puts a <c>HasIndex</c> declared on a TPC type: on every concrete table
    /// of the hierarchy below it, each under its own default name. Until 5.5.0 every declaration of
    /// this package landed on the declaring type's table only, so a unique index or an exclusion
    /// constraint on a concrete TPC base held among its own rows and not among a derived type's.
    /// Under TPH and TPT the inherited columns live in the declaring type's table, the only one.
    /// <para>
    /// A model declared before rendering version 3 — a snapshot scaffolded before 5.5.0 — keeps the
    /// old answer. Resolved alike, the snapshot and the model would never differ, and an existing
    /// database would never get the derived tables' copies; resolved by the old rule, the first
    /// <c>migrations add</c> after upgrading creates them.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<(IEntityType EntityType, StoreObjectIdentifier Table)> DeclarationTables(IEntityType entityType)
    {
        var everyTable = entityType.GetMappingStrategy() == RelationalAnnotationNames.TpcMappingStrategy
                      && ComplexIndexStorage.GetRenderingVersion(entityType.Model) >= 3;

        IEnumerable<IEntityType> types = everyTable ? entityType.GetDerivedTypesInclusive() : [entityType];

        var tables = new List<(IEntityType, StoreObjectIdentifier)>();
        foreach (var type in types)
        {
            if (type.GetTableName() is { } table)
                tables.Add((type, StoreObjectIdentifier.Table(table, type.GetSchema())));
        }

        return tables;
    }

    /// <summary>
    /// Fails when a declaration on a TPC type reads a member that EF Core maps to no column in the
    /// table of a derived type. Call it for each table of <see cref="DeclarationTables"/>; it checks
    /// the derived types' tables only.
    /// </summary>
    /// <remarks>
    /// EF Core 10 keeps the complex properties of a TPC type in that type's own table: the table of a
    /// derived type has no column for them, table-split or JSON. Resolving such a member there gave a
    /// column the table does not have, or worse, the name of one it does: a table-split member
    /// resolves to its bare property name on a derived table, so <c>Contact.Email</c> came out as
    /// <c>"Email"</c>, which a derived type with an <c>Email</c> property of its own would have
    /// indexed instead.
    /// </remarks>
    internal static void ThrowIfMissingFromDerivedTable(
        IRelationalModel      model,
        IEntityType           declaringType,
        IEntityType           tableType,
        StoreObjectIdentifier storeObject,
        IEnumerable<string>   paths,
        string                declaration)
    {
        if (tableType == declaringType || model.FindTable(storeObject.Name, storeObject.Schema) is not { } table)
            return;

        foreach (var path in paths)
        {
            if (IsMappedTo(table, tableType, path))
                continue;

            throw new InvalidOperationException(
                $"'{declaringType.DisplayName()}' declares {declaration} over '{path}'. Declared on a TPC type, it is created on "
              + $"the table of every type derived from it too, but EF Core maps no column for '{path}' in '{table.Name}', the table "
              + $"of '{tableType.DisplayName()}': it keeps the complex properties of a TPC type in that type's own table only. Map "
              + "the member as a regular property, or remove the declaration.");
        }
    }

    // True unless the path reaches into a complex property that has no column in the table. The
    // entity type's scalars are always there: TPC repeats them in every table of the hierarchy.
    private static bool IsMappedTo(ITable table, IEntityType entityType, string path)
    {
        ITypeBase current   = entityType;
        var       traversed = false;

        foreach (var segment in path.Split('.'))
        {
            var complexProperty = current.FindComplexProperty(segment);
            if (complexProperty is null)
                break;

            if (complexProperty.ComplexType.IsMappedToJson())
                return complexProperty.ComplexType.GetContainerColumnName() is { } container && table.FindColumn(container) is not null;

            current   = complexProperty.ComplexType;
            traversed = true;
        }

        if (!traversed || ResolveProperty(entityType, path) is not { } property)
            return true;

        return property.GetTableColumnMappings().Any(m => m.TableMapping.Table.Name   == table.Name
                                                        && m.TableMapping.Table.Schema == table.Schema);
    }

    // The {Property.Path} placeholders of a template or a filter. A brace pair that is no
    // placeholder ('{urgent}' inside a literal, an escaped {{x}}) adds at worst a path that reaches
    // into no complex property, which the column check passes.
    internal static IEnumerable<string> PlaceholderPaths(string? text)
        => text is null
               ? []
               : PlaceholderPattern.Matches(text).Select(m => m.Groups[1].Value);

    private static readonly System.Text.RegularExpressions.Regex PlaceholderPattern =
        new(@"\{([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Fails when <paramref name="entityType"/> carries declarations only a table can satisfy, yet
    /// neither it nor, under TPC, any type derived from it is mapped to one. Call it when
    /// <see cref="DeclarationTables"/> is empty; satellites use it for their own descriptors.
    /// </summary>
    /// <remarks>
    /// Such declarations produced nothing: no DDL, no error. Types mapped to a view, a SQL query or
    /// a function are left alone: an index on those is nothing this package could create, and
    /// models have carried the annotation there harmlessly.
    /// </remarks>
    protected static void ThrowIfDeclaredOnUnmappedType(IEntityType entityType, string declarations)
    {
        if (entityType.GetViewName() is not null
         || entityType.GetSqlQuery() is not null
         || entityType.GetFunctionName() is not null)
            return;

        throw new InvalidOperationException(
            $"'{entityType.DisplayName()}' declares {declarations} but is not mapped to a table, and no type derived from it "
          + "under TPC is either, so they cannot be created. Map it or a derived type to a table, or declare them on an "
          + "entity type that is.");
    }

    private IndexDescriptor ResolvePropertyLevelIndex(
        IEntityType             entityType,
        ComplexIndexDeclaration declaration,
        IReadOnlyProperty       property,
        string                  tableName,
        string?                 schema,
        StoreObjectIdentifier   storeObject
    )
    {
        var columnName = property.GetColumnName(storeObject);

        // No table column — a JSON-mapped complex member, for example. Give the provider
        // satellite a chance to resolve it to an expression part before giving up.
        var part = columnName is not null
                       ? new ResolvedIndexPart(false, RenderedColumn(columnName, storeObject)) { NameToken = columnName }
                       : ResolveUnmappedPart(entityType, declaration.Parts[0], storeObject)
                      ?? throw new InvalidOperationException(
                             $"The property '{property.Name}' on '{property.DeclaringType.Name}' is marked with " +
                             $"HasComplexIndex but has no column mapping for table '{tableName}'. " +
                             "A property mapped to JSON (or not mapped to this table) cannot carry " +
                             "a complex index here; use an expression index over the JSON column instead.");

        var indexName = declaration.Name ?? $"IX_{tableName}_{BuildPartToken(part)}";

        // Collect only whitelisted provider index options; everything else on the property is a
        // column facet that does not belong on an index operation.
        var providerAnnotations = new Dictionary<string, object?>();
        foreach (var annotation in property.GetAnnotations())
        {
            if (IsForwardedIndexAnnotation(annotation.Name))
                providerAnnotations[annotation.Name] = TransformIndexAnnotation(entityType, annotation.Name, annotation.Value, storeObject);
        }

        var filter = ResolveFilter(entityType, declaration.Filter, storeObject, renderingVersion: null, out var filterRefusal)
                  ?? RenderedImplicitFilter(entityType, storeObject, [part], declaration.IsUnique, providerAnnotations);

        return new IndexDescriptor(tableName, schema, [part], indexName, declaration.IsUnique, filter, providerAnnotations)
        {
            FilterRefusal = filterRefusal
        };
    }

    private IndexDescriptor ResolveEntityLevelIndex(
        IEntityType             entityType,
        ComplexIndexDeclaration declaration,
        string                  tableName,
        string?                 schema,
        StoreObjectIdentifier   storeObject
    )
    {
        var parts = new List<ResolvedIndexPart>(declaration.Parts.Count);

        foreach (var part in declaration.Parts)
        {
            if (part.IsExpression)
            {
                parts.Add(new ResolvedIndexPart(true, part.Expression!, part.Descending, part.NullSort));
                continue;
            }

            if (part.IsTemplate)
            {
                parts.Add(ResolveTemplatePart(entityType, part, storeObject));
                continue;
            }

            var col = ResolveColumnName(entityType, part.PropertyPath!, storeObject);
            if (col is not null)
            {
                parts.Add(new ResolvedIndexPart(false, RenderedColumn(col, storeObject), part.Descending, part.NullSort) { NameToken = col });
                continue;
            }

            // No table column — give the provider satellite a chance (JSON members, …).
            var unmapped = ResolveUnmappedPart(entityType, part, storeObject)
                        ?? throw new InvalidOperationException(
                               $"Could not resolve property path '{part.PropertyPath}' for index on entity {entityType.Name}."
                           );

            parts.Add(unmapped);
        }

        var indexName = declaration.Name ?? $"IX_{tableName}_{string.Join("_", parts.Select(BuildPartToken))}";

        var providerAnnotations = new Dictionary<string, object?>(declaration.ProviderAnnotations.Count);
        foreach (var (key, value) in declaration.ProviderAnnotations)
            providerAnnotations[key] = TransformIndexAnnotation(entityType, key, value, storeObject);

        var filter = ResolveFilter(entityType, declaration.Filter, storeObject, renderingVersion: null, out var filterRefusal)
                  ?? RenderedImplicitFilter(entityType, storeObject, parts, declaration.IsUnique, providerAnnotations);

        return new IndexDescriptor(tableName, schema, parts, indexName, declaration.IsUnique, filter, providerAnnotations)
        {
            FilterRefusal = filterRefusal
        };
    }

    // ImplicitFilter over the key columns as the declaring model has them, since a provider reads
    // their facets from that model, with each column it names renamed as the base operations
    // rename it (ResolveSource). The filter is this package's own SQL, built by QuoteIdentifier, so
    // a quoted name in it is a column.
    private string? RenderedImplicitFilter(
        IEntityType                          entityType,
        StoreObjectIdentifier                storeObject,
        IReadOnlyList<ResolvedIndexPart>     parts,
        bool                                 isUnique,
        IReadOnlyDictionary<string, object?> providerAnnotations)
    {
        var columns = parts.Where(p => !p.IsExpression).Select(p => p.NameToken ?? p.Value).ToList();
        var filter  = ImplicitFilter(entityType, storeObject, columns, isUnique, providerAnnotations);

        var renamed = columns.Distinct()
                             .Where(column => RenderedColumn(column, storeObject) != column)
                             .ToDictionary(QuoteIdentifier, column => QuoteIdentifier(RenderedColumn(column, storeObject)));
        if (filter is null || renamed.Count == 0)
            return filter;

        // One pass, so that two columns swapping names do not rename each other twice.
        var quoted = string.Join("|", renamed.Keys.Select(System.Text.RegularExpressions.Regex.Escape));
        return System.Text.RegularExpressions.Regex.Replace(filter, quoted, match => renamed[match.Value]);
    }

    // Builds a default index-name token for a part: column names pass through, as the declaring
    // model has them (the name token; the value is renamed while the source is resolved);
    // expressions are reduced to their alphanumeric characters (e.g. lower("Email") -> "lowerEmail"),
    // starting from the part's name token where it has one, so a rendering change never renames the
    // index.
    private static string BuildPartToken(ResolvedIndexPart part)
    {
        if (!part.IsExpression)
            return part.NameToken ?? part.Value;

        var token = new string([.. (part.NameToken ?? part.Value).Where(char.IsLetterOrDigit)]);
        return token.Length > 0 ? token : "expr";
    }

    /// <summary>Resolves a dotted property path (complex members included) to its column name, or null.</summary>
    protected static string? ResolveColumnName(
        IEntityType           entityType,
        string                dotPath,
        StoreObjectIdentifier storeObject
    )
        => ResolveProperty(entityType, dotPath)?.GetColumnName(storeObject);

    /// <summary>
    /// Resolves a dotted property path to the scalar property it names, walking complex
    /// properties, or null when there is no such property.
    /// </summary>
    /// <remarks>
    /// A path may also end one step <em>past</em> a scalar property, at a member of its CLR type:
    /// <c>Email.Value</c> where <c>Email</c> is a value object mapped through a value converter.
    /// The member unwraps to the property when it is the one the converter stores: the converter's
    /// expression reads that member and nothing else (<c>e =&gt; e.Value</c>), and the member has
    /// the converter's provider type — the column holds exactly that member. Without the type
    /// check, <c>CreatedAt.Year</c> would resolve to the whole column and index something other
    /// than what was written. The type alone is not enough: until 5.7.0 a second member of that
    /// type, <c>Email.Domain</c> beside <c>Email.Value</c>, resolved to the column as well, and a
    /// unique index declared per domain was built per address without an error (#215). Such a
    /// path is refused here, by name. A model snapshot cannot be checked that way: it persists the
    /// property as its provider type on a property-bag type and drops the converter, so there the
    /// path — already validated against the configured model when it was scaffolded — unwraps to
    /// the persisted scalar unconditionally.
    /// </remarks>
    /// <param name="typeBase">The entity or complex type the path starts from.</param>
    /// <param name="dotPath">The path, e.g. <c>Address.City</c>.</param>
    /// <returns>The property, or null.</returns>
    protected static IProperty? ResolveProperty(ITypeBase typeBase, string dotPath)
    {
        var parts   = dotPath.Split('.');
        var current = typeBase;

        for (var i = 0; i < parts.Length; i++)
        {
            if (i == parts.Length - 1)
                return current.FindProperty(parts[i]);

            var complexProperty = current.FindComplexProperty(parts[i]);
            if (complexProperty is not null)
            {
                current = complexProperty.ComplexType;
                continue;
            }

            return i == parts.Length - 2 ? FindConvertedMember(current, parts[i], parts[i + 1]) : null;
        }

        return null;
    }

    private static IProperty? FindConvertedMember(ITypeBase typeBase, string propertyName, string memberName)
    {
        var property = typeBase.FindProperty(propertyName);
        if (property is null)
            return null;

        var converter = property.FindTypeMapping()?.Converter ?? property.GetValueConverter();
        if (converter is null)
        {
            // A model snapshot rebuilds entity and complex types alike as property bags and persists
            // a converted property as its provider type, without the converter — there is no member
            // left to check. The path was validated against the configured model when the snapshot
            // was scaffolded, so resolve it to the persisted scalar. Every diff whose source is the
            // snapshot depends on this: the next `migrations add`, `has-pending-model-changes`, and
            // the pending-changes check `Migrate()` runs before applying anything.
            return typeBase.IsPropertyBag && property.IsIndexerProperty() ? property : null;
        }

        var memberType = property.ClrType.GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance)?.PropertyType
                      ?? property.ClrType.GetField(memberName, BindingFlags.Public | BindingFlags.Instance)?.FieldType;
        if (memberType is null)
            return null;

        if (Unwrap(memberType) != Unwrap(converter.ProviderClrType))
            return null;

        var stored = StoredMember(converter.ConvertToProviderExpression);
        if (stored == memberName)
            return property;

        var path = $"'{propertyName}.{memberName}' on '{typeBase.DisplayName()}'";

        throw new InvalidOperationException(stored is not null
            ? $"The path {path} reads '{memberName}' of '{propertyName}', but the value converter of '{propertyName}' stores "
            + $"'{stored}': the column holds '{propertyName}.{stored}'. An index, filter or constraint over '{memberName}' would be "
            + $"built over that whole column instead, without an error. Use '{propertyName}.{stored}' for what the column "
            + $"holds, or write the expression over the column yourself in the raw-SQL overload."
            : $"The path {path} reads '{memberName}' of '{propertyName}', whose value converter computes what it stores "
            + $"({converter.ConvertToProviderExpression}), so no member of {property.ClrType.Name} is known to be what the column "
            + $"holds. Name the property itself (x => x.{propertyName}) to index the column, or write the expression over the "
            + "column yourself in the raw-SQL overload.");

        static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;
    }

    // The member a converter stores, when its expression is that member's access on its parameter
    // and nothing else, under the conversions the compiler adds (to a nullable, to object); null
    // for a converter that computes what it stores.
    private static string? StoredMember(LambdaExpression toProvider)
    {
        var body = Unconverted(toProvider.Body);

        return body is MemberExpression { Expression: { } target } access
            && Unconverted(target) == toProvider.Parameters[0]
                   ? access.Member.Name
                   : null;

        static Expression Unconverted(Expression node)
        {
            while (node is UnaryExpression
                           {
                               NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked,
                               Method: null
                           } convert)
                node = convert.Operand;

            return node;
        }
    }

    internal sealed record IndexDescriptor(
        string                        TableName,
        string?                       Schema,
        IReadOnlyList<ResolvedIndexPart> Parts,
        string                        IndexName,
        bool                          IsUnique,
        string?                       Filter,
        Dictionary<string, object?>   ProviderAnnotations)
    {
        // Outside equality: why the filter cannot apply, raised for the target model only.
        public string? FilterRefusal { get; init; }

        public IEnumerable<string> ColumnNames => Parts.Where(p => !p.IsExpression).Select(p => p.Value);

        public bool HasExpression => Parts.Any(p => p.IsExpression);

        // True when a provider's custom generator must render the index from the parts annotation.
        public bool RequiresPartsAnnotation => Parts.Any(p => p.IsExpression || p.NullSort != DbNullSort.Default);

        public bool Equals(IndexDescriptor? other)
        {
            if (other is null) return false;
            return TableName == other.TableName
                && Schema    == other.Schema
                && Parts.SequenceEqual(other.Parts)
                && IndexName == other.IndexName
                && IsUnique  == other.IsUnique
                && Filter    == other.Filter
                && ProviderAnnotationsEqual(other);
        }

        private bool ProviderAnnotationsEqual(IndexDescriptor other)
        {
            if (ProviderAnnotations.Count != other.ProviderAnnotations.Count) return false;
            foreach (var (key, value) in ProviderAnnotations)
            {
                if (!other.ProviderAnnotations.TryGetValue(key, out var otherValue)) return false;
                if (!AnnotationValues.ValuesEqual(value, otherValue)) return false;
            }

            return true;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(TableName);
            hash.Add(Schema);

            foreach (var part in Parts)
                hash.Add(part);

            hash.Add(IndexName);
            hash.Add(IsUnique);
            hash.Add(Filter);

            foreach (var (key, value) in ProviderAnnotations.OrderBy(kv => kv.Key))
            {
                hash.Add(key);
                AnnotationValues.AddValue(ref hash, value);
            }

            return hash.ToHashCode();
        }
    }
}

#pragma warning restore EF1001
