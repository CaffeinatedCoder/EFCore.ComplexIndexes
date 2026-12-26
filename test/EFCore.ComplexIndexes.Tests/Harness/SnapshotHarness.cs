using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Sqlite.Design.Internal;
using Microsoft.EntityFrameworkCore.SqlServer.Design.Internal;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Design.Internal;

namespace EFCore.ComplexIndexes.Tests;

#pragma warning disable EF1001

/// <summary>
/// Builds the model a project has <em>stored</em>: the snapshot C# the design-time code generator
/// writes for a context's model, compiled with Roslyn and rebuilt through <see cref="ModelSnapshot"/>,
/// as <c>dotnet ef migrations add</c> reads it.
/// </summary>
/// <remarks>
/// A second in-memory context is no stand-in for a snapshot: a stored model has neither CLR types
/// nor value converters, and EF Core hands it to the differ on both sides, as the source of Up and
/// as the target of Down.
/// </remarks>
internal static class SnapshotHarness
{
    /// <summary>The stored form of <paramref name="context"/>'s model, for the provider the context uses.</summary>
    /// <param name="context">The context whose design-time model is scaffolded into a snapshot.</param>
    /// <param name="editSnapshot">Edits the generated C# before it is compiled, to imitate an older snapshot.</param>
    public static IRelationalModel StoredModel(DbContext context, Func<string, string>? editSnapshot = null)
    {
        var designServices = new ServiceCollection();
        designServices.AddEntityFrameworkDesignTimeServices();
        ProviderDesignTimeServices(context).ConfigureDesignTimeServices(designServices);
        designServices.AddDbContextDesignTimeServices(context);

        using var designProvider = designServices.BuildServiceProvider();

        var code = designProvider.GetRequiredService<IMigrationsCodeGenerator>().GenerateSnapshot(
            modelSnapshotNamespace: "EFCore.ComplexIndexes.Tests.Generated",
            contextType: context.GetType(),
            modelSnapshotName: "RoundTripSnapshot",
            model: context.GetService<IDesignTimeModel>().Model);

        var snapshot = CompileSnapshot(editSnapshot?.Invoke(code) ?? code);

        var model = designProvider.GetRequiredService<IModelRuntimeInitializer>()
                                  .Initialize(snapshot.Model, designTime: true, validationLogger: null);

        return model.GetRelationalModel();
    }

    private static IDesignTimeServices ProviderDesignTimeServices(DbContext context) => context.Database.ProviderName switch
    {
        "Npgsql.EntityFrameworkCore.PostgreSQL"   => new NpgsqlDesignTimeServices(),
        "Microsoft.EntityFrameworkCore.SqlServer" => new SqlServerDesignTimeServices(),
        "Microsoft.EntityFrameworkCore.Sqlite"    => new SqliteDesignTimeServices(),
        var other                                 => throw new NotSupportedException($"No design-time services known for '{other}'."),
    };

    private static ModelSnapshot CompileSnapshot(string code)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                        .Split(Path.PathSeparator)
                        .Concat(AppDomain.CurrentDomain.GetAssemblies()
                                         .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                                         .Select(a => a.Location))
                        .Distinct()
                        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
                        .ToList();

        var compilation = CSharpCompilation.Create(
            "SnapshotRoundTrip.Generated",
            [CSharpSyntaxTree.ParseText(code)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);

        if (!result.Success)
        {
            var errors = string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            Assert.Fail($"Generated snapshot failed to compile:\n{errors}\n--- generated code ---\n{code}");
        }

        var assembly     = Assembly.Load(stream.ToArray());
        var snapshotType = assembly.GetTypes().Single(t => typeof(ModelSnapshot).IsAssignableFrom(t));

        return (ModelSnapshot)Activator.CreateInstance(snapshotType)!;
    }
}

#pragma warning restore EF1001
