using System.Text;

namespace Structly.AI;

/// <summary>Prepared immutable JSONL and manifest snapshots for submission and persistence.</summary>
public sealed class PreparedBatch
{
    readonly byte[] _jsonl;
    readonly string _manifest;

    /// <summary>Copies UTF-8 JSONL bytes and snapshots the manifest.</summary>
    public PreparedBatch(ReadOnlySpan<byte> jsonl, BatchManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        _jsonl = jsonl.ToArray();
        _manifest = manifest.ToJson();
    }

    /// <summary>Gets a fresh manifest snapshot; caller mutation does not affect preparation.</summary>
    public BatchManifest Manifest => BatchManifest.FromJson(_manifest);

    /// <summary>Gets the complete UTF-8 JSONL as text.</summary>
    public string Jsonl => Encoding.UTF8.GetString(_jsonl);

    /// <summary>Writes prepared UTF-8 JSONL and leaves the destination stream open.</summary>
    public ValueTask WriteJsonlAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return destination.WriteAsync(_jsonl, cancellationToken);
    }
}
