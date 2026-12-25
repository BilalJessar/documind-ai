using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.AI;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace DocuMind.API;

public static class RuntimeServices
{
    public static IServiceCollection AddRuntimeServices(this IServiceCollection services, string redisConnection)
    {
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var config = ConfigurationOptions.Parse(redisConnection);
            config.AbortOnConnectFail = false;
            config.ConnectTimeout = 1500;
            config.ConnectRetry = 1;
            config.AsyncTimeout = 1500;
            return ConnectionMultiplexer.Connect(config);
        });
        services.AddScoped<RagOrchestrator>();
        services.AddScoped<IRagService, CachedRagService>();
        services.AddHttpClient("ollama-health", (provider, client) =>
            client.BaseAddress = provider.GetRequiredService<AiOptions>().OllamaEndpoint);
        var timeout = TimeSpan.FromSeconds(5);
        services.AddHealthChecks()
            .AddCheck<PostgresHealth>("postgres", timeout: timeout)
            .AddCheck<RedisHealth>("redis", timeout: timeout)
            .AddCheck<OllamaHealth>("ollama", timeout: timeout);
        return services;
    }

    private sealed class PostgresHealth(ApplicationDbContext db) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken token)
        {
            await db.Documents.AnyAsync(token);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class RedisHealth(IConnectionMultiplexer redis) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken token)
        {
            await redis.GetDatabase().PingAsync().WaitAsync(token);
            return HealthCheckResult.Healthy();
        }
    }

    private sealed class OllamaHealth(IHttpClientFactory clients) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken token)
        {
            using var http = clients.CreateClient("ollama-health");
            using var response = await http.GetAsync("/api/tags", token);
            return response.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
        }
    }
}
