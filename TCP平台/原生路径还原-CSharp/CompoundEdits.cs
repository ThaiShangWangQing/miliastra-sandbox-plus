using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    // The definition key (22001) and its implementation key (21002) are independent.
    // Only the former is referenced by calling nodes. Both can share the same numeric ID.
    private sealed record CompoundEntry(byte[] Record, InstructionKey Key, InstructionKey Graph)
    {
        public byte[] Body => Wire.One(Record, 1);
    }

    private static IEnumerable<CompoundEntry> Compounds(byte[] section)
    {
        foreach (var row in Proto.Records(section, 2))
        {
            var node = Wire.One(row, 1);
            if (!Proto.Records(node, 107).Any(meta => Wire.Num(meta, 1) == 1000)) continue;
            var header = Wire.One(node, 4);
            var graph = Proto.Records(header, 4).SingleOrDefault();
            if (graph != null && Wire.Num(graph, 3) == 21002)
                yield return new(row, InstructionKey.From(Wire.One(header, 1)), InstructionKey.From(graph));
        }
    }

    private static IEnumerable<byte[]> AllGraphs(byte[] section) =>
        Proto.Records(section, 1).Concat(Proto.Records(section, 4));

    private static bool CallsCompound(byte[] node, InstructionKey key) =>
        Proto.Records(node, 2).Concat(Proto.Records(node, 3)).Any(k => InstructionKey.From(k) == key);

    private static bool HasCallers(byte[] section, InstructionKey key) =>
        AllGraphs(section).Any(row => Proto.Records(Wire.One(row, 1), 3).Any(node => CallsCompound(node, key)));

    private static byte[] Implementation(byte[] section, InstructionKey key) =>
        Proto.Records(section, 4).SingleOrDefault(r => InstructionKey.From(GraphHeader(r)) == key)
        ?? throw new InvalidDataException($"复合实现图 {key.Id} 未登记");

    private static byte[] CompoundText(JsonNode args, string field)
    {
        var value = McpControl.Text(args, field);
        if (field == "name" && (string.IsNullOrWhiteSpace(value) || value.Length > 30))
            throw new InvalidDataException("名称必须为 1 到 30 个字符");
        return Encoding.UTF8.GetBytes(value);
    }

    private static byte[] EditCompound(byte[] root, string op, JsonNode args, JsonObject output,
        HashSet<(ulong Family, ulong Id)> touched)
    {
        ulong Id(string key) => uint.Parse(McpControl.Text(args, key), NumberStyles.None, CultureInfo.InvariantCulture);
        var section = Wire.One(root, 10);
        if (op == "graph.properties.set")
        {
            var key = (Id("family"), Id("id"));
            var record = Proto.Records(section, 1).SingleOrDefault(r => Key(r) == key)
                ?? throw new InvalidDataException("普通节点图不存在；复合节点名称应通过 compound.edit 修改");
            if (args["name"] == null && args["filterInterval"] == null)
                throw new InvalidDataException("未提供图属性");
            var graph = Wire.One(record, 1);
            if (args["name"] != null) graph = SetText(graph, 2, CompoundText(args, "name"));
            if (args["filterInterval"] != null)
            {
                // WPF vmFilterInterval uses L5q0AaWwPFy and mA30AegEZEw as its bounds.
                var interval = args["filterInterval"]!.GetValue<float>();
                if (key.Item1 is not (20001 or 20006) || !float.IsFinite(interval) || interval < 0.03f || interval > 999999f)
                    throw new InvalidDataException("过滤器节点图的执行间隔须为 0.03 到 999999 秒");
                byte[] field = [0xad, 0x06, 0, 0, 0, 0]; // tag 101, fixed32
                BinaryPrimitives.WriteSingleLittleEndian(field.AsSpan(2), interval);
                var previous = Wire.Raw(graph).Where(f => f.Field == 101).SelectMany(f => f.Bytes).ToArray();
                graph = Wire.MergeFields(graph, previous, field);
            }
            var updated = Wire.Edit(record, 1, _ => graph);
            section = Wire.Edit(section, 1, r => Key(r) == key ? updated : r);
            touched.Add(key);
            return ReplaceSection(root, 10, section);
        }

        var entries = Compounds(section).ToArray();
        bool create = op is "compound.create" or "compound.extract";
        CompoundEntry? current = create ? null : entries.SingleOrDefault(e => e.Key.Id == Id("id"))
            ?? throw new InvalidDataException("找不到该复合节点定义");
        if (current != null && (current.Key.Family != 20000 || current.Graph.Family != 20000))
            throw new InvalidDataException("只能编辑服务器复合节点");
        byte[]? name = args["name"] == null ? null : CompoundText(args, "name");
        if (name != null && entries.Any(e => e != current && Proto.Records(e.Body, 200).Any(n => n.AsSpan().SequenceEqual(name))))
            throw new InvalidDataException("复合节点名称已存在");

        if (create)
        {
            static ulong Next(IEnumerable<ulong> ids)
            {
                var next = ids.Where(i => i >= 0x60000000 && i < 0x60400000)
                    .DefaultIfEmpty(0x60000000UL).Max() + 1;
                return next < 0x60400000 ? next : throw new InvalidDataException("复合节点编号已用完");
            }
            var graphId = Next(AllGraphs(section).Select(r => Key(r).Id));
            var nodeId = Next(Proto.Records(section, 2).Select(r => Wire.Num(Wire.One(DefinitionHeader(r), 1), 5)));
            static byte[] MakeKey(ulong domain, ulong kind, ulong id) => Wire.Join(
                Wire.UInt(1, domain), Wire.UInt(2, 20000), Wire.UInt(3, kind), Wire.UInt(5, id));
            var defKey = MakeKey(10001, 22001, nodeId);
            var implKey = MakeKey(10000, 21002, graphId);
            byte[] header = Wire.Join(Wire.Blob(1, defKey), Wire.Blob(2, defKey), Wire.Blob(4, implKey));
            byte[] definition = Wire.Join(Wire.Blob(4, header), Wire.Blob(107, Wire.UInt(1, 1000)),
                Wire.Blob(200, name ?? throw new InvalidDataException("缺少复合节点名称")), Wire.UInt(203, 6));
            if (args["description"] != null) definition = SetText(definition, 201, CompoundText(args, "description"));
            byte[] graph = Wire.Blob(1, implKey);
            if (op == "compound.extract")
                section = ExtractCompound(section, args, output, defKey, ref graph, ref definition, touched);
            if (!Proto.Records(section, 3).Any())
            {
                var category = Wire.Join(Wire.UInt(1, 2), Wire.Blob(2, Wire.Blob(1, "复合节点"u8.ToArray())));
                section = Wire.Join(section, Wire.Blob(3, category));
            }
            section = Wire.Join(section, Wire.Blob(2, Wire.Blob(1, definition)), Wire.Blob(4, Wire.Blob(1, graph)));
            current = new(Wire.Blob(1, definition), InstructionKey.From(defKey), InstructionKey.From(implKey));
        }
        else if (current != null)
        {
            var graph = Implementation(section, current.Graph);
            var definition = current.Body;
            switch (op)
            {
                case "compound.delete":
                    if (HasCallers(section, current.Key))
                        throw new InvalidDataException("复合节点仍被使用，请先通过 compound.references 核对并移除调用");
                    section = Wire.Edit(section, 2, r => IsDefinition(r, current.Key) ? null : r);
                    if (!entries.Any(e => e != current && e.Graph == current.Graph))
                        section = Wire.Edit(section, 4, r => InstructionKey.From(GraphHeader(r)) == current.Graph ? null : r);
                    break;
                case "compound.edit":
                    if (name == null && args["description"] == null && args["pins"] == null)
                        throw new InvalidDataException("请提供名称、说明或引脚表");
                    if (name != null) definition = SetText(definition, 200, name);
                    if (args["description"] != null) definition = SetText(definition, 201, CompoundText(args, "description"));
                    if (args["pins"] is JsonArray pins)
                    {
                        var inner = Wire.One(graph, 1);
                        var edited = RebuildPorts(section, pins, definition, inner);
                        section = RewireCompoundCalls(section, current.Key, definition, edited.Definition, touched);
                        definition = edited.Definition;
                        section = Wire.Edit(section, 4, row => InstructionKey.From(GraphHeader(row)) == current.Graph
                            ? Wire.Edit(row, 1, _ => edited.Graph) : row);
                    }
                    section = UpdateDefinition(section, current.Key, definition);
                    break;
                case "compound.bind":
                    var targetId = Id("implementationId");
                    var target = Proto.Records(section, 4).SingleOrDefault(r => Key(r) == (20000UL, targetId))
                        ?? throw new InvalidDataException("未找到目标实现图");
                    var targetKey = InstructionKey.From(GraphHeader(target));
                    if (targetKey.Type != 21002 || targetKey.Domain != 10000)
                        throw new InvalidDataException("目标不是服务器复合实现图");
                    if (targetKey == current.Graph) break;
                    var other = entries.SingleOrDefault(e => e.Graph == targetKey);
                    if (other != null)
                    {
                        if (args["swap"]?.GetValue<bool>() != true)
                            throw new InvalidDataException("实现图已绑定其他定义，需显式传入 swap=true 交换");
                        if (!SameInterface(definition, other.Body))
                            throw new InvalidDataException("两份复合定义的虚拟引脚接口不兼容");
                        section = Bind(section, other, GraphHeader(graph));
                        touched.Add((other.Graph.Family, other.Graph.Id));
                    }
                    else
                    {
                        CheckBinding(section, definition, Wire.One(target, 1));
                    }
                    section = Bind(section, current, GraphHeader(target));
                    current = current with { Graph = targetKey };
                    break;
                default:
                    throw new InvalidDataException("未知复合节点操作");
            }
        }
        if (current == null) throw new InvalidDataException("未确定复合节点定义");
        output["id"] = current.Key.Id.ToString(CultureInfo.InvariantCulture);
        output["family"] = current.Graph.Family.ToString(CultureInfo.InvariantCulture);
        output["implementationId"] = current.Graph.Id.ToString(CultureInfo.InvariantCulture);
        output["definitionKeyBase64"] = Convert.ToBase64String(Wire.One(DefinitionHeader(current.Record), 1));
        if (op != "compound.delete") touched.Add((current.Graph.Family, current.Graph.Id));
        return ReplaceSection(root, 10, section);
    }

    private static bool IsDefinition(byte[] row, InstructionKey key) =>
        InstructionKey.From(Wire.One(DefinitionHeader(row), 1)) == key;

    private static byte[] UpdateDefinition(byte[] section, InstructionKey key, byte[] definition) =>
        Wire.Edit(section, 2, r => IsDefinition(r, key) ? Wire.Edit(r, 1, _ => definition) : r);

    private static byte[] Bind(byte[] section, CompoundEntry entry, byte[] key) =>
        UpdateDefinition(section, entry.Key, Wire.Edit(entry.Body, 4, h => Wire.Edit(h, 4, _ => key)));

    private static void ValidateCompoundCalls(byte[] section, HashSet<(ulong Family, ulong Id)> touched)
    {
        var entries = Compounds(section).ToDictionary(e => e.Key);
        var impl = Proto.Records(section, 4).ToDictionary(r => InstructionKey.From(GraphHeader(r)));
        if (!impl.Keys.Any(k => touched.Contains((k.Family, k.Id)))) return;
        var done = new HashSet<InstructionKey>();
        var path = new HashSet<InstructionKey>();
        void Visit(InstructionKey key)
        {
            if (done.Contains(key)) return;
            if (!path.Add(key)) throw new InvalidDataException($"复合节点循环调用实现图 {key.Id}");
            if (!impl.TryGetValue(key, out var record)) throw new InvalidDataException($"缺失实现图 {key.Id}");
            var graph = Wire.One(record, 1);
            var nodes = Proto.Records(graph, 3).ToDictionary(n => Wire.Num(n, 1));
            foreach (var binding in Proto.Records(graph, 4))
                if (!nodes.ContainsKey(Wire.Num(binding, 2)))
                    throw new InvalidDataException("虚拟引脚仍指向已移除节点，请同时更新复合引脚");
            foreach (var node in nodes.Values)
                foreach (var call in Proto.Records(node, 2))
                    if (entries.TryGetValue(InstructionKey.From(call), out var entry)) Visit(entry.Graph);
            path.Remove(key);
            done.Add(key);
        }
        foreach (var key in impl.Keys.Where(k => touched.Contains((k.Family, k.Id)))) Visit(key);
    }
}
