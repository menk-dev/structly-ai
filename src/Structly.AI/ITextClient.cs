namespace Structly.AI;

/// <summary>Generates free text through a provider.</summary>
public interface ITextClient
{
    /// <summary>Generates free text without an output schema.</summary>
    Task<StructuredResult<string>> GenerateTextAsync(TextRequest request, CancellationToken cancellationToken = default);
}
