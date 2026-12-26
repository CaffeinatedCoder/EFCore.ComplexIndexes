using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NpgsqlTypes;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// A path of more than one step into a JSON document is written <c>#&gt;&gt; '{a,b}'</c> when every
/// name is ASCII letters and digits, as Npgsql's query translation writes it. A name that is
/// <c>null</c>, in any case, passes that test, and PostgreSQL reads an unquoted <c>null</c> in an
/// array literal as a NULL element: the expression is NULL for every row. A unique index on such a
/// member applied and took any two rows (#219). Written another way the index would enforce and
/// match no query of Npgsql's, so the model being built is refused, with the SQL that does read
/// the member in the message.
/// </summary>
[TestClass]
public class NpgsqlJsonNullNameTests
{
    public class Geo
    {
        public string Lat { get; set; } = "";
    }

    public class Address
    {
        public string Zip   { get; set; } = "";
        public int    Floor { get; set; }
        public Geo    Geo   { get; set; } = new();
    }

    public class Prefs
    {
        public string  Zip  { get; set; } = "";
        public Address Addr { get; set; } = new();
    }

    public class Person
    {
        public int                   Id     { get; set; }
        public NpgsqlRange<DateTime> Period { get; set; }
        public Prefs                 Prefs  { get; set; } = new();
    }

    public interface IShape
    {
        void Declare(EntityTypeBuilder<Person> b);
    }

    public class ShapeContext<TShape>(DbContextOptions<ShapeContext<TShape>> options) : DbContext(options)
        where TShape : IShape, new()
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Person>(new TShape().Declare);
    }

    private static void Map(
        EntityTypeBuilder<Person> b, string? addr = null, string zip = "zip", string floor = "floor", string topZip = "zip",
        string? geo = null, bool propertyLevelIndex = false)
    {
        b.ToTable("people");
        b.HasKey(x => x.Id);
        b.ComplexProperty(x => x.Prefs, p =>
        {
            p.ToJson("prefs");
            p.Property(x => x.Zip).HasJsonPropertyName(topZip);
            p.ComplexProperty(x => x.Addr, a =>
            {
                if (addr is not null)
                    a.HasJsonPropertyName(addr);
                var member = a.Property(x => x.Zip).HasJsonPropertyName(zip);
                if (propertyLevelIndex)
                    member.HasComplexIndex();
                a.Property(x => x.Floor).HasJsonPropertyName(floor);
                if (geo is not null)
                    a.ComplexProperty(x => x.Geo, g => g.HasJsonPropertyName(geo));
            });
        });
    }

    // ── Refused: the path would be written '{…,null}' ──

    public class UniqueIndex : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    public class UpperCase : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "NULL");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    public class MixedCase : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "Null");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    public class CastMember : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, floor: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Floor, indexName: "ix_floor");
        }
    }

    public class PropertyLevel : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b) => Map(b, zip: "null", propertyLevelIndex: true);
    }

    public class IndexFilter : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasComplexIndex(x => x.Id, filter: "{Prefs.Addr.Zip} IS NOT NULL", indexName: "ix_filtered");
        }
    }

    public class TypedFilter : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, floor: "null");
            b.HasComplexIndex(x => x.Id, x => x.Prefs.Addr.Floor > 0, indexName: "ix_typed");
        }
    }

    public class TypedExpression : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasExpressionIndex(x => x.Prefs.Addr.Zip.ToLower(), indexName: "ix_lower");
        }
    }

    public class NameInTheMiddle : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, addr: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    // The path ends at an object inside the document, which is read as jsonb.
    public class NestedObject : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, geo: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Geo, indexName: "ix_geo");
        }
    }

    // An exclusion filter keeps the 5.3 rendering for a string and takes the current one for a
    // member that is cast, which is the one that writes the path literal.
    public class ExclusionFilterOverACastMember : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, floor: "null");
            b.HasExclusionConstraint(x => x.Id, x => x.Period, x => x.Prefs.Addr.Floor > 0, name: "ex_floor");
        }
    }

    public static IEnumerable<object[]> Refused =>
    [
        [typeof(UniqueIndex), "Prefs.Addr.Zip", "null", "'{Addr,null}'", "\"prefs\" #>> ARRAY['Addr','null']::text[]"],
        [typeof(UpperCase), "Prefs.Addr.Zip", "NULL", "'{Addr,NULL}'", "\"prefs\" #>> ARRAY['Addr','NULL']::text[]"],
        [typeof(MixedCase), "Prefs.Addr.Zip", "Null", "'{Addr,Null}'", "\"prefs\" #>> ARRAY['Addr','Null']::text[]"],
        [typeof(CastMember), "Prefs.Addr.Floor", "null", "'{Addr,null}'", "CAST(\"prefs\" #>> ARRAY['Addr','null']::text[] AS integer)"],
        [typeof(PropertyLevel), "Prefs.Addr.Zip", "null", "'{Addr,null}'", "\"prefs\" #>> ARRAY['Addr','null']::text[]"],
        [typeof(IndexFilter), "Prefs.Addr.Zip", "null", "'{Addr,null}'", "\"prefs\" #>> ARRAY['Addr','null']::text[]"],
        [typeof(TypedFilter), "Prefs.Addr.Floor", "null", "'{Addr,null}'", "CAST(\"prefs\" #>> ARRAY['Addr','null']::text[] AS integer)"],
        [typeof(TypedExpression), "Prefs.Addr.Zip", "null", "'{Addr,null}'", "\"prefs\" #>> ARRAY['Addr','null']::text[]"],
        [typeof(NameInTheMiddle), "Prefs.Addr.Zip", "null", "'{null,zip}'", "\"prefs\" #>> ARRAY['null','zip']::text[]"],
        [typeof(NestedObject), "Prefs.Addr.Geo", "null", "'{Addr,null}'", "\"prefs\" #> ARRAY['Addr','null']::text[]"],
        [typeof(ExclusionFilterOverACastMember), "Prefs.Addr.Floor", "null", "'{Addr,null}'", "CAST(\"prefs\" #>> ARRAY['Addr','null']::text[] AS integer)"],
    ];

    [TestMethod(DisplayName = "A JSON path whose literal PostgreSQL reads as NULL is refused, with the SQL that reads the member (#219)")]
    [DynamicData(nameof(Refused))]
    public void A_path_the_literal_reads_as_null_is_refused(Type shape, string path, string name, string literal, string handWritten)
    {
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => Diff(shape));

        StringAssert.Contains(exception.Message, $"'{path}'");
        StringAssert.Contains(exception.Message, $"named '{name}'");
        StringAssert.Contains(exception.Message, literal);
        StringAssert.Contains(exception.Message, handWritten);
        StringAssert.Contains(exception.Message, "npgsql/efcore.pg#4169");
    }

    // ── Accepted: the twins, where the name is a string to PostgreSQL ──

    public class TopLevel : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, topZip: "null");
            b.HasComplexIndex(x => x.Prefs.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    public class LongerName : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "nullable");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    public class NameWithADigit : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "Null1");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    // One name that is not letters and digits puts the whole path in the ARRAY form, where every
    // name is a string literal.
    public class BesideAQuotedName : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, addr: "my-addr", zip: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
        }
    }

    // A model scaffolded before 5.4.0 writes one step at a time, each name a string literal.
    public class Before54 : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasComplexIndex(x => x.Prefs.Addr.Zip, isUnique: true, indexName: "ux_zip");
            b.Metadata.Model.RemoveAnnotation(ComplexIndexAnnotations.RenderingVersion);
        }
    }

    public static IEnumerable<object[]> Accepted =>
    [
        [typeof(TopLevel), "\"prefs\" ->> 'null'"],
        [typeof(LongerName), "\"prefs\" #>> '{Addr,nullable}'"],
        [typeof(NameWithADigit), "\"prefs\" #>> '{Addr,Null1}'"],
        [typeof(BesideAQuotedName), "\"prefs\" #>> ARRAY['my-addr','null']::text[]"],
        [typeof(Before54), "\"prefs\" -> 'Addr' ->> 'null'"],
    ];

    [TestMethod(DisplayName = "A name PostgreSQL reads as a string is rendered as before (#219)")]
    [DynamicData(nameof(Accepted))]
    public void A_name_read_as_a_string_is_rendered(Type shape, string sql)
    {
        Assert.AreEqual(sql, Part(Diff(shape).OfType<CreateIndexOperation>().Single()));
    }

    public class ExclusionFilterOverAString : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasExclusionConstraint(x => x.Id, x => x.Period, filter: "{Prefs.Addr.Zip} IS NOT NULL", name: "ex_zip");
        }
    }

    [TestMethod(DisplayName = "An exclusion filter over a string member named null keeps its step-by-step rendering (#219)")]
    public void An_exclusion_filter_over_a_string_is_rendered()
    {
        var sql = Diff(typeof(ExclusionFilterOverAString)).OfType<SqlOperation>().Single(o => o.Sql.Contains("ex_zip")).Sql;

        StringAssert.Contains(sql, "WHERE ((\"prefs\" -> 'Addr' ->> 'null') IS NOT NULL)");
    }

    // ── The way out ──

    public class HandWritten : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b)
        {
            Map(b, zip: "null");
            b.HasExpressionIndex("\"prefs\" #>> ARRAY['Addr','null']::text[]", isUnique: true, indexName: "ux_zip");
        }
    }

    // A project that scaffolded the index before the refusal has it in its snapshot. The model
    // with the message's expression diffs against it: the index that enforced nothing goes, the
    // one that reads the member comes, and Down puts the first back as it was.
    [TestMethod(DisplayName = "Following the message, the next migration replaces the index over the literal, and Down restores it (#219)")]
    public void The_hand_written_expression_replaces_the_index()
    {
        using var before = new ShapeContext<UniqueIndex>(
            new DbContextOptionsBuilder<ShapeContext<UniqueIndex>>().UseNpgsql(MigrationHarness.NpgsqlConnection).Options);

        var stored  = SnapshotHarness.StoredModel(before);
        var written = MigrationHarness.NpgsqlModel<ShapeContext<HandWritten>>();

        var up = MigrationHarness.NpgsqlDiff(stored, written);
        Assert.AreEqual("ux_zip", up.OfType<DropIndexOperation>().Single().Name);
        Assert.AreEqual("\"prefs\" #>> ARRAY['Addr','null']::text[]", Part(up.OfType<CreateIndexOperation>().Single()));
        Assert.IsTrue(up.OfType<CreateIndexOperation>().Single().IsUnique);

        var down = MigrationHarness.NpgsqlDiff(written, stored);
        Assert.AreEqual("ux_zip", down.OfType<DropIndexOperation>().Single().Name);
        Assert.AreEqual("\"prefs\" #>> '{Addr,null}'", Part(down.OfType<CreateIndexOperation>().Single()));
    }

    private static string Part(CreateIndexOperation index)
        => IndexPartsSerializer.Deserialize((string)index.FindAnnotation(ComplexIndexAnnotations.IndexParts)!.Value!)[0].Value;

    // ── The premise ──

    // The nested object keeps its CLR name in every shape above but two: EF Core 10.0.0 writes a
    // nested complex property under the name HasJsonPropertyName gives it and reads it under the
    // CLR name (#233), so only the default name is one both sides of this comparison agree on.

    // The refusal stands for as long as Npgsql writes the path this way. When this fails, Npgsql
    // has changed what it writes (npgsql/efcore.pg#4169): render the member as the query now does,
    // and take the refusal out.
    [TestMethod(DisplayName = "Npgsql's own query still writes the member as '{Addr,null}'")]
    public void Npgsqls_query_writes_the_unquoted_literal()
    {
        using var context = new ShapeContext<LongerNameAsNull>(
            new DbContextOptionsBuilder<ShapeContext<LongerNameAsNull>>().UseNpgsql(MigrationHarness.NpgsqlConnection).Options);

        var sql = context.People.Where(p => p.Prefs.Addr.Zip == "x").ToQueryString();

        StringAssert.Contains(sql, "#>> '{Addr,null}'");
    }

    // The member named null with no index declared: only the query is asked.
    public class LongerNameAsNull : IShape
    {
        public void Declare(EntityTypeBuilder<Person> b) => Map(b, zip: "null");
    }

    private static IReadOnlyList<MigrationOperation> Diff(Type shape)
        => (IReadOnlyList<MigrationOperation>)typeof(NpgsqlJsonNullNameTests)
          .GetMethod(nameof(DiffOf), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
          .MakeGenericMethod(shape)
          .InvokeUnwrapped();

    private static IReadOnlyList<MigrationOperation> DiffOf<TShape>() where TShape : IShape, new()
        => MigrationHarness.NpgsqlDiff(null, MigrationHarness.NpgsqlModel<ShapeContext<TShape>>());
}

file static class Reflection
{
    // Invoke wraps what the method throws; the tests assert on the exception itself.
    public static object InvokeUnwrapped(this System.Reflection.MethodInfo method)
    {
        try
        {
            return method.Invoke(null, null)!;
        }
        catch (System.Reflection.TargetInvocationException wrapped) when (wrapped.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
            throw;
        }
    }
}
