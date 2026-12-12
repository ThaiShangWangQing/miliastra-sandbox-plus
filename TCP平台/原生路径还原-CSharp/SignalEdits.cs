using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    private sealed record SignalRole(int Slot, string Name, ulong Family, ulong Operation, string Title,
        int[] Peers, int ParamField, int FixedParams);

    // The signal document and each definition have different peer ordering.
    private static readonly SignalRole[] SignalRoles =
    [
        new(1, "sender",   20000, 1001, "发送信号",             [2, 7, 9], 102, 0),
        new(2, "listener", 20000, 1002, "监听信号",             [1, 7, 9], 103, 3),
        new(7, "client",   20002, 1001, "向服务器节点图发送信号", [2, 1, 9], 102, 0),
        new(9, "script",   20000, 1006, "发送客户端脚本信号",    [1, 7, 2], 102, 1)
    ];

    // CN 7.2 QgELbAxbZKe3FLCgSgbV lists the allowed signal types. The client
    // projection follows Vp7YNsvCfCd0c6Xjb6n6, including GUIDs and the list element types.
    private sealed record SignalType(string Name, ulong Client, ulong Kind, ulong Element = 0);
    private static readonly Dictionary<ulong, SignalType> SignalTypes = new()
    {
        [1] = new("entity", 1, 0), [2] = new("guid", 14, 1), [3] = new("int", 3, 2),
        [4] = new("bool", 5, 6), [5] = new("float", 7, 4), [6] = new("string", 9, 5),
        [7] = new("guidList", 15, 10002, 2), [8] = new("intList", 4, 10002, 3),
        [9] = new("boolList", 6, 10002, 4), [10] = new("floatList", 8, 10002, 5),
        [11] = new("stringList", 10, 10002, 6), [12] = new("vector3", 11, 7),
        [13] = new("entityList", 2, 10002, 1), [15] = new("vector3List", 12, 10002, 12),
        [20] = new("config", 18, 1), [21] = new("prefab", 19, 1),
        [22] = new("configList", 20, 10002, 20), [23] = new("prefabList", 21, 10002, 21)
    };

    private static byte[] SignalDataType(ulong type, bool client)
    {
        if (!SignalTypes.TryGetValue(type, out var spec))
            throw new InvalidDataException($"当前编辑器不支持信号参数类型 {type}");
        ulong mapped = client ? spec.Client : type;
        using var data = new MemoryStream();
        if (spec.Kind != 0) Proto.UInt(data, 1, spec.Kind);
        Proto.UInt(data, 3, mapped);
        Proto.UInt(data, 4, mapped);
        if (type == 4) Proto.Blob(data, 101, Wire.UInt(1, client ? 200001UL : 1UL));
        if (spec.Element != 0) Proto.Blob(data, 102, Wire.Blob(1, SignalDataType(spec.Element, client)));
        return data.ToArray();
    }

    private static byte[] SignalNodeKey(ulong family, ulong id, bool builtIn = false) =>
        Wire.Join(Wire.UInt(1, 10001), Wire.UInt(2, family), Wire.UInt(3, builtIn ? 22000UL : 22001UL), Wire.UInt(5, id));

    private static byte[] SignalPinKey(ulong kind, int index) =>
        index == 0 ? Wire.UInt(1, kind) : Wire.Join(Wire.UInt(1, kind), Wire.UInt(2, (ulong)index));

    private static byte[] SignalNameLiteral(string name, bool client)
    {
        var type = client ? Wire.Join(Wire.UInt(1, 2), Wire.Blob(101, Wire.UInt(2, 9))) :
            Wire.Join(Wire.UInt(1, 1), Wire.Blob(100, []));
        return Wire.Join(Wire.UInt(1, 5), Wire.UInt(2, 1), Wire.Blob(4, type),
            Wire.Blob(105, Wire.Blob(1, Encoding.UTF8.GetBytes(name))));
    }

    private sealed record SignalParameter(string Name, ulong Type);

    private static string SignalNameChecked(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new InvalidDataException("信号及参数名不能为空或包含控制字符");
        return name;
    }

    private static SignalParameter[] ReadSignalParameters(JsonArray array)
    {
        if (array.Count > 10) throw new InvalidDataException("信号参数超过原生上限 10");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<SignalParameter>();
        foreach (var entry in array)
        {
            if (entry == null) throw new InvalidDataException("缺少信号参数");
            var name = SignalNameChecked(McpControl.Text(entry, "name"));
            if (!names.Add(name)) throw new InvalidDataException("信号参数名称重复：" + name);
            var type = entry["type"]?.ToString();
            if (!ulong.TryParse(type, NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                code = SignalTypes.FirstOrDefault(k => k.Value.Name == type).Key;
            if (!SignalTypes.ContainsKey(code)) throw new InvalidDataException("未知信号参数类型：" + type);
            output.Add(new(name, code));
        }
        return output.ToArray();
    }

    private static byte[] SignalDefinition(SignalRole role, Dictionary<int, byte[]> keys, string name,
        SignalParameter[] parameters, ulong revision, byte[]? previous, Func<ulong> nextPort)
    {
        bool client = role.Slot == 7;
        var oldPins = new Dictionary<int, byte[][]>();
        if (previous != null)
            oldPins = Proto.Fields(Wire.One(previous, 1)).Where(f => f.Field is >= 100 and <= 106 && f.Body != null)
                .ToLookup(f => f.Field, f => f.Body!).ToDictionary(g => g.Key, g => g.ToArray());
        ulong Port(int field, int index = 0) =>
            oldPins.TryGetValue(field, out var pins) && index < pins.Length && Wire.Num(pins[index], 8) != 0
                ? Wire.Num(pins[index], 8) : nextPort();
        var self = keys[role.Slot];
        var baseKey = client ? SignalNodeKey(20002, 2000, true) : self;
        using var node = new MemoryStream();
        Proto.Blob(node, 4, Wire.Join(Wire.Blob(1, self), Wire.Blob(2, baseKey), Wire.Blob(4, []), Wire.UInt(5, revision)));
        void Execution(int field, ulong kind) =>
            Proto.Blob(node, field, Wire.Join(Wire.UInt(2, 1), Wire.Blob(3, Wire.UInt(1, kind)), Wire.Blob(4, []),
                Wire.UInt(8, Port(field))));
        if (role.Slot != 2) Execution(100, 1);
        Execution(101, 2);
        // Native allocates metadata pin IDs before the ordinary data pins.
        ulong clientMeta = client ? Port(106) : 0;
        ulong namePort = Port(106, client ? 1 : 0);
        int index = 0;
        void Parameter(string label, ulong type)
        {
            int field = role.ParamField;
            var pinKey = SignalPinKey(field == 102 ? 3UL : 4UL, index);
            Proto.Blob(node, field, Wire.Join(Wire.Blob(1, Encoding.UTF8.GetBytes(label)), Wire.UInt(2, 1),
                Wire.Blob(3, pinKey), Wire.Blob(4, SignalDataType(type, client)), Wire.UInt(8, Port(field, index))));
            index++;
        }
        if (role.Slot == 2)
        {
            Parameter("事件源实体", 1);
            Parameter("事件源GUID", 2);
            Parameter("信号来源实体", 1);
        }
        if (role.Slot == 9) Parameter("目标玩家", 1);
        foreach (var p in parameters) Parameter(p.Name, p.Type);
        if (client)
        {
            var op = Wire.Join(Wire.UInt(1, 5), Wire.UInt(2, 1), Wire.Blob(100, Wire.UInt(1, 200124)));
            Proto.Blob(node, 106, Wire.Join(Wire.UInt(2, 1), Wire.Blob(3, SignalPinKey(5, 0)),
                Wire.Blob(4, Wire.Join(Wire.UInt(1, 2), Wire.UInt(4, 3))), Wire.Blob(5, op), Wire.UInt(8, clientMeta)));
        }
        var nameType = Wire.Join(Wire.UInt(1, 5), Wire.Blob(2, SignalNameLiteral(name, client)),
            client ? Wire.UInt(4, 9) : [], Wire.UInt(6, 1), Wire.Blob(7, Wire.UInt(1, 4)));
        Proto.Blob(node, 106, Wire.Join(Wire.Blob(1, "信号名"u8.ToArray()), client ? Wire.Join(Wire.UInt(2, 1),
            Wire.Blob(3, SignalPinKey(5, 1))) : [], Wire.Blob(4, nameType),
            Wire.Blob(5, Wire.Join(Wire.UInt(1, 6), Wire.UInt(2, 1))), Wire.UInt(8, namePort)));
        using var peers = new MemoryStream();
        Proto.Text(peers, 1, name);
        for (int i = 0; i < role.Peers.Length; i++) Proto.Blob(peers, 2 + i, keys[role.Peers[i]]);
        var operation = Wire.UInt(1, role.Operation);
        Proto.Blob(node, 107, Wire.Join(operation, Wire.Blob(SignalPayload(operation), peers.ToArray())));
        Proto.Text(node, 200, role.Title);
        Proto.UInt(node, 203, role.Slot == 2 ? 2UL : 1UL);
        Proto.UInt(node, 204, 8);
        var fresh = node.ToArray();
        if (previous == null) return Wire.Blob(1, fresh);
        // Keep unrelated top-level fields of existing definitions and their wrappers.
        return Wire.Edit(previous, 1, old => Wire.MergeFields(old,
            Wire.Raw(old).Where(f => f.Field is 4 or 100 or 101 or 102 or 103 or 106 or 107 or 200 or 203 or 204)
                .SelectMany(f => f.Bytes).ToArray(), fresh));
    }

    private static byte[] SignalRegistration(Dictionary<int, byte[]> keys, Dictionary<int, byte[]> definitions,
        string name, SignalParameter[] parameters, ulong revision, byte[]? previous)
    {
        using var output = new MemoryStream();
        Proto.Blob(output, 1, keys[1]);
        Proto.Blob(output, 2, keys[2]);
        Proto.Text(output, 3, name);
        var ports = SignalRoles.Select(role => Proto.Records(Wire.One(definitions[role.Slot], 1), role.ParamField)
            .Skip(role.FixedParams).Select(pin => Proto.Number(pin, 8)).ToArray()).ToArray();
        for (int i = 0; i < parameters.Length; i++)
        {
            using var param = new MemoryStream();
            Proto.Text(param, 1, parameters[i].Name);
            Proto.UInt(param, 2, parameters[i].Type);
            Proto.UInt(param, 3, 1);
            for (int j = 0; j < ports.Length; j++) Proto.UInt(param, j + 4, ports[j][i]);
            Proto.Blob(output, 4, param.ToArray());
        }
        Proto.UInt(output, 6, revision);
        Proto.Blob(output, 7, keys[7]);
        Proto.Blob(output, 9, keys[9]);
        var fresh = output.ToArray();
        if (previous == null) return fresh;
        var known = Wire.Raw(previous).Where(f => f.Field is 1 or 2 or 3 or 4 or 6 or 7 or 9).SelectMany(f => f.Bytes).ToArray();
        return Wire.MergeFields(previous, known, fresh);
    }

    private static byte[] EditSignal(byte[] root, string operation, JsonNode args, JsonObject output,
        HashSet<(ulong Family, ulong Id)> touched)
    {
        string name = SignalNameChecked(McpControl.Text(args, "name"));
        bool creating = operation == "signal.create";
        bool deleting = operation == "signal.delete";
        string newName = operation is "signal.rename" or "signal.edit" && args["newName"] != null
            ? SignalNameChecked(McpControl.Text(args, "newName")) : name;
        var section = Proto.Records(root, 10).SingleOrDefault() ?? [];
        var table = Proto.Records(section, 5).SingleOrDefault() ?? [];
        if (Wire.Num(table, 1) != 0) throw new InvalidDataException("有未应用的信号草稿，请先提交或重置该草稿");
        var signals = Proto.Records(table, 3).ToDictionary(r => Wire.Text(r, 3), StringComparer.Ordinal);
        signals.TryGetValue(name, out var existing);
        if (!creating && existing == null) throw new InvalidDataException($"没有信号「{name}」");
        if ((creating || newName != name) && signals.ContainsKey(newName))
            throw new InvalidDataException($"已存在信号「{newName}」");

        var definitions = Proto.Records(section, 2).ToDictionary(r => InstructionKey.From(Wire.One(DefinitionHeader(r), 1)));
        var usedIds = definitions.Keys.Select(k => k.Id).Concat(Proto.Records(table, 2).Select(k => Wire.Num(k, 5))).ToHashSet();
        ulong id = usedIds.Where(v => v is >= 0x60000000 and < 0x60400000).DefaultIfEmpty(0x60000000UL).Max();
        var keys = new Dictionary<int, byte[]>();
        var previous = new Dictionary<int, byte[]>();
        foreach (var role in SignalRoles)
        {
            var key = existing == null ? null : Proto.Records(existing, role.Slot).SingleOrDefault();
            // 7.1 tables sometimes have only the three registered roles, but the
            // sender already names a fourth, separately saved script definition.
            if (existing != null && role.Slot == 9 && key == null)
            {
                var meta = Wire.One(Wire.One(previous[1], 1), 107);
                var script = Proto.Records(Wire.One(meta, 101), 4).SingleOrDefault();
                if (script != null && definitions.ContainsKey(InstructionKey.From(script))) key = script;
            }
            if (key == null)
            {
                if (existing != null && role.Slot != 9) throw new InvalidDataException("信号缺少必要角色键");
                if (++id >= 0x60400000) throw new InvalidDataException("自定义节点定义编号已用尽");
                key = SignalNodeKey(role.Family, id);
            }
            else
            {
                var identity = InstructionKey.From(key);
                if (identity.Domain != 10001 || identity.Type != 22001 || identity.Family != role.Family ||
                    !definitions.TryGetValue(identity, out var definition))
                    throw new InvalidDataException($"信号「{name}」缺少 {role.Title} 的配套定义");
                var meta = Wire.One(Wire.One(definition, 1), 107);
                if (Wire.Num(meta, 1) != role.Operation || Wire.Text(Wire.One(meta, SignalPayload(meta)), 1) != name)
                    throw new InvalidDataException($"信号「{name}」的 {role.Title} 定义与登记不符");
                previous.Add(role.Slot, definition);
            }
            keys.Add(role.Slot, key);
        }
        var roleKeys = keys.ToDictionary(e => InstructionKey.From(e.Value), e => e.Key);
        foreach (var (otherName, other) in signals)
            if (otherName != name && SignalRoles.Any(role => Proto.Records(other, role.Slot)
                .Any(k => roleKeys.ContainsKey(InstructionKey.From(k)))))
                throw new InvalidDataException("其他信号占用了所选角色的节点定义键");

        output["name"] = newName;
        if (operation == "signal.place")
            return PlaceSignalNode(root, args, keys, previous, name, output, touched);
        var original = existing == null ? [] : Proto.Records(existing, 4)
            .Select(p => new SignalParameter(Wire.Text(p, 1), Wire.Num(p, 2))).ToArray();
        var parameters = operation is "signal.create" or "signal.edit"
            ? ReadSignalParameters(args["parameters"]?.AsArray() ?? (creating ? new JsonArray() :
                throw new InvalidDataException("需要提供完整参数列表"))) : original;
        if (!creating && !deleting && name == newName && parameters.SequenceEqual(original)) return root;
        ulong revision = previous.Values.Select(r => Wire.Num(DefinitionHeader(r), 5))
            .Append(existing == null ? 0 : Wire.Num(existing, 6)).Max() + 1;
        if (revision > uint.MaxValue) throw new InvalidDataException("信号修订号已达到上限");
        bool compatible = original.Length <= parameters.Length && original.Select((p, i) =>
            p.Type == parameters[i].Type && !original.Where((_, j) => j != i).Any(o => o.Name == parameters[i].Name)).All(v => v);
        if (!creating)
            section = UpdateSignalCalls(section, roleKeys, newName, revision, deleting, compatible, touched);

        var generated = new Dictionary<int, byte[]>();
        if (!deleting)
        {
            ulong port = definitions.Values.SelectMany(d => Proto.Fields(Wire.One(d, 1)))
                .Where(f => f.Field is >= 100 and <= 106 && f.Body != null)
                .Select(f => Wire.Num(f.Body!, 8)).DefaultIfEmpty().Max();
            ulong NextPort() => ++port <= uint.MaxValue ? port : throw new InvalidDataException("引脚编号已用尽");
            foreach (var role in SignalRoles)
            {
                generated[role.Slot] = SignalDefinition(role, keys, newName, parameters, revision,
                    previous.GetValueOrDefault(role.Slot), NextPort);
                output[role.Name + "Id"] = Wire.Num(keys[role.Slot], 5).ToString(CultureInfo.InvariantCulture);
            }
            output["revision"] = revision.ToString(CultureInfo.InvariantCulture);
        }
        byte[]? registration = deleting ? null : SignalRegistration(keys, generated, newName, parameters, revision, existing);
        var needed = new HashSet<InstructionKey>(roleKeys.Keys);
        table = Wire.Edit(table, 2, k => {
            if (!needed.Remove(InstructionKey.From(k))) return k;
            return deleting ? null : k;
        });
        if (!deleting && needed.Count > 0)
        {
            var appended = Wire.Join(Proto.Records(table, 2).Select(k => Wire.Blob(2, k))
                .Concat(keys.Values.Where(k => needed.Contains(InstructionKey.From(k))).Select(k => Wire.Blob(2, k))).ToArray());
            table = Wire.Join(appended, Wire.Edit(table, 2, _ => null));
        }
        table = Wire.Edit(table, 3, r => Wire.Text(r, 3) == name ? registration : r, creating ? registration : null);
        section = Wire.Edit(section, 2, row => roleKeys.TryGetValue(InstructionKey.From(Wire.One(DefinitionHeader(row), 1)),
            out int slot) ? generated.GetValueOrDefault(slot) : row);
        foreach (var (slot, definition) in generated)
            if (!previous.ContainsKey(slot)) section = Wire.Join(section, Wire.Blob(2, definition));
        return ReplaceSection(root, 10, ReplaceSection(section, 5, table));
    }

    private static byte[] UpdateSignalCalls(byte[] section, Dictionary<InstructionKey, int> roles,
        string name, ulong revision, bool deleting, bool compatible, HashSet<(ulong Family, ulong Id)> touched)
    {
        foreach (int table in new[] { 1, 4 })
        {
            section = Wire.Edit(section, table, row => {
                var graph = Wire.One(row, 1);
                var graphKey = Key(row);
                bool changed = false;
                var updated = Wire.Edit(graph, 3, node => {
                    var key = InstructionKey.From(Wire.One(node, 2));
                    if (!roles.TryGetValue(key, out int slot)) return node;
                    if (deleting || !compatible)
                        throw new InvalidDataException($"图 {graphKey.Id} 的节点 {Wire.Num(node, 1)} 引用了此信号，请先移除引用或仅改名和追加参数");
                    bool client = slot == 7;
                    changed = true;
                    var pin = Wire.Edit(node, 4, p => {
                        var port = Wire.One(p, 1);
                        if (Wire.Num(port, 1) != 5 || Wire.Num(port, 2) != (client ? 1UL : 0UL)) return p;
                        return ReplaceSection(p, 3, SignalNameLiteral(name, client));
                    });
                    return SetNumber(pin, 9, revision);
                });
                if (!changed) return row;
                touched.Add(graphKey);
                return Wire.Edit(row, 1, _ => updated);
            });
        }
        return section;
    }

    private static byte[] PlaceSignalNode(byte[] root, JsonNode args, Dictionary<int, byte[]> keys,
        Dictionary<int, byte[]> definitions, string name, JsonObject output, HashSet<(ulong Family, ulong Id)> touched)
    {
        ulong Id(string key) => uint.Parse(McpControl.Text(args, key), NumberStyles.None, CultureInfo.InvariantCulture);
        var graphKey = (Family: Id("family"), Id: Id("id"));
        ulong nodeId = Id("nodeId");
        var role = SignalRoles.SingleOrDefault(r => r.Name == McpControl.Text(args, "role"))
            ?? throw new InvalidDataException("未知信号节点角色");
        bool client = role.Slot == 7;
        if (client ? graphKey.Family is not (20001 or 20002 or 20007 or 20008 or 20009)
            : graphKey.Family is not (20000 or 20003 or 20005))
            throw new InvalidDataException("信号节点角色与节点图族不匹配");
        if (!definitions.TryGetValue(role.Slot, out var definition))
            throw new InvalidDataException("旧版信号尚未登记此角色，请先编辑信号");
        var data = Wire.One(definition, 1);
        var header = Wire.One(data, 4);
        var key = keys[role.Slot];
        using var node = new MemoryStream();
        Proto.UInt(node, 1, nodeId);
        Proto.Blob(node, 2, key);
        Proto.Blob(node, 3, Wire.One(header, 2));
        foreach (var meta in Proto.Records(data, 106))
        {
            bool isName = Proto.Records(meta, 1).Any(v => v.AsSpan().SequenceEqual("信号名"u8));
            var pin = Proto.Records(meta, 3).SingleOrDefault() ?? SignalPinKey(5, 0);
            var literal = isName ? SignalNameLiteral(name, client)
                : Wire.Join(Wire.UInt(1, 2), Wire.Blob(4, Wire.Join(Wire.UInt(1, 2), Wire.Blob(101, Wire.UInt(2, 3)))),
                    Wire.Blob(102, []));
            var parameter = Wire.Join(Wire.Blob(1, pin), client ? Wire.Blob(2, pin) : [],
                Wire.Blob(3, literal), client ? Wire.UInt(4, isName ? 9UL : 3UL) : [],
                Wire.Blob(6, Wire.One(meta, 5)), Wire.UInt(7, Proto.Number(meta, 8)));
            Proto.Blob(node, 4, parameter);
        }
        var pos = args["position"] ?? throw new InvalidDataException("缺少节点位置");
        void Coordinate(int field, string keyName)
        {
            float value = pos[keyName]!.GetValue<float>();
            if (!float.IsFinite(value)) throw new InvalidDataException("节点位置无效");
            var bytes = new byte[5];
            bytes[0] = (byte)((field << 3) | 5);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(1), value);
            node.Write(bytes);
        }
        Coordinate(5, "x");
        Coordinate(6, "y");
        Proto.UInt(node, 9, Wire.Num(header, 5));
        var replacement = new JsonObject { ["nodeId"] = McpControl.Text(args, "nodeId"),
            ["recordBase64"] = Convert.ToBase64String(node.ToArray()) };
        output["nodeId"] = McpControl.Text(args, "nodeId");
        output["role"] = role.Name;
        output["definitionId"] = Wire.Num(key, 5).ToString(CultureInfo.InvariantCulture);
        touched.Add(graphKey);
        return McpGraphEdit(root, "node.add", replacement, graphKey);
    }
}
