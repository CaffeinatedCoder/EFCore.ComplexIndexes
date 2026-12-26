using EFCore.ComplexIndexes.PostgreSQL;
using EFCore.ComplexIndexes.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NpgsqlTypes;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// What a differ refuses of a model, it refuses of the model being built, never of one a project has
/// stored. EF Core hands the differ a stored model on both sides: the snapshot is the source of Up
/// and the <em>target</em> of Down (<c>MigrationsScaffolder.ScaffoldMigration</c>), and
/// <c>migrations remove</c> compares two stored models. Until 5.7.0 every "target only" check ran on
/// whatever stood as the target, so a project whose snapshot held something a later version refuses
/// could not scaffold the migration that takes it out (#220).
/// </summary>
/// <remarks>
/// One case per refusal, each over a real compiled snapshot (<see cref="SnapshotHarness"/>). A check
/// added to a differ belongs in <see cref="Cases"/>: the first assertion of each row holds that the
/// model is refused at all, so a row cannot pass by declaring something harmless.
/// </remarks>
[TestClass]
public class StoredModelRefusalTests
{
    public enum Db { Sqlite, Npgsql, SqlServer, CoreOverNpgsql }

    // ── The table ──

    public static IEnumerable<object[]> Cases =>
    [
        Case<TwoIndexesOneName>(Db.Sqlite, "Two complex indexes both resolve to the name"),
        Case<TwoIndexesOneName>(Db.Npgsql, "Two complex indexes both resolve to the name"),
        Case<NamedLikeANativeIndex>(Db.Sqlite, "has the same name as the native index"),
        Case<IndexNameTooLong>(Db.Npgsql, "but the provider allows at most"),
        Case<NullsOrdered>(Db.Sqlite, "declares NULLS FIRST/LAST ordering"),
        Case<NullsOrdered>(Db.SqlServer, "declares NULLS FIRST/LAST ordering"),
        Case<ExpressionPart>(Db.SqlServer, "contains a SQL expression part"),
        Case<OtherProvidersOption>(Db.SqlServer, "carries the PostgreSQL annotation"),
        Case<TwoClusteredIndexes>(Db.SqlServer, "clustered"),
        Case<SatelliteOptionUnderTheCoreDiffer>(Db.CoreOverNpgsql, "provider-agnostic core differ"),
        Case<MemberTheConverterDoesNotStore>(Db.Sqlite, "stores 'Value'"),
        Case<MemberTheConverterDoesNotStore>(Db.Npgsql, "stores 'Value'"),
        Case<MemberTheConverterDoesNotStore>(Db.SqlServer, "stores 'Value'"),
        Case<LeadingDateMember>(Db.Npgsql, "starts with the JSON member"),
        Case<JsonMemberNamedNull>(Db.Npgsql, "PostgreSQL reads an unquoted null there as NULL"),
        Case<IncludedColumnThatIsNone>(Db.Npgsql, "neither a property path of the entity nor a column"),
        Case<IndexOnATypeWithoutATable>(Db.Sqlite, "is not mapped to a table"),
        Case<IndexOnATypeWithoutATable>(Db.Npgsql, "is not mapped to a table"),
        Case<IndexNamedLikeATable>(Db.Npgsql, "has the same name as"),
        Case<ExclusionNameTooLong>(Db.Npgsql, "but the provider allows at most"),
        Case<TemporalNameTooLong>(Db.Npgsql, "but the provider allows at most"),
        Case<ExclusionOnATypeWithoutATable>(Db.Npgsql, "is not mapped to a table"),
        Case<TemporalOnATypeWithoutATable>(Db.Npgsql, "is not mapped to a table"),
        Case<TemporalForeignKeyOnATypeWithoutATable>(Db.Npgsql, "is not mapped to a table"),
        Case<TemporalForeignKeyNameTooLong>(Db.Npgsql, "but the provider allows at most"),
        Case<TwoExclusionConstraintsOneName>(Db.Npgsql, "Two exclusion constraints on table"),
        Case<IndexFilterComparesADateMember>(Db.Npgsql, "compares the JSON member"),
        Case<ExclusionFilterComparesADateMember>(Db.Npgsql, "compares the JSON member"),
    ];

    private static object[] Case<TCase>(Db db, string refusal) where TCase : IStoredCase, new()
        => [$"{typeof(TCase).Name} on {db}", new StoredCase(db, refusal, typeof(TCase))];

    public static string CaseName(System.Reflection.MethodInfo method, object[] data) => $"{method.Name}: {data[0]}";

    // ── The four ways a model reaches the differ ──

    [TestMethod(DisplayName = "The model being built is refused")]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public void The_model_being_built_is_refused(string name, StoredCase @case)
    {
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => @case.Diff(null, @case.Live(refused: true)), name);
        StringAssert.Contains(exception.Message, @case.Refusal, name);
    }

    [TestMethod(DisplayName = "Up: a snapshot that holds the refused state diffs to the corrected model")]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public void Up_from_a_snapshot_that_holds_it(string name, StoredCase @case)
        => Assert.AreNotEqual(0, @case.Diff(@case.Stored(refused: true), @case.Live(refused: false)).Count, name);

    [TestMethod(DisplayName = "Down: the corrected model diffs back to the snapshot that holds the refused state")]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public void Down_to_a_snapshot_that_holds_it(string name, StoredCase @case)
        => Assert.AreNotEqual(0, @case.Diff(@case.Live(refused: false), @case.Stored(refused: true)).Count, name);

    [TestMethod(DisplayName = "migrations remove: two stored models compare, whichever holds the refused state")]
    [DynamicData(nameof(Cases), DynamicDataDisplayName = nameof(CaseName))]
    public void Two_stored_models_compare(string name, StoredCase @case)
    {
        var refused   = @case.Stored(refused: true);
        var corrected = @case.Stored(refused: false);

        Assert.IsTrue(@case.HasDifferences(corrected, refused), name);
        Assert.IsTrue(@case.HasDifferences(refused, corrected), name);
        Assert.IsFalse(@case.HasDifferences(refused, refused), name);
    }

    // The rule reads a model's shape, and a context may hold nothing but property bags. The
    // context's own model is told by reference, so the shape cannot excuse it.
    [TestMethod(DisplayName = "A context's own model is refused even when every entity type is a property bag")]
    public void The_contexts_own_model_is_refused_whatever_its_shape()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(MigrationHarness.SqliteConnection);
        connection.Open();
        using var context = new PropertyBagContext(new DbContextOptionsBuilder<PropertyBagContext>().UseSqlite(connection).UseComplexIndexes().Options);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => context.Database.EnsureCreated());
        StringAssert.Contains(exception.Message, "Two complex indexes both resolve to the name");
    }

    private sealed class PropertyBagContext(DbContextOptions<PropertyBagContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var table in new[] { "bag_a", "bag_b" })
            {
                modelBuilder.SharedTypeEntity<Dictionary<string, object>>(table, b =>
                {
                    b.ToTable(table);
                    b.IndexerProperty<int>("Id");
                    b.IndexerProperty<string>("Name");
                    b.HasKey("Id");
                });
                modelBuilder.Model.FindEntityType(table)!.AddComplexIndex(new CompositeIndexDefinition { PropertyPaths = ["Name"], IndexName = "IX_same" });
            }
        }
    }

    // ── A case, its two models and its differ ──

    public sealed record StoredCase(Db Db, string Refusal, Type Case)
    {
        public IRelationalModel Live(bool refused)
        {
            using var context = Context(refused);
            return context.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        }

        public IRelationalModel Stored(bool refused)
        {
            using var context = Context(refused);
            return SnapshotHarness.StoredModel(context);
        }

        public IReadOnlyList<MigrationOperation> Diff(IRelationalModel? source, IRelationalModel? target) => Db switch
        {
            Db.Sqlite         => MigrationHarness.CoreDiff(source, target),
            Db.Npgsql         => MigrationHarness.NpgsqlDiff(source, target),
            Db.SqlServer      => MigrationHarness.SqlServerDiff(source, target),
            Db.CoreOverNpgsql => MigrationHarness.Diff<CustomMigrationsModelDiffer>(MigrationHarness.NpgsqlOptions(), source, target),
            _                 => throw new NotSupportedException(),
        };

        public bool HasDifferences(IRelationalModel source, IRelationalModel target)
        {
            using var context = new MigrationHarness.EmptyContext(Options(new DbContextOptionsBuilder()).Options);
            CustomMigrationsModelDiffer differ = Db switch
            {
                Db.Npgsql    => MigrationHarness.CreateDiffer<NpgsqlComplexIndexMigrationsModelDiffer>(context),
                Db.SqlServer => MigrationHarness.CreateDiffer<SqlServerComplexIndexMigrationsModelDiffer>(context),
                _            => MigrationHarness.CreateDiffer<CustomMigrationsModelDiffer>(context),
            };
            return differ.HasDifferences(source, target);
        }

        private DbContext Context(bool refused)
        {
            var type    = (refused ? typeof(RefusedContext<>) : typeof(CorrectedContext<>)).MakeGenericType(Case);
            var builder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(type))!;
            return (DbContext)Activator.CreateInstance(type, Options(builder).Options)!;
        }

        private DbContextOptionsBuilder Options(DbContextOptionsBuilder builder) => Db switch
        {
            Db.Sqlite    => builder.UseSqlite(MigrationHarness.SqliteConnection),
            Db.SqlServer => builder.UseSqlServer(MigrationHarness.SqlServerConnection),
            _            => builder.UseNpgsql(MigrationHarness.NpgsqlConnection),
        };

        public override string ToString() => $"{Case.Name} on {Db}";
    }
}

// ── The models. Internal and top-level, since the compiled snapshot names its context type. ──

internal interface IStoredCase
{
    /// <summary>The model a version before the refusal scaffolded, which this version refuses.</summary>
    void Refused(ModelBuilder modelBuilder);

    /// <summary>The model after the refusal's advice was followed.</summary>
    void Corrected(ModelBuilder modelBuilder);
}

internal sealed class RefusedContext<TCase>(DbContextOptions options) : DbContext(options) where TCase : IStoredCase, new()
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => new TCase().Refused(modelBuilder);
}

internal sealed class CorrectedContext<TCase>(DbContextOptions options) : DbContext(options) where TCase : IStoredCase, new()
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => new TCase().Corrected(modelBuilder);
}

internal class StoredOrder
{
    public int     Id   { get; set; }
    public string  Name { get; set; } = "";
    public string? Note { get; set; }
}

internal class StoredInvoice
{
    public int    Id   { get; set; }
    public string Name { get; set; } = "";
}

internal class StoredProfile
{
    public DateTime At   { get; set; }
    public string   Kind { get; set; } = "";
}

internal class StoredAccount
{
    public int           Id      { get; set; }
    public string        Name    { get; set; } = "";
    public StoredProfile Profile { get; set; } = new();
}

internal class StoredBooking
{
    public int                   Id     { get; set; }
    public int                   RoomId { get; set; }
    public NpgsqlRange<DateOnly> Period { get; set; }
}

internal class StoredRoom
{
    public int                   Id     { get; set; }
    public int                   RoomId { get; set; }
    public NpgsqlRange<DateOnly> Open   { get; set; }
}

internal class StoredStay
{
    public int                   Id        { get; set; }
    public int                   RoomId    { get; set; }
    public string                Name      { get; set; } = "";
    public DateTime              CreatedAt { get; set; }
    public NpgsqlRange<DateOnly> Period    { get; set; }
    public StoredProfile         Profile   { get; set; } = new();
}

internal sealed class StoredEmail
{
    public string Value  { get; set; } = "";
    public string Domain => Value[(Value.IndexOf('@') + 1)..];
}

internal class StoredMember
{
    public int         Id    { get; set; }
    public StoredEmail Email { get; set; } = new();
}

// A snapshot keeps the path and neither the CLR type nor the converter, so it reads the member
// as the column, as it was scaffolded (#215).
internal sealed class MemberTheConverterDoesNotStore : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredMember>(b =>
    {
        Map(b);
        b.HasComplexIndex(x => x.Email.Domain, isUnique: true, indexName: "ux_domain");
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredMember>(b =>
    {
        Map(b);
        b.HasComplexIndex(x => x.Email.Value, isUnique: true, indexName: "ux_email");
    });

    private static void Map(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<StoredMember> b)
    {
        b.ToTable("members");
        b.Property(x => x.Email).HasConversion(
            new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<StoredEmail, string>(e => e.Value, s => new StoredEmail { Value = s }));
    }
}

internal sealed class TwoIndexesOneName : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "IX_same");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "IX_other");

    private static void Declare(ModelBuilder modelBuilder, string second)
    {
        modelBuilder.Entity<StoredOrder>(b => { b.ToTable("orders"); b.HasComplexIndex(x => x.Name, indexName: "IX_same"); });
        modelBuilder.Entity<StoredInvoice>(b => { b.ToTable("invoices"); b.HasComplexIndex(x => x.Name, indexName: second); });
    }
}

internal sealed class NamedLikeANativeIndex : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "IX_note");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "IX_name");

    private static void Declare(ModelBuilder modelBuilder, string name) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasIndex(x => x.Note).HasDatabaseName("IX_note");
        b.HasComplexIndex(x => x.Name, indexName: name);
    });
}

internal sealed class IndexNameTooLong : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "ix_" + new string('n', 70));
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "ix_short");

    private static void Declare(ModelBuilder modelBuilder, string name) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, indexName: name);
    });
}

internal sealed class NullsOrdered : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexCompositeIndex(x => new { x.Name, Note = DbOrder.NullsLast(x.Note) }, indexName: "ix_ordered");
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexCompositeIndex(x => new { x.Name, x.Note }, indexName: "ix_ordered");
    });
}

internal sealed class ExpressionPart : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasExpressionIndex("upper(Name)", indexName: "ix_upper");
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, indexName: "ix_upper");
    });
}

internal sealed class OtherProvidersOption : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, ix => ix.HasName("ix_gin").UseGin());
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, ix => ix.HasName("ix_gin"));
    });
}

internal sealed class TwoClusteredIndexes : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, clusteredKey: true);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, clusteredKey: false);

    private static void Declare(ModelBuilder modelBuilder, bool clusteredKey) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasKey(x => x.Id).IsClustered(clusteredKey);
        b.HasComplexIndex(x => x.Name, ix => SqlServerComplexIndexBuilderExtensions.IsClustered(ix.HasName("cx_name")));
    });
}

internal sealed class SatelliteOptionUnderTheCoreDiffer : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, ix => ix.HasName("ix_gin").UseGin());
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, ix => ix.HasName("ix_gin"));
    });
}

internal sealed class LeadingDateMember : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, unique: false);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, unique: true);

    private static void Declare(ModelBuilder modelBuilder, bool unique) => modelBuilder.Entity<StoredAccount>(b =>
    {
        b.ToTable("accounts");
        b.ComplexProperty(x => x.Profile, p => p.ToJson("profile"));
        b.HasComplexIndex(x => x.Profile.At, isUnique: unique, indexName: "ix_at");
    });
}

internal class StoredPrefs
{
    public StoredProfile Addr { get; set; } = new();
}

internal class StoredPerson
{
    public int         Id    { get; set; }
    public StoredPrefs Prefs { get; set; } = new();
}

// A snapshot scaffolded before the refusal holds the index over '{Addr,null}', and is read as it
// was written, so the migration that takes it out can be scaffolded (#219).
internal sealed class JsonMemberNamedNull : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredPerson>(b =>
    {
        Map(b);
        b.HasComplexIndex(x => x.Prefs.Addr.Kind, isUnique: true, indexName: "ux_kind");
    });

    public void Corrected(ModelBuilder modelBuilder) => modelBuilder.Entity<StoredPerson>(b =>
    {
        Map(b);
        b.HasExpressionIndex("\"prefs\" #>> ARRAY['Addr','null']::text[]", isUnique: true, indexName: "ux_kind");
    });

    private static void Map(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<StoredPerson> b)
    {
        b.ToTable("persons");
        b.ComplexProperty(x => x.Prefs, p =>
        {
            p.ToJson("prefs");
            p.ComplexProperty(x => x.Addr, a => a.Property(x => x.Kind).HasJsonPropertyName("null"));
        });
    }
}

internal sealed class IncludedColumnThatIsNone : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "Gone");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "Note");

    private static void Declare(ModelBuilder modelBuilder, string included) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable("orders");
        b.HasComplexIndex(x => x.Name, ix => NpgsqlComplexIndexBuilderExtensions.IncludeProperties(ix.HasName("ix_incl"), included));
    });
}

internal sealed class IndexOnATypeWithoutATable : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, table: null);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, table: "orders");

    private static void Declare(ModelBuilder modelBuilder, string? table) => modelBuilder.Entity<StoredOrder>(b =>
    {
        b.ToTable(table);
        b.HasComplexIndex(x => x.Name, indexName: "ix_name");
    });
}

internal sealed class IndexNamedLikeATable : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "invoices");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "ix_orders_name");

    private static void Declare(ModelBuilder modelBuilder, string name)
    {
        modelBuilder.Entity<StoredOrder>(b => { b.ToTable("orders"); b.HasComplexIndex(x => x.Name, indexName: name); });
        modelBuilder.Entity<StoredInvoice>(b => b.ToTable("invoices"));
    }
}

internal sealed class ExclusionNameTooLong : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "ex_" + new string('n', 70));
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "ex_short");

    private static void Declare(ModelBuilder modelBuilder, string name) => modelBuilder.Entity<StoredBooking>(b =>
    {
        b.ToTable("bookings");
        b.HasExclusionConstraint(x => x.RoomId, x => x.Period, name: name);
    });
}

internal sealed class TemporalNameTooLong : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "tc_" + new string('n', 70));
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "tc_short");

    private static void Declare(ModelBuilder modelBuilder, string name) => modelBuilder.Entity<StoredBooking>(b =>
    {
        b.ToTable("bookings");
        b.HasTemporalConstraint(x => x.RoomId, x => x.Period, name: name);
    });
}

internal sealed class ExclusionOnATypeWithoutATable : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, table: null);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, table: "bookings");

    private static void Declare(ModelBuilder modelBuilder, string? table) => modelBuilder.Entity<StoredBooking>(b =>
    {
        b.ToTable(table);
        b.HasExclusionConstraint(x => x.RoomId, x => x.Period, name: "ex_room");
    });
}

internal sealed class TemporalOnATypeWithoutATable : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, table: null);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, table: "bookings");

    private static void Declare(ModelBuilder modelBuilder, string? table) => modelBuilder.Entity<StoredBooking>(b =>
    {
        b.ToTable(table);
        b.HasTemporalConstraint(x => x.RoomId, x => x.Period, name: "tc_room");
    });
}

internal sealed class TemporalForeignKeyOnATypeWithoutATable : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, table: null);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, table: "bookings");

    private static void Declare(ModelBuilder modelBuilder, string? table)
    {
        modelBuilder.Entity<StoredRoom>(b => { b.ToTable("rooms"); b.HasTemporalConstraint(x => x.RoomId, x => x.Open, name: "tc_room"); });
        modelBuilder.Entity<StoredBooking>(b =>
        {
            b.ToTable(table);
            b.HasTemporalForeignKey<StoredBooking, StoredRoom>(x => x.RoomId, x => x.Period, r => r.RoomId, r => r.Open, name: "fk_room");
        });
    }
}

internal sealed class TemporalForeignKeyNameTooLong : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "fk_" + new string('n', 70));
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "fk_short");

    private static void Declare(ModelBuilder modelBuilder, string name)
    {
        modelBuilder.Entity<StoredRoom>(b => { b.ToTable("rooms"); b.HasTemporalConstraint(x => x.RoomId, x => x.Open, name: "tc_room"); });
        modelBuilder.Entity<StoredBooking>(b =>
        {
            b.ToTable("bookings");
            b.HasTemporalForeignKey<StoredBooking, StoredRoom>(x => x.RoomId, x => x.Period, r => r.RoomId, r => r.Open, name: name);
        });
    }
}

// Two default names from different paths that resolve to the same columns.
internal sealed class TwoExclusionConstraintsOneName : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, second: null);
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, second: "ex_second");

    private static void Declare(ModelBuilder modelBuilder, string? second) => modelBuilder.Entity<StoredBooking>(b =>
    {
        b.ToTable("bookings");
        b.Property(x => x.RoomId).HasColumnName("roomid");
        b.Property(x => x.Period).HasColumnName("period");
        b.HasExclusionConstraint(ex => ex.WithEquality(x => x.RoomId).WithOverlaps(x => x.Period));
        b.HasExclusionConstraint(ex =>
        {
            ex.WithExpression("(roomid)", "=").WithOverlaps(x => x.Period);
            if (second is not null)
                ex.HasName(second);
        });
    });
}

internal sealed class IndexFilterComparesADateMember : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "{Profile.At} < \"CreatedAt\"");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "{Profile.At} IS NOT NULL");

    private static void Declare(ModelBuilder modelBuilder, string filter) => modelBuilder.Entity<StoredStay>(b =>
    {
        b.ToTable("stays");
        b.ComplexProperty(x => x.Profile, p => p.ToJson("profile"));
        b.HasComplexIndex(x => x.Name, filter: filter, indexName: "ix_filtered");
    });
}

internal sealed class ExclusionFilterComparesADateMember : IStoredCase
{
    public void Refused(ModelBuilder modelBuilder)   => Declare(modelBuilder, "{Profile.At} < \"CreatedAt\"");
    public void Corrected(ModelBuilder modelBuilder) => Declare(modelBuilder, "{Profile.At} IS NOT NULL");

    private static void Declare(ModelBuilder modelBuilder, string filter) => modelBuilder.Entity<StoredStay>(b =>
    {
        b.ToTable("stays");
        b.ComplexProperty(x => x.Profile, p => p.ToJson("profile"));
        b.HasExclusionConstraint(x => x.RoomId, x => x.Period, filter: filter, name: "ex_filtered");
    });
}
