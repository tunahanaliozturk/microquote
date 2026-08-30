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

        builder.Services.AddExceptionHandler<UnhandledExceptionHandler>();

        AddOutputCache(builder);

        // The hand-written handler declares no parameters, so a transformer supplies them. Without it
        // the document would describe an endpoint that appears to take nothing.
        builder.Services.AddOpenApi(options =>
            options.AddOperationTransformer<QuoteOperationTransformer>());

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

        // Outermost, so it catches anything the rest of the pipeline throws. It writes the same error
        // shape every other failure uses, with the trace id, rather than a bare 500 with an empty body.
        app.UseExceptionHandler(static _ => { });

        // Order matters. Both observability middlewares sit outside the cache: from there they can
        // tell a cached response from a computed one, and their headers are written per response
        // rather than captured into the cached copy and replayed forever.
        app.UseRequestTiming();
        app.UseOutputCacheObservability();
        app.UseOutputCache();

        // Served in every environment, not just development. The contract is part of what this service
        // offers, and a document that only exists on a developer's machine is not a contract.
        app.MapOpenApi();

        app.MapQuoteEndpoints();

        if (builder.Configuration.GetValue("MicroQuote:EnableFaultEndpoint", defaultValue: false))
        {
            app.MapFaultEndpoint();
        }

        return app;
    }

    private static void AddOutputCache(WebApplicationBuilder builder)
    {
        string store = builder.Configuration["MicroQuote:OutputCache:Store"] ?? "InMemory";

        builder.Services.AddOutputCache(options =>
            options.AddPolicy(QuoteEndpoints.CachePolicy, policy => policy
                .Expire(TimeSpan.FromSeconds(5))
                .SetVaryByRouteValue("sku")
                .SetVaryByQuery("qty", "region")

                // A quote is a pure function of sku, quantity and region. The default cache key also
                // includes the host, which is harmless with an in-process cache and quietly fatal with a
                // shared one: two instances reached on different ports write two entries for the same
                // question and neither ever sees the other's. Nothing about the answer depends on which
                // address the caller used, so the host is dropped from the key.
                .SetVaryByHost(false)
                .Tag(QuoteEndpoints.CacheTag)));

        if (!string.Equals(store, "Redis", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Registered after AddOutputCache, and the order is load-bearing. AddOutputCache installs the
        // in-memory store with TryAdd, so registering Redis first leaves that call a no-op and every
        // instance quietly keeps its own private cache. The symptom is not an error: it is a hit ratio
        // that silently halves when a second instance appears, which is why there is a test for it.
        builder.Services.AddStackExchangeRedisOutputCache(options =>
            options.Configuration = builder.Configuration.GetConnectionString("redis")
                ?? throw new InvalidOperationException(
                    "Connection string 'redis' is required when the output cache store is Redis."));
    }
}
