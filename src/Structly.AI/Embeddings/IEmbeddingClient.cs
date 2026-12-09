namespace Structly.AI.Embeddings;

/// <summary>Computes float embeddings through a provider.</summary>
public interface IEmbeddingClient
{
    /// <summary>Embeds one text batch and returns immutable finite vectors in input order.</summary>
    Task<StructuredResult<IReadOnlyList<IReadOnlyList<float>>>> EmbedAsync(EmbeddingRequest request, CancellationToken cancellationToken = default);
}
