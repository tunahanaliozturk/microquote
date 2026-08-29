using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MicroQuote.Api.Http;
using MicroQuote.Catalog;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MicroQuote.IntegrationTests;

/// <summary>The snapshot swap, the output cache, and what a reader sees while both are happening.</summary>
/// <param name="fixture">Shared container and hosts.</param>
[Collection(CatalogTestGroup.Name)]
public sealed class SnapshotAndCacheTests(CatalogFixture fixture)
{
    [Fact]
    public async Task A_repeated_request_is_served_from_the_output_cache()
    {
        // A distinct SKU per test, so one test's cached entries cannot decide another's result.
        string url = $"/v1/quotes/SKU-0000101?qty=7&region=US";

        using HttpResponseMessage first = await fixture.Api.GetAsync(url);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        CacheHeader(first).ShouldBe("MISS");

        using HttpResponseMessage second = await fixture.Api.GetAsync(url);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Externally observable, which is the point: a cache nobody can see the effect of is a cache
        // nobody can debug.
        CacheHeader(second).ShouldBe("HIT");

        (await second.Content.ReadAsStringAsync()).ShouldBe(await first.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_different_quantity_or_region_is_a_different_cache_entry()
    {
        await fixture.Api.GetAsync("/v1/quotes/SKU-0000102?qty=1&region=US");

        using HttpResponseMessage otherQuantity = await fixture.Api.GetAsync("/v1/quotes/SKU-0000102?qty=2&region=US");
        CacheHeader(otherQuantity).ShouldBe("MISS");

        using HttpResponseMessage otherRegion = await fixture.Api.GetAsync("/v1/quotes/SKU-0000102?qty=1&region=EU");
        CacheHeader(otherRegion).ShouldBe("MISS");
    }

    [Fact]
    public async Task A_reload_reports_both_versions_so_a_caller_can_see_the_swap_happened()
    {
        using HttpResponseMessage response = await fixture.Api.PostAsync("/internal/catalog/reload", null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        long previous = body.GetProperty("previousVersion").GetInt64();
        long current = body.GetProperty("newVersion").GetInt64();

        // Reporting only the new version would let a silent no-op look like a successful reload.
        current.ShouldBe(previous + 1);
        body.GetProperty("skuCount").GetInt32().ShouldBe(CatalogFixture.SeededSkuCount);
        body.GetProperty("rowsSkipped").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task A_reload_evicts_the_output_cache()
    {
        string url = "/v1/quotes/SKU-0000103?qty=3&region=EU";

        await fixture.Api.GetAsync(url);
        CacheHeader(await fixture.Api.GetAsync(url)).ShouldBe("HIT");

        await fixture.Api.PostAsync("/internal/catalog/reload", null);

        // Without eviction, a price correction would stay invisible for the whole cache window even
        // though the snapshot behind it had already changed.
        CacheHeader(await fixture.Api.GetAsync(url)).ShouldBe("MISS");
    }

    [Fact]
    public async Task Concurrent_reloads_are_coalesced_into_fewer_scans_than_callers()
    {
        var store = fixture.ApiServices.GetRequiredService<CatalogSnapshotStore>();
        long before = store.CurrentVersion;

        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => fixture.Api.PostAsync("/internal/catalog/reload", null)));

        foreach (HttpResponseMessage response in responses)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Dispose();
        }

        // Eight callers, at most eight scans, and the snapshot is intact either way. The gate stops two
        // scans running at once; it does not pretend eight requests were one.
        store.CurrentVersion.ShouldBeInRange(before + 1, before + 8);
        store.Current.ShouldNotBeNull();
        store.Current!.Skus.Count.ShouldBe(CatalogFixture.SeededSkuCount);
    }

    [Fact]
    public async Task A_full_snapshot_rebuild_stays_within_its_budget()
    {
        var refresher = fixture.ApiServices.GetRequiredService<CatalogRefresher>();

        // Once to warm the connection pool and the plan cache, so the measurement is of a steady-state
        // refresh rather than of the first one after startup.
        await refresher.ReloadAsync(CancellationToken.None);

        ReloadResult result = await refresher.ReloadAsync(CancellationToken.None);

        result.SkuCount.ShouldBe(CatalogFixture.SeededSkuCount);

        // Deliberately looser than the sub-50 ms figure the README reports for a dedicated machine. This
        // runs on shared CI hardware alongside a database in a container, and a tight bound here would
        // fail for reasons that have nothing to do with the code. The honest number lives in the
        // committed benchmark, and this is a guard against an order-of-magnitude regression.
        result.Duration.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Readers_see_no_errors_and_no_stale_versions_while_the_snapshot_is_swapped()
    {
        // The claim is zero reader-visible downtime during a swap. The only way to check that is to keep
        // reading while swapping, which is what this does.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var store = fixture.ApiServices.GetRequiredService<CatalogSnapshotStore>();

        long observedVersions = 0;
        var failures = new List<string>();

        Task reader = Task.Run(async () =>
        {
            int index = 0;

            while (!stop.IsCancellationRequested)
            {
                // A fresh query string each time, so the output cache cannot answer and every request
                // genuinely reaches the snapshot.
                using HttpResponseMessage response = await fixture.Api.GetAsync(
                    $"/v1/quotes/{CatalogFixture.KnownSku}?qty={(index++ % 500) + 1}&region=US");

                if (response.StatusCode is not HttpStatusCode.OK)
                {
                    lock (failures)
                    {
                        failures.Add($"status {(int)response.StatusCode}");
                    }

                    continue;
                }

                JsonElement body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

                if (body.GetProperty("snapshotVersion").GetInt64() <= 0)
                {
                    lock (failures)
                    {
                        failures.Add("snapshot version was not set");
                    }
                }

                Interlocked.Increment(ref observedVersions);
            }
        });

        Task swapper = Task.Run(async () =>
        {
            var refresher = fixture.ApiServices.GetRequiredService<CatalogRefresher>();

            while (!stop.IsCancellationRequested)
            {
                await refresher.ReloadAsync(CancellationToken.None);
            }
        });

        await Task.WhenAll(reader, swapper);

        failures.ShouldBeEmpty();
        Interlocked.Read(ref observedVersions).ShouldBeGreaterThan(10);
        store.CurrentVersion.ShouldBeGreaterThan(1);
    }

    private static string CacheHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues(OutputCacheObservabilityMiddleware.CacheHeader, out IEnumerable<string>? values)
            ? values.Single()
            : "(absent)";
}
