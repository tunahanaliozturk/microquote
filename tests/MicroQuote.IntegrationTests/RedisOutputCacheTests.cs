using System.Net;
using MicroQuote.Api;
using MicroQuote.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace MicroQuote.IntegrationTests;

/// <summary>
/// Two instances, one Redis, one cache.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory output cache is per process, so scaling to two instances halves the hit ratio and each
/// instance recomputes what the other already has. Swapping the store to Redis is meant to fix that
/// without any change to the endpoint. This suite is what makes that a tested claim rather than a
/// configuration option nobody has ever switched on.
/// </para>
/// <para>
/// Two real hosts on two real ports, sharing a Redis and a Postgres. Anything less, such as one host with
/// its cache cleared, would not prove that a cache entry written by one process can be read by another.
/// </para>
/// </remarks>
public sealed class RedisOutputCacheTests : IAsyncLifetime
{
    private const int SeededSkuCount = 500;

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine")
        .WithDatabase("catalog")
        .WithUsername("microquote")
        .WithPassword("microquote")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:8-alpine").Build();

    private WebApplication? _first;
    private WebApplication? _second;
    private HttpClient? _firstClient;
    private HttpClient? _secondClient;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());
        await SeedAsync();

        _first = await StartInstanceAsync();
        _second = await StartInstanceAsync();

        _firstClient = new HttpClient { BaseAddress = new Uri(_first.Urls.First()) };
        _secondClient = new HttpClient { BaseAddress = new Uri(_second.Urls.First()) };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _firstClient?.Dispose();
        _secondClient?.Dispose();

        foreach (WebApplication? app in (WebApplication?[])[_first, _second])
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        await _redis.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public void The_configured_store_is_actually_Redis()
    {
        // Registration order for the two AddOutputCache calls is load-bearing and the wrong order fails
        // silently, so the resolved store is asserted directly rather than inferred from a hit ratio.
        string name = _first!.Services.GetRequiredService<IOutputCacheStore>().GetType().FullName!;

        name.ShouldContain("Redis", Case.Insensitive);
    }

    [Fact]
    public async Task An_entry_cached_by_one_instance_is_served_by_the_other()
    {
        const string Url = "/v1/quotes/SKU-0000007?qty=12&region=EU";

        using HttpResponseMessage computed = await _firstClient!.GetAsync(Url);
        computed.StatusCode.ShouldBe(HttpStatusCode.OK);
        CacheHeader(computed).ShouldBe("MISS");

        // The second instance has never seen this request and has no in-process cache entry for it. A hit
        // here can only have come from Redis.
        using HttpResponseMessage shared = await _secondClient!.GetAsync(Url);
        shared.StatusCode.ShouldBe(HttpStatusCode.OK);
        CacheHeader(shared).ShouldBe("HIT");

        (await shared.Content.ReadAsStringAsync())
            .ShouldBe(await computed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_reload_on_one_instance_evicts_the_entry_the_other_would_have_served()
    {
        const string Url = "/v1/quotes/SKU-0000008?qty=3&region=US";

        await _firstClient!.GetAsync(Url);
        CacheHeader(await _secondClient!.GetAsync(Url)).ShouldBe("HIT");

        // Eviction is by tag, and with a shared store that tag is shared too. Without this, a price
        // correction applied on one instance would stay invisible on the other for the whole TTL.
        using HttpResponseMessage reload = await _firstClient.PostAsync("/internal/catalog/reload", null);
        reload.StatusCode.ShouldBe(HttpStatusCode.OK);

        CacheHeader(await _secondClient.GetAsync(Url)).ShouldBe("MISS");
    }

    private async Task<WebApplication> StartInstanceAsync()
    {
        WebApplication app = MicroQuoteApiHost.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:catalog"] = _postgres.GetConnectionString(),
                ["ConnectionStrings:redis"] = _redis.GetConnectionString(),
                ["MicroQuote:OutputCache:Store"] = "Redis",
                ["MicroQuote:Catalog:Interval"] = "01:00:00",
            });
        });

        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        for (int attempt = 0; attempt < 60; attempt++)
        {
            if ((await client.GetAsync("/health/ready")).IsSuccessStatusCode)
            {
                return app;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new InvalidOperationException("An instance never became ready.");
    }

    private async Task SeedAsync()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());

        string schema = await File.ReadAllTextAsync(
            Path.Combine(RepositoryRoot(), "deploy", "schema.sql"));

        await using (NpgsqlCommand create = dataSource.CreateCommand(schema))
        {
            await create.ExecuteNonQueryAsync();
        }

        // A small catalog: this suite is about cache coherence between processes, and seeding two hundred
        // thousand rows twice over would only make it slower.
        await using NpgsqlCommand seed = dataSource.CreateCommand($"SELECT seed_catalog({SeededSkuCount})");
        await seed.ExecuteNonQueryAsync();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MicroQuote.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find the repository root.");
    }

    private static string CacheHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues(OutputCacheObservabilityMiddleware.CacheHeader, out IEnumerable<string>? values)
            ? values.Single()
            : "(absent)";
}
