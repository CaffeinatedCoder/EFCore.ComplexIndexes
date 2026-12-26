using System.Linq.Expressions;
using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// The translator leaves out the conversions the compiler adds: to a nullable, to <c>object</c>, to
/// a wider number for a comparison. Until 5.7.0 it left out every conversion, a cast you wrote
/// included, so <c>(int)x.Amount == 2</c> was stored as <c>"Amount" = 2</c>: true of 2.4 in C# and
/// false of it in the database, and the row was outside the index without an error (#217). A cast
/// that can change a number is refused where the lambda is written.
/// </summary>
[TestClass]
public class NpgsqlTypedConversionTests
{
    private sealed class Item
    {
        public int      Id     { get; set; }
        public string   Name   { get; set; } = "";
        public decimal  Amount { get; set; }
        public decimal? Paid   { get; set; }
        public double   Rate   { get; set; }
        public float    Ratio  { get; set; }
        public long     Big    { get; set; }
        public int      Count  { get; set; }
        public int?     Stock  { get; set; }
        public short    Small  { get; set; }
        public char     Grade  { get; set; }
    }

    private static string Filter(Expression<Func<Item, bool>> predicate) => NpgsqlLinqIndexTranslator.TranslatePredicate(predicate);

    private static string Expression<TResult>(Expression<Func<Item, TResult>> expression) => NpgsqlLinqIndexTranslator.Translate(expression);

    private static void AssertRefused(Func<string> translate, string from, string to)
    {
        var message = Assert.ThrowsExactly<NotSupportedException>(() => translate()).Message;

        StringAssert.Contains(message, $"converts {from} to {to}");
        StringAssert.Contains(message, "can change the value");
        StringAssert.Contains(message, "raw SQL");
    }

    [TestMethod(DisplayName = "A cast that can change a number is refused in a typed filter")]
    public void A_narrowing_cast_is_refused_in_a_filter()
    {
        AssertRefused(() => Filter(x => (int)x.Amount == 2), "Decimal", "Int32");
        AssertRefused(() => Filter(x => (long)x.Ratio > 1), "Single", "Int64");
        AssertRefused(() => Filter(x => (int)x.Big == 1), "Int64", "Int32");
        AssertRefused(() => Filter(x => (float)x.Rate == 1f), "Double", "Single");
        AssertRefused(() => Filter(x => (decimal)x.Rate == 1m), "Double", "Decimal");
        AssertRefused(() => Filter(x => (double)x.Amount == 1d), "Decimal", "Double");
        AssertRefused(() => Filter(x => (short)x.Count == 1), "Int32", "Int16");
        AssertRefused(() => Filter(x => (uint)x.Count == 1u), "Int32", "UInt32");
        AssertRefused(() => Filter(x => (int?)x.Paid == 2), "Decimal", "Int32");
        AssertRefused(() => Filter(x => 2 == (int)x.Amount && x.Count > 0), "Decimal", "Int32");
    }

    [TestMethod(DisplayName = "A cast that can change a number is refused in a typed expression")]
    public void A_narrowing_cast_is_refused_in_an_expression()
    {
        AssertRefused(() => Expression(x => (int)x.Amount), "Decimal", "Int32");
        AssertRefused(() => Expression(x => x.Name + (int)x.Amount), "Decimal", "Int32");
        AssertRefused(() => Expression(x => x.Name + (int?)x.Paid), "Decimal", "Int32");
        AssertRefused(() => Expression(x => x.Name.Substring((int)x.Big)), "Int64", "Int32");
    }

    [TestMethod(DisplayName = "The conversions the compiler adds, and a widening, are still left out")]
    public void Compiler_conversions_and_widenings_are_left_out()
    {
        Assert.AreEqual("{Count} = 5", Filter(x => x.Count == 5L));
        Assert.AreEqual("{Ratio} = 0.5", Filter(x => x.Ratio == 0.5));
        Assert.AreEqual("{Small} = 5", Filter(x => x.Small == 5));
        Assert.AreEqual("{Count} > 2.5", Filter(x => x.Count > 2.5m));
        Assert.AreEqual("{Big} = {Count}", Filter(x => x.Big == x.Count));
        Assert.AreEqual("{Grade} = 'A'", Filter(x => x.Grade == 'A'));
        Assert.AreEqual("({Name} || {Count})", Expression(x => x.Name + x.Count));
        Assert.AreEqual("{Amount}", Expression(x => (decimal?)x.Amount));
        Assert.AreEqual("{Count}", Expression(x => (long)x.Count));
    }

    [TestMethod(DisplayName = "A cast of a captured value is applied before the value is written")]
    public void A_cast_of_a_captured_value_is_applied()
    {
        var threshold = 2.7;
        var limit     = 300L;

        Assert.AreEqual("{Count} = 2", Filter(x => x.Count == (int)threshold));
        Assert.AreEqual("{Count} < 300", Filter(x => x.Count < (int)limit));
        Assert.AreEqual("({Name} || 2)", Expression(x => x.Name + (int)threshold));
    }

    private sealed class DeclaredContext(DbContextOptions<DeclaredContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Item>(b =>
        {
            b.ToTable("items");
            b.HasComplexIndex(x => x.Id, x => (int)x.Amount == 2, indexName: "ix_cast");
        });
    }

    [TestMethod(DisplayName = "The declaration fails where it is written, not at migrations add")]
    public void The_declaration_fails_where_it_is_written()
    {
        var exception = Assert.ThrowsExactly<NotSupportedException>(() => MigrationHarness.NpgsqlModel<DeclaredContext>());
        StringAssert.Contains(exception.Message, "converts Decimal to Int32");
    }
}
