using Structly.AI.Embeddings;
using Structly.AI.Imaging;
using Structly.AI.Providers;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient : IStructuredClient, ITextClient, IConversationClient, IEmbeddingClient, IImageClient
{
    static readonly OpenAiResponseOptions _defaultResponseOptions = new();

    static OpenAiResponseOptions ResponseOptions(StructuredRequest request) => (request as OpenAiRequest)?.OpenAi ?? _defaultResponseOptions;

    readonly HttpClient _http;
    readonly OpenAiClientOptions _options;
    readonly Dictionary<string, ModelSelection> _profiles;

    /// <summary>Snapshots and validates configuration without resolving credentials.</summary>
    public OpenAiClient(HttpClient httpClient, OpenAiClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Profiles);
        ArgumentNullException.ThrowIfNull(options.CacheCompatibility);
        ProviderSettings.ValidateTransport(options.BaseAddress, options.TimeProvider, options.TotalTimeout,
            options.InactivityTimeout, options.MaxResponseBytes, options.MaxImageResponseBytes);

        _profiles = ProviderSettings.SnapshotProfiles(options.Profiles, allowReasoning: true);
        if(options.DefaultModel is not null)
            SelectModel(options.DefaultModel);

        var embeddingProfiles = ProviderSettings.SnapshotProfiles(options.EmbeddingProfiles, allowReasoning: false);
        var imageProfiles = ProviderSettings.SnapshotProfiles(options.ImageProfiles, allowReasoning: false);
        var decisionProfiles = ProviderSettings.SnapshotProfiles(options.DecisionProfiles, allowReasoning: false);
        if(options.DefaultDecisionModel is { } decision)
        {
            var selected = SelectModel(decision, decisionProfiles);
            if(selected.ReasoningEffort is not null)
                throw new ArgumentException("Decisions do not support reasoning settings.", nameof(options));
        }

        var compatibility = new Dictionary<string, OpenAiCacheCompatibility>(options.CacheCompatibility, StringComparer.Ordinal);
        if(compatibility.Any(x => String.IsNullOrWhiteSpace(x.Key) || !Enum.IsDefined(x.Value)))
            throw new ArgumentException("Invalid cache compatibility configuration.", nameof(options));

        _http = httpClient;
        _options = options with
        {
            Profiles = new System.Collections.ObjectModel.ReadOnlyDictionary<string, ModelSelection>(_profiles),
            EmbeddingProfiles = new System.Collections.ObjectModel.ReadOnlyDictionary<string, ModelSelection>(embeddingProfiles),
            ImageProfiles = new System.Collections.ObjectModel.ReadOnlyDictionary<string, ModelSelection>(imageProfiles),
            DecisionProfiles = new System.Collections.ObjectModel.ReadOnlyDictionary<string, ModelSelection>(decisionProfiles),
            CacheCompatibility = new System.Collections.ObjectModel.ReadOnlyDictionary<string, OpenAiCacheCompatibility>(compatibility),
        };
    }

    ModelSelection SelectModel(ModelSelection? selection, IReadOnlyDictionary<string, ModelSelection>? profiles = null)
        => ProviderSettings.SelectModel(selection, profiles ?? _profiles);
}
