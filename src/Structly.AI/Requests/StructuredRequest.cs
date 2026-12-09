namespace Structly.AI;

/// <summary>Per-call settings for typed provider execution.</summary>
public record StructuredRequest
{
    /// <summary>Gets the total execution budget, overriding task and client defaults (positive, at most 24 hours).</summary>
    public TimeSpan? TotalTimeout { get; init; }
    /// <summary>Gets the SSE inactivity budget; valid only with streaming.</summary>
    public TimeSpan? InactivityTimeout { get; init; }
    /// <summary>Gets whether to use SSE, independently of progress observation.</summary>
    public bool Stream { get; init; }
    /// <summary>Gets whether to request and expose reasoning summaries in metadata and streaming progress.</summary>
    public bool IncludeReasoningSummary { get; init; }
    /// <summary>Gets an ordered, best-effort streaming progress callback.</summary>
    public Func<StructuredProgress, CancellationToken, ValueTask>? Progress { get; init; }
    /// <summary>Gets a best-effort accounting callback overriding the client observer.</summary>
    public Func<StructuredUsageEvent, CancellationToken, ValueTask>? UsageObserver { get; init; }
    /// <summary>Gets nonblank text input, mutually exclusive with Messages.</summary>
    public string? Input { get; init; }
    /// <summary>Gets ordered messages, mutually exclusive with Input.</summary>
    public IReadOnlyList<StructuredMessage>? Messages { get; init; }
    /// <summary>Gets optional contract-derived output guidance.</summary>
    public OutputSpecificationOptions? OutputSpecification { get; init; }
    /// <summary>Gets runtime vocabularies, snapshotted at execution entry.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Vocabularies { get; init; }
    /// <summary>Gets model selection overriding task and client.</summary>
    public ModelSelection? ModelSelection { get; init; }
    /// <summary>Gets credentials overriding task and client without fallback.</summary>
    public Func<CancellationToken, ValueTask<string?>>? CredentialResolver { get; init; }
    /// <summary>Gets a positive output token cap.</summary>
    public int? MaxOutputTokens { get; init; }
    /// <summary>Gets a local correlation identifier.</summary>
    public string? CorrelationId { get; init; }
    /// <summary>Gets optional nonblank instructions replacing task instructions for this call. Typed execution and prewarming require nonblank instructions on the task or request.</summary>
    public string? Instructions { get; init; }
    /// <summary>Gets whether to retain the sensitive raw response envelope when supported by the provider.</summary>
    public bool CaptureRawResponse { get; init; }
    /// <summary>Gets whether to retain sensitive output text in result metadata.</summary>
    public bool CaptureOutputText { get; init; }
}
