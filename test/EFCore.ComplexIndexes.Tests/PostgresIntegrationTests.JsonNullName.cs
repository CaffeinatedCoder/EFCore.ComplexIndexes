using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EFCore.ComplexIndexes.Tests;

public partial class PostgresIntegrationTests
{
    // ── A JSON member named null (#219) ──

    // The differ refuses a path Npgsql writes as '{Addr,null}'. These hold what the refusal rests
    // on, on a server: PostgreSQL reads that literal as a path through NULL, Npgsql's own query
    // writes it, and the expression the message hands over does read the member.

    private class NullNameAddress
    {
        public string Zip { get; set; } = "";
    }

    private class NullNamePrefs
    {
        public NullNameAddress Addr { get; set; } = new();
    }

    private class NullNamePerson
    {
        public int           Id    { get; set; }
        public NullNamePrefs Prefs { get; set; } = new();
    }

    private class NullNameContext(DbContextOptions<NullNameContext> options) : DbContext(options)
    {
        public DbSet<NullNamePerson> People => Set<NullNamePerson>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<NullNamePerson>(b =>
            {
                b.ToTable("jn_people");
                b.ComplexProperty(x => x.Prefs, p =>
                {
                    p.ToJson("prefs");
                    p.ComplexProperty(x => x.Addr, a => a.Property(x => x.Zip).HasJsonPropertyName("null"));
                });

                // What the refusal's message hands over, and what the differ wrote until 5.7.0.
                b.HasExpressionIndex("\"prefs\" #>> ARRAY['Addr','null']::text[]", isUnique: true, indexName: "jn_ux_quoted");
                b.HasExpressionIndex("\"prefs\" #>> '{Addr,null}'", isUnique: true, indexName: "jn_ux_literal");
            });
    }

    [TestMethod(DisplayName = "PostgreSQL reads '{Addr,null}' as NULL, Npgsql's query writes it, and the ARRAY form reads the member (#219)")]
    public void A_json_member_named_null_is_read_by_the_quoted_path_only()
    {
        Migrate<NullNameContext>();

        using (var context = new NullNameContext(new DbContextOptionsBuilder<NullNameContext>().UseNpgsql(ConnectionString).Options))
        {
            context.People.Add(new NullNamePerson { Id = 1, Prefs = new() { Addr = new() { Zip = "10115" } } });
            context.SaveChanges();

            // The premise of the refusal. When this finds the row, Npgsql writes the path another
            // way (npgsql/efcore.pg#4169): render the member as its query now does, and take the
            // refusal out.
            Assert.AreEqual(0, context.People.Count(p => p.Prefs.Addr.Zip == "10115"),
                            "Npgsql's query reads the member now: the refusal of #219 has lost its reason.");
        }

        Assert.AreEqual("""{"Addr": {"null": "10115"}}""", Scalar("SELECT prefs::text FROM jn_people"));
        Assert.AreEqual(DBNull.Value, Scalar("SELECT prefs #>> '{Addr,null}' FROM jn_people"));
        Assert.AreEqual(DBNull.Value, Scalar("SELECT prefs #>> '{Addr,NULL}' FROM jn_people"));
        Assert.AreEqual("10115", Scalar("SELECT prefs #>> ARRAY['Addr','null']::text[] FROM jn_people"));

        // A second row with the same value: the index over the literal takes it, every key being
        // NULL, and the index over the quoted path refuses it.
        var refused = AssertRejected("""INSERT INTO jn_people ("Id", prefs) VALUES (2, '{"Addr": {"null": "10115"}}')""");
        Assert.AreEqual("jn_ux_quoted", refused.ConstraintName);

        Sql("DROP INDEX jn_ux_quoted");
        Sql("""INSERT INTO jn_people ("Id", prefs) VALUES (2, '{"Addr": {"null": "10115"}}')""");

        static object? Scalar(string sql)
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            using var cmd = new NpgsqlCommand(sql, connection);
            return cmd.ExecuteScalar();
        }
    }
}
