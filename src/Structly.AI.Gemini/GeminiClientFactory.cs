namespace Structly.AI.Gemini;

/// <summary>Constructs Gemini clients without resolving credentials during validation.</summary>
public sealed class GeminiClientFactory : IStructuredClientFactory<GeminiClient, GeminiOptions>
{
    /// <summary>Validates configuration without resolving credentials.</summary>
    public void Validate(GeminiOptions options)
    {
        using var http = new HttpClient();
        _ = Create(http, options);
    }

    /// <summary>Creates a client that snapshots the supplied options.</summary>
    public GeminiClient Create(HttpClient http, GeminiOptions options) => new(http, options);
}
