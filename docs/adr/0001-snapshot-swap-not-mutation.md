# 1. The snapshot is swapped, never mutated

Status: accepted
Date: 2026-08-29

## Context

The hot path needs the whole catalog in memory, and a background job needs to keep it current. Those two
requirements pull against each other: the obvious implementations either let a reader see a partially
updated catalog, or make readers take a lock and pay for the refresher's work on every request.

A reader-writer lock would work and is easy to reason about, but it puts a lock acquisition on a path whose
entire budget is a few microseconds, and it lets the refresher stall every request in flight. Updating a
concurrent dictionary in place avoids the lock but not the real problem: a request arriving mid-update sees
some products at new prices and some at old ones, which is a quoting bug rather than a performance one.

## Decision

The catalog is an immutable `CatalogSnapshot`, and refreshing means building a new one and publishing it
with a single `Interlocked.Exchange`.

Readers take one reference and work from it to completion. There is no lock on the read path, so a refresh
cannot make a request wait, and there is no window in which a partially built dictionary is visible,
because the dictionary is finished before the reference pointing at it is published.

The previous snapshot is retained for one generation. In-flight requests already hold their own reference
so they would be safe regardless, but keeping it explicit bounds the live set at two generations rather
than however many the collector has not reached yet.

The refresher runs in the same process as the reader. That is what makes an interlocked exchange
sufficient: there is no second process, no shared cache, and no network hop between the thing that builds
a snapshot and the thing that reads it.

## Consequences

- Reads never block and never see a torn catalog. Asserted by
  `A_reader_never_sees_a_torn_or_missing_snapshot_during_a_swap`, and again over HTTP by a test that keeps
  reading while forcing reloads.
- Read-your-writes is not offered. A price corrected in Postgres appears within one refresh interval,
  fifteen seconds by default, or immediately after a manual reload. This is documented rather than left
  for a caller to discover.
- Memory is bounded at two generations. At 200,000 products that is tens of megabytes, which is the price
  of the whole design and is worth stating rather than hiding.
- Scaling out needs more thought than this repository contains. Each instance holds its own snapshot on its
  own schedule, so two instances can briefly disagree by up to one interval. For a quote that is
  acceptable; for something that must not disagree, it is not.
