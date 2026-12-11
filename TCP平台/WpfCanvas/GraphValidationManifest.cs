using System.Buffers.Binary;
using System.IO;
using System.Text;

// Index only saved graph identities and node counts. All risk decisions use the live WPF models.
internal static class GraphValidationManifest
{
    internal sealed record Entry(string Name, int Nodes, ReadOnlyMemory<byte> GraphBody);
    private readonly record struct Field(int Tag, int Type, ulong Number, ReadOnlyMemory<byte> Data);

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
            if (family is not (20000 or 20003 or 20004 or 20005)) continue;
            uint id = checked((uint)key.Single(f => f is { Tag: 5, Type: 0 }).Number);
            string name = Encoding.UTF8.GetString(core.SingleOrDefault(f => f is { Tag: 2, Type: 2 }).Data.Span);
            result.Add((family, id), new(name, core.Count(f => f is { Tag: 3, Type: 2 }), bytes));
        }
        return result;
    }

    private static ReadOnlyMemory<byte> Body(ReadOnlyMemory<byte> data, int tag) =>
        Fields(data).Single(f => f.Tag == tag && f.Type == 2).Data;

    private static IEnumerable<Field> Fields(ReadOnlyMemory<byte> data)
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
