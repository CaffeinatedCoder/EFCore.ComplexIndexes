using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// PostgreSQL changes a column's type in place and rebuilds every index and constraint on the
/// column from the definition it has stored. Where a filter or an expression reads the column, that
/// definition is parsed again with the new type, and a cast of the old one goes where the two no
/// longer fit: <c>"Status" = 'Active'</c> over a column going from <c>text</c> to <c>citext</c>
/// stays a comparison of <c>text</c>. Until #221 the declarations were unchanged, so the differs
/// emitted nothing, the migration applied, and the database enforced another condition than one
/// created from the same model. What reads the column that way is now dropped before the base
/// operations and created again after them.
/// </summary>
[TestClass]
public class TypeChangeUnderFilterTests
{
    private class Account
    {
        public int    Id     { get; set; }
        public string Handle { get; set; } = "";
        public string Status { get; set; } = "";
        public string Tag    { get; set; } = "";
    }

    private abstract class AccountContext(DbContextOptions options) : DbContext(options)
    {
        protected virtual string  Column    => "Status";
        protected virtual string  Type      => "text";
        protected virtual string? Collation => null;
        protected virtual string? Default   => null;
        protected virtual bool    Required  => true;
        protected virtual string  Renamed   => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>(b =>
            {
                b.ToTable("accounts");

                var status = b.Property(x => x.Status).HasColumnName(Column).HasColumnType(Type).IsRequired(Required);
                if (Collation is { } collation)
                    status.UseCollation(collation);
                if (Default is { } value)
                    status.HasDefaultValue(value);

                // What reads the column in a filter or an expression.
                b.HasComplexIndex(x => x.Handle, x => x.Status == "Active", isUnique: true, indexName: "ux_typed" + Renamed);
                b.HasComplexIndex(x => x.Handle, isUnique: true, filter: $"\"{Column}\" = 'Active'", indexName: "ux_hand");
                b.HasExpressionIndex($"replace(\"{Column}\", ' ', '')", indexName: "ix_expression");
                b.HasExpressionIndex(x => x.Status.ToLower(), indexName: "ix_typed_expression");
                b.HasComplexIndex(x => x.Tag, ix => ix.HasName("ix_concurrent").HasFilter($"\"{Column}\" <> ''").IsCreatedConcurrently());
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Handle).HasFilter(x => x.Status == "Active").HasName("ex_typed" + Renamed));
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Tag).WithExpression($"lower(\"{Column}\")", "=").HasName("ex_expression"));

                // What has it as a plain column, or does not read it.
                b.HasComplexIndex(x => x.Status, indexName: "ix_key");
                b.HasComplexIndex(x => x.Tag, ix => ix.HasName("ix_included").IncludeProperties(Column));
                b.HasComplexIndex(x => x.Handle, x => x.Tag == "x", indexName: "ix_other");
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Status).HasName("ex_key"));
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Handle).HasFilter(x => x.Tag == "x").HasName("ex_other"));
            });
    }

    private class Before(DbContextOptions<Before> options) : AccountContext(options);

    private class Citext(DbContextOptions<Citext> options) : AccountContext(options)
    {
        protected override string Type => "citext";
    }

    private class RenamedColumnCitext(DbContextOptions<RenamedColumnCitext> options) : AccountContext(options)
    {
        protected override string Column => "State";
        protected override string Type   => "citext";
    }

    private class RenamedObjectsCitext(DbContextOptions<RenamedObjectsCitext> options) : AccountContext(options)
    {
        protected override string Type    => "citext";
        protected override string Renamed => "_2";
    }

    private class Collated(DbContextOptions<Collated> options) : AccountContext(options)
    {
        protected override string Collation => "C";
    }

    private class Defaulted(DbContextOptions<Defaulted> options) : AccountContext(options)
    {
        protected override string Default => "Active";
    }

    private class Optional(DbContextOptions<Optional> options) : AccountContext(options)
    {
        protected override bool Required => false;
    }

    private class Varchar20(DbContextOptions<Varchar20> options) : AccountContext(options)
    {
        protected override string Type => "character varying(20)";
    }

    private class Varchar50(DbContextOptions<Varchar50> options) : AccountContext(options)
    {
        protected override string Type => "character varying(50)";
    }

    private static readonly string[] Readers =
        ["ux_typed", "ux_hand", "ix_expression", "ix_typed_expression", "ix_concurrent", "ex_typed", "ex_expression"];

    private static List<MigrationOperation> Diff<TSource, TTarget>() where TSource : DbContext where TTarget : DbContext
        => MigrationHarness.NpgsqlDiff(MigrationHarness.NpgsqlModel<TSource>(), MigrationHarness.NpgsqlModel<TTarget>()).ToList();

    // The names this package's operations drop before the given position and create after it.
    private static string[] Dropped(List<MigrationOperation> operations, int before)
        => [.. operations.Take(before).Select(o => o switch
           {
               DropIndexOperation drop => drop.Name,
               // An ADD is preceded by a DROP … IF EXISTS in its own statement, which is no drop here.
               SqlOperation sql when sql.Sql.Contains("DROP CONSTRAINT IF EXISTS") && !sql.Sql.Contains("ADD CONSTRAINT") => sql.Sql.Split('"')[^2],
               _                       => null
           }).OfType<string>()];

    private static string[] Created(List<MigrationOperation> operations, int after)
        => [.. operations.Skip(after + 1).Select(o => o switch
           {
               CreateIndexOperation create => create.Name,
               SqlOperation sql when sql.Sql.Contains("ADD CONSTRAINT") => sql.Sql.Split("ADD CONSTRAINT ")[1].Split('"')[1],
               _                           => null
           }).OfType<string>()];

    private static int AlterOf(List<MigrationOperation> operations, string column)
    {
        var alter = operations.FindIndex(o => o is AlterColumnOperation { Table: "accounts" } a && a.Name == column);
        Assert.IsTrue(alter >= 0, "The base operations alter the column.");
        return alter;
    }

    // Everything of this package's in the migration, wherever it stands.
    private static void AssertNothingOfOurs(List<MigrationOperation> operations)
    {
        CollectionAssert.AreEqual(Array.Empty<string>(), Dropped(operations, operations.Count));
        CollectionAssert.AreEqual(Array.Empty<string>(), Created(operations, -1));
        Assert.IsFalse(operations.Any(o => o is RenameIndexOperation || o is SqlOperation { Sql: var sql } && sql.Contains("RENAME CONSTRAINT")));
    }

    private static void AssertRebuiltAround(List<MigrationOperation> operations, int firstBase, int alter, params string[] names)
    {
        CollectionAssert.AreEquivalent(names, Dropped(operations, firstBase), "Dropped before the base operations.");
        CollectionAssert.AreEquivalent(names, Created(operations, alter), "Created after ALTER COLUMN.");

        // And nothing else of this package's anywhere: not a plain key, an included column, or an
        // index and a constraint over other columns.
        CollectionAssert.AreEquivalent(names, Dropped(operations, operations.Count));
        CollectionAssert.AreEquivalent(names, Created(operations, -1));
    }

    [TestMethod]
    public void A_changed_type_rebuilds_what_reads_the_column_in_a_filter_or_an_expression()
    {
        var operations = Diff<Before, Citext>();
        var alter      = AlterOf(operations, "Status");

        AssertRebuiltAround(operations, alter, alter, Readers);
    }

    [TestMethod]
    public void The_way_back_rebuilds_them_as_well()
    {
        var operations = Diff<Citext, Before>();
        var alter      = AlterOf(operations, "Status");

        AssertRebuiltAround(operations, alter, alter, Readers);
    }

    [TestMethod]
    public void A_column_renamed_in_the_same_migration_is_rebuilt_around_both()
    {
        var operations = Diff<Before, RenamedColumnCitext>();
        var rename     = operations.FindIndex(o => o is RenameColumnOperation { Name: "Status", NewName: "State" });
        var alter      = AlterOf(operations, "State");

        Assert.IsTrue(rename >= 0 && rename < alter, "EF Core renames the column, then alters it.");
        AssertRebuiltAround(operations, rename, alter, Readers);

        // Created under the column's new name.
        var typed = operations.OfType<CreateIndexOperation>().Single(o => o.Name == "ux_typed");
        Assert.AreEqual("\"State\" = 'Active'", typed.Filter);
    }

    [TestMethod]
    public void A_changed_collation_rebuilds_them_as_a_changed_type_does()
    {
        // Npgsql writes both as ALTER COLUMN … TYPE, with COLLATE for this one.
        var operations = Diff<Before, Collated>();
        var alter      = AlterOf(operations, "Status");

        AssertRebuiltAround(operations, alter, alter, Readers);
    }

    [TestMethod]
    public void A_changed_length_is_a_changed_type()
    {
        var operations = Diff<Varchar20, Varchar50>();
        var alter      = AlterOf(operations, "Status");

        AssertRebuiltAround(operations, alter, alter, Readers);
    }

    [TestMethod]
    public void A_changed_default_alone_rebuilds_nothing()
    {
        var operations = Diff<Before, Defaulted>();

        AlterOf(operations, "Status");
        AssertNothingOfOurs(operations);
    }

    [TestMethod]
    public void A_changed_nullability_alone_rebuilds_nothing()
    {
        var operations = Diff<Before, Optional>();

        AlterOf(operations, "Status");
        AssertNothingOfOurs(operations);
    }

    [TestMethod]
    public void An_index_built_concurrently_is_created_again_as_declared()
    {
        var operations = Diff<Before, Citext>();
        var created    = operations.OfType<CreateIndexOperation>().SingleOrDefault(o => o.Name == "ix_concurrent");

        // CONCURRENTLY, and so outside the migration's transaction and after it: between the drop
        // and the end of the build the index is not there, as for any other change to it.
        Assert.IsNotNull(created, "The index is created again after ALTER COLUMN.");
        Assert.AreEqual(true, created["Npgsql:CreatedConcurrently"]);
    }

    [TestMethod]
    public void An_index_and_a_constraint_renamed_in_the_same_migration_are_dropped_and_created()
    {
        // A rename runs after the base operations, and so after PostgreSQL has rebuilt the object
        // from its stored definition.
        var operations = Diff<Before, RenamedObjectsCitext>();
        var alter      = AlterOf(operations, "Status");

        CollectionAssert.IsSubsetOf(new[] { "ux_typed", "ex_typed" }, Dropped(operations, alter));
        CollectionAssert.IsSubsetOf(new[] { "ux_typed_2", "ex_typed_2" }, Created(operations, alter));
        Assert.IsFalse(operations.Any(o => o is RenameIndexOperation || o is SqlOperation { Sql: var sql } && sql.Contains("RENAME CONSTRAINT")));
    }

    // ── SQL written by hand that names the column without quotes ──

    private class Member
    {
        public int    Id     { get; set; }
        public string Handle { get; set; } = "";
        public string Status { get; set; } = "";
    }

    private abstract class MemberContext(DbContextOptions options, string type) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Member>(b =>
            {
                b.ToTable("accounts");
                b.Property(x => x.Status).HasColumnName("status").HasColumnType(type);

                // PostgreSQL folds an unquoted identifier to lower case: both read the column "status".
                b.HasComplexIndex(x => x.Handle, isUnique: true, filter: "Status = 'Active'", indexName: "ux_unquoted");
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Handle).WithExpression("LOWER(STATUS)", "=").HasName("ex_unquoted"));
            });
    }

    private class MemberText(DbContextOptions<MemberText> options) : MemberContext(options, "text");

    private class MemberCitext(DbContextOptions<MemberCitext> options) : MemberContext(options, "citext");

    [TestMethod]
    public void Sql_that_names_the_column_without_quotes_in_another_case_reads_it_too()
    {
        var operations = Diff<MemberText, MemberCitext>();
        var alter      = AlterOf(operations, "status");

        AssertRebuiltAround(operations, alter, alter, "ux_unquoted", "ex_unquoted");
    }
}
