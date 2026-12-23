using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    private readonly record struct Port(ulong Kind, ulong Index)
    {
        public static Port Read(byte[] key) => new(Wire.Num(key, 1), Wire.Num(key, 2));
        public byte[] Key() => Wire.Join(Wire.UInt(1, Kind), Index == 0 ? [] : Wire.UInt(2, Index));
    }

    private readonly record struct Endpoint(ulong Node, Port Pin);
    private sealed record ExposedPort(Port Pin, string Name, byte[] Type, ulong Version, List<Endpoint> Targets);

    // The embedded table comes from the release's node_defs.json. Its fields are the native
    // definition records (100..103) including list, enum and concrete type information.
    private static readonly Lazy<Dictionary<ulong, byte[]>> CompoundCatalog = new(() =>
    {
        using var stream = typeof(LevelEdits).Assembly.GetManifestResourceStream("McpNodeDefs.json")
            ?? throw new InvalidDataException("缺少节点定义索引，无法确定复合引脚类型");
        using var doc = JsonDocument.Parse(stream);
        var nodes = new Dictionary<ulong, byte[]>();
        foreach (var row in doc.RootElement.EnumerateObject())
        {
            using var record = new MemoryStream();
            foreach (var field in row.Value.GetProperty("fields").EnumerateArray())
            {
                int number = field[0].GetInt32();
                if ((number is >= 100 and <= 103 or 106) && field[1].GetInt32() == 2)
                {
                    byte[] payload = Convert.FromHexString(field[2].GetString()!);
                    // Some index releases contain a 40-byte preview of longer pins.
                    // Keep complete fields preceding the truncation, never use a partial type.
                    using var complete = new MemoryStream();
                    try
                    {
                        foreach (var part in Wire.Raw(payload)) complete.Write(part.Bytes);
                    }
                    catch (InvalidDataException) when (payload.Length == 40) { }
                    var pin = complete.ToArray();
                    if (Proto.Records(pin, 3).Any()) Proto.Blob(record, number, pin);
                }
                if (number == 107 && field[1].GetInt32() == 2)
                    Proto.Blob(record, number, Convert.FromHexString(field[2].GetString()!));
                if (number == 203 && field[1].GetInt32() == 0)
                    Proto.UInt(record, number, field[2].GetUInt64());
            }
            nodes.Add(ulong.Parse(row.Name, CultureInfo.InvariantCulture), record.ToArray());
        }
        return nodes;
    });

    private static byte[]? NodeConfig(byte[] section, byte[] node)
    {
        var key = InstructionKey.From(Wire.One(node, 2));
        if (key.Type == 22001)
        {
            var record = Proto.Records(section, 2).SingleOrDefault(r => IsDefinition(r, key));
            return record == null ? null : Wire.One(record, 1);
        }
        if (key.Type != 22000) return null;
        return CompoundCatalog.Value.GetValueOrDefault(key.Id);
    }

    private static byte[] PortType(byte[] section, byte[] node, Port pin)
    {
        var definition = NodeConfig(section, node);
        var port = definition == null ? null : Proto.Records(definition, checked((int)pin.Kind + 99))
            .ElementAtOrDefault(checked((int)pin.Index));
        var saved = Proto.Records(node, 4).SingleOrDefault(p => Port.Read(Wire.One(p, 1)) == pin);
        if (port == null && saved == null)
            throw new InvalidDataException($"无法解析节点 {Wire.Num(node, 1)} 的引脚 ({pin.Kind}, {pin.Index})");
        if (pin.Kind <= 2) return [];
        var type = port == null ? null : Proto.Records(port, 4).SingleOrDefault();
        ulong code = saved == null ? 0UL : Wire.Num(saved, 4);
        if (type != null && (code == 0 || Wire.Num(type, 4) == code) && Wire.Num(type, 4) != 0) return type;
        // Generic pins hold their resolved server type in the saved port. The native
        // compound and signal definitions use the same GKHNHEFJBAC type descriptor.
        if (SignalTypes.ContainsKey(code)) return SignalDataType(code, false);
        throw new InvalidDataException($"复合引脚缺少完整类型，节点 {Wire.Num(node, 1)}，引脚 ({pin.Kind}, {pin.Index})");
    }

    private static IEnumerable<byte[]> DeclaredPins(byte[] definition) =>
        Enumerable.Range(100, 4).SelectMany(field => Proto.Records(definition, field));

    private static bool SameInterface(byte[] before, byte[] after)
    {
        static IEnumerable<(Port, string)> Ports(byte[] raw) => DeclaredPins(raw)
            .Select(p => (Port.Read(Wire.One(p, 3)), Convert.ToHexString(Wire.One(p, 4))));
        return Ports(before).SequenceEqual(Ports(after));
    }

    private static ulong NextPinVersion(byte[] section)
    {
        var versions = Compounds(section).SelectMany(e => DeclaredPins(e.Body)).Select(p => Wire.Num(p, 8));
        return checked(versions.DefaultIfEmpty().Max() + 1);
    }

    private static Dictionary<ulong, byte[]> CompoundNodes(byte[] graph) =>
        Proto.Records(graph, 3).ToDictionary(node => Wire.Num(node, 1));

    private static (byte[] Definition, byte[] Graph) WritePorts(byte[] definition, byte[] graph, List<ExposedPort> ports)
    {
        byte[] declarations = Wire.Raw(definition).Where(p => p.Field is >= 100 and <= 103)
            .SelectMany(p => p.Bytes).ToArray();
        var existing = DeclaredPins(definition).Where(p => Wire.Num(p, 8) != 0).ToDictionary(p => Wire.Num(p, 8));
        using var written = new MemoryStream();
        using var bindings = new MemoryStream();
        foreach (var pin in ports)
        {
            if (pin.Version > uint.MaxValue) throw new InvalidDataException("虚拟引脚版本号超出范围");
            byte[] index = pin.Pin.Key();
            byte[] header = Wire.Join(Wire.UInt(2, 1), Wire.Blob(3, index), Wire.Blob(4, pin.Type), Wire.UInt(8, pin.Version));
            if (existing.TryGetValue(pin.Version, out var original))
                header = Wire.Edit(original, 3, _ => index);
            var renamed = SetText(header, 1, Encoding.UTF8.GetBytes(pin.Name));
            Proto.Blob(written, (int)pin.Pin.Kind + 99, renamed);
            foreach (var endpoint in pin.Targets)
            {
                var internalPin = endpoint.Pin.Key();
                Proto.Blob(bindings, 4, Wire.Join(Wire.Blob(1, index), Wire.UInt(2, endpoint.Node),
                    Wire.Blob(3, internalPin), Wire.Blob(4, internalPin)));
            }
        }
        definition = Wire.MergeFields(definition, declarations, written.ToArray());
        var previous = Wire.Raw(graph).Where(p => p.Field == 4).SelectMany(p => p.Bytes).ToArray();
        graph = Wire.MergeFields(graph, previous, bindings.ToArray());
        return (definition, graph);
    }

    private static (byte[] Definition, byte[] Graph) RebuildPorts(byte[] section, JsonArray requested,
        byte[] definition, byte[] graph)
    {
        var nodes = CompoundNodes(graph);
        var used = new HashSet<Endpoint>();
        var ports = new List<ExposedPort>();
        ulong version = NextPinVersion(section);
        var declared = DeclaredPins(definition).ToDictionary(p => Port.Read(Wire.One(p, 3)));
        var versions = new HashSet<ulong>();
        foreach (var item in requested)
        {
            var spec = item ?? throw new InvalidDataException("缺少引脚说明");
            ulong kind = spec["kind"]?.GetValue<ulong>() ?? 0;
            if (kind is < 1 or > 4) throw new InvalidDataException("未知引脚方向");
            var key = new Port(kind, (ulong)ports.Count(p => p.Pin.Kind == kind));
            var targets = new List<Endpoint>();
            byte[]? type = null;
            var list = spec["targets"]?.AsArray() ?? throw new InvalidDataException("缺少内部端点");
            foreach (var value in list)
            {
                var target = value ?? throw new InvalidDataException("缺少内部端点");
                uint id = uint.Parse(McpControl.Text(target, "nodeId"), CultureInfo.InvariantCulture);
                var pin = new Port(kind, target["index"]!.GetValue<uint>());
                var endpoint = new Endpoint(id, pin);
                if (!used.Add(endpoint) || !nodes.TryGetValue(id, out var node))
                    throw new InvalidDataException($"内部端点重复或节点 {id} 不存在");
                var actual = PortType(section, node, pin);
                if (type != null && !type.AsSpan().SequenceEqual(actual))
                    throw new InvalidDataException("合并的虚拟引脚类型不一致");
                type = actual;
                if (Proto.Records(node, 4).Where(p => Port.Read(Wire.One(p, 1)) == pin).Any(p => Proto.Records(p, 5).Any()))
                    throw new InvalidDataException("虚拟引脚的内部端点已有连接");
                targets.Add(endpoint);
            }
            if (type == null) throw new InvalidDataException("每个虚拟引脚都需要至少一个内部端点");
            ulong requestedVersion = spec["version"]?.GetValue<uint>() ?? 0;
            var prior = requestedVersion == 0
                ? declared.GetValueOrDefault(key)
                : declared.Values.SingleOrDefault(p => Wire.Num(p, 8) == requestedVersion)
                    ?? throw new InvalidDataException("复合引脚版本已失效，请重新读取定义");
            if (prior != null && (Port.Read(Wire.One(prior, 3)).Kind != kind ||
                !Wire.One(prior, 4).AsSpan().SequenceEqual(type)))
            {
                if (requestedVersion != 0) throw new InvalidDataException("已登记的虚拟引脚不能原地改变方向或类型");
                prior = null;
            }
            ulong stable = prior == null ? 0 : Wire.Num(prior, 8);
            if (stable == 0) stable = version++;
            if (!versions.Add(stable)) throw new InvalidDataException("虚拟引脚版本重复");
            ports.Add(new(key, spec["name"]?.GetValue<string>() ?? "", type, stable, targets));
        }
        return WritePorts(definition, graph, ports);
    }

    // A caller stores its own pin index on the node and the other side's index in
    // each edge. Nested compound boundaries contain the same peer keys in f3/f4.
    private static byte[] RewireCompoundCalls(byte[] section, InstructionKey key, byte[] old, byte[] updated,
        HashSet<(ulong Family, ulong Id)> touched)
    {
        var latest = DeclaredPins(updated).ToDictionary(p => Wire.Num(p, 8), p => Port.Read(Wire.One(p, 3)));
        var changes = new Dictionary<Port, Port?>();
        foreach (var pin in DeclaredPins(old))
        {
            var original = Port.Read(Wire.One(pin, 3));
            if (!latest.TryGetValue(Wire.Num(pin, 8), out var next)) changes[original] = null;
            else if (next != original) changes[original] = next;
        }
        if (changes.Count == 0) return section;
        byte[] Remap(byte[] payload, int first, int second)
        {
            var original = Port.Read(Wire.One(payload, first));
            if (!changes.TryGetValue(original, out var next)) return payload;
            if (next == null)
                throw new InvalidDataException($"虚拟引脚 ({original.Kind},{original.Index}) 仍被调用，请先解除其连线或参数");
            var port = next.Value.Key();
            return Wire.Edit(Wire.Edit(payload, first, _ => port), second, _ => port);
        }
        byte[] Apply(byte[] row)
        {
            var graph = Wire.One(row, 1);
            var callers = Proto.Records(graph, 3).Where(n => CallsCompound(n, key)).Select(n => Wire.Num(n, 1)).ToHashSet();
            if (callers.Count == 0) return row;
            touched.Add(Key(row));
            graph = Wire.Edit(graph, 3, node => Wire.Edit(node, 4, pin =>
            {
                if (callers.Contains(Wire.Num(node, 1))) pin = Remap(pin, 1, 2);
                return Wire.Edit(pin, 5, link => callers.Contains(Wire.Num(link, 1)) ? Remap(link, 2, 3) : link);
            }));
            graph = Wire.Edit(graph, 4, link => callers.Contains(Wire.Num(link, 2)) ? Remap(link, 3, 4) : link);
            return Wire.Edit(row, 1, _ => graph);
        }
        return Wire.Edit(Wire.Edit(section, 1, Apply), 4, Apply);
    }

    private static void CheckBinding(byte[] section, byte[] definition, byte[] graph)
    {
        var nodes = CompoundNodes(graph);
        var declared = DeclaredPins(definition).ToDictionary(p => Port.Read(Wire.One(p, 3)), p => Wire.One(p, 4));
        var bound = new HashSet<Port>();
        foreach (var row in Proto.Records(graph, 4))
        {
            var externalPin = Port.Read(Wire.One(row, 1));
            var internalPin = Port.Read(Wire.One(row, 3));
            if (!declared.TryGetValue(externalPin, out var type) || externalPin.Kind != internalPin.Kind ||
                !nodes.TryGetValue(Wire.Num(row, 2), out var node) ||
                !type.AsSpan().SequenceEqual(PortType(section, node, internalPin)))
                throw new InvalidDataException("实现图的虚拟引脚与目标定义不一致");
            bound.Add(externalPin);
        }
        if (bound.Count != declared.Count) throw new InvalidDataException("实现图缺少定义需要的虚拟引脚");
    }
}
