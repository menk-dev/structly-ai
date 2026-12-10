namespace Structly.AI.Gemini;

/// <summary>Configuration for the Gemini Developer API.</summary>
public sealed class GeminiOptions : IStructuredUsageOptions
{
    /// <summary>The default hosting configuration section.</summary>
    public const string SectionName = "Gemini";
    /// <summary>Gets or sets the configured API key.</summary>
    public string? ApiKey { get; set; }
    /// <summary>Gets or sets whether GEMINI_API_KEY is read per execution when no client resolver or key is configured.</summary>
    public bool UseEnvironmentApiKey { get; set; }
    /// <summary>Gets or sets the client credential resolver, overriding the configured key and environment lookup.</summary>
    public Func<CancellationToken, ValueTask<string?>>? CredentialResolver { get; set; }
    /// <summary>Gets or sets the default model. Each task or request must select a model when this is omitted.</summary>
    public ModelSelection? DefaultModel { get; set; }
    /// <summary>Gets or sets named model profiles.</summary>
    public Dictionary<string, ModelSelection> Profiles { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Gets or sets the absolute HTTPS API directory ending in a slash.</summary>
    public Uri BaseAddress { get; set; } = new("https://generativelanguage.googleapis.com/v1beta/");
    /// <summary>Gets or sets the execution budget, including credential resolution and response processing.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(120);
    /// <summary>Gets or sets the default SSE inactivity budget for streaming calls. Per-call settings override it.</summary>
    public TimeSpan? InactivityTimeout { get; set; }
    /// <summary>Gets or sets the clock used for execution deadlines and retry dates.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
    /// <summary>Gets or sets the response size limit in bytes, including all SSE bytes when streaming.</summary>
    public int MaxResponseBytes { get; set; } = 16 * 1024 * 1024;
    /// <summary>Gets or sets the best-effort usage observer.</summary>
    public Func<StructuredUsageEvent, CancellationToken, ValueTask>? UsageObserver { get; set; }
}
