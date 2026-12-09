using Structly.AI.Imaging;
using System.Diagnostics.CodeAnalysis;

namespace Structly.AI.Providers;

/// <summary>Shared image signature, data-URL and HTTPS URL validation helpers for providers.</summary>
public static class ImageValidation
{
    /// <summary>Detects PNG, JPEG, GIF or WebP media types from leading signature bytes.</summary>
    public static string? DetectMediaType(ReadOnlySpan<byte> bytes)
        => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
            : bytes.StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg"
            : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
            : bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8) ? "image/webp"
            : null;

    /// <summary>Returns whether leading signature bytes match the requested output image format.</summary>
    public static bool MatchesFormat(ReadOnlySpan<byte> bytes, ImageFormat format) => format switch
    {
        ImageFormat.Png => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        ImageFormat.Jpeg => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        ImageFormat.WebP => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
        _ => false,
    };

    /// <summary>Parses a base64 PNG, JPEG, WebP or GIF data URL into its media type and decoded bytes.</summary>
    public static bool TryParseDataUrl(string? url, [NotNullWhen(true)] out string? mediaType, [NotNullWhen(true)] out byte[]? bytes)
    {
        mediaType = null;
        bytes = null;
        if(url is null || !url.StartsWith("data:", StringComparison.Ordinal))
            return false;

        var comma = url.IndexOf(',');
        if(comma < 0)
            return false;

        mediaType = url[..comma] switch
        {
            "data:image/png;base64" => "image/png",
            "data:image/jpeg;base64" => "image/jpeg",
            "data:image/webp;base64" => "image/webp",
            "data:image/gif;base64" => "image/gif",
            _ => null,
        };
        if(mediaType is null)
            return false;

        try
        {
            var decoded = Convert.FromBase64String(url[(comma + 1)..]);
            if(decoded.Length == 0)
            {
                mediaType = null;
                return false;
            }

            bytes = decoded;
            return true;
        }
        catch(FormatException)
        {
            mediaType = null;
            return false;
        }
    }

    /// <summary>Returns whether the value is a valid HTTPS image URL or supported base64 image data URL.</summary>
    public static bool IsValidImageUrl(string? url)
    {
        if(String.IsNullOrWhiteSpace(url))
            return false;

        if(url.StartsWith("data:", StringComparison.Ordinal))
            return TryParseDataUrl(url, out _, out _);

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host.Length > 0 &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
    }
}
