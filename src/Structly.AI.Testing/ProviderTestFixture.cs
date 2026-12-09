using System.Net;
using System.Text.Json;

namespace Structly.AI.Testing;

/// <summary>Creates provider-agnostic offline test fixtures for any structured client.</summary>
public static class ProviderTestFixture
{
    /// <summary>Creates an offline fixture using a client factory delegate.</summary>
    public static ProviderTestFixture<TClient> Create<TClient>(Func<HttpClient, TClient> createClient,
        Func<CapturedRequest, CancellationToken, ValueTask<HttpResponseMessage>>? responder = null,
        Func<CapturedRequest, JsonElement, HttpStatusCode, HttpResponseMessage>? formatQueuedResponse = null)
        where TClient : class, IStructuredClient
        => new(createClient, responder, formatQueuedResponse);

    /// <summary>Creates an offline fixture using a provider client factory and options.</summary>
    public static ProviderTestFixture<TClient> Create<TClient, TOptions>(IStructuredClientFactory<TClient, TOptions> factory, TOptions options,
        Func<CapturedRequest, CancellationToken, ValueTask<HttpResponseMessage>>? responder = null,
        Func<CapturedRequest, JsonElement, HttpStatusCode, HttpResponseMessage>? formatQueuedResponse = null)
        where TClient : class, IStructuredClient where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(options);
        return new(http => factory.Create(http, options), responder, formatQueuedResponse);
    }
}
