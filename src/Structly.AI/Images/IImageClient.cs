namespace Structly.AI.Imaging;

/// <summary>Generates images through a provider.</summary>
public interface IImageClient
{
    /// <summary>Generates validated images in provider order.</summary>
    Task<StructuredResult<IReadOnlyList<GeneratedImage>>> GenerateImagesAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default);
}
