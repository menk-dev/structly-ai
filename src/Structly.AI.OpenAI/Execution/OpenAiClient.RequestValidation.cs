using Structly.AI.Providers;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient
{
    static void ValidateCommonRequest(StructuredRequest request)
    {
        if(ResponseOptions(request) is null || request.TotalTimeout is { } total && !ProviderExecution.ValidTimeout(total))
            throw new ArgumentException("Invalid deadlines/provider options.");

        if(ResponseOptions(request).IdempotencyKey is { } key && (String.IsNullOrWhiteSpace(key) || key.Any(c => c < 32 || c > 126)))
            throw new ArgumentException("Invalid idempotency header.");

        if(ResponseOptions(request).Metadata is { } metadata && (metadata.Count > 16 || metadata.Any(x =>
            String.IsNullOrWhiteSpace(x.Key) || x.Key.Length > 64 || x.Value is null || x.Value.Length > 512)))
            throw new ArgumentException("Invalid provider metadata.");
    }
}
