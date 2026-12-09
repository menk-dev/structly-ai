using Structly.AI.Providers;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient
{
    static OpenAiRequest BatchControls(BatchOperationOptions? options) => new()
    {
        TotalTimeout = options?.TotalTimeout,
        CredentialResolver = options?.CredentialResolver,
        CorrelationId = options?.CorrelationId,
        OpenAi = new() { IdempotencyKey = options?.IdempotencyKey },
    };

    Task<StructuredResult<T>> BatchOperation<T>(BatchOperationOptions? options, string name,
        Func<ProviderExecution, Task<StructuredResult<T>>> action, CancellationToken token)
        => RunOperation(BatchControls(options), name, async execution =>
        {
            execution.CheckCancellation();
            try
            {
                ValidateCommonRequest(BatchControls(options));
                if(options?.MaxDownloadBytes <= 0)
                    throw new ArgumentException();
            }
            catch(ArgumentException)
            {
                return InvalidOptions<T>(execution);
            }

            try
            {
                return await action(execution).ConfigureAwait(false);
            }
            catch(ArgumentException)
            {
                return InvalidOptions<T>(execution);
            }
        }, token);

    async Task<StructuredResult<T>> BatchHttp<T>(HttpMethod method, string endpoint, HttpContent? content,
        BatchOperationOptions? options, ProviderExecution execution, Func<HttpResponseMessage, Task<T>> read)
    {
        using var message = new HttpRequestMessage(method, new Uri(_options.BaseAddress, endpoint)) { Content = content };
        var (credential, credentialFailure) = await ProviderTransport.ResolveCredentialAsync(
            execution, options?.CredentialResolver ?? _options.CredentialResolver).ConfigureAwait(false);
        if(credentialFailure is { } failureKind)
            return LocalFailure<T>(execution, failureKind);

        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if(options?.IdempotencyKey is { } key && method == HttpMethod.Post)
            message.Headers.Add("Idempotency-Key", key);

        try
        {
            execution.CheckCancellation();
            using var response = await execution.Await(_http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, execution.Token), r => r.Dispose()).ConfigureAwait(false);
            execution.Metadata = execution.Metadata with { ProviderRequestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null };
            if(!response.IsSuccessStatusCode)
            {
                var kind = ProviderTransport.ClassifyHttpStatus(response.StatusCode);
                string? providerCode = null;
                try
                {
                    providerCode = Text(Property(await ReadBatchEnvelope(response, execution).ConfigureAwait(false), "error"), "code");
                }
                catch(Exception e) when(e is JsonException or ArgumentException or InvalidOperationException) { }

                var delay = ProviderTransport.GetRetryAfter(response, _options.TimeProvider);
                return StructuredResult<T>.Failure(new()
                {
                    Kind = kind,
                    Message = $"Batch operation failed: {kind}.",
                    HttpStatusCode = response.StatusCode,
                    IsTransient = kind == StructuredErrorKind.ProviderUnavailable || kind == StructuredErrorKind.RateLimited && providerCode != "insufficient_quota",
                    RetryAfter = delay,
                }, execution.Metadata);
            }

            var value = await read(response).ConfigureAwait(false);
            execution.CheckCancellation();
            return StructuredResult<T>.Success(value, execution.Metadata);
        }
        catch(OperationCanceledException) when(!execution.Token.IsCancellationRequested)
        {
            return LocalFailure<T>(execution, StructuredErrorKind.TransportFailure, true);
        }
        catch(HttpRequestException)
        {
            return LocalFailure<T>(execution, StructuredErrorKind.TransportFailure, true);
        }
        catch(IOException)
        {
            return LocalFailure<T>(execution, StructuredErrorKind.TransportFailure, true);
        }
        catch(Exception e) when(e is JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return LocalFailure<T>(execution, StructuredErrorKind.InvalidResponse);
        }
    }

    async Task<JsonElement> ReadBatchEnvelope(HttpResponseMessage response, ProviderExecution execution)
    {
        using var document = await ProviderTransport.ReadJsonDocumentAsync(response, _options.MaxResponseBytes, execution).ConfigureAwait(false);
        return document.RootElement.Clone();
    }

    static string RemoteId(string id)
    {
        if(String.IsNullOrWhiteSpace(id))
            throw new ArgumentException("A remote ID is required.");

        return Uri.EscapeDataString(id);
    }

    static HttpContent JsonContent(object body) => new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
