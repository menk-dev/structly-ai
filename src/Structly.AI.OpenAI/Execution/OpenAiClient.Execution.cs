using Structly.AI.Providers;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient
{
    Task<StructuredResult<T>> RunOperation<T>(StructuredRequest request, string operation,
        Func<ProviderExecution, Task<StructuredResult<T>>> core, CancellationToken cancellationToken, string? schemaName = null)
        => ProviderExecution.RunAsync("openai", operation, request, _options.TimeProvider, _options.TotalTimeout,
            _options.UsageObserver, core, cancellationToken, schemaName);

    static StructuredResult<T> LocalFailure<T>(ProviderExecution execution, StructuredErrorKind kind, bool transient = false,
        IReadOnlyList<StructuredIssue>? issues = null)
        => execution.CreateFailure<T>(kind, transient, issues);

    static StructuredResult<T> InvalidOptions<T>(ProviderExecution execution) => LocalFailure<T>(execution, StructuredErrorKind.InvalidRequest,
        issues: [new("$", "RequestOptions", "Check input, model/profile, deadlines and provider options. Output guidance requires a valid ExampleJson or IncludeExample=false when a sample cannot be generated.")]);
}
