namespace Structly.AI.Gemini;

/// <summary>Registers Gemini for hosting.</summary>
public static class GeminiProviderExtensions
{
    /// <summary>Registers Gemini with an optional deferred configuration callback.</summary>
    public static void ConfigureGeminiProvider(this AiProviderBuilder builder, Action<GeminiOptions>? configure = null)
        => builder.ConfigureProvider(new AiProviderDescriptor<GeminiClient, GeminiOptions>(GeminiOptions.SectionName, new GeminiClientFactory())
        {
            DisableAutomaticRedirects = true,
        }, configure);
}
