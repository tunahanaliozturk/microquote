# MicroQuote

A pricing lookup that answers in microseconds, and the ordinary version of the same endpoint next to it so
the difference is a measurement rather than a claim.

[![ci](https://github.com/tunahanaliozturk/microquote/actions/workflows/ci.yml/badge.svg)](https://github.com/tunahanaliozturk/microquote/actions/workflows/ci.yml)
[![license: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)

`GET /v1/quotes/{sku}?qty=&region=` returns what a quantity of a product costs and whether it is in stock.
It is the kind of call that sits behind a search results page and gets hit thousands of times a second.
The scope is deliberately one endpoint, so the whole request can be profiled end to end and every
optimization can be measured against a same-shape baseline instead of a strawman.

Two services are in this repository. `MicroQuote.Api` is the optimized one. `MicroQuote.Baseline` is an
ordinary MVC controller with model binding, the reflection-based serializer, and a database query per
request: no sabotage, just the version you get when nobody has asked for a latency budget. Both call the
same pricing code, and a test asserts they price every request identically.

## The numbers

Measured on an Intel Core Ultra 7 255H under .NET 10.0.11. Every figure below has a command that
reproduces it and a file it was copied from.

**Per-response work** ([full report](docs/benchmark-results/2026-08-29-allocation-report.md)):

| | Naive | Optimized | |
| --- | ---: | ---: | --- |
| Allocated per response | 600 B | **0 B** | source-generated JSON into a pooled writer |
| Time per response | 431.7 ns | **169.4 ns** | 1,000-SKU working set |
| Serialization alone | 398.5 ns, 600 B | **139.9 ns, 0 B** | |

**Server-side latency under load** ([full report](docs/benchmark-results/2026-08-29-load-report.md)),
from a header both services emit, so both are on the same clock:

| Service | Rate | p50 | p99 |
| --- | ---: | ---: | ---: |
| Optimized, cache defeated | 5,000/s | **9.9 µs** | 811 µs |
| Optimized, repeated keys | 5,000/s | **5.0 µs** | 110 µs |
| Baseline, below saturation | 500/s | 2,624 µs | 13.7 ms |

At ten times the request rate the optimized service's p50 is about 265 times lower.

These are one run each on a laptop, and repeats move by a few microseconds either way. The gap is three
orders of magnitude, so the noise does not change the conclusion, but the individual digits should not be
read as precise.

**What is deliberately not claimed.** There is no throughput ceiling here. The load generator runs on the
same machine and falls over around 8,000 requests per second while the service's own handler time stays
under 10 µs, so the service was never pushed to its limit and this repository does not pretend to know
where that limit is. Establishing it needs a generator on separate hardware.

## Two minutes

```bash
docker compose up -d --build

curl -s 'localhost:5080/v1/quotes/SKU-0000001?qty=20&region=US' | jq
```

```json
{
  "sku": "SKU-0000001", "region": "US", "currency": "USD", "quantity": 20,
  "unitPriceCents": 137, "quantityTierDiscountBp": 500, "discountCents": 137,
  "taxCents": 189, "totalPriceCents": 2792, "availableUnits": 7,
  "snapshotVersion": 1, "traceId": "00-41abae…-01"
}
```

The same request against the baseline on port 5081 returns the same prices. Then watch the two diverge:

```bash
dotnet run -c Release --project loadtests/MicroQuote.LoadTests -- http://localhost:5080 5000 40 50000
dotnet run -c Release --project loadtests/MicroQuote.LoadTests -- http://localhost:5081  500 40 50000
```

Note the second one runs at a tenth of the rate. At 5,000 requests per second the baseline is past
capacity and its numbers stop being a latency measurement.

## Where the time goes

Four things account for the difference, in descending order of how much they were worth.

### The database is not on the hot path

The baseline queries Postgres per request. The optimized service reads a `FrozenDictionary` snapshot held
in a field, rebuilt every fifteen seconds by a background service in the same process and published with a
single interlocked exchange:

```csharp
var next = new CatalogSnapshot(skus, Interlocked.Increment(ref _version), loadedAt);

CatalogSnapshot? replaced = Interlocked.Exchange(ref _current, next);
Volatile.Write(ref _previous, replaced);
```

A reader takes one reference and works from it. There is no lock, so a refresh never makes a request wait,
and no reader can see a half-built dictionary because the dictionary is finished before the reference to it
is visible. The previous snapshot is kept for one generation, so a request that took its reference just
before a swap finishes reading against data that is still alive.

The price is staleness: a correction written to Postgres takes up to fifteen seconds to appear, and
read-your-writes is explicitly not offered. That is the trade, and it is stated in the API docs rather than
discovered by a caller.

[`CatalogSnapshotStoreTests`](tests/MicroQuote.UnitTests/CatalogSnapshotStoreTests.cs) hammers `Current`
from every core while a writer swaps underneath it.
[`Readers_see_no_errors_and_no_stale_versions_while_the_snapshot_is_swapped`](tests/MicroQuote.IntegrationTests/SnapshotAndCacheTests.cs)
does the same thing over HTTP.

### Serialization does not go through reflection

`System.Text.Json` source generation, and the JSON is written straight into `HttpResponse.BodyWriter`,
which is Kestrel's own pooled output buffer:

```csharp
Utf8JsonWriter writer = writers.Get();
try
{
    writer.Reset(context.Response.BodyWriter);
    JsonSerializer.Serialize(writer, value, typeInfo);
    writer.Flush();
}
finally
{
    writers.Return(writer);
}
```

That is the whole 600 bytes. The reflection serializer builds a string, which is then encoded to UTF-8 on
the way out; this writes UTF-8 once, into memory the server was going to send anyway. The writer itself is
pooled because it carries an internal state stack, and constructing one per request is a real allocation on
the hottest path in the service.

There is a [tripwire test](tests/MicroQuote.UnitTests/AllocationBudgetTests.cs) that fails in milliseconds
if someone reintroduces reflection or drops the pool, so a regression does not have to wait for a benchmark
run to be noticed.

### The endpoint reads its own inputs

The quote handler takes `HttpContext` and pulls three values out of it rather than declaring parameters.
Parameter binding produces a bound value per parameter and the framework's JSON result serializes through
options resolved at call time; doing both by hand removes both. Everything off the hot path uses ordinary
minimal-API conventions, because there is nothing to buy there.

### An output cache, with the honesty to say so

Repeated `(sku, qty, region)` lookups are served from an output cache with a five second TTL, and every
response carries `X-Cache: HIT` or `MISS`. A reload evicts the cache tag after the swap commits, never
before, so no request can compute from the old snapshot and have that answer cached as if it were new.

A cache nobody can observe is a cache nobody can debug, which is why the header exists and why the
[test suite asserts on it](tests/MicroQuote.IntegrationTests/SnapshotAndCacheTests.cs).

## What did not work

`FrozenDictionary` with a span-based alternate lookup was expected to beat a plain `Dictionary`, and it
did not:

| Working set | `Dictionary` + string key | `FrozenDictionary` + span key |
| --- | ---: | ---: |
| 1 SKU | 7.3 ns | **4.8 ns** |
| 1,000 SKUs | **7.8 ns** | 9.4 ns |

Neither allocates: `string.Trim()` returns the same instance when there is nothing to trim, so the span
lookup saves nothing on well-formed input. At a realistic working set the frozen dictionary is slightly
slower here.

It is still what the service uses, because the shape is right for a build-once read-many snapshot and the
span lookup keeps the untidy input case as cheap as the tidy one. But the win in this project is
serialization and not querying the database, and the lookup contributes roughly nothing. Reporting it the
other way round would have been easy and wrong.

## Correctness

Both services compute the same prices, and a [parity suite](tests/MicroQuote.IntegrationTests/BaselineParityTests.cs)
asserts it across every tier boundary, all three regions, and the extremes of the quantity range. Two
fields are excluded and both describe how an answer was produced rather than what it is: the trace id is
per-request, and the snapshot version is zero on the baseline because the baseline has no snapshot.

All money is integer cents and all rates are basis points, so both paths produce bit-identical arithmetic
and there is no rounding drift to explain away. Shares round half away from zero, because truncating
quietly favours the customer on every line and only becomes visible when someone reconciles a month of
invoices.

Every error is the same JSON shape carrying a trace id, including an unhandled one: a bug produces a
structured 500 a caller can quote in a ticket, not a bare empty body. The exception itself is logged and
never returned, because a stack trace tells an attacker the framework version and the file layout and
tells a legitimate caller nothing they can act on.

Beyond that: 38 unit tests and 47 integration tests against real Postgres and real Redis, covering tier
boundaries, concurrent snapshot swaps, cache eviction on reload, coalesced concurrent reloads, cross-instance
cache coherence, the published OpenAPI contract, and the input validation that keeps a caller-controlled
SKU out of a dictionary key and a log line before it is checked.

## Running it

```bash
docker compose up -d --build     # Postgres seeded with 200,000 SKUs, both services
dotnet test                      # unit and integration, Testcontainers starts its own Postgres

dotnet run -c Release --project benchmarks/MicroQuote.Benchmarks    # the allocation numbers
dotnet run -c Release --project loadtests/MicroQuote.LoadTests      # the latency numbers
dotnet run --project tools/MicroQuote.LicenseAudit -- .             # the dependency licences
```

The Redis-backed output cache, for keeping hits coherent across several instances, is behind
`MicroQuote__OutputCache__Store=Redis` and a compose profile, and is covered by
[a suite that runs two instances against one Redis](tests/MicroQuote.IntegrationTests/RedisOutputCacheTests.cs).
That suite found a real bug: the default cache key includes the host, which is harmless in process and
quietly fatal with a shared store, because instances reached on different addresses write separate entries
for the same question and never see each other's.

The numbers above are single-instance and measured with the in-memory store, because putting a network
round trip on a path with a microsecond budget is a different trade and should be measured as one.

[`docs/operations.md`](docs/operations.md) covers the metrics, the alerts worth having, what each failure
mode does, and every configuration knob. [`MicroQuote.http`](MicroQuote.http) walks the whole API by hand.

## Dependency licences

Every package in the tree, at every depth, is permissively licensed, and the build checks rather than
assumes:

```
Checking 81 packages against 12 allowed licences.

    60  MIT
    16  Apache-2.0
     2  MIT (file)
     2  PostgreSQL
     1  BSD-3-Clause

All 81 packages are permissively licensed.
```

This runs in CI. It exists because terms live in a file inside the package rather than anywhere a build
looks, and two dependencies elsewhere in this portfolio turned out to carry a commercial subscription and a
maintenance-fee demand that nothing in the build mentioned. Reasoning in
[ADR 4](docs/adr/0004-permissive-dependencies-only.md).

## Decisions

- [1. The snapshot is swapped, never mutated](docs/adr/0001-snapshot-swap-not-mutation.md)
- [2. The hot path writes its own response](docs/adr/0002-hand-written-hot-path.md)
- [3. The load generator is written by hand](docs/adr/0003-hand-written-load-generator.md)
- [4. Permissive dependencies only, checked by the build](docs/adr/0004-permissive-dependencies-only.md)

Operational detail is in [`docs/operations.md`](docs/operations.md); release history in
[`CHANGELOG.md`](CHANGELOG.md).

## What this is not

Not a product catalog service: no cart, no checkout, no write API. Not multi-tenant. Not authenticated,
because it is designed to sit behind a gateway that terminates TLS and rate-limits. Not a distributed
system: one writer, one process, no replication. The Postgres side is one table and one full scan on
purpose, because all the interesting engineering is on the read path.

## Licence

MIT. See [LICENSE](LICENSE).
