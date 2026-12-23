using System.Buffers.Binary;
using System.IO;
using System.Text;

// Index only saved graph identities and node counts. All risk decisions use the live WPF models.
internal static class GraphValidationManifest
{
    internal sealed record Entry(string Name, int Nodes, ReadOnlyMemory<byte> GraphBody, int Kind);
    internal readonly record struct Field(int Tag, int Type, ulong Number, ReadOnlyMemory<byte> Data);

    internal static uint CheckCompound(uint family, byte[] draft, byte[] implementation)
    {
        // WPF adds the implementation key and the interface-pin table when committing
        // a 21004 draft. Compare every other value, including all nodes and comments.
        var key = Fields(Body(implementation, 1)).ToArray();
        if (!key.Any(f => f is { Tag: 2, Type: 0 } && f.Number == family) ||
            !key.Any(f => f is { Tag: 3, Type: 0, Number: 21002 }))
            throw new InvalidDataException("原生复合图没有可核验的实现图。");
        var a = Fields(draft).Where(f => f.Tag is not (1 or 4)).ToArray();
        var b = Fields(implementation).Where(f => f.Tag is not (1 or 4)).ToArray();
        if (a.Length != b.Length || !a.Zip(b).All(pair =>
            pair.First.Tag == pair.Second.Tag && pair.First.Type == pair.Second.Type &&
            pair.First.Number == pair.Second.Number && pair.First.Data.Span.SequenceEqual(pair.Second.Data.Span)))
            throw new InvalidDataException("原生复合图草稿和实现图内容不一致，无法确认保存。");
        return checked((uint)key.Single(f => f is { Tag: 5, Type: 0 }).Number);
    }

    // Local TCP saves can retain fields the 7.2 WPF does not display. A full byte match
    // is conclusive. A mismatch must never be turned into a successful save receipt.
    internal static string? VerifySave(string path, uint family, uint id, byte[] expected, CancellationToken token)
    {
        var file = File.ReadAllBytes(path);
        if (file.Length < 24 || BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(16)) != file.Length - 24)
            throw new InvalidDataException("当前关卡 GIL 长度不正确。");
        foreach (var section in Fields(file.AsMemory(20, file.Length - 24)).Where(f => f is { Tag: 10, Type: 2 }))
        foreach (var item in Fields(section.Data).Where(f => f.Type == 2 && f.Tag is 1 or 4))
        {
            token.ThrowIfCancellationRequested();
            var bytes = Body(item.Data, 1);
            var key = Body(bytes, 1);
            if (!Fields(key).Any(f => f is { Tag: 2, Type: 0 } && f.Number == family) ||
                !Fields(key).Any(f => f is { Tag: 5, Type: 0 } && f.Number == id)) continue;
            return bytes.Span.SequenceEqual(expected)
                ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant() : null;
        }
        return null;
    }

    internal static Dictionary<(int Family, uint Id), Entry> Load(string? path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("未获得当前关卡路径。");
        var file = File.ReadAllBytes(path);
        if (file.Length < 24 || BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(16)) != file.Length - 24)
            throw new InvalidDataException("当前关卡 GIL 长度不正确。");
        var result = new Dictionary<(int Family, uint Id), Entry>();
        foreach (var section in Fields(file.AsMemory(20, file.Length - 24)).Where(f => f is { Tag: 10, Type: 2 }))
        foreach (var item in Fields(section.Data).Where(f => f.Type == 2 && f.Tag is 1 or 4))
        {
            token.ThrowIfCancellationRequested();
            var bytes = Body(item.Data, 1);
            var core = Fields(bytes).ToArray();
            var key = Fields(core.Single(f => f is { Tag: 1, Type: 2 }).Data).ToArray();
            int family = checked((int)key.Single(f => f is { Tag: 2, Type: 0 }).Number);
            // Mirrors the native cross-subgraph risk rule (server graphs only).
            // It is not a list of families supported by the canvas or save verification.
            if (family is not (20000 or 20003 or 20004 or 20005)) continue;
            uint id = checked((uint)key.Single(f => f is { Tag: 5, Type: 0 }).Number);
            string name = Encoding.UTF8.GetString(core.SingleOrDefault(f => f is { Tag: 2, Type: 2 }).Data.Span);
            int kind = checked((int)key.Single(f => f is { Tag: 3, Type: 0 }).Number);
            result.Add((family, id), new(name, core.Count(f => f is { Tag: 3, Type: 2 }), bytes, kind));
        }
        return result;
    }

    private static ReadOnlyMemory<byte> Body(ReadOnlyMemory<byte> data, int tag) =>
        Fields(data).Single(f => f.Tag == tag && f.Type == 2).Data;

    internal static IEnumerable<Field> Fields(ReadOnlyMemory<byte> data)
    {
        int i = 0;
        while (i < data.Length)
        {
            ulong head = Number(data, ref i);
            int tag = checked((int)(head >> 3)), type = (int)(head & 7);
            if (tag == 0) throw new InvalidDataException("无效的 GIL 字段号。");
            if (type == 0) { yield return new(tag, type, Number(data, ref i), default); continue; }
            int length = type switch { 1 => 8, 5 => 4, 2 => checked((int)Number(data, ref i)),
                _ => throw new InvalidDataException("不支持的 GIL 字段编码。") };
            if (length > data.Length - i) throw new InvalidDataException("GIL 字段不完整。");
            var payload = data.Slice(i, length);
            i += length;
            yield return new(tag, type, 0, payload);
        }
    }

    private static ulong Number(ReadOnlyMemory<byte> data, ref int position)
    {
        ulong value = 0;
        for (int shift = 0; shift <= 63 && position < data.Length; shift += 7)
        {
            byte b = data.Span[position++];
            if (shift == 63 && b > 1) break;
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("无效的 GIL 整数。");
    }
}
