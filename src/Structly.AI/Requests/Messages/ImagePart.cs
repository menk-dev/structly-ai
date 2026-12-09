using Structly.AI.Providers;

namespace Structly.AI;

/// <summary>An image URL or base64 data URL. The library never downloads it.</summary>
public sealed record ImagePart : ContentPart
{
    /// <summary>Creates a data URL from PNG, JPEG, WebP or GIF signatures. Signature detection does not decode or validate the entire image.</summary>
    public static ImagePart FromBytes(ReadOnlySpan<byte> bytes, string? contentType = null, ImageDetail detail = ImageDetail.Auto)
    {
        if(!Enum.IsDefined(detail))
            throw new ArgumentOutOfRangeException(nameof(detail));

        var detected = ImageValidation.DetectMediaType(bytes)
            ?? throw new ArgumentException("Expected PNG, JPEG, WebP or GIF image bytes.", nameof(bytes));
        if(contentType is not null && !String.Equals(contentType.Trim(), detected, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Content type must match the detected image format.", nameof(contentType));

        return new() { Url = $"data:{detected};base64,{Convert.ToBase64String(bytes)}", Detail = detail };
    }

    /// <summary>Gets an absolute HTTPS or PNG/JPEG/WebP/GIF base64 data URL.</summary>
    public required string Url { get; init; }
    /// <summary>Gets the requested image detail.</summary>
    public ImageDetail Detail { get; init; } = ImageDetail.Auto;
}
