using System.Buffers.Binary;

internal sealed class GraphConflictException(string message) : Exception(message);

// Work on complete GIL 10.1 records. The first side can be the live canvas
// or the saved graph when a delayed WPF save arrives after an MCP edit.
internal static class GraphMerge
{
    private enum Scope { Record, Graph, Node }
    private enum Item { Node, Pin, Comment }
    private readonly record struct ItemKey(Item Kind, ulong First, ulong Second = 0)
    {
        public override string ToString() => Kind switch
        {
            Item.Node => $"节点 {First}",
            Item.Pin => $"引脚 {First}/{Second}",
            _ => $"自由注释 ({BitConverter.UInt32BitsToSingle((uint)First)}, {BitConverter.UInt32BitsToSingle((uint)Second)})"
        };
    }

    internal static byte[] Merge(byte[] baseline, byte[] current, byte[] proposed) =>
        MergeCore(baseline, current, proposed, projection: false);

    // Only for a view decoded from this exact stored record. The differences
    // between stored and previous are serializer defaults or hidden data, not
    // another editor's changes. Never use this mode to rebase a stale edit.
    internal static byte[] ApplyProjection(byte[] stored, byte[] previous, byte[] incoming)
    {
        if (Same(stored, previous)) return incoming;
        if (Same(previous, incoming)) return stored;
        return MergeCore(previous, stored, incoming, projection: true);
    }

    private static byte[] MergeCore(byte[] baseline, byte[] current, byte[] proposed, bool projection)
    {
        string path = "节点图";
        try
        {
            var key = LevelEdits.Key(baseline);
            path = $"节点图 {key.Family}/{key.Id}";
            if (LevelEdits.Key(current) != key || LevelEdits.Key(proposed) != key)
                throw new GraphConflictException($"{path} 的标识已变化，无法合并。");
            byte[] merged = MergeFields(Scope.Record, path, baseline, current, proposed, projection);
            CheckLinks(path, Wire.One(merged, 1));
            return merged;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        {
            throw new GraphConflictException($"{path} 的记录不完整或标识不唯一，无法合并。{ex.Message}");
        }
    }

    private static bool Same(byte[]? a, byte[]? b) =>
        a == null || b == null ? a == b : a.AsSpan().SequenceEqual(b);

    private static string Label(Scope scope, int field) => (scope, field) switch
    {
        (Scope.Graph, 1) => "图标识",
        (Scope.Graph, 2) => "图名称",
        (Scope.Graph, 6) => "图变量",
        (Scope.Graph, 7) => "依赖",
        (Scope.Node, 2) => "节点定义",
        (Scope.Node, 3) => "执行指令",
        (Scope.Node, 5) => "位置",
        (Scope.Node, 7) => "节点注释",
        _ => $"字段 {field}"
    };

    private static byte[] MergeFields(Scope scope, string path, byte[] baseline, byte[] current, byte[] proposed,
        bool projection)
    {
        if (Same(current, proposed) || Same(baseline, proposed)) return current;
        if (Same(baseline, current)) return proposed;

        // A drag edits a single position. Combining X from one drag and Y
        // from another would produce a position chosen by neither editor.
        int Group(int field) => scope == Scope.Node && field == 6 ? 5 : field;
        Dictionary<int, byte[]> Fields(byte[] msg) => Wire.Raw(msg).GroupBy(f => Group(f.Field))
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First().Bytes : Wire.Join(g.Select(f => f.Bytes).ToArray()));
        var before = Fields(baseline);
        var now = Fields(current);
        var next = Fields(proposed);
        // Slots are local to a definition. A pin made for the old definition
        // is not safe to transplant to a replacement node with the same ID.
        if (!projection && scope == Scope.Node && !Same(now.GetValueOrDefault(2), next.GetValueOrDefault(2)) &&
            !Same(now.GetValueOrDefault(4), next.GetValueOrDefault(4)))
        {
            bool Changed(Dictionary<int, byte[]> side, int field) =>
                !Same(before.GetValueOrDefault(field), side.GetValueOrDefault(field));
            if ((Changed(now, 2) && Changed(next, 4)) || (Changed(next, 2) && Changed(now, 4)))
                throw new GraphConflictException($"{path} 的节点定义与引脚同时变化，无法确认槽位对应关系。");
        }
        var changes = new Dictionary<int, byte[]>();
        foreach (int field in before.Keys.Union(next.Keys))
        {
            if (projection && scope == Scope.Record && field != 1) continue;
            byte[]? a = before.GetValueOrDefault(field);
            byte[]? b = now.GetValueOrDefault(field);
            byte[]? c = next.GetValueOrDefault(field);
            if (Same(a, c) || Same(b, c)) continue;
            if (Same(a, b)) { changes[field] = c ?? []; continue; }
            changes[field] = (scope, field) switch
            {
                (Scope.Record, 1) => Wire.Blob(1, MergeFields(Scope.Graph, path,
                    Wire.One(baseline, 1), Wire.One(current, 1), Wire.One(proposed, 1), projection)),
                (Scope.Graph, 3) => MergeItems(path, field, a, b, c, Item.Node, projection),
                (Scope.Graph, 5) => MergeItems(path, field, a, b, c, Item.Comment, projection),
                (Scope.Node, 4) => MergeItems(path, field, a, b, c, Item.Pin, projection),
                _ when projection => c ?? [],
                _ => throw new GraphConflictException($"{path} 的{Label(scope, field)}被双方修改，无法合并。")
            };
        }

        // Preserve the current layout and all untouched wire bytes, including
        // repeated unknown fields and fixed-width values.
        if (changes.Count == 0) return current;
        using var output = new MemoryStream();
        var written = new HashSet<int>();
        foreach (var (field, bytes) in Wire.Raw(current))
        {
            int group = Group(field);
            if (!changes.TryGetValue(group, out var edit)) output.Write(bytes);
            else if (written.Add(group)) output.Write(edit);
        }
        foreach (var (group, edit) in changes)
            if (!written.Contains(group)) output.Write(edit);
        return output.ToArray();
    }

    private static ItemKey Identify(Item kind, byte[] data)
    {
        if (kind == Item.Node) return new(kind, Proto.Number(data, 1));
        // f1 is the displayed slot within a kind. f2 can have a different
        // declaration index, and slot zero may be omitted in the key.
        if (kind == Item.Pin)
        {
            var key = Wire.One(data, 1);
            return new(kind, Wire.Num(key, 1), Wire.Num(key, 2));
        }
        // Free comments have no persistent ID. Use the same pair of float
        // bit patterns as WPF CommentView.CommentKey, never the array index.
        var fields = Wire.Raw(data).ToArray();
        uint Coordinate(int number)
        {
            byte[]? raw = fields.SingleOrDefault(f => f.Field == number).Bytes;
            if (raw == null) return 0;
            if (raw.Length != 5 || (raw[0] & 7) != 5) throw new InvalidDataException("自由注释坐标无效");
            return BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(1));
        }
        return new(kind, Coordinate(2), Coordinate(3));
    }

    private static Dictionary<ItemKey, byte[]> Index(string path, byte[]? message, int field, Item kind)
    {
        var items = new Dictionary<ItemKey, byte[]>();
        foreach (var item in Proto.Records(message ?? [], field))
        {
            var id = Identify(kind, item);
            if (!items.TryAdd(id, item))
                throw new GraphConflictException($"{path} 中的{id}重复，无法合并。");
        }
        return items;
    }

    private static byte[] MergeItems(string path, int field, byte[]? baseline, byte[]? current, byte[]? proposed,
        Item kind, bool projection)
    {
        var before = Index(path, baseline, field, kind);
        var now = Index(path, current, field, kind);
        var next = Index(path, proposed, field, kind);
        if (kind == Item.Comment)
        {
            // A move looks like a removal plus an addition. Shared origins
            // or destinations may be two incompatible moves of one comment.
            var currentRemoved = before.Keys.Except(now.Keys).ToHashSet();
            var proposedRemoved = before.Keys.Except(next.Keys).ToHashSet();
            var currentAdded = now.Keys.Except(before.Keys).ToHashSet();
            var proposedAdded = next.Keys.Except(before.Keys).ToHashSet();
            if ((currentRemoved.Overlaps(proposedRemoved) && !currentAdded.SetEquals(proposedAdded)) ||
                (currentAdded.Overlaps(proposedAdded) && !currentRemoved.SetEquals(proposedRemoved)))
                throw new GraphConflictException($"{path} 的自由注释同时移动或删除，无法确认对应关系。");
        }
        using var output = new MemoryStream();
        foreach (var id in now.Keys.Union(next.Keys))
        {
            byte[]? a = before.GetValueOrDefault(id);
            byte[]? b = now.GetValueOrDefault(id);
            byte[]? c = next.GetValueOrDefault(id);
            byte[]? result;
            if (Same(a, c) || Same(b, c)) result = b;
            else if (Same(a, b)) result = c;
            else if (a == null) throw new GraphConflictException($"{path} 双方同时新增了{id}，内容不同。");
            else if (projection && (b == null || c == null)) result = c;
            else if (b == null || c == null) throw new GraphConflictException($"{path} 的{id}被一方删除，另一方同时修改。");
            else if (kind == Item.Node) result = MergeFields(Scope.Node, $"{path} 的{id}", a, b, c, projection);
            else if (projection) result = Wire.MergeFields(b, a, c);
            else throw new GraphConflictException($"{path} 的{id}被双方修改，无法合并。");
            if (result != null) Proto.Blob(output, field, result);
        }
        return output.ToArray();
    }

    private static void CheckLinks(string path, byte[] graph)
    {
        var nodes = Index(path, graph, 3, Item.Node);
        foreach (var (id, node) in nodes)
        foreach (var (slot, pin) in Index($"{path} 的{id}", node, 4, Item.Pin))
        foreach (var link in Proto.Records(pin, 5))
        {
            ulong target = Proto.Number(link, 1);
            if (!nodes.ContainsKey(new(Item.Node, target)))
                throw new GraphConflictException($"{path} 的{id}、{slot}连到不存在的节点 {target}，无法合并。");
        }
    }
}
