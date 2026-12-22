using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace LoggingWayMaster.Data;

// Migrations are provider specific, so each provider gets a derived context with its own migration set
// (Migrations/Sqlite, Migrations/Postgres). The app only ever depends on LoggingwayDbContext.
public abstract class LoggingwayDbContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Character> Characters => Set<Character>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Encounter> Encounters => Set<Encounter>();
    public DbSet<EncounterPlayerStat> EncounterPlayerStats => Set<EncounterPlayerStat>();
    public DbSet<AdminLogEntry> AdminLog => Set<AdminLogEntry>();
    public DbSet<AdventurePlate> AdventurePlates => Set<AdventurePlate>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSnakeCaseNamingConvention();

    // Everything is stored as UTC. SQLite hands DateTimes back as Unspecified and Npgsql refuses non-UTC ones
    protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.OwnsOne(u => u.Settings);
            e.Navigation(u => u.Settings).IsRequired();
        });

        b.Entity<Character>(e =>
        {
            e.HasIndex(c => c.XivAuthKey).IsUnique();
            e.HasOne(c => c.User).WithMany(u => u.Characters).HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<Session>(e =>
        {
            e.HasIndex(s => s.AccessTokenHash).IsUnique();
            e.HasIndex(s => s.RefreshTokenHash).IsUnique();
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Encounter>(e =>
        {
            e.HasIndex(en => new { en.UploadedBy, en.UploadedAt });
            e.HasIndex(en => new { en.UploadedBy, en.PayloadHash }).IsUnique();
            // Rankings
            e.HasIndex(en => en.CfcId);
            e.HasOne(en => en.Uploader).WithMany().HasForeignKey(en => en.UploadedBy).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EncounterPlayerStat>(e =>
        {
            e.HasOne(s => s.Encounter).WithMany(en => en.PlayerStats).HasForeignKey(s => s.EncounterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.Character).WithMany().HasForeignKey(s => s.CharacterId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<AdventurePlate>(e =>
        {
            e.HasIndex(p => p.CharacterId).IsUnique();
            e.HasOne(p => p.Character).WithMany().HasForeignKey(p => p.CharacterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AdminLogEntry>(e =>
        {
            e.ToTable("admin_log");
            e.HasIndex(l => l.At);
        });
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}

public sealed class SqliteDbContext(DbContextOptions<SqliteDbContext> options) : LoggingwayDbContext(options);

public sealed class PostgresDbContext(DbContextOptions<PostgresDbContext> options) : LoggingwayDbContext(options);

// Used by `dotnet ef` only, the connection strings here never reach a real database when generating migrations
public sealed class SqliteDesignTimeFactory : IDesignTimeDbContextFactory<SqliteDbContext>
{
    public SqliteDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteDbContext>().UseSqlite("Data Source=design.db").Options);
}

public sealed class PostgresDesignTimeFactory : IDesignTimeDbContextFactory<PostgresDbContext>
{
    public PostgresDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PostgresDbContext>().UseNpgsql("Host=localhost;Database=design").Options);
}

public static class DatabaseSetup
{
    public static IServiceCollection AddLoggingwayDatabase(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"] ?? "Sqlite";
        var connectionString = config.GetConnectionString("Loggingway")
            ?? throw new InvalidOperationException("ConnectionStrings:Loggingway is not configured");

        return provider.ToLowerInvariant() switch
        {
            "sqlite" => services.AddDbContext<LoggingwayDbContext, SqliteDbContext>(o => o.UseSqlite(connectionString)),
            "postgres" => services.AddDbContext<LoggingwayDbContext, PostgresDbContext>(o => o.UseNpgsql(connectionString)),
            _ => throw new InvalidOperationException($"Unknown Database:Provider '{provider}', expected Sqlite or Postgres"),
        };
    }
}
