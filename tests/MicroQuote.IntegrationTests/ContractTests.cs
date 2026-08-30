using System.Net;
using System.Text.Json;
using Shouldly;

namespace MicroQuote.IntegrationTests;

/// <summary>
/// The published contract: the OpenAPI document, and the error shape every failure uses.
/// </summary>
/// <remarks>
/// The quote handler declares no parameters, so nothing about its contract can be inferred. That makes
/// these assertions worth having: without them the document could silently describe an endpoint taking no
/// arguments and nobody would notice until an integrator tried to use it.
/// </remarks>
/// <param name="fixture">Shared container and hosts.</param>
[Collection(CatalogTestGroup.Name)]
public sealed class ContractTests(CatalogFixture fixture)
{
    [Fact]
    public async Task The_OpenAPI_document_is_served()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync("/openapi/v1.json");

        // Served in every environment, not only development: a contract that exists solely on a
        // developer's machine is not a contract.
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement document = JsonDocument
            .Parse(await response.Content.ReadAsStringAsync())
            .RootElement;

        JsonElement paths = document.GetProperty("paths");

        paths.TryGetProperty("/v1/quotes/{sku}", out _).ShouldBeTrue();
        paths.TryGetProperty("/healthz", out _).ShouldBeTrue();
        paths.TryGetProperty("/health/ready", out _).ShouldBeTrue();
        paths.TryGetProperty("/internal/catalog/reload", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task The_quote_endpoint_documents_its_three_parameters()
    {
        // The handler reads its inputs out of HttpContext, so the framework has nothing to infer from and
        // an operation transformer supplies these. If that transformer stops being registered, the
        // document keeps serving and quietly describes an endpoint that takes nothing.
        JsonElement operation = await GetQuoteOperationAsync();

        string[] names =
        [
            .. operation.GetProperty("parameters")
                .EnumerateArray()
                .Select(parameter => parameter.GetProperty("name").GetString()!),
        ];

        names.ShouldBe(["sku", "qty", "region"], ignoreOrder: true);

        JsonElement sku = operation.GetProperty("parameters")
            .EnumerateArray()
            .First(parameter => parameter.GetProperty("name").GetString() == "sku");

        sku.GetProperty("in").GetString().ShouldBe("path");
        sku.GetProperty("required").GetBoolean().ShouldBeTrue();
        sku.GetProperty("description").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task The_quote_endpoint_documents_every_status_it_can_return()
    {
        JsonElement responses = (await GetQuoteOperationAsync()).GetProperty("responses");

        foreach (string status in (string[])["200", "400", "404", "503"])
        {
            responses.TryGetProperty(status, out _).ShouldBeTrue($"status {status} is undocumented");
        }
    }

    [Fact]
    public async Task An_unhandled_exception_becomes_the_same_error_shape_as_everything_else()
    {
        // Without a handler this is a bare 500 with an empty body: a caller is left with a failed request,
        // no trace id, and nothing to put in a support ticket.
        using HttpResponseMessage response = await fixture.Api.GetAsync("/internal/fault");

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");

        JsonElement body = JsonDocument
            .Parse(await response.Content.ReadAsStringAsync())
            .RootElement;

        body.GetProperty("status").GetInt32().ShouldBe(500);
        body.GetProperty("title").GetString().ShouldBe("Internal error");
        body.GetProperty("traceId").GetString().ShouldNotBeNullOrWhiteSpace();

        // The exception is logged, never returned. A stack trace tells an attacker the framework version
        // and the file layout, and tells a legitimate caller nothing they can act on.
        string raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain("InvalidOperationException");
        raw.ShouldNotContain("at MicroQuote");
    }

    [Fact]
    public async Task The_fault_endpoint_stays_out_of_the_published_contract()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync("/openapi/v1.json");

        JsonElement paths = JsonDocument
            .Parse(await response.Content.ReadAsStringAsync())
            .RootElement
            .GetProperty("paths");

        paths.TryGetProperty("/internal/fault", out _).ShouldBeFalse();
    }

    private async Task<JsonElement> GetQuoteOperationAsync()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync("/openapi/v1.json");

        return JsonDocument
            .Parse(await response.Content.ReadAsStringAsync())
            .RootElement
            .GetProperty("paths")
            .GetProperty("/v1/quotes/{sku}")
            .GetProperty("get")
            .Clone();
    }
}
