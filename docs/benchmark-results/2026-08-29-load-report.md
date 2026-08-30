# Load measurements, 29 August 2026

Reproduce with:

```bash
docker compose up -d --build
dotnet run -c Release --project loadtests/MicroQuote.LoadTests -- http://localhost:5080 5000 40 50000
```

Raw output from every run is in [`raw-load-runs.txt`](raw-load-runs.txt).

## What was measured on

| | |
| --- | --- |
| Machine | Intel Core Ultra 7 255H, 16 logical cores, Windows 11 |
| Runtime | .NET 10.0.11, server GC |
| Services | `docker compose`, 4 vCPU and 8 GB limit each, identical for both |
| Database | PostgreSQL 18, 200,000 SKUs, same container for both services |
| Generator | The harness in `loadtests/`, running on the same machine |

The last row matters more than the rest, and it is the reason this report does not claim a throughput
ceiling. See "What could not be measured" below.

## Latency

Server-side handler duration, from the `X-Handler-Duration-Us` header. Both services emit it, so both are
measured on the same clock. 40 second runs, first 10 seconds discarded, zero failed requests.

| Service | Rate | Workload | p50 | p90 | p99 | p99.9 |
| --- | ---: | --- | ---: | ---: | ---: | ---: |
| Optimized | 5,000/s | repeated keys | **5.0 µs** | 18.7 µs | 110 µs | 1.93 ms |
| Optimized | 5,000/s | distinct keys | **9.9 µs** | 38.9 µs | 811 µs | 12.0 ms |
| Baseline | 500/s | distinct keys | **2,624 µs** | 9,481 µs | 13.7 ms | 17.9 ms |
| Baseline | 5,000/s | repeated keys | 62.9 ms | 81.7 ms | 91.3 ms | 99.8 ms |
| Baseline | 5,000/s | distinct keys | 61.8 ms | 82.4 ms | 94.5 ms | 99.3 ms |

The fair comparison is the first and third rows: the optimized service at ten times the request rate has a
p50 roughly **265 times lower** than the baseline has at a rate it can comfortably serve.

The first three rows were re-measured against the code as it stands, after the exception handler and the
OpenAPI transformer were added. The two saturated baseline rows below are from the earlier run and were not
repeated, because they are not a latency measurement in the first place. Repeat runs on this machine move
by a few microseconds either way.

The baseline's two 5,000/s rows are not a latency measurement. At that rate it is past capacity and the
numbers are queueing, which is why its unsaturated 500/s run is included and is the one worth comparing
against.

Its two rows are also nearly identical whether keys repeat or not, and that flat line is the point: the
baseline has no output cache, so repetition buys it nothing. The optimized service goes from 9.9 µs to
5.0 µs on the same change.

## Output cache

| Workload | Hit ratio |
| --- | ---: |
| 10 distinct keys, 150,000 requests | 100.0% (149,938 hit, 62 miss) |
| 50,000 distinct keys | 0.0%, by construction |

The 62 misses are the first request for each of the ten keys, plus the entries that expired during the run
at the five second TTL.

The second row is the interesting one for a different reason: with the cache fully defeated the service
still answered every request at a p50 of 9.9 µs, because a miss is a dictionary lookup and some integer
arithmetic rather than a database round trip. A client that deliberately varies its parameters to bypass
the cache degrades this service gently.

## What could not be measured

**Throughput has no number here.** A run at 20,000 req/s produced 489,705 client-side failures and a
client-observed p50 of 9.3 seconds, while the server's own handler duration stayed at 8.9 µs. That is the
generator falling over, not the service: it runs on the same 16 cores, and past roughly 8,000 requests per
second it spends its time on its own scheduling.

So the honest statement is that the service was never pushed to its limit, and this report does not say
what that limit is. Establishing it needs the generator on separate hardware. Publishing a ceiling derived
from a saturated client would be a number that sounds better and means less.

**Client-observed latency is not the service's latency.** It is reported in the raw output for context,
because it is what a caller experiences, but at these rates most of it is the generator's own queueing.

## Cold start

Every run discards its first ten seconds. The first request after a container starts takes tens of
milliseconds of server-side time for JIT, tiered compilation and the first connection: measured at
17.7 ms for the optimized service and 161.9 ms for the baseline, which additionally has to open a database
connection. Blending that into a steady-state percentile would misrepresent both.
