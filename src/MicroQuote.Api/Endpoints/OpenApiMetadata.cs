using MicroQuote.Catalog;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MicroQuote.Api.Endpoints;

/// <summary>
/// Describes the quote endpoint's parameters, which the framework cannot infer.
/// </summary>
/// <remarks>
/// The handler takes <see cref="HttpContext"/> and reads its own inputs, which is what removes model
/// binding from the hot path. The cost is that nothing is left for the framework to infer a contract from:
/// no parameters are declared, so none would appear in the document, and the published contract would
/// describe an endpoint that takes nothing.
///
/// Writing them out here pays that cost back. It is the honest trade for a hand-written handler, and
/// leaving it unpaid would mean the service had no usable machine-readable contract at all.
/// </remarks>
public sealed class QuoteOperationTransformer : IOpenApiOperationTransformer
{
    private const string QuoteRoute = "v1/quotes/{sku}";

    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        if (!string.Equals(context.Description.RelativePath, QuoteRoute, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        operation.Parameters =
        [
            Parameter(
                "sku",
                ParameterLocation.Path,
                required: true,
                "Product identifier. Letters, digits and hyphens, up to 64 characters, matched exactly "
                + "and case-sensitively.",
                "SKU-0000001"),

            Parameter(
                "qty",
                ParameterLocation.Query,
                required: true,
                $"Units wanted. A whole number from 1 to {QuoteCalculator.MaxQuantity}.",
                "20"),

            Parameter(
                "region",
                ParameterLocation.Query,
                required: true,
                "Destination region. Accepted in any casing; the response echoes the canonical upper-case "
                + $"form. One of {string.Join(", ", Regions.Names.ToArray())}.",
                "US"),
        ];

        return Task.CompletedTask;
    }

    private static OpenApiParameter Parameter(
        string name,
        ParameterLocation location,
        bool required,
        string description,
        string example) =>
        new()
        {
            Name = name,
            In = location,
            Required = required,
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            Example = example,
        };
}

/// <summary>Endpoint documentation helpers.</summary>
public static class OpenApiMetadata
{
    /// <summary>Adds the summary and description an endpoint carries in the document.</summary>
    /// <param name="builder">The endpoint.</param>
    /// <param name="summary">One-line summary.</param>
    /// <param name="description">Longer explanation.</param>
    public static RouteHandlerBuilder WithDocumentation(
        this RouteHandlerBuilder builder,
        string summary,
        string description)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithSummary(summary).WithDescription(description);
    }
}
