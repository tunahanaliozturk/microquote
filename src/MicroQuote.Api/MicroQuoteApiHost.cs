using System.Text.Json;
using MicroQuote.Api.Endpoints;
using MicroQuote.Api.Http;
using MicroQuote.Api.Serialization;
using MicroQuote.Catalog;
using MicroQuote.Catalog.Http;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace MicroQuote.Api;

/// <summary>
/// Builds the optimized API.
/// </summary>
/// <remarks>
/// Separated from the entry point so the benchmark harness and the integration suite can start the real
/// application in process. Benchmarking a hand-assembled pipeline rather than the one that actually ships
/// would measure something nobody deploys.
/// </remarks>
public static class MicroQuoteApiHost
{
    /// <summary>Builds the application.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="configure">Applied to the builder before it is built.</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        configure?.Invoke(builder);

        builder.Services.Configure<CatalogRefreshOptions>(
            builder.Configuration.GetSection(CatalogRefreshOptions.SectionName));

        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
            builder.Configuration.GetConnectionString("catalog")
            ?? throw new InvalidOperationException("Connection string 'catalog' is not configured.")));

        builder.Services.AddSingleton<CatalogSnapshotStore>();
        builder.Services.AddSingleton<CatalogMetrics>();
        builder.Services.AddScoped<CatalogRepository>();

        // One instance, two roles: the timer that keeps the snapshot fresh and the object the reload
        // endpoint calls. Registering it twice would give the endpoint a refresher whose coalescing gate
        // is not the one the timer holds, and two scans could then run at once.
        builder.Services.AddSingleton<CatalogRefresher>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CatalogRefresher>());

        builder.Services.AddSingleton<ObjectPool<Utf8JsonWriter>>(services =>
            services.GetRequiredService<ObjectPoolProvider>().Create(new Utf8JsonWriterPolicy()));

        builder.Services.AddSingleton<ObjectPoolProvider>(new DefaultObjectPoolProvider());

        // Wired for the endpoints that use the framework's own JSON result. The hot path passes its type
        // metadata explicitly, so it never consults this.
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, QuoteJsonContext.Default));

        AddOutputCache(builder);

        builder.Services.AddOpenApi();

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(CatalogMetrics.SourceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddNpgsql());

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        WebApplication app = builder.Build();

        // Order matters. Both observability middlewares sit outside the cache: from there they can
        // tell a cached response from a computed one, and their headers are written per response
        // rather than captured into the cached copy and replayed forever.
        app.UseRequestTiming();
        app.UseOutputCacheObservability();
        app.UseOutputCache();

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        app.MapQuoteEndpoints();

        return app;
    }

    private static void AddOutputCache(WebApplicationBuilder builder)
    {
        string store = builder.Configuration["MicroQuote:OutputCache:Store"] ?? "InMemory";

        void Configure(Microsoft.AspNetCore.OutputCaching.OutputCacheOptions options) =>
            options.AddPolicy(QuoteEndpoints.CachePolicy, policy => policy
                .Expire(TimeSpan.FromSeconds(5))
                .SetVaryByRouteValue("sku")
                .SetVaryByQuery("qty", "region")
                .Tag(QuoteEndpoints.CacheTag));

        if (string.Equals(store, "Redis", StringComparison.OrdinalIgnoreCase))
        {
            // Behind a switch rather than on by default. Redis makes hits coherent across instances, which
            // is what a horizontally scaled deployment needs, but it also puts a network round trip on a
            // path whose whole budget is a fraction of a millisecond. The single-instance numbers this
            // project reports are measured with the in-memory store, and the README says so.
            builder.Services.AddStackExchangeRedisOutputCache(options =>
            {
                options.Configuration = builder.Configuration.GetConnectionString("redis")
                    ?? throw new InvalidOperationException(
                        "Connection string 'redis' is required when the output cache store is Redis.");
            });

            builder.Services.AddOutputCache(Configure);
            return;
        }

        builder.Services.AddOutputCache(Configure);
    }
}
