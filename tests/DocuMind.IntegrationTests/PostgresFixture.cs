using DocuMind.Infrastructure;
using DocuMind.Infrastructure.DocumentProcessing;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace DocuMind.IntegrationTests;

[CollectionDefinition("PostgreSQL")]
public class PostgresCollection : ICollectionFixture<PostgresFixture> { }

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("pgvector/pgvector:pg16").Build();
    private readonly IContainer _redis = new ContainerBuilder("redis:7-alpine")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("redis-cli", "ping"))
        .Build();
    public string RedisConnection => $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)}";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("documind-tests-");
    public ServiceProvider Services { get; private set; } = null!;
    public string ConnectionString => _database.GetConnectionString();
    public string StorageRoot => _directory.FullName;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_database.StartAsync(), _redis.StartAsync());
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
        await _redis.DisposeAsync();
        _directory.Delete(recursive: true);
    }
}
