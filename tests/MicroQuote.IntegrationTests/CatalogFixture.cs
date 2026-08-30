using MicroQuote.Api;
using MicroQuote.Baseline;
using MicroQuote.Catalog;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MicroQuote.IntegrationTests;

/// <summary>
/// A real Postgres, a real catalog, and both APIs running on real sockets.
/// </summary>
/// <remarks>
/// <para>
/// Both hosts are started the way they ship, over Kestrel on a loopback port, rather than through an
/// in-memory test server. This project's claims are about a response path that includes framing, the
/// output cache and header handling, and a test server short-circuits enough of that to make the
/// interesting assertions vacuous.
/// </para>
/// <para>
/// The catalog is seeded to the same two hundred thousand rows the published numbers are measured
/// against, using the same SQL function the compose stack runs. A suite that quietly tested a thousand
/// rows would not be exercising the snapshot build that the fifty-millisecond claim is about.
/// </para>
/// </remarks>
public sealed class CatalogFixture : IAsyncLifetime
{
    /// <summary>How many products the fixture seeds. The size every measurement uses.</summary>
    public const int SeededSkuCount = 200_000;

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine")
        .WithDatabase("catalog")
        .WithUsername("microquote")
        .WithPassword("microquote")
        .Build();

    private WebApplication? _api;
    private WebApplication? _baseline;

    /// <summary>The optimized API.</summary>
    public HttpClient Api { get; private set; } = null!;

    /// <summary>The naive baseline.</summary>
    public HttpClient Baseline { get; private set; } = null!;

    /// <summary>Connection string for tests that need their own data source.</summary>
    public string ConnectionString => _postgres.GetConnectionString();

    /// <summary>The optimized API's services, for reaching the refresher and the snapshot store directly.</summary>
    public IServiceProvider ApiServices => _api!.Services;

    /// <summary>A SKU that exists in every region.</summary>
    public static string KnownSku => "SKU-0000001";

    /// <summary>A SKU seeded with no availability in APAC, so the out-of-stock path has real data.</summary>
    public static string OutOfStockInApacSku => "SKU-0000003";

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        await using (NpgsqlDataSource dataSource = NpgsqlDataSource.Create(ConnectionString))
        {
            string schema = await File.ReadAllTextAsync(RepositoryFile("deploy/schema.sql"));

            await using (NpgsqlCommand create = dataSource.CreateCommand(schema))
            {
                await create.ExecuteNonQueryAsync();
            }

            await using NpgsqlCommand seed = dataSource.CreateCommand($"SELECT seed_catalog({SeededSkuCount})");
            await seed.ExecuteNonQueryAsync();
        }

        _api = MicroQuoteApiHost.Build([], builder => Configure(builder, ConnectionString));
        await _api.StartAsync();
        Api = new HttpClient { BaseAddress = new Uri(_api.Urls.First()) };

        _baseline = MicroQuoteBaselineHost.Build([], builder => Configure(builder, ConnectionString));
        await _baseline.StartAsync();
        Baseline = new HttpClient { BaseAddress = new Uri(_baseline.Urls.First()) };

        // The optimized API loads on startup, but the host returns before the hosted service has finished
        // its first scan of two hundred thousand rows. Waiting on readiness is what the deployment's
        // probe would do, and it keeps every test from racing the first load.
        await WaitForReadyAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Api?.Dispose();
        Baseline?.Dispose();

        if (_api is not null)
        {
            await _api.StopAsync();
            await _api.DisposeAsync();
        }

        if (_baseline is not null)
        {
            await _baseline.StopAsync();
            await _baseline.DisposeAsync();
        }

        await _postgres.DisposeAsync();
    }

    private static void Configure(WebApplicationBuilder builder, string connectionString)
    {
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:catalog"] = connectionString,

            // Long enough that no test races an automatic refresh it did not ask for. The refresh path
            // itself is exercised by calling the reload endpoint, which runs exactly the same code.
            ["MicroQuote:Catalog:Interval"] = "01:00:00",

            // Something has to actually throw for the unhandled-error contract to be asserted rather
            // than assumed.
            ["MicroQuote:EnableFaultEndpoint"] = "true",
        });
    }

    private async Task WaitForReadyAsync()
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            HttpResponseMessage response = await Api.GetAsync("/health/ready");

            if (response.IsSuccessStatusCode)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new InvalidOperationException("The API never became ready.");
    }

    private static string RepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MicroQuote.slnx")))
        {
            directory = directory.Parent;
        }

        return directory is null
            ? throw new InvalidOperationException("Could not find the repository root.")
            : Path.Combine(directory.FullName, relativePath);
    }
}

/// <summary>Shares one container and one pair of hosts across the whole suite.</summary>
[CollectionDefinition(Name)]
public sealed class CatalogTestGroup : ICollectionFixture<CatalogFixture>
{
    /// <summary>Collection name.</summary>
    public const string Name = "catalog";
}
