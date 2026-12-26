using System.Linq.Expressions;
using System.Reflection;
using EFCore.ComplexIndexes.PostgreSQL;
using EFCore.ComplexIndexes.Tests.TranslatorParity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// PostgreSQL uses an expression index only for a query whose expression matches it, so a
/// <c>??</c> has to be written as EF Core's query writes the same lambda. Until 5.7.0 the translator
/// went operand by operand: <c>a ?? b ?? c</c> was <c>coalesce(a, coalesce(b, c))</c> where the query
/// has <c>COALESCE(a, b, c)</c>, and <c>x.Last ?? "x"</c> over a required <c>Last</c> kept a coalesce
/// the query does not have. Both indexes were built and served no query EF Core writes (#218).
/// </summary>
/// <remarks>
/// Each row is rendered both ways, through the declaration and the differ and through
/// <c>ToQueryString()</c>, and the two are compared as PostgreSQL's parser reads them
/// (<see cref="PostgresCanonicalForm"/>). The package's text is asserted as well, so a row cannot
/// pass by both sides changing together.
/// </remarks>
[TestClass]
public class NpgsqlCoalesceChainTests
{
    public sealed class Person
    {
        public int      Id    { get; set; }
        public string?  Nick  { get; set; }
        public string?  First { get; set; }
        public string?  Other { get; set; }
        public string   Last  { get; set; } = "";
        public string   Code  { get; set; } = "";
        public int?     Rank  { get; set; }
        public int?     Score { get; set; }
        public int      Level { get; set; }
        public long?    Big   { get; set; }
        public int?     Stock { get; set; }
        public decimal? Paid  { get; set; }
    }

    private static void Map(EntityTypeBuilder<Person> b)
    {
        b.ToTable("people");
        b.HasKey(x => x.Id);
    }

    private sealed class QueryContext(DbContextOptions<QueryContext> options) : DbContext(options)
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Person>(Map);
    }

    // Built without service provider caching, so each instance runs its own OnModelCreating.
    private sealed class IndexContext(DbContextOptions<IndexContext> options, Action<EntityTypeBuilder<Person>> declare) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Person>(b =>
        {
            Map(b);
            declare(b);
        });
    }

    // ── The two renderings ──

    private static CreateIndexOperation Declared(Action<EntityTypeBuilder<Person>> declare)
    {
        var options = new DbContextOptionsBuilder<IndexContext>().UseNpgsql(MigrationHarness.NpgsqlConnection)
                                                                 .EnableServiceProviderCaching(false)
                                                                 .Options;
        using var context = new IndexContext(options, declare);
        var operations = MigrationHarness.NpgsqlDiff(null, context.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        return Assert.ContainsSingle(operations.OfType<CreateIndexOperation>());
    }

    private static string DeclaredKey<T>(Expression<Func<Person, T>> key)
    {
        var index = Declared(b => b.HasExpressionIndex(key, indexName: "ix"));
        var json  = index.FindAnnotation(ComplexIndexAnnotations.IndexParts)?.Value as string;
        Assert.IsNotNull(json, "The index has no parts annotation.");

        return Assert.ContainsSingle(IndexPartsSerializer.Deserialize(json)).Value;
    }

    private static string DeclaredFilter(Expression<Func<Person, bool>> filter)
        => Declared(b => b.HasComplexIndex(x => x.Id, filter, indexName: "ix")).Filter!;

    private static QueryContext Query()
        => new(new DbContextOptionsBuilder<QueryContext>().UseNpgsql(MigrationHarness.NpgsqlConnection).Options);

    // A captured value is a constant to the package and a parameter to EF Core, so it is inlined
    // first, as the parity sweep does.
    private static string QueriedKey<T>(Expression<Func<Person, T>> key)
    {
        using var context = Query();
        var sql = context.People.Select((Expression<Func<Person, T>>)new CaptureInliner().Visit(key)).ToQueryString();

        return sql["SELECT ".Length..sql.IndexOf("\nFROM ", StringComparison.Ordinal)];
    }

    private static string QueriedFilter(Expression<Func<Person, bool>> filter)
    {
        using var context = Query();
        var sql   = context.People.Where((Expression<Func<Person, bool>>)new CaptureInliner().Visit(filter)).ToQueryString();
        var where = sql.IndexOf("\nWHERE ", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, where, $"EF Core's query has no WHERE:\n{sql}");

        return sql[(where + "\nWHERE ".Length)..];
    }

    private sealed class CaptureInliner : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
            => node.Expression is ConstantExpression closure
                   ? Expression.Constant(((FieldInfo)node.Member).GetValue(closure.Value), node.Type)
                   : base.VisitMember(node);
    }

    private static void AssertKey<T>(string expected, Expression<Func<Person, T>> key)
    {
        var declared = DeclaredKey(key);
        var queried  = QueriedKey(key);

        Assert.AreEqual(expected, declared, $"The index key of {key}.");
        Assert.AreEqual(PostgresCanonicalForm.Of(queried), PostgresCanonicalForm.Of(declared),
                        $"The index key of {key} is not the expression of EF Core's query.\n  index: {declared}\n  query: {queried}");
    }

    private static void AssertFilter(string expected, Expression<Func<Person, bool>> filter)
    {
        var declared = DeclaredFilter(filter);
        var queried  = QueriedFilter(filter);

        Assert.AreEqual(expected, declared, $"The filter of {filter}.");
        Assert.AreEqual(PostgresCanonicalForm.Of(queried), PostgresCanonicalForm.Of(declared),
                        $"The filter of {filter} is not the condition of EF Core's query.\n  index: {declared}\n  query: {queried}");
    }

    // ── As an index key ──

    [TestMethod(DisplayName = "A chain of ?? is one coalesce with every operand, as in EF Core's query")]
    public void A_chain_is_one_coalesce()
    {
        AssertKey("coalesce(\"Nick\", \"First\", \"Last\")", x => x.Nick ?? x.First ?? x.Last);
        AssertKey("coalesce(\"Nick\", \"First\", \"Other\")", x => x.Nick ?? x.First ?? x.Other);
        AssertKey("coalesce(\"Nick\", \"First\", 'x')", x => x.Nick ?? x.First ?? "x");
        AssertKey("coalesce(\"Rank\", \"Score\", 0)", x => x.Rank ?? x.Score ?? 0);

        // However it is nested.
        AssertKey("coalesce(\"Nick\", \"First\", \"Last\")", x => (x.Nick ?? x.First) ?? x.Last);
        AssertKey("coalesce(\"Nick\", \"First\", \"Other\", \"Last\")", x => (x.Nick ?? x.First) ?? (x.Other ?? x.Last));

        // And inside another construct.
        AssertKey("lower(coalesce(\"Nick\", \"First\", \"Last\"))", x => (x.Nick ?? x.First ?? x.Last).ToLower());
        AssertKey("(\"Code\" || coalesce(\"Nick\", \"First\", 'z'))", x => x.Code + (x.Nick ?? x.First ?? "z"));
    }

    [TestMethod(DisplayName = "A ?? ends at the first operand that cannot be null, as in EF Core's query")]
    public void A_coalesce_ends_at_the_first_operand_that_cannot_be_null()
    {
        // The first operand cannot be null: no coalesce at all.
        AssertKey("\"Last\"", x => x.Last ?? "x");
        AssertKey("\"Last\"", x => x.Last ?? x.Nick);
        AssertKey("lower(\"Last\")", x => x.Last.ToLower() ?? x.Nick ?? "x");
        AssertKey("(\"Code\" || \"Last\")", x => x.Code + (x.Last ?? "x"));

        // One in the middle ends the chain.
        AssertKey("coalesce(\"Nick\", \"Last\")", x => x.Nick ?? x.Last ?? x.First);
        AssertKey("coalesce(\"Nick\", 'a')", x => x.Nick ?? "a" ?? x.First);
    }

    [TestMethod(DisplayName = "A concatenation on the left of ?? stands alone, since it is never null")]
    public void A_concatenation_on_the_left_stands_alone()
    {
        AssertKey("(\"Last\" || coalesce(\"Nick\", ''))", x => (x.Last + x.Nick) ?? x.First);
        AssertKey("coalesce(\"Nick\", (coalesce(\"First\", '') || \"Last\"))", x => x.Nick ?? (x.First + x.Last) ?? "x");
    }

    [TestMethod(DisplayName = "The same operand twice in a ?? is written once, as in EF Core's query")]
    public void The_same_operand_twice_is_written_once()
    {
        AssertKey("\"First\"", x => x.First ?? x.First);
        AssertKey("\"Rank\"", x => x.Rank ?? x.Rank);
        AssertKey("coalesce(\"Nick\", \"First\")", x => x.Nick ?? x.First ?? x.Nick);
        AssertKey("coalesce(\"Rank\", \"Score\", 0)", x => x.Rank ?? x.Score ?? x.Rank ?? 0);
        AssertKey("btrim(\"Nick\", E' \\t\\n\\r')", x => x.Nick!.Trim() ?? x.Nick!.Trim());

        // Two operands that read one column and are not the same stay two.
        AssertKey("coalesce(\"Nick\", lower(\"Nick\"))", x => x.Nick ?? x.Nick!.ToLower());
    }

    [TestMethod(DisplayName = "A captured null on the left of a ?? gives way to the right side, as in EF Core's query")]
    public void A_null_on_the_left_gives_way()
    {
        string? none = null;

        AssertKey("\"Nick\"", x => none ?? x.Nick);
        AssertKey("coalesce(\"Nick\", \"First\")", x => x.Nick ?? none ?? x.First);

        // On the right it stays, in EF Core's query too.
        AssertKey("coalesce(\"Nick\", NULL)", x => x.Nick ?? none);
    }

    [TestMethod(DisplayName = "A ?? under a widening stays a coalesce of its own, which PostgreSQL casts as EF Core does")]
    public void A_widening_keeps_the_inner_coalesce()
    {
        // EF Core: COALESCE("Big", COALESCE("Rank", "Level")::bigint). The cast is the one
        // PostgreSQL's parser adds to the nested call, which the live parity sweep shows.
        Assert.AreEqual("coalesce(\"Big\", coalesce(\"Rank\", \"Level\"))", DeclaredKey(x => x.Big ?? x.Rank ?? x.Level));

        // Without a conversion between them the calls are one.
        AssertKey("coalesce(\"Rank\", \"Big\", 5)", x => x.Rank ?? x.Big ?? 5L);
    }

    // ── As a typed filter ──

    [TestMethod(DisplayName = "A typed filter over a chain that cannot be null compares it without null handling")]
    public void A_filter_over_a_chain_that_cannot_be_null()
    {
        AssertFilter("coalesce(\"Nick\", \"First\", \"Last\") = 'a'", x => (x.Nick ?? x.First ?? x.Last) == "a");
        AssertFilter("coalesce(\"Nick\", \"First\", \"Last\") <> 'a'", x => (x.Nick ?? x.First ?? x.Last) != "a");
        AssertFilter("coalesce(\"Nick\", \"Last\") <> 'a'", x => (x.Nick ?? x.Last ?? x.First) != "a");
    }

    [TestMethod(DisplayName = "A typed filter over a chain that can be null tests each operand once, as EF Core's query does")]
    public void A_filter_over_a_chain_that_can_be_null()
    {
        AssertFilter("coalesce(\"Nick\", \"First\", \"Other\") = 'a'", x => (x.Nick ?? x.First ?? x.Other) == "a");
        AssertFilter("(coalesce(\"Nick\", \"First\", \"Other\") <> 'a' OR (\"Nick\" IS NULL AND \"First\" IS NULL AND \"Other\" IS NULL))",
                     x => (x.Nick ?? x.First ?? x.Other) != "a");
        AssertFilter("(coalesce(\"Nick\", \"First\", \"Other\") <> 'a' OR (\"Nick\" IS NULL AND \"First\" IS NULL AND \"Other\" IS NULL))",
                     x => !((x.Nick ?? x.First ?? x.Other) == "a"));
        AssertFilter("(\"Nick\" IS NULL AND \"First\" IS NULL AND \"Other\" IS NULL)", x => (x.Nick ?? x.First ?? x.Other) == null);
        AssertFilter("(\"Nick\" IS NOT NULL OR \"First\" IS NOT NULL OR \"Other\" IS NOT NULL)", x => (x.Nick ?? x.First ?? x.Other) != null);
        AssertFilter("(coalesce(\"Nick\", \"First\", \"Other\") <> \"Code\" OR (\"Nick\" IS NULL AND \"First\" IS NULL AND \"Other\" IS NULL))",
                     x => (x.Nick ?? x.First ?? x.Other) != x.Code);
    }

    [TestMethod(DisplayName = "A typed filter over a ?? that is its first operand compares that operand")]
    public void A_filter_over_a_coalesce_that_is_one_operand()
    {
        // Over an operand that cannot be null: until 5.7.0 the right side decided, and
        // `x.Last ?? x.Nick` counted as nullable.
        AssertFilter("\"Last\" = 'a'", x => (x.Last ?? "x") == "a");
        AssertFilter("\"Last\" <> 'a'", x => (x.Last ?? "x") != "a");
        AssertFilter("\"Last\" <> 'a'", x => (x.Last ?? x.Nick) != "a");
        AssertFilter("lower(\"Last\") <> 'a'", x => (x.Last ?? x.Nick)!.ToLower() != "a");
        AssertFilter("(\"Last\" || coalesce(\"Nick\", '')) <> 'a'", x => ((x.Last + x.Nick) ?? x.First) != "a");

        // The same operand twice: one comparison, one null test.
        AssertFilter("\"First\" = 'a'", x => (x.First ?? x.First) == "a");
        AssertFilter("(\"First\" <> 'a' OR \"First\" IS NULL)", x => (x.First ?? x.First) != "a");
        AssertFilter("\"First\" IS NULL", x => (x.First ?? x.First) == null);
        AssertFilter("(coalesce(\"Nick\", \"First\") <> 'a' OR (\"Nick\" IS NULL AND \"First\" IS NULL))", x => (x.Nick ?? x.First ?? x.Nick) != "a");
    }

    // ── What does not change ──

    [TestMethod(DisplayName = "A ?? of two different operands that can be null is written as before")]
    public void A_pair_is_written_as_before()
    {
        AssertKey("coalesce(\"Nick\", \"First\")", x => x.Nick ?? x.First);
        AssertKey("coalesce(\"Nick\", 'x')", x => x.Nick ?? "x");
        AssertKey("(\"Code\" || coalesce(coalesce(\"Nick\", \"First\"), ''))", x => x.Code + (x.Nick ?? x.First));
        AssertFilter("(coalesce(\"Nick\", \"First\") <> 'a' OR (\"Nick\" IS NULL AND \"First\" IS NULL))", x => (x.Nick ?? x.First) != "a");
        AssertFilter("(coalesce(\"Nick\", \"First\") = \"Other\" OR ((\"Nick\" IS NULL AND \"First\" IS NULL) AND \"Other\" IS NULL))",
                     x => (x.Nick ?? x.First) == x.Other);
    }

    [TestMethod(DisplayName = "An operand the translator does not support is refused wherever it stands in a ??")]
    public void An_unsupported_operand_is_still_refused()
    {
        // After an operand that cannot be null it is never written, and is translated all the same.
        Assert.ThrowsExactly<NotSupportedException>(() => NpgsqlLinqIndexTranslator.Translate((Expression<Func<Person, string>>)(x => x.Last ?? x.Nick!.PadLeft(3))));
        Assert.ThrowsExactly<NotSupportedException>(() => NpgsqlLinqIndexTranslator.Translate((Expression<Func<Person, string>>)(x => x.Nick ?? x.Last ?? x.First!.PadLeft(3))));
        Assert.ThrowsExactly<NotSupportedException>(() => NpgsqlLinqIndexTranslator.Translate((Expression<Func<Person, int>>)(x => x.Level + (x.Rank ?? x.Score ?? 0))));
    }

    [TestMethod(DisplayName = "A null test over a ?? still reads an operand through a cast")]
    public void A_null_test_reads_through_a_cast()
    {
        // (int?)x.Paid is refused as a value (#217) and is null exactly when Paid is, so the null
        // test never needed its value.
        AssertFilter("(\"Stock\" IS NULL AND \"Paid\" IS NULL)", x => (x.Stock ?? (int?)x.Paid) == null);
    }

    // ── The migration an upgrade writes ──

    // Public, because the snapshot compiled from it names it in its [DbContext] attribute.
    public sealed class UpgradeContext(DbContextOptions<UpgradeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Person>(b =>
        {
            Map(b);

            b.HasExpressionIndex(x => x.Nick ?? x.First ?? x.Last, indexName: "ix_chain");
            b.HasExpressionIndex(x => (x.Last ?? "x").ToLower(), indexName: "ix_never_null");
            b.HasComplexIndex(x => x.Id, x => (x.Nick ?? x.First ?? x.Other) != "a", indexName: "ix_chain_filter");

            b.HasExpressionIndex(x => x.Nick ?? x.First, indexName: "ix_pair");
            b.HasExpressionIndex(x => x.Code.ToLower(), indexName: "ix_lower");
            b.HasComplexIndex(x => x.Id, x => (x.Nick ?? x.First) != "a", indexName: "ix_pair_filter");
        });
    }

    // What 5.6 stored for the three declarations 5.7.0 writes differently, by what 5.7.0 stores.
    private static readonly (string Is, string Was)[] StoredTexts =
    [
        ("coalesce({Nick}, {First}, {Last})", "coalesce({Nick}, coalesce({First}, {Last}))"),
        ("lower({Last})", "lower(coalesce({Last}, 'x'))"),
        ("(coalesce({Nick}, {First}, {Other}) <> 'a' OR ({Nick} IS NULL AND {First} IS NULL AND {Other} IS NULL))",
         "(coalesce({Nick}, coalesce({First}, {Other})) <> 'a' OR ({Nick} IS NULL AND ({First} IS NULL AND {Other} IS NULL)))"),
    ];

    // The snapshot is C# holding JSON: the serializer escapes < > and ' and the C# literal doubles
    // each backslash.
    private static string Stored(string text)
        => text.Replace("<", @"\\u003C").Replace(">", @"\\u003E").Replace("'", @"\\u0027");

    private static UpgradeContext Upgrade()
        => new(new DbContextOptionsBuilder<UpgradeContext>().UseNpgsql(MigrationHarness.NpgsqlConnection).Options);

    // A typed lambda is translated where it is declared, and the snapshot holds the template. So a
    // snapshot scaffolded by 5.6 holds the old text, and differs from what 5.7.0 declares without a
    // step of ComplexIndexAnnotations.RenderingVersion, as Substring and Trim did in 5.5.0.
    private static IRelationalModel SnapshotFrom56()
    {
        using var context = Upgrade();

        return SnapshotHarness.StoredModel(context, snapshot =>
        {
            foreach (var (now, was) in StoredTexts.Select(t => (Stored(t.Is), Stored(t.Was))))
            {
                var count = snapshot.Split(now).Length - 1;
                Assert.AreEqual(1, count, $"The snapshot holds '{now}' {count} times, not once:\n{snapshot}");
                snapshot = snapshot.Replace(now, was);
            }

            return snapshot;
        });
    }

    [TestMethod(DisplayName = "The first migrations add after the upgrade drops and re-creates each index whose ?? is written differently")]
    public void The_upgrade_recreates_each_affected_index()
    {
        using var context = Upgrade();
        var target = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        var operations = MigrationHarness.NpgsqlDiff(SnapshotFrom56(), target);

        string[] affected = ["ix_chain", "ix_chain_filter", "ix_never_null"];
        CollectionAssert.AreEquivalent(affected, operations.OfType<DropIndexOperation>().Select(o => o.Name).ToList());
        CollectionAssert.AreEquivalent(affected, operations.OfType<CreateIndexOperation>().Select(o => o.Name).ToList());
        Assert.HasCount(6, operations, "Only the three indexes move: " + string.Join(", ", operations.Select(o => o.GetType().Name)));

        // The pair, the index without ?? and the filter over a pair are stored as they were.
        var sql = MigrationHarness.NpgsqlSql(operations);
        StringAssert.Contains(sql, "CREATE INDEX ix_chain ON people ((coalesce(\"Nick\", \"First\", \"Last\")));");
        StringAssert.Contains(sql, "CREATE INDEX ix_never_null ON people ((lower(\"Last\")));");
        StringAssert.Contains(sql, "WHERE (coalesce(\"Nick\", \"First\", \"Other\") <> 'a' OR (\"Nick\" IS NULL AND \"First\" IS NULL AND \"Other\" IS NULL));");
    }

    [TestMethod(DisplayName = "A snapshot scaffolded by this version writes no migration")]
    public void The_current_snapshot_does_not_move()
    {
        using var context = Upgrade();
        var target = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        Assert.IsEmpty(MigrationHarness.NpgsqlDiff(SnapshotHarness.StoredModel(context), target));
        Assert.IsEmpty(MigrationHarness.NpgsqlDiff(target, SnapshotHarness.StoredModel(context)));
    }

    [TestMethod(DisplayName = "Down of that migration restores the indexes as 5.6 built them")]
    public void Down_restores_the_old_indexes()
    {
        using var context = Upgrade();
        var target = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        var sql = MigrationHarness.NpgsqlSql(MigrationHarness.NpgsqlDiff(target, SnapshotFrom56()));

        StringAssert.Contains(sql, "CREATE INDEX ix_chain ON people ((coalesce(\"Nick\", coalesce(\"First\", \"Last\"))));");
        StringAssert.Contains(sql, "CREATE INDEX ix_never_null ON people ((lower(coalesce(\"Last\", 'x'))));");
    }
}
