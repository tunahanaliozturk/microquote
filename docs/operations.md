# Running this in anger

What to watch, what to do when it misbehaves, and which knobs exist.

## Endpoints an operator cares about

| Endpoint | Use |
| --- | --- |
| `GET /healthz` | Liveness. Returns 200 while the process runs and checks no dependency. Point a restart probe here. |
| `GET /health/ready` | Readiness. 200 once a catalog load has succeeded, 503 before. Point the load balancer here. |
| `POST /internal/catalog/reload` | Rebuild the snapshot now and evict the cache. Reports the previous and new version. |
| `GET /openapi/v1.json` | The contract, served in every environment. |

Liveness deliberately ignores Postgres. A slow database failing liveness turns a transient outage into a
restart loop, which is strictly worse than serving a catalog that is a few seconds stale.

Readiness reflects *has ever loaded*, not *loaded recently*. An instance whose refreshes are failing keeps
serving its last good snapshot and stays in rotation, because a stale quote beats no quote. Staleness is
what the snapshot age metric is for.

## Metrics

Emitted on the `MicroQuote` meter and exported over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

| Instrument | Type | What it tells you |
| --- | --- | --- |
| `microquote.quote.requests` | counter, tagged `outcome` | Traffic split across `computed`, `not-found`, `invalid`, `unavailable`. |
| `microquote.catalog.snapshot.age` | gauge, seconds | How stale the served catalog is. |
| `microquote.catalog.swap.duration` | histogram, ms | How long a rebuild takes. |
| `microquote.catalog.row_parse_errors` | counter | Rows dropped because their JSON columns would not parse. |

Snapshot age is an observable gauge rather than something the refresher pushes. That is deliberate: if the
refresher stops entirely, which is the failure worth alerting on, a pushed gauge would simply stop
reporting and look like silence. This one keeps climbing.

Per-request allocation is not metered. Measuring it in process costs more than the allocation it would
report, so that number comes from BenchmarkDotNet and is committed under `docs/benchmark-results`.

## Alerts worth having

| Condition | Why | First thing to check |
| --- | --- | --- |
| `microquote.catalog.snapshot.age > 45s` | Three missed refresh cycles. The catalog is drifting from the database. | Postgres reachability, then the refresh warnings in the log. |
| `microquote.catalog.row_parse_errors` increasing | Someone hand-edited a `jsonb` column into something unparseable. Those products have silently vanished from the catalog. | The warning log names the SKU. |
| `microquote.catalog.swap.duration` p99 climbing | The catalog is outgrowing a full rescan every 15 seconds. | Row count. An incremental refresh keyed on `updated_at` is the documented next step. |
| `outcome=unavailable` above zero after startup | Requests are arriving before any snapshot exists. | Readiness gating. Traffic is reaching an instance that is not ready. |

## Failure modes and what happens

**Postgres is unreachable.** The refresher logs a warning and keeps the last good snapshot indefinitely.
Readiness stays true, quotes keep being served, and snapshot age climbs until the alert fires. Nothing
needs doing beyond fixing Postgres; the next successful cycle catches up on its own.

**A catalog row will not parse.** That row is logged, counted, and skipped. The rest of the snapshot
publishes normally. The product is absent from the catalog and its quotes return 404 until the data is
fixed, which is louder than silently serving a wrong price for it.

**An instance is serving stale prices.** `POST /internal/catalog/reload` rebuilds and swaps immediately,
then evicts the cache. The response reports both versions, so a caller can confirm the swap happened
rather than trusting a 200.

**Several reload calls at once.** They are coalesced behind a gate: two scans never run concurrently. Each
caller still gets a response describing the swap it observed.

## Configuration

| Setting | Default | Notes |
| --- | --- | --- |
| `ConnectionStrings:catalog` | none, required | Postgres. |
| `MicroQuote:Catalog:Interval` | `00:00:15` | The staleness bound the API promises. Raising it widens the window in which a price correction is invisible. |
| `MicroQuote:Catalog:LoadOnStartup` | `true` | Off means the first request arrives before any snapshot exists and gets a 503. |
| `MicroQuote:OutputCache:Store` | `InMemory` | `Redis` shares the cache across instances. |
| `ConnectionStrings:redis` | none | Required when the store is Redis. |
| `MicroQuote:EnableFaultEndpoint` | `false` | Maps an endpoint that always throws, so the error contract can be exercised. Leave off. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset | Turns on the OTLP exporter for traces and metrics. |

## Scaling out

Each instance holds its own snapshot and refreshes on its own schedule, so two instances can disagree by
up to one refresh interval. For a quote that is acceptable. For anything that must not disagree, it is not,
and this design is the wrong one.

With `MicroQuote:OutputCache:Store=Redis` the output cache is shared, so a request answered by one instance
is a hit on every other, and a reload on one evicts for all. Both are covered by
`RedisOutputCacheTests`.

One detail is load-bearing there: the cache key deliberately excludes the host. The default key includes
it, which is harmless in process and quietly fatal with a shared store, because instances reached on
different addresses would write separate entries for the same question and never see each other's.

The single-instance numbers in the README are measured with the in-memory store. Redis puts a network round
trip on a path whose budget is microseconds, and that is a different trade that should be measured as one
rather than assumed to be free.

## What this service does not do

No authentication and no rate limiting. It is designed to sit behind a gateway that terminates TLS and
limits per client. Exposing it directly means anyone can drive its catalog lookups as fast as they like.

The saving grace is that a cache-defeating request stream degrades gently rather than catastrophically: a
miss is a dictionary lookup and some integer arithmetic, measured at a p50 of 9.9 µs with the cache fully
bypassed. Abuse is still a gateway's problem, not this service's.
