using MicroQuote.Catalog;
using MicroQuote.Catalog.Http;
using Npgsql;

namespace MicroQuote.Baseline;

/// <summary>
/// Builds the naive baseline.
/// </summary>
/// <remarks>
/// Controllers, model binding, the default serializer, and a data source. Nothing else, because anything
/// else would be an optimization and this project's job is to be un-optimized in a realistic way.
/// </remarks>
public static class MicroQuoteBaselineHost
{
    /// <summary>Builds the application.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="configure">Applied to the builder before it is built.</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        configure?.Invoke(builder);

        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
            builder.Configuration.GetConnectionString("catalog")
            ?? throw new InvalidOperationException("Connection string 'catalog' is not configured.")));

        builder.Services.AddScoped<CatalogRepository>();
        // The application part is named explicitly rather than left to discovery. MVC finds controllers
        // by scanning the entry assembly, which is this service when it is run normally and the test
        // runner when the integration suite starts it in process. Without this line the suite gets a
        // routing 404 from a service that works perfectly well in production, which is the worst kind of
        // test failure: real-looking and entirely about the harness.
        builder.Services.AddControllers().AddApplicationPart(typeof(QuotesController).Assembly);

        WebApplication app = builder.Build();

        // Instrumentation, not optimization. Without the same timing header on both services there
        // is no shared clock to compare them on.
        app.UseRequestTiming();

        app.MapControllers();
        app.MapGet("/healthz", static () => Results.Ok());

        return app;
    }
}
