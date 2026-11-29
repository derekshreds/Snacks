using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Snacks.Data;

namespace Snacks.Tests.Fixtures;

/// <summary>
///     Test fixture that hosts a fresh, private SQLite database per instance and exposes
///     it as a real <see cref="IDbContextFactory{TContext}"/> so the production
///     <see cref="MediaFileRepository"/> can be exercised against it without mocking.
///
///     Like production, every context opens its own connection to a WAL database file, so a
///     scheduler loop and the test may query at the same time (one shared
///     <see cref="SqliteConnection"/> is not safe across threads). The file lives in the temp
///     folder and is deleted on <see cref="Dispose"/>.
/// </summary>
internal sealed class InMemoryDb : IDisposable
{
    private readonly string _path;

    public IDbContextFactory<SnacksDbContext> Factory { get; }

    public InMemoryDb()
    {
        _path = Path.Combine(Path.GetTempPath(), $"snacks-test-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString();

        var opts = new DbContextOptionsBuilder<SnacksDbContext>()
            .UseSqlite(connectionString)
            .Options;

        Factory = new TestContextFactory(opts);
        using var ctx = Factory.CreateDbContext();
        ctx.Database.EnsureCreated();
        ctx.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    public MediaFileRepository CreateRepository() => new(Factory);

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class TestContextFactory : IDbContextFactory<SnacksDbContext>
    {
        private readonly DbContextOptions<SnacksDbContext> _opts;
        public TestContextFactory(DbContextOptions<SnacksDbContext> opts) { _opts = opts; }
        public SnacksDbContext CreateDbContext() => new(_opts);
    }
}
