# 3. The load generator is written by hand

Status: accepted
Date: 2026-08-29

## Context

The latency claims need a load generator. The obvious choices are k6, a separate Go binary with its own
scripting language, and a .NET load-testing library, which would keep everything in one toolchain.

The .NET option was ruled out on licensing: the library this project would have reached for ships a paid
commercial subscription agreement, discovered while auditing a sibling repository in this portfolio. k6 is
a reasonable tool, but it means a second runtime to install, a second language for the scenario, and a CI
step that fetches a binary.

What is actually needed is narrow: fire requests on a fixed schedule, read two response headers, and
compute percentiles.

## Decision

The generator is about two hundred lines under `loadtests/`, with no package references and no project
references.

It uses an open model: requests go out on a one-second timer whether or not earlier ones have come back. A
closed loop that waits for each response before sending the next measures the system at whatever rate it
happens to allow, which is the load test telling you what you already knew.

It reports two clocks separately and never blends them. `X-Handler-Duration-Us`, which both services emit,
is server-side handler time and is what the latency figures are stated against. Client-observed round trip
is reported alongside for context, because it is what a caller experiences, but at these rates most of it
is the generator's own queueing.

It has no project reference to the services, so it cannot accidentally measure shared code instead of the
service.

## Consequences

- One toolchain, one `dotnet run`, no binary to install, and no licence question.
- No distributed load generation, no scenario language, and no HTML report. None of those were needed.
- The generator competes with the services for CPU, because it runs on the same machine. Past roughly
  8,000 requests per second it falls over while the service's own handler time stays under 10 µs, so this
  repository reports no throughput ceiling at all. That limitation belongs to the setup rather than to this
  decision: k6 on the same box would hit the same wall.
- Warm-up is excluded explicitly, and cold-start numbers are reported separately rather than blended into
  a steady-state percentile.
