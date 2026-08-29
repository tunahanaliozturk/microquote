using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;

// Drives a running service and reports what a caller actually experiences.
//
// Two clocks matter and they measure different things. The client's own round-trip time includes the
// network, and on a loaded machine that alone can exceed this project's entire latency budget. The
// service therefore reports its own elapsed time in X-Handler-Duration-Us, and the percentiles that the
// targets are stated against come from that header. Both are printed, because the client number is what a
// caller sees and pretending otherwise would be dishonest.
//
// Written by hand and depends on nothing. See docs/adr/0003.
//
// Usage:
//   dotnet run -c Release --project loadtests/MicroQuote.LoadTests -- <baseUrl> <requestsPerSecond> <seconds> [keyspace]

string baseUrl = Arg(0) ?? "http://localhost:5080";
int requestsPerSecond = int.Parse(Arg(1) ?? "5000", CultureInfo.InvariantCulture);
int seconds = int.Parse(Arg(2) ?? "60", CultureInfo.InvariantCulture);
int keyspace = int.Parse(Arg(3) ?? "10", CultureInfo.InvariantCulture);

// The first seconds are JIT, tiered compilation and connection setup. Including them would put a
// multi-millisecond outlier in a percentile that is supposed to describe steady state.
const int WarmupSeconds = 10;

using var handler = new SocketsHttpHandler
{
    // A generator that queues behind its own connection pool measures the pool, not the service.
    MaxConnectionsPerServer = Math.Max(requestsPerSecond / 4, 256),
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    EnableMultipleHttp2Connections = true,
};

using var client = new HttpClient(handler)
{
    BaseAddress = new Uri(baseUrl),
    Timeout = TimeSpan.FromSeconds(10),
};

Console.WriteLine($"Target      {baseUrl}");
Console.WriteLine($"Rate        {requestsPerSecond:N0} req/s for {seconds}s ({WarmupSeconds}s warm-up, excluded)");
Console.WriteLine($"Keyspace    {keyspace} distinct (sku, qty, region) combinations");
Console.WriteLine();

await WaitForReadyAsync();

var handlerMicroseconds = new ConcurrentBag<double>();
var clientMilliseconds = new ConcurrentBag<double>();
int cacheHits = 0;
int cacheMisses = 0;
int failures = 0;
int completed = 0;
bool measuring = false;

string[] paths =
[
    .. Enumerable.Range(0, keyspace).Select(i =>
        $"/v1/quotes/SKU-{(i % 200_000) + 1:D7}?qty={(i % 40) + 1}&region={(i % 3) switch
        {
            0 => "US",
            1 => "EU",
            _ => "APAC",
        }}"),
];

var wall = Stopwatch.StartNew();
List<Task> inFlight = [];
int cursor = 0;

using (var tick = new PeriodicTimer(TimeSpan.FromSeconds(1)))
{
    for (int second = 0; second < seconds; second++)
    {
        measuring = second >= WarmupSeconds;

        for (int i = 0; i < requestsPerSecond; i++)
        {
            inFlight.Add(SendAsync(paths[Interlocked.Increment(ref cursor) % paths.Length]));
        }

        inFlight.RemoveAll(static task => task.IsCompleted);
        await tick.WaitForNextTickAsync();
    }
}

await Task.WhenAll(inFlight);
wall.Stop();

List<double> handlerSamples = [.. handlerMicroseconds];
List<double> clientSamples = [.. clientMilliseconds];
handlerSamples.Sort();
clientSamples.Sort();

int measuredSeconds = Math.Max(seconds - WarmupSeconds, 1);

Console.WriteLine();
Console.WriteLine($"Completed          {Volatile.Read(ref completed):N0} requests in {wall.Elapsed.TotalSeconds:0.0}s");
Console.WriteLine($"Failed             {Volatile.Read(ref failures):N0}");
Console.WriteLine($"Measured           {handlerSamples.Count:N0} requests after warm-up");
Console.WriteLine($"Achieved rate      {handlerSamples.Count / (double)measuredSeconds:N0} req/s");
Console.WriteLine();

if (handlerSamples.Count == 0)
{
    Console.WriteLine("Nothing was measured.");
    return 1;
}

int hits = Volatile.Read(ref cacheHits);
int misses = Volatile.Read(ref cacheMisses);

Console.WriteLine("Server-side handler duration, from X-Handler-Duration-Us");
Report(handlerSamples, "us", 1);
Console.WriteLine();
Console.WriteLine("Client-observed round trip, includes the network");
Report(clientSamples, "ms", 3);

if (hits + misses > 0)
{
    Console.WriteLine();
    Console.WriteLine($"Output cache       {100d * hits / (hits + misses):0.0}% hit ({hits:N0} hit, {misses:N0} miss)");
}

return Volatile.Read(ref failures) == 0 ? 0 : 1;

async Task SendAsync(string path)
{
    long started = Stopwatch.GetTimestamp();

    try
    {
        using HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        await response.Content.CopyToAsync(Stream.Null);

        if (response.StatusCode is not HttpStatusCode.OK)
        {
            Interlocked.Increment(ref failures);
            return;
        }

        Interlocked.Increment(ref completed);

        if (!measuring)
        {
            return;
        }

        clientMilliseconds.Add(elapsedMs);

        if (response.Headers.TryGetValues("X-Handler-Duration-Us", out IEnumerable<string>? duration)
            && double.TryParse(duration.First(), CultureInfo.InvariantCulture, out double microseconds))
        {
            handlerMicroseconds.Add(microseconds);
        }

        if (response.Headers.TryGetValues("X-Cache", out IEnumerable<string>? cache))
        {
            if (string.Equals(cache.First(), "HIT", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref cacheHits);
            }
            else
            {
                Interlocked.Increment(ref cacheMisses);
            }
        }
    }
#pragma warning disable CA1031 // A load generator counts failures, it does not stop on them.
    catch (Exception)
#pragma warning restore CA1031
    {
        Interlocked.Increment(ref failures);
    }
}

async Task WaitForReadyAsync()
{
    // Readiness first, liveness as a fallback. The optimized service gates readiness on having loaded a
    // snapshot; the baseline has no snapshot to be ready about, and inventing one just to satisfy a load
    // generator would be the harness changing the thing it measures.
    string[] probes = ["/health/ready", "/healthz"];

    for (int attempt = 0; attempt < 120; attempt++)
    {
        foreach (string probe in probes)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync(probe);

                if (response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"Service is up ({probe}).");
                    return;
                }
            }
#pragma warning disable CA1031 // The service may simply not be up yet.
            catch (Exception)
#pragma warning restore CA1031
            {
                // Keep waiting.
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
    }

    throw new InvalidOperationException($"{baseUrl} never came up.");
}

static void Report(List<double> sorted, string unit, int decimals)
{
    if (sorted.Count == 0)
    {
        Console.WriteLine("  no samples");
        return;
    }

    string format = "F" + decimals.ToString(CultureInfo.InvariantCulture);

    Console.WriteLine($"  p50   {Percentile(sorted, 0.50).ToString(format, CultureInfo.InvariantCulture),10} {unit}");
    Console.WriteLine($"  p90   {Percentile(sorted, 0.90).ToString(format, CultureInfo.InvariantCulture),10} {unit}");
    Console.WriteLine($"  p99   {Percentile(sorted, 0.99).ToString(format, CultureInfo.InvariantCulture),10} {unit}");
    Console.WriteLine($"  p99.9 {Percentile(sorted, 0.999).ToString(format, CultureInfo.InvariantCulture),10} {unit}");
    Console.WriteLine($"  max   {sorted[^1].ToString(format, CultureInfo.InvariantCulture),10} {unit}");
}

static double Percentile(List<double> sorted, double percentile) =>
    sorted[Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1)];

string? Arg(int index) => args.Length > index ? args[index] : null;
