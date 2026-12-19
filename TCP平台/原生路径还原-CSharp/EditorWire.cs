using System.Text.Json;

// Mirror the CN 7.3 reader's message boundaries. Wire type 2 alone cannot
// distinguish an embedded message from a string, a byte string or packed data.
internal static class EditorWire
{
    private sealed record Schema(Dictionary<int,int> Commands, Dictionary<int,int>[] Messages);
    private static readonly Schema Table = Load();
    private const int MaxDepth = 64;
    private static Schema Load()
    {
        using var stream = typeof(EditorWire).Assembly.GetManifestResourceStream("EditorWire73.json")
            ?? throw new InvalidOperationException("Missing EditorWire73.json");
        return JsonSerializer.Deserialize<Schema>(stream) ?? throw new InvalidDataException("Empty editor schema");
    }

    internal static void Check(int command, ReadOnlySpan<byte> data)
    {
        if (!Table.Commands.TryGetValue(command, out var root))
            throw new ArgumentOutOfRangeException(nameof(command));
        if (data.Length > 67108854) throw new InvalidDataException($"{command} 超出 TCP 单帧容量");
        Span<Step> path = stackalloc Step[MaxDepth];
        var reader = new Reader(data, path);
        try { reader.Visit(root, data.Length); }
        catch (InvalidDataException ex)
        {
            var fields = path[..reader.Depth];
            string where = command + string.Concat(fields.ToArray().Select(s => $".f{s.Field}"));
            // Snapshot.Group writes the document key first. Read it only for diagnostics.
            if (command == 1017 && fields.Length >= 2 && fields[0].Field == 1 && fields[1].Field == 3)
            {
                var doc = data[fields[1].Start..fields[1].End];
                try
                {
                    var key = Proto.Records(doc.ToArray(),1).First();
                    where += $" (文档 ID={Wire.Num(key,4)} 类型={Wire.Num(key,2)}/{Wire.Num(key,3)})";
                }
                catch (Exception e) when (e is InvalidDataException or InvalidOperationException or OverflowException) { }
            }
            throw new InvalidDataException($"{where} 偏移 {reader.Offset}: {ex.Message}", ex);
        }
    }

    private readonly record struct Step(int Field, int Start, int End);
    private ref struct Reader(ReadOnlySpan<byte> data, Span<Step> path)
    {
        private readonly ReadOnlySpan<byte> bytes = data;
        private readonly Span<Step> steps = path;
        internal int Depth;
        internal int Offset;
        private int cursor;

        private ulong Read(int end)
        {
            ulong n = 0;
            for (int shift = 0; shift <= 63 && cursor < end; shift += 7)
            {
                byte b = bytes[cursor++];
                if (shift == 63 && b > 1) throw new InvalidDataException("varint 溢出");
                n |= (ulong)(b & 127) << shift;
                if (b < 128) return n;
            }
            throw new InvalidDataException("varint 截断");
        }

        internal void Visit(int type, int end, int group = 0)
        {
            var fields = type < 0 ? null : Table.Messages[type];
            while (cursor < end)
            {
                Offset = cursor;
                ulong tag = Read(end);
                if (tag < 8) throw new InvalidDataException("非法字段号 0 (invalid tag)");
                if (tag > uint.MaxValue) throw new InvalidDataException("字段号溢出");
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (wire == 0) { Read(end); continue; }
                if (wire is 1 or 5)
                {
                    cursor += wire == 1 ? 8 : 4;
                    if (cursor > end) throw new InvalidDataException($"f{field} 定长字段截断");
                    continue;
                }
                if (wire == 4)
                {
                    if (field != group) throw new InvalidDataException("分组结束标记不匹配");
                    return;
                }
                if (wire == 3)
                {
                    if (Depth >= MaxDepth - 1) throw new InvalidDataException("分组嵌套过深");
                    steps[Depth++] = new(field, cursor, end);
                    Visit(-1, end, field);
                    Depth--;
                    continue;
                }
                if (wire != 2) throw new InvalidDataException($"f{field} 非法 wire type {wire}");
                ulong length = Read(end);
                if (length > (ulong)(end - cursor)) throw new InvalidDataException($"f{field} 长度越界");
                int limit = cursor + (int)length;
                if (fields == null || !fields.TryGetValue(field, out int target))
                {
                    cursor = limit; // Includes unknown length-delimited fields. Keep the original bytes.
                    continue;
                }
                if (target < 0)
                {
                    if (target == -1) while (cursor < limit) Read(limit);
                    else if ((int)length % -target != 0) throw new InvalidDataException($"f{field} 打包字段截断");
                    cursor = limit;
                    continue;
                }
                if (Depth >= MaxDepth) throw new InvalidDataException("消息嵌套超过 64 层");
                steps[Depth++] = new(field, cursor, limit);
                Visit(target, limit);
                Depth--;
            }
            if (group != 0) throw new InvalidDataException("分组未结束");
        }
    }
}
