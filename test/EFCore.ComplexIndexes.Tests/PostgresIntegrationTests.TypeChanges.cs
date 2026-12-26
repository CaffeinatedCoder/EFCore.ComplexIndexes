using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace EFCore.ComplexIndexes.Tests;

public partial class PostgresIntegrationTests
{
    // ── A changed column type keeps the condition the model declares (#221) ──

    // PostgreSQL changes the type in place and rebuilds what is on the column from its stored
    // definition, parsed again: under a filter or an expression a cast of the old type goes where
    // the new one does not fit, and "Status" = 'Active' over citext stays a comparison of text. The
    // migrated database is compared with one created from the target model, object by object.

    private class RetypedAccount
    {
        public int    Id     { get; set; }
        public string Handle { get; set; } = "";
        public string Status { get; set; } = "";
        public string Tag    { get; set; } = "";
        public string Code   { get; set; } = "";
    }

    private abstract class RetypedContext(DbContextOptions options, string prefix, string column, string type, string codeType) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasPostgresExtension("citext");
            modelBuilder.Entity<RetypedAccount>(b =>
            {
                b.ToTable($"{prefix}_accounts");
                b.Property(x => x.Status).HasColumnName(column).HasColumnType(type);
                b.Property(x => x.Tag).HasColumnType(type);
                b.Property(x => x.Code).HasColumnType(codeType);

                b.HasComplexIndex(x => x.Handle, x => x.Status == "Active", isUnique: true, indexName: $"{prefix}_ux_typed");
                b.HasComplexIndex(x => x.Handle, isUnique: true, filter: $"\"{column}\" = 'Active'", indexName: $"{prefix}_ux_hand");
                b.HasExpressionIndex($"replace(\"{column}\", 'ACTIVE', 'on')", indexName: $"{prefix}_ix_expression");
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Handle).HasFilter(x => x.Status == "Active").HasName($"{prefix}_ex_active"));

                // Plain columns, which this package leaves to PostgreSQL: a key of an index and an
                // element of an exclusion constraint, each on a column whose type changes too.
                b.HasComplexIndex(x => x.Tag, isUnique: true, indexName: $"{prefix}_ux_tag");
                b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Code).HasName($"{prefix}_ex_code"));
            });
        }
    }

    private class RetypedBeforeContext(DbContextOptions<RetypedBeforeContext> options)
        : RetypedContext(options, "tc", "status", "text", "character varying(20)");

    private class RetypedAfterContext(DbContextOptions<RetypedAfterContext> options)
        : RetypedContext(options, "tc", "status", "citext", "text");

    private class RetypedRenamedBeforeContext(DbContextOptions<RetypedRenamedBeforeContext> options)
        : RetypedContext(options, "tcr", "status", "text", "character varying(20)");

    private class RetypedRenamedAfterContext(DbContextOptions<RetypedRenamedAfterContext> options)
        : RetypedContext(options, "tcr", "state", "citext", "text");

    [TestMethod(DisplayName = "A column going from text to citext under a filter leaves the database a new one would be, Up and Down (#221)")]
    public void Changed_type_under_a_filter_matches_a_new_database()
        => AssertTypeChangeMatchesANewDatabase<RetypedBeforeContext, RetypedAfterContext>("tc", "status", "status");

    [TestMethod(DisplayName = "The same with the column renamed in that migration (#221)")]
    public void Changed_type_and_name_under_a_filter_match_a_new_database()
        => AssertTypeChangeMatchesANewDatabase<RetypedRenamedBeforeContext, RetypedRenamedAfterContext>("tcr", "status", "state");

    private static void AssertTypeChangeMatchesANewDatabase<TBefore, TAfter>(string prefix, string columnBefore, string columnAfter)
        where TBefore : DbContext
        where TAfter : DbContext
    {
        var table  = $"{prefix}_accounts";
        var before = BuildRelationalModel<TBefore>();
        var after  = BuildRelationalModel<TAfter>();

        Apply(GetDifferences(null, before));
        Sql($"INSERT INTO {table} (\"Id\", \"Handle\", {columnBefore}, \"Tag\", \"Code\") VALUES (1, 'ada', 'Active', 't1', 'c1')");

        // Up.
        var up = GetDifferences(before, after);
        Assert.IsFalse(up.Any(o => Names(o, $"{prefix}_ux_tag") || Names(o, $"{prefix}_ex_code")),
                       "A plain key and a plain element are left to PostgreSQL.");
        ApplyInTransaction(up, after.Model);

        var created = NewDatabase($"ig_{prefix}_created_after", GetDifferences(null, after), after.Model);
        var catalog = Catalog(ConnectionString, table);

        Assert.AreEqual(Catalog(created, table), catalog);
        StringAssert.Contains(catalog, "= 'Active'::citext");
        Assert.IsFalse(catalog.Contains("::text"), $"A cast of the old type is left in:\n{catalog}");

        // Each of the three refuses 'active' beside 'Active' by itself: the other two are dropped
        // in a transaction that is rolled back.
        string[] indexes = [$"{prefix}_ux_typed", $"{prefix}_ux_hand"];
        var      exclude = $"{prefix}_ex_active";
        foreach (var alone in indexes.Append(exclude))
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();

            foreach (var index in indexes.Where(i => i != alone))
                Execute($"DROP INDEX {index}");
            if (alone != exclude)
                Execute($"ALTER TABLE {table} DROP CONSTRAINT {exclude}");

            var refused = Assert.ThrowsExactly<PostgresException>(
                () => Execute($"INSERT INTO {table} (\"Id\", \"Handle\", {columnAfter}, \"Tag\", \"Code\") VALUES (2, 'ada', 'active', 't2', 'c2')"));
            Assert.AreEqual(alone, refused.ConstraintName);
            Assert.AreEqual(alone == exclude ? PostgresErrorCodes.ExclusionViolation : PostgresErrorCodes.UniqueViolation, refused.SqlState);

            void Execute(string sql)
            {
                using var cmd = new NpgsqlCommand(sql, connection, transaction);
                cmd.ExecuteNonQuery();
            }
        }

        // The plain key compares as citext does, with no help from the migration.
        var tag = AssertRejected($"INSERT INTO {table} (\"Id\", \"Handle\", {columnAfter}, \"Tag\", \"Code\") VALUES (3, 'bob', 'Idle', 'T1', 'c3')");
        Assert.AreEqual($"{prefix}_ux_tag", tag.ConstraintName);

        // Down.
        ApplyInTransaction(GetDifferences(after, before), before.Model);

        created = NewDatabase($"ig_{prefix}_created_before", GetDifferences(null, before), before.Model);
        Assert.AreEqual(Catalog(created, table), Catalog(ConnectionString, table));

        // The condition is one of text again: 'active' is another status than 'Active'.
        Sql($"INSERT INTO {table} (\"Id\", \"Handle\", {columnBefore}, \"Tag\", \"Code\") VALUES (2, 'ada', 'active', 't2', 'c2')");
        AssertRejected($"INSERT INTO {table} (\"Id\", \"Handle\", {columnBefore}, \"Tag\", \"Code\") VALUES (4, 'ada', 'Active', 't4', 'c4')");

        static bool Names(MigrationOperation operation, string name) => operation switch
        {
            CreateIndexOperation create => create.Name == name,
            DropIndexOperation drop     => drop.Name == name,
            RenameIndexOperation rename => rename.Name == name,
            SqlOperation sql            => sql.Sql.Contains(name),
            _                           => false
        };
    }

    // A database of its own, created from the model in one migration.
    private static string NewDatabase(string name, IReadOnlyList<MigrationOperation> operations, IModel model)
    {
        var connectionString = FreshDatabase(name);

        using var context  = new MigrationHarness.EmptyContext(new DbContextOptionsBuilder().UseNpgsql(connectionString).UseNpgsqlComplexIndexes().Options);
        var       commands = context.GetService<IMigrationsSqlGenerator>().Generate(operations, model);

        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        foreach (var command in commands)
        {
            using var cmd = new NpgsqlCommand(command.CommandText, connection);
            cmd.ExecuteNonQuery();
        }

        return connectionString;
    }

    // Every column, index and constraint of the table as the catalog has it, one per line. Without
    // the NOT NULL constraints PostgreSQL 18 keeps there: one is named after its column and keeps
    // that name when the column is renamed, in EF Core's migration as in any other.
    private static string Catalog(string connectionString, string table)
    {
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var cmd = new NpgsqlCommand(
            """
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
                SELECT 'column ' || attname || ': ' || format_type(atttypid, atttypmod) AS line
                  FROM pg_attribute WHERE attrelid = @table::regclass AND attnum > 0 AND NOT attisdropped
                UNION ALL
                SELECT 'index ' || c.relname || ': ' || pg_get_indexdef(c.oid)
                  FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE i.indrelid = @table::regclass
                UNION ALL
                SELECT 'constraint ' || conname || ': ' || pg_get_constraintdef(oid)
                  FROM pg_constraint WHERE conrelid = @table::regclass AND contype <> 'n'
            ) AS lines
            """, connection);
        cmd.Parameters.AddWithValue("table", table);
        return (string)cmd.ExecuteScalar()!;
    }
}
