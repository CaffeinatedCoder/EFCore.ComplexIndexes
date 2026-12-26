using EFCore.ComplexIndexes.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NpgsqlTypes;

namespace EFCore.ComplexIndexes.Tests;

/// <summary>
/// A path may end one step past a property with a value converter, at the member the column
/// holds: <c>Email.Value</c> where the converter is <c>e =&gt; e.Value</c>. Until 5.7.0 any member
/// of the converter's provider type passed, so <c>Email.Domain</c>, a second string, resolved to
/// the column <c>Email</c> as well, and a unique index declared per domain was built per address,
/// without an error (#215). The member has to be the one the converter's expression reads.
/// </summary>
[TestClass]
public class ConvertedMemberTests
{
    private sealed class EmailAddress
    {
        public string Value  { get; set; } = "";
        public string Domain => Value[(Value.IndexOf('@') + 1)..];
    }

    private readonly record struct Score(int Value)
    {
        public int Half => Value / 2;
    }

    private sealed class Member
    {
        public int                   Id     { get; set; }
        public string                Name   { get; set; } = "";
        public EmailAddress          Email  { get; set; } = new();
        public Score                 Score  { get; set; }
        public NpgsqlRange<DateOnly> Period { get; set; }
    }

    private interface IDeclaration
    {
        void Declare(EntityTypeBuilder<Member> b);
    }

    private sealed class ModelContext<TDeclaration>(DbContextOptions options) : DbContext(options) where TDeclaration : IDeclaration, new()
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Member>(b =>
        {
            b.ToTable("members");
            if (Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
                b.Ignore(x => x.Period);
            if (typeof(TDeclaration) != typeof(ComputingConverter) && typeof(TDeclaration) != typeof(ComputingConverterOnTheProperty))
                b.Property(x => x.Email).HasConversion(new ValueConverter<EmailAddress, string>(e => e.Value, s => new EmailAddress { Value = s }));

            // Typed int?, so the expression is e.Value under the conversion the compiler adds.
            b.Property(x => x.Score).HasConversion(new ValueConverter<Score, int?>(s => s.Value, v => new Score(v ?? 0)));
            new TDeclaration().Declare(b);
        });
    }

    private sealed class Key : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexIndex(x => x.Email.Domain, isUnique: true, indexName: "ux_domain"); }
    private sealed class Composite : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexCompositeIndex(x => new { x.Name, x.Email.Domain }, indexName: "ix_composite"); }
    private sealed class TypedExpression : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasExpressionIndex(x => x.Email.Domain.ToLower(), indexName: "ix_lower"); }
    private sealed class TypedFilter : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexIndex(x => x.Name, x => x.Email.Domain == "example.org", indexName: "ix_filtered"); }
    private sealed class Placeholder : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexIndex(x => x.Name, filter: "{Email.Domain} <> ''", indexName: "ix_placeholder"); }
    private sealed class Included : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexIndex(x => x.Name, ix => NpgsqlComplexIndexBuilderExtensions.IncludeProperties(ix.HasName("ix_included"), "Email.Domain")); }
    private sealed class ExclusionElement : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasExclusionConstraint(ex => ex.WithEquality(x => x.Email.Domain).WithOverlaps(x => x.Period).HasName("ex_domain")); }
    private sealed class OtherMemberOfAStruct : IDeclaration { public void Declare(EntityTypeBuilder<Member> b) => b.HasComplexIndex(x => x.Score.Half, indexName: "ix_half"); }

    private sealed class StoredMembers : IDeclaration
    {
        public void Declare(EntityTypeBuilder<Member> b)
        {
            b.HasComplexIndex(x => x.Email.Value, isUnique: true, indexName: "ux_email");
            b.HasComplexIndex(x => x.Score.Value, indexName: "ix_score");
            b.HasExpressionIndex(x => x.Email.Value.ToLower(), filter: "{Email.Value} <> ''", indexName: "ix_lower");
        }
    }

    // A converter that computes what it stores names no member, so none is the column.
    private sealed class ComputingConverter : IDeclaration
    {
        public void Declare(EntityTypeBuilder<Member> b)
        {
            b.Property(x => x.Email).HasConversion(new ValueConverter<EmailAddress, string>(e => e.Value.ToLowerInvariant(), s => new EmailAddress { Value = s }));
            b.HasComplexIndex(x => x.Email.Value, isUnique: true, indexName: "ux_email");
        }
    }

    // The way out the refusal names: the property itself is the column, whatever the converter does.
    private sealed class ComputingConverterOnTheProperty : IDeclaration
    {
        public void Declare(EntityTypeBuilder<Member> b)
        {
            b.Property(x => x.Email).HasConversion(new ValueConverter<EmailAddress, string>(e => e.Value.ToLowerInvariant(), s => new EmailAddress { Value = s }));
            b.HasComplexIndex(x => x.Email, isUnique: true, indexName: "ux_email");
        }
    }

    private static IRelationalModel Npgsql<T>() where T : IDeclaration, new() => MigrationHarness.NpgsqlModel<ModelContext<T>>();

    private static string Refusal(Func<IReadOnlyList<MigrationOperation>> diff)
        => Assert.ThrowsExactly<InvalidOperationException>(() => diff()).Message;

    private static void AssertNamesTheStoredMember(string message)
    {
        StringAssert.Contains(message, "'Email.Domain'");
        StringAssert.Contains(message, "stores 'Value'");
        StringAssert.Contains(message, "'Email.Value'");
    }

    [TestMethod(DisplayName = "A key over a member the converter does not store is refused by every differ")]
    public void A_key_over_another_member_is_refused()
    {
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.CoreDiff(null, MigrationHarness.SqliteModel<ModelContext<Key>>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<Key>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.SqlServerDiff(null, MigrationHarness.SqlServerModel<ModelContext<Key>>())));
    }

    [TestMethod(DisplayName = "PostgreSQL: the member is refused wherever a path is read")]
    public void Another_member_is_refused_wherever_a_path_is_read()
    {
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<Composite>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<TypedExpression>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<TypedFilter>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<Placeholder>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<Included>())));
        AssertNamesTheStoredMember(Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<ExclusionElement>())));
    }

    [TestMethod(DisplayName = "Another member of a struct is refused, under the conversion the compiler adds")]
    public void Another_member_of_a_struct_is_refused()
    {
        var message = Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<OtherMemberOfAStruct>()));

        StringAssert.Contains(message, "'Score.Half'");
        StringAssert.Contains(message, "stores 'Value'");
    }

    [TestMethod(DisplayName = "The member the converter stores is the column, as a key, in an expression and in a filter")]
    public void The_stored_member_is_the_column()
    {
        var sql = MigrationHarness.NpgsqlSql(MigrationHarness.NpgsqlDiff(null, Npgsql<StoredMembers>()).OfType<CreateIndexOperation>());

        StringAssert.Contains(sql, """CREATE UNIQUE INDEX ux_email ON members ("Email");""");
        StringAssert.Contains(sql, """CREATE INDEX ix_score ON members ("Score");""");
        StringAssert.Contains(sql, """CREATE INDEX ix_lower ON members ((lower("Email"))) WHERE "Email" <> '';""");
    }

    [TestMethod(DisplayName = "A converter that computes what it stores names no member: the path is refused, naming the property")]
    public void A_converter_that_computes_names_no_member()
    {
        var message = Refusal(() => MigrationHarness.NpgsqlDiff(null, Npgsql<ComputingConverter>()));

        StringAssert.Contains(message, "'Email.Value'");
        StringAssert.Contains(message, "computes what it stores");
        StringAssert.Contains(message, "x => x.Email");

        // And the advice can be followed.
        var sql = MigrationHarness.NpgsqlSql(MigrationHarness.NpgsqlDiff(null, Npgsql<ComputingConverterOnTheProperty>()).OfType<CreateIndexOperation>());
        StringAssert.Contains(sql, """CREATE UNIQUE INDEX ux_email ON members ("Email");""");
    }
}
