using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Snacks.MediaServer.Data;

/// <summary>
///     EF Core design-time factory for <see cref="MediaServerDbContext"/>, used by
///     <c>dotnet ef migrations add … --context MediaServerDbContext --output-dir MediaServer/Data/Migrations</c>.
///     Creating migrations never opens the database; the scratch file name only matters for
///     commands that connect (<c>database update</c>).
/// </summary>
public sealed class MediaServerDesignTimeDbContextFactory : IDesignTimeDbContextFactory<MediaServerDbContext>
{
    /// <summary> Creates a context for migration tooling. </summary>
    /// <param name="args"> Command-line arguments (unused). </param>
    public MediaServerDbContext CreateDbContext(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var optionsBuilder = new DbContextOptionsBuilder<MediaServerDbContext>();
        optionsBuilder.UseSqlite("Data Source=mediaserver_design.db")
                      .AddInterceptors(new MediaServerConnectionInterceptor());
        return new MediaServerDbContext(optionsBuilder.Options);
    }
}
