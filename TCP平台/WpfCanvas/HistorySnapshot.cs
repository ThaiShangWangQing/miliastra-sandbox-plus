using System.IO;
using System.IO.Compression;

// Only serialize graph messages into this type, never live WPF objects.
// Avoid pointless copying of small or incompressible records.
internal sealed class HistorySnapshot
{
    private readonly byte[] data;
    private readonly int originalLength;
    internal int StoredBytes => data.Length;

    internal HistorySnapshot(byte[] body)
    {
        originalLength = body.Length;
        data = body;
        if (body.Length < 16 * 1024) return;
        using var stream = new MemoryStream();
        using (var deflate = new BrotliStream(stream, CompressionLevel.Fastest, true))
            deflate.Write(body);
        if (stream.Length < body.Length) data = stream.ToArray();
    }

    internal byte[] Read()
    {
        if (data.Length == originalLength) return data;
        var body = GC.AllocateUninitializedArray<byte>(originalLength);
        if (!BrotliDecoder.TryDecompress(data, body, out int count) || count != originalLength)
            throw new InvalidDataException("无法还原节点图历史记录。");
        return body;
    }
}
