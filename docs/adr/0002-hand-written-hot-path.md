# 2. The hot path writes its own response

Status: accepted
Date: 2026-08-29

## Context

An endpoint that declares `string sku, int qty, string region` and returns an object is the idiomatic way
to write this, and for almost every endpoint it is the right answer. It is also not free: parameter binding
produces a bound value per parameter, and the framework's JSON result serializes through options resolved
at call time into a buffer it manages.

At a few hundred nanoseconds of real work per request, those costs are most of the request.

## Decision

The quote handler takes `HttpContext`, reads its three inputs out of the route values and query string
itself, and writes the response by hand: a pooled `Utf8JsonWriter` bound directly to
`HttpResponse.BodyWriter`, serializing through source-generated metadata.

`BodyWriter` is an `IBufferWriter<byte>` over Kestrel's own pooled output buffers, so the payload is copied
exactly once, from the serializer into memory the server was going to send anyway. Serializing to a stream,
or to a rented array and then copying, would add a buffer and a copy for nothing at this payload size.

Everything off the hot path stays idiomatic. Readiness, reload and the error responses use ordinary
minimal-API conventions and the framework's own JSON result, because there is nothing to buy there and
hand-writing them would only add ways to be wrong.

## Consequences

- Zero bytes allocated for the response body, against 600 for the reflection-based equivalent. Measured in
  `docs/benchmark-results`.
- The handler is longer and less declarative than the idiomatic version, and it validates its own inputs.
  That is a real readability cost, paid deliberately on one endpoint rather than across the codebase.
- No `Content-Length`. The length is not known until the body is written and buffering to learn it would
  undo the point, so Kestrel frames the response with chunked encoding.
- Every rent of the JSON writer is returned in a `finally`, so a serializer throwing mid-write cannot
  strand a writer outside the pool or leave one bound to a dead response.
- A stateless calculator is deliberately *not* pooled, although the original plan called for it. An object
  with no fields costs nothing to not create, and pooling one would have been a line in a benchmark table
  that measured nothing. Pooling is applied where it pays, which is the JSON writer.
