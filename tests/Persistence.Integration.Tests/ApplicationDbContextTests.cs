using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Persistence.Tests;

public class ApplicationDbContextTests
{
    // Fails when the model changed without a migration, and kills the mutants of the model configuration.
    // EF Core caches the model once per process, which would hide the mutants of OnModelCreating that were not
    // active when it was first built: this context builds its model again on every use (no database needed).
    [Fact]
    public void HasPendingModelChanges_Should_BeFalse_WhenEveryModelChangeHasItsMigration()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost", npgsqlOptions => npgsqlOptions.MigrationsAssembly("Persistence"))
            .ReplaceService<IModelCacheKeyFactory, UncachedModelCacheKeyFactory>()
            .Options;
        using var context = new ApplicationDbContext(options);

        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812", Justification = "Instantiated by EF Core through ReplaceService.")]
    private sealed class UncachedModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new();
    }
}
