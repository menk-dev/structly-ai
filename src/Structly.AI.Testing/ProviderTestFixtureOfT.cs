using System.Net;
using System.Text.Json;

namespace Structly.AI.Testing;

/// <summary>Runs a real provider client against queued offline envelopes or a custom responder. Dispose after all operations finish.</summary>
public sealed class ProviderTestFixture<TClient> : IDisposable where TClient : class, IStructuredClient
{
    readonly FixtureHandler _handler;
    readonly HttpClient _http;
    bool _disposed;

    /// <summary>Creates an offline fixture that constructs the client using an offline HTTP transport.</summary>
    /// <remarks>Queued responses take precedence. The responder runs outside the capture lock and owns creation of a fresh response for each request.</remarks>
    public ProviderTestFixture(Func<HttpClient, TClient> createClient,
        Func<CapturedRequest, CancellationToken, ValueTask<HttpResponseMessage>>? responder = null,
        Func<CapturedRequest, JsonElement, HttpStatusCode, HttpResponseMessage>? formatQueuedResponse = null)
    {
        ArgumentNullException.ThrowIfNull(createClient);
        _handler = new(responder, formatQueuedResponse ?? DefaultFormatQueuedResponse);
        _http = new(_handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            Client = createClient(_http) ?? throw new ArgumentException("Client factory returned null.", nameof(createClient));
        }
        catch
        {
            _http.Dispose();
            throw;
        }
    }

    /// <summary>Gets the real client. Its transport never connects to a provider.</summary>
    public TClient Client { get; }

    /// <summary>Gets a detached snapshot of requests in arrival order, including requests with no queued response.</summary>
    public IReadOnlyList<CapturedRequest> Requests => _handler.Requests;

    /// <summary>Gets the number of responses not yet consumed.</summary>
    public int PendingResponseCount => _handler.PendingResponseCount;

    /// <summary>Queues a copied envelope and HTTP status. Each request consumes one response in arrival order.</summary>
    public void Enqueue(JsonElement envelope, HttpStatusCode status = HttpStatusCode.OK)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _handler.Enqueue(envelope.Clone(), status);
    }

    /// <summary>Disposes the HTTP client and handler. Captured request snapshots remain readable.</summary>
    public void Dispose()
    {
        if(_disposed)
            return;

        _disposed = true;
        _http.Dispose();
    }

    static HttpResponseMessage DefaultFormatQueuedResponse(CapturedRequest captured, JsonElement envelope, HttpStatusCode status)
    {
        var streamed = captured.Body is not null && captured.ReadJson().TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        return streamed && (int)status is >= 200 and < 300
            && envelope.ValueKind == JsonValueKind.Object
            && envelope.TryGetProperty("status", out var statusValue)
            && statusValue.ValueKind == JsonValueKind.String
            && statusValue.GetString() is "completed" or "incomplete" or "failed"
            ? ResponseEnvelopes.Streamed(envelope)
            : ResponseEnvelopes.ToHttpResponse(envelope, status);
    }

    sealed class FixtureHandler(
        Func<CapturedRequest, CancellationToken, ValueTask<HttpResponseMessage>>? responder,
        Func<CapturedRequest, JsonElement, HttpStatusCode, HttpResponseMessage> formatQueuedResponse) : HttpMessageHandler
    {
        readonly object _gate = new();
        readonly Queue<(JsonElement Envelope, HttpStatusCode Status)> _responses = new();
        readonly List<CapturedRequest> _requests = [];

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock(_gate)
                    return Array.AsReadOnly(_requests.ToArray());
            }
        }

        public int PendingResponseCount
        {
            get
            {
                lock(_gate)
                    return _responses.Count;
            }
        }

        public void Enqueue(JsonElement envelope, HttpStatusCode status)
        {
            lock(_gate)
                _responses.Enqueue((envelope, status));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var captured = new CapturedRequest { Method = request.Method, Uri = request.RequestUri!, Body = body };
            lock(_gate)
            {
                _requests.Add(captured);
                if(_responses.TryDequeue(out var response))
                    return formatQueuedResponse(captured, response.Envelope, response.Status);
            }

            if(responder is not null)
                return await responder(captured, cancellationToken).ConfigureAwait(false);

            throw new InvalidOperationException("No response is queued in ProviderTestFixture. Call Enqueue before executing a request or configure a responder.");
        }
    }
}
