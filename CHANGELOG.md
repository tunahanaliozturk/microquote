# Changelog

Notable changes to this project. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and versions follow [semantic versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-08-29

First release. A quote endpoint answered from an in-memory snapshot, and an ordinary MVC implementation of
the same endpoint beside it so every performance claim is a measurement against a same-shape baseline.

### The API

- `GET /v1/quotes/{sku}?qty=&region=` prices a quantity of a product for a region, from a catalog snapshot
  rebuilt every 15 seconds. All money is integer cents and all rates basis points, so results are exact.
- `POST /internal/catalog/reload` rebuilds and swaps the snapshot, then evicts the output cache. Concurrent
  calls are coalesced. Reports both the previous and the new version.
- `GET /healthz` and `GET /health/ready`, the second gated on having loaded a catalog at least once.
- `GET /openapi/v1.json` in every environment. The quote endpoint's parameters are supplied by an operation
  transformer, because the hand-written handler declares none for the framework to infer.
- Every response carries `X-Handler-Duration-Us`; quote responses also carry `X-Cache`.
- Every error, including an unhandled one, is the same JSON shape with a trace id. Stack traces are logged,
  never returned.

### Measured

On an Intel Core Ultra 7 255H under .NET 10.0.11, reproduced by committed commands:

- Response production: 0 B and 169.4 ns, against 600 B and 431.7 ns for the reflection-based equivalent.
- Server-side latency at 5,000 req/s with the cache defeated: p50 9.9 µs, p99 811 µs. The baseline manages
  p50 2,624 µs at a tenth of that rate.
- No throughput ceiling is claimed. The load generator shares the machine and gives out around 8,000 req/s
  while the service's handler time stays under 10 µs, so the service was never pushed to its limit.

### Also true, and reported

- `FrozenDictionary` with a span lookup did not beat a plain `Dictionary` at a realistic working set. It is
  kept for its shape, not for a speed it does not have.
- The output cache key excludes the host. The default includes it, which is harmless in process and quietly
  fatal with a shared Redis store.

[1.0.0]: https://github.com/tunahanaliozturk/microquote/releases/tag/v1.0.0
