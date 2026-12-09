using Structly.AI.Providers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Structly.AI.Mistral;

public sealed partial class MistralClient
{
    static StructuredResult<T> Failure<T>(ProviderExecution execution, StructuredErrorKind kind,
        HttpStatusCode? status = null, TimeSpan? retryAfter = null)
        => execution.CreateFailure<T>(kind,
            transient: kind is StructuredErrorKind.RateLimited or StructuredErrorKind.ProviderUnavailable or
                StructuredErrorKind.TransportFailure or StructuredErrorKind.DeadlineExceeded or StructuredErrorKind.InactivityExceeded,
            status: status, retryAfter: retryAfter, message: "Mistral execution failed.");

    Task<StructuredResult<T>> RunOperation<T>(StructuredRequest request, string operation,
        Func<ProviderExecution, Task<StructuredResult<T>>> run, CancellationToken caller, string? schemaName = null)
        => ProviderExecution.RunAsync("Mistral", operation, request, _clock, _totalTimeout, _usageObserver, async execution =>
        {
            execution.CheckCancellation();
            var timeout = request.TotalTimeout ?? _totalTimeout;
            if(!ProviderExecution.ValidTimeout(timeout))
                return Failure<T>(execution, StructuredErrorKind.InvalidRequest);

            try
            {
                return await run(execution).ConfigureAwait(false);
            }
            catch(StructuredSchemaException)
            {
                return Failure<T>(execution, StructuredErrorKind.UnsupportedSchema);
            }
            catch(ArgumentException exception) when(exception.ParamName == nameof(StructuredRequest.Instructions))
            {
                return StructuredResult<T>.Failure(new()
                {
                    Kind = StructuredErrorKind.InvalidRequest,
                    Message = "Provide nonblank instructions on the task or request.",
                    Issues = [new("$.instructions", "InstructionsRequired", "Provide nonblank instructions on the task or request.")],
                }, execution.Metadata, execution.Warnings);
            }
            catch(ArgumentException)
            {
                return Failure<T>(execution, StructuredErrorKind.InvalidRequest);
            }
            catch(HttpRequestException)
            {
                return Failure<T>(execution, StructuredErrorKind.TransportFailure);
            }
            catch(IOException)
            {
                return Failure<T>(execution, StructuredErrorKind.TransportFailure);
            }
            catch(Exception exception) when(exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
            {
                return Failure<T>(execution, StructuredErrorKind.InvalidResponse);
            }
        }, caller, schemaName, (execution, kind, _) => Failure<T>(execution, kind));

    async Task<StructuredResult<T>> Send<T>(ProviderExecution execution, StructuredRequest request,
        Func<CancellationToken, ValueTask<string?>>? taskCredentials, HttpMethod method, string path, HttpContent? content,
        Func<HttpResponseMessage, Task<StructuredResult<T>>> read)
    {
        using var message = new HttpRequestMessage(method, new Uri(_baseAddress, path)) { Content = content };
        var (key, credentialFailure) = await ProviderTransport.ResolveCredentialAsync(
            execution, request.CredentialResolver ?? taskCredentials ?? _credentials).ConfigureAwait(false);
        if(credentialFailure is { } failureKind)
            return Failure<T>(execution, failureKind);

        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await execution.Await(_http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, execution.Token), response => response.Dispose()).ConfigureAwait(false);
        execution.Metadata = execution.Metadata with { ProviderRequestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null };
        if(!response.IsSuccessStatusCode)
            return Failure<T>(execution, ProviderTransport.ClassifyHttpStatus(response.StatusCode), response.StatusCode, ProviderTransport.GetRetryAfter(response, _clock));

        try
        {
            return await read(response).ConfigureAwait(false);
        }
        catch(Exception exception) when(exception is ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return Failure<T>(execution, StructuredErrorKind.InvalidResponse);
        }
    }

    Task<JsonDocument> ReadEnvelope(HttpResponseMessage response, ProviderExecution execution)
        => ProviderTransport.ReadJsonDocumentAsync(response, _maxResponseBytes, execution);

    static void RetainEnvelope(JsonElement root, StructuredRequest request, ProviderExecution execution)
        => execution.Metadata = execution.Metadata with
        {
            ResponseId = StringValue(root, "id"),
            ResolvedModel = StringValue(root, "model"),
            Usage = ReadUsage(root, execution.Warnings),
            RawResponse = request.CaptureRawResponse ? root : null,
        };
}
