using DocuMind.Infrastructure;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace DocuMind.IntegrationTests;

[CollectionDefinition("PostgreSQL")]
public class PostgresCollection : ICollectionFixture<PostgresFixture> { }

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("pgvector/pgvector:pg16").Build();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("documind-tests-");
    public ServiceProvider Services { get; private set; } = null!;
    public string ConnectionString => _database.GetConnectionString();
    public string StorageRoot => _directory.FullName;

    public async Task InitializeAsync()
    {
        await _database.StartAsync();
        Services = new ServiceCollection()
            .AddLogging()
            .AddPersistence(_database.GetConnectionString())
            .AddSingleton<BatchRecorder>()
            .AddDocumentIngestion<TestEmbeddings>(_directory.FullName)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (Services is not null) await Services.DisposeAsync();
        await _database.DisposeAsync();
        _directory.Delete(recursive: true);
    }
}
