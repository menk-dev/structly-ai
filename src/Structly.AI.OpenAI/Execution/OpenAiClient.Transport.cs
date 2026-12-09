using Structly.AI.Providers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient
{
    async Task<StructuredResult<T>> Send<T>(Dictionary<string, object?> payload, string endpoint,
        StructuredRequest request, ProviderExecution execution,
        Func<CancellationToken, ValueTask<string?>>? taskCredential,
        Func<JsonElement, ValueTask<StructuredResult<T>>> process)
    {
        var cancellationToken = execution.Token;
        var warnings = execution.Warnings;
        StructuredResult<T> Fail(StructuredErrorKind kind, bool transient = false, HttpStatusCode? status = null, TimeSpan? retry = null)
            => execution.CreateFailure<T>(kind, transient, status: status, retryAfter: retry);

        execution.CheckCancellation();
        var (credential, credentialFailure) = await ProviderTransport.ResolveCredentialAsync(
            execution, request.CredentialResolver ?? taskCredential ?? _options.CredentialResolver).ConfigureAwait(false);
        if(credentialFailure is { } failureKind)
            return Fail(failureKind);

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseAddress, endpoint));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if(ResponseOptions(request).IdempotencyKey is { } idempotency)
            message.Headers.Add("Idempotency-Key", idempotency);

        message.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        execution.CheckCancellation();
        await execution.Progress(new() { Kind = StructuredProgressKind.Started }).ConfigureAwait(false);
        execution.CheckCancellation();
        try
        {
            using var response = await execution.Await(_http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken), value => value.Dispose()).ConfigureAwait(false);
            execution.Metadata = execution.Metadata with { ProviderRequestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null };
            using var stream = await execution.Await(response.Content.ReadAsStreamAsync(cancellationToken), value => value.Dispose()).ConfigureAwait(false);
            JsonDocument document;
            try
            {
                if(request.Stream && response.IsSuccessStatusCode)
                {
                    if(response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                        return LocalFailure<T>(execution, StructuredErrorKind.InvalidResponse,
                            issues: [new("$", "ContentType", "Expected text/event-stream for a streamed request.")]);

                    document = await ReadEvents(stream, request, execution).ConfigureAwait(false);
                }
                else
                {
                    var limit = endpoint == "images/generations" ? _options.MaxImageResponseBytes : _options.MaxResponseBytes;
                    using var buffer = new MemoryStream();
                    await ProviderTransport.CopyLimitedAsync(stream, buffer, limit, execution).ConfigureAwait(false);
                    document = JsonDocument.Parse(buffer.ToArray());
                }
            }
            catch(JsonException)
            {
                return response.IsSuccessStatusCode ? Fail(StructuredErrorKind.InvalidResponse) : HttpFailure(null);
            }

            using(document)
            {
                var root = document.RootElement;
                execution.Metadata = execution.Metadata with
                {
                    ResponseId = Text(root, "id") ?? execution.Metadata.ResponseId,
                    ResolvedModel = Text(root, "model") ?? execution.Metadata.ResolvedModel,
                    RawResponse = request.CaptureRawResponse || ResponseOptions(request).CaptureRawResponse ? root : null,
                    Usage = ParseUsage(root, warnings),
                    CacheDiagnostics = ParseCacheDiagnostics(root, warnings),
                };
                if(!response.IsSuccessStatusCode)
                    return HttpFailure(Text(Property(root, "error"), "code"));

                execution.CheckCancellation();
                var result = await process(root).ConfigureAwait(false);
                execution.CheckCancellation();
                return result;
            }

            StructuredResult<T> HttpFailure(string? code)
            {
                var kind = ProviderTransport.ClassifyHttpStatus(response.StatusCode);
                var delay = ProviderTransport.GetRetryAfter(response, _options.TimeProvider);
                return Fail(kind, kind == StructuredErrorKind.ProviderUnavailable || kind == StructuredErrorKind.RateLimited && code != "insufficient_quota",
                    response.StatusCode, delay);
            }
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested)
        {
            return Fail(StructuredErrorKind.TransportFailure, true);
        }
        catch(HttpRequestException)
        {
            return Fail(StructuredErrorKind.TransportFailure, true);
        }
        catch(IOException)
        {
            return Fail(StructuredErrorKind.TransportFailure, true);
        }
    }
}
