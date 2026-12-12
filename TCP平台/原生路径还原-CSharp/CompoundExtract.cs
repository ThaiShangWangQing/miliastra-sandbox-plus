using System.Globalization;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    // Flow edges are stored on the source output and data edges on the receiving input.
    // Each crossing is moved once, retaining both endpoint keys and the link direction.
    private static byte[] ExtractCompound(byte[] section, JsonNode args, JsonObject output, byte[] defKey,
        ref byte[] implementation, ref byte[] definition, HashSet<(ulong Family, ulong Id)> touched)
    {
        ulong family = uint.Parse(McpControl.Text(args, "family"), CultureInfo.InvariantCulture);
        ulong graphId = uint.Parse(McpControl.Text(args, "id"), CultureInfo.InvariantCulture);
        if (family is not (20000 or 20003 or 20004 or 20005))
            throw new InvalidDataException("复合节点只允许从服务器节点图提取");
        var record = Proto.Records(section, 1).SingleOrDefault(r => Key(r) == (family, graphId))
            ?? throw new InvalidDataException("找不到待封装的普通节点图");
        if (Wire.Num(GraphHeader(record), 3) != 21001) throw new InvalidDataException("只能从普通节点图封装");
        var graph = Wire.One(record, 1);
        var nodes = CompoundNodes(graph);
        var selected = new HashSet<ulong>();
        foreach (var value in args["nodeIds"]?.AsArray() ?? throw new InvalidDataException("缺少节点集合"))
        {
            ulong id = uint.Parse(value!.GetValue<string>(), CultureInfo.InvariantCulture);
            if (!selected.Add(id) || !nodes.TryGetValue(id, out var node))
                throw new InvalidDataException($"节点 {id} 重复或不存在");
            var config = NodeConfig(section, node);
            if (config != null && Wire.Num(config, 203) == 2)
                throw new InvalidDataException($"事件入口节点 {id} 需要保留在外部图中");
        }
        if (selected.Count == 0) throw new InvalidDataException("请选择需要封装的节点");
        ulong callId = nodes.Keys.Max() + 1;
        if (callId > uint.MaxValue) throw new InvalidDataException("当前图内节点编号已用尽");
        var virtualPins = new Dictionary<Endpoint, ExposedPort>();
        var externalLinks = new Dictionary<Port, List<byte[]>>();
        ulong nextVersion = NextPinVersion(section);
        ExposedPort Expose(Endpoint endpoint)
        {
            if (virtualPins.TryGetValue(endpoint, out var existing)) return existing;
            ulong kind = endpoint.Pin.Kind;
            var index = (ulong)virtualPins.Values.Count(p => p.Pin.Kind == kind);
            var type = PortType(section, nodes[endpoint.Node], endpoint.Pin);
            string name = kind switch { 3 => $"输入{index + 1}", 4 => $"输出{index + 1}", _ => "" };
            var port = new ExposedPort(new(kind, index), name, type, nextVersion++, [endpoint]);
            virtualPins.Add(endpoint, port);
            return port;
        }

        byte[] Rewire(byte[] node)
        {
            ulong id = Wire.Num(node, 1);
            bool moving = selected.Contains(id);
            return Wire.Edit(node, 4, pin =>
            {
                if (!Proto.Records(pin, 5).Any()) return pin;
                var ownPin = Port.Read(Wire.One(pin, 1));
                return Wire.Edit(pin, 5, link =>
                {
                    var peer = Wire.Num(link, 1);
                    if (!nodes.ContainsKey(peer)) throw new InvalidDataException($"连线指向不存在的节点 {peer}");
                    if (moving == selected.Contains(peer)) return link;
                    var peerPin = Port.Read(Wire.One(link, 2));
                    if ((ownPin.Kind, peerPin.Kind) is not ((2, 1) or (3, 4)))
                        throw new InvalidDataException("跨边界连线的方向不符合执行或数据引脚约定");
                    if (moving)
                    {
                        var port = Expose(new(id, ownPin)).Pin;
                        if (!externalLinks.TryGetValue(port, out var links)) externalLinks[port] = links = [];
                        links.Add(link);
                        return null;
                    }
                    byte[] target = Expose(new(peer, peerPin)).Pin.Key();
                    var edited = SetNumber(link, 1, callId);
                    edited = Wire.Edit(edited, 2, _ => target);
                    return Wire.Edit(edited, 3, _ => null, target);
                });
            });
        }

        using var inner = new MemoryStream();
        inner.Write(implementation);
        byte[] parent = Wire.Edit(graph, 3, node =>
        {
            var updated = Rewire(node);
            if (!selected.Contains(Wire.Num(node, 1))) return updated;
            Proto.Blob(inner, 3, updated);
            return null;
        });
        var ports = virtualPins.Values.ToList();
        (definition, implementation) = WritePorts(definition, inner.ToArray(), ports);
        using var invocation = new MemoryStream();
        Proto.UInt(invocation, 1, callId);
        Proto.Blob(invocation, 2, defKey);
        Proto.Blob(invocation, 3, defKey);
        foreach (var external in ports)
        {
            if (!externalLinks.TryGetValue(external.Pin, out var links)) continue;
            using var pin = new MemoryStream();
            Proto.Blob(pin, 1, external.Pin.Key());
            Proto.Blob(pin, 2, external.Pin.Key());
            if (external.Pin.Kind == 3) Proto.UInt(pin, 4, Wire.Num(external.Type, 4));
            foreach (var link in links) Proto.Blob(pin, 5, link);
            Proto.UInt(pin, 7, external.Version);
            Proto.Blob(invocation, 4, pin.ToArray());
        }
        foreach (var coord in Wire.Raw(nodes[selected.Min()]).Where(f => f.Field is 5 or 6))
            invocation.Write(coord.Bytes);
        parent = Wire.Join(parent, Wire.Blob(3, invocation.ToArray()));
        touched.Add((family, graphId));
        output["callNodeId"] = callId.ToString(CultureInfo.InvariantCulture);
        output["portCount"] = ports.Count;
        return Wire.Edit(section, 1, row => Key(row) == (family, graphId) ? Wire.Edit(row, 1, _ => parent) : row);
    }
}
