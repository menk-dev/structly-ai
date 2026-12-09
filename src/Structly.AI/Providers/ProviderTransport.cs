using System.Net;
using System.Text.Json;

namespace Structly.AI.Providers;

/// <summary>Shared credential validation, HTTP error classification and bounded stream helpers for provider clients.</summary>
public static class ProviderTransport
{
    /// <summary>Resolves and validates a credential string without leaking secrets or silently falling back.</summary>
    public static async Task<(string? Credential, StructuredErrorKind? Failure)> ResolveCredentialAsync(
        ProviderExecution execution, Func<CancellationToken, ValueTask<string?>>? resolver)
    {
        ArgumentNullException.ThrowIfNull(execution);
        string? credential;
        try
        {
            credential = resolver is null ? null : await execution.Await(resolver(execution.Token).AsTask()).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(execution.Token.IsCancellationRequested)
        {
            throw;
        }
        catch(Exception exception) when(exception is not OutOfMemoryException and not StackOverflowException)
        {
            return (null, StructuredErrorKind.Authentication);
        }

        if(String.IsNullOrWhiteSpace(credential))
            return (null, StructuredErrorKind.CredentialsMissing);

        if(credential.Any(c => c < 33 || c > 126))
            return (null, StructuredErrorKind.Authentication);

        return (credential, null);
    }

    /// <summary>Maps an HTTP failure status code to a sanitized error classification.</summary>
    public static StructuredErrorKind ClassifyHttpStatus(HttpStatusCode status) => (int)status switch
    {
        401 => StructuredErrorKind.Authentication,
        403 => StructuredErrorKind.PermissionDenied,
        429 => StructuredErrorKind.RateLimited,
        408 or >= 500 and <= 599 => StructuredErrorKind.ProviderUnavailable,
        _ => StructuredErrorKind.ProviderRejected,
    };

    /// <summary>Computes a nonnegative Retry-After delay using the configured clock, or null when absent.</summary>
    public static TimeSpan? GetRetryAfter(HttpResponseMessage response, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(clock);
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - clock.GetUtcNow() : (TimeSpan?)null);
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>Copies a stream up to the supplied byte ceiling under the execution budget.</summary>
    public static async Task CopyLimitedAsync(Stream source, Stream destination, long maxBytes, ProviderExecution execution)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(execution);
        var buffer = new byte[8192];
        long total = 0;
        int count;
        while((count = await execution.Await(source.ReadAsync(buffer, execution.Token).AsTask()).ConfigureAwait(false)) != 0)
        {
            total += count;
            if(total > maxBytes)
                throw new JsonException("Response size ceiling exceeded.");

            await execution.Await(destination.WriteAsync(buffer.AsMemory(0, count), execution.Token).AsTask()).ConfigureAwait(false);
        }
    }

    /// <summary>Reads and parses a JSON response envelope within the supplied byte ceiling.</summary>
    public static async Task<JsonDocument> ReadJsonDocumentAsync(HttpResponseMessage response, long maxBytes, ProviderExecution execution)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(execution);
        await using var source = await execution.Await(response.Content.ReadAsStreamAsync(execution.Token), stream => stream.Dispose()).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(source, buffer, maxBytes, execution).ConfigureAwait(false);
        return JsonDocument.Parse(buffer.ToArray());
    }
}
