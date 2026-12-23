using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    // WPF 7.3: f2 identifies the editor definition. f3 selects the native
    // instruction. Its ID need not equal f2.5, even on non-generic nodes.
    private sealed record Binding73(ulong? Base, bool Dynamic, int[][] Choices);
    private static readonly Lazy<Dictionary<string, Binding73>> Bindings = new(() =>
    {
        using var stream = typeof(LevelEdits).Assembly.GetManifestResourceStream("NodeBindings73.json")
            ?? throw new InvalidDataException("缺少原生指令映射表");
        return JsonSerializer.Deserialize<Dictionary<string, Binding73>>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });

    private static Binding73? Binding(InstructionKey key) => key.Type == 22000
        ? Bindings.Value.GetValueOrDefault($"{key.Family}/{key.Id}") : null;

    private static void CheckNodeFamily(ulong family, byte[] definition)
    {
        var key = InstructionKey.From(definition);
        if (key.Domain != 10001 || key.Id == 0 || key.Type is not (22000 or 22001))
            throw new InvalidDataException("节点定义键无效");
        if (key.Family != GraphFamilies.Base(family))
            throw new InvalidDataException($"节点定义 {key.Id} 属于 {key.Family}，节点图族 {family} 需要 {GraphFamilies.Base(family)}");
        if (key.Type == 22000 && Binding(key) == null)
            throw new InvalidDataException($"节点 {key.Id} 未在图族 {key.Family} 的原生定义中注册");
    }

    // For a saved pin, f1 is the zero-based display slot *within this kind*;
    // f2 is the original declaration key. 200289 has data slots 0..7 with
    // declaration indices 1..8. A link refers to slots, not declaration indices.
    private sealed record PinSpec(Port Slot, Port Key, byte[] Declaration, byte[] Type, byte[][] Choices)
    {
        internal ulong Code => Wire.Num(Type, 4);
        internal bool Generic => Wire.Num(Type, 1) == 10000;
    }

    private static PinSpec[] PinSpecs(byte[]? config)
    {
        if (config == null) return [];
        var result = new List<PinSpec>();
        foreach (int field in new[]{100,101,102,103,106})
        {
            ulong slot = 0;
            foreach (var item in Proto.Records(config,field))
            {
                // Server-side signal metadata in f106 may omit f3 entirely.
                var raw = Proto.Records(item,3).SingleOrDefault();
                var key = raw!=null ? Port.Read(raw) : field==106 ? new Port(5,slot)
                    : throw new InvalidDataException("节点定义缺少引脚键");
                var type = Proto.Records(item,4).SingleOrDefault() ?? [];
                var options = Proto.Records(type,103).SelectMany(o=>Proto.Records(o,1)).ToArray();
                result.Add(new(new(key.Kind,slot++),key,item,type,options));
            }
        }
        return result.ToArray();
    }

    private static byte[] PinTypeRef(bool client, ulong code)
    {
        var entry = code == 0 ? [] : Wire.UInt(client ? 2 : 1,code);
        return Wire.Join(Wire.UInt(1,client ? 2UL : 1UL),Wire.Blob(client ? 101 : 100,entry));
    }

    private static string? ScalarName(bool client, ulong code) => (client,code) switch
    {
        (_,3) => "int", (false,4) or (true,5) => "bool",
        (false,5) or (true,7) => "float", (false,6) or (true,9) => "string", _ => null
    };

    private static ulong ScalarCode(bool client, string type) => type switch
    {
        "int" => 3, "bool" => client ? 5UL : 4UL, "float" => client ? 7UL : 5UL,
        "string" => client ? 9UL : 6UL, _ => throw new InvalidDataException("未知常量类型 " + type)
    };

    private static byte[] NewPin(PinSpec port, bool client)
    {
        using var stream = new MemoryStream();
        Proto.Blob(stream,1,port.Slot.Key());
        Proto.Blob(stream,2,port.Key.Key());
        // f106 declares extra configuration pins. The instruction reference
        // belongs to f6, not to the user value in f3.
        if (port.Key.Kind == 5)
        {
            foreach (var option in Proto.Records(port.Declaration,5))
            {
                if (Wire.Num(option,1)==6 && Proto.Records(port.Type,2).SingleOrDefault() is {} name)
                {
                    Proto.Blob(stream,3,name);
                    Proto.Blob(stream,6,option);
                }
                if (Wire.Num(option,1)!=5) continue;
                Proto.Blob(stream,3,Literal(client,port.Type,null));
                Proto.Blob(stream,6,Wire.Join(Wire.UInt(1,5),Wire.UInt(2,1),Wire.Blob(100,Wire.One(option,100))));
            }
        }
        if (port.Code != 0) Proto.UInt(stream,4,port.Code);
        return stream.ToArray();
    }

    // CN 7.3 wAgytnkax8rwgBXc3cXq.WriteTo, ol8uXijTXqYvN4nEdgWP.amtjMmdbXvU.
    // A null value here denotes an unassigned typed placeholder for a generic
    // sibling, not a JSON null constant. Keep an empty message for explicit 0.
    private static byte[] Literal(bool client, byte[] desc, JsonNode? value)
    {
        ulong code = Wire.Num(desc,4), kind = Wire.Num(desc,1);
        using var result = new MemoryStream();
        if (kind != 0) Proto.UInt(result,1,kind);
        if (value != null) Proto.UInt(result,2,1);
        Proto.Blob(result,4,PinTypeRef(client,code));
        byte[] payload = [];
        if (value != null)
        {
            var v = value.AsValue();
            switch (ScalarName(client,code),kind)
            {
                case ("int",2):
                    if (!v.TryGetValue<int>(out int i)) throw new InvalidDataException("整数常量需要 32 位有符号整数");
                    if (i != 0) payload = Wire.UInt(1,unchecked((ulong)i));
                    break;
                case ("float",4):
                    if (!v.TryGetValue<float>(out float f) || !float.IsFinite(f))
                        throw new InvalidDataException("浮点常量需要有限的 32 位浮点数");
                    if (f != 0)
                    {
                        payload = new byte[5]; payload[0]=13;
                        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(1),f);
                    }
                    break;
                case ("string",5):
                    if (!v.TryGetValue<string>(out var text) || text==null) throw new InvalidDataException("字符串常量需要文本");
                    if (text.Length != 0) payload = Wire.Blob(1,Encoding.UTF8.GetBytes(text));
                    break;
                case ("bool",6):
                    if (!v.TryGetValue<bool>(out var b)) throw new InvalidDataException("布尔常量需要 true 或 false");
                    if (b) payload = Wire.UInt(1,1);
                    break;
                default: throw new InvalidDataException("该引脚未声明支持的标量类型");
            }
        }
        if (kind is >= 1 and <= 6) Proto.Blob(result,100+(int)kind,payload);
        else if (kind == 7) Proto.Blob(result,107,Wire.Blob(1,[]));
        else if (kind == 10002) Proto.Blob(result,109,[]);
        else if (kind != 0) throw new InvalidDataException($"不支持的泛型子类型 {kind}");
        return result.ToArray();
    }

    private static byte[] WrapChoice(int index, byte[] literal)
    {
        var selected = Wire.Join(index == 0 ? [] : Wire.UInt(1,(ulong)index),Wire.Blob(2,literal));
        return Wire.Join(Wire.UInt(1,10000),Wire.UInt(2,1),Wire.Blob(110,selected));
    }

    // Presence is distinct from a default protobuf scalar. In particular a
    // typed zero has f2 set even when the numeric payload is an empty message.
    private static JsonValue? SavedScalar(byte[] pin, bool client, ulong code)
    {
        var literal=Proto.Records(pin,3).SingleOrDefault();
        if(literal==null || Wire.Num(literal,2)!=1) return null;
        if(Wire.Num(literal,1)==10000)
        {
            var choice=Proto.Records(literal,110).SingleOrDefault();
            if(choice==null) return null;
            literal=Proto.Records(choice,2).SingleOrDefault();
            if(literal==null || Wire.Num(literal,2)!=1) return null;
        }
        var type=Proto.Records(literal,4).SingleOrDefault();
        if(type==null || Wire.Num(type,1)!=(client?2UL:1UL)) return null;
        var key=Proto.Records(type,client?101:100).SingleOrDefault();
        if(key==null || Wire.Num(key,client?2:1)!=code) return null;
        ulong kind=Wire.Num(literal,1);
        if(kind is not (2 or 4 or 5 or 6)) return null;
        byte[]? payload=Proto.Records(literal,100+(int)kind).SingleOrDefault();
        if(payload==null) return null;
        switch (ScalarName(client,code),kind)
        {
            case ("bool",6):
                ulong flag=Wire.Num(payload,1);
                return flag<=1 ? JsonValue.Create(flag==1) : null;
            case ("int",2):
                ulong number=Wire.Num(payload,1);
                return number<=uint.MaxValue || number>=unchecked((ulong)int.MinValue)
                    ?JsonValue.Create(unchecked((int)number)):null;
            case ("float",4):
                var part=Wire.Raw(payload).SingleOrDefault(i=>i.Field==1).Bytes;
                if(part==null) return JsonValue.Create(0f);
                if(part.Length!=5 || part[0]!=13) return null;
                float f=BinaryPrimitives.ReadSingleLittleEndian(part.AsSpan(1));
                return float.IsFinite(f)?JsonValue.Create(f):null;
            case ("string",5):
                return JsonValue.Create(Proto.Records(payload,1).Any()?Wire.Text(payload,1):"");
            default: return null;
        }
    }

    private static bool GenericPlaceholder(byte[] pin)
    {
        var literal=Proto.Records(pin,3).SingleOrDefault();
        if(literal==null) return true;
        if(Wire.Num(literal,1)!=10000) return false;
        var choice=Proto.Records(literal,110).SingleOrDefault();
        if(choice==null || Proto.Records(choice,5).Any())return false;
        var inner=Proto.Records(choice,2).SingleOrDefault();
        return inner==null || Wire.Num(inner,2)==0;
    }

    private static byte[] BindVariant(byte[] node, PinSpec[] specs, Port target, ulong code,
        bool client, JsonNode? value, HashSet<Port> linkedOutputs)
    {
        var generic = specs.Where(p=>p.Generic).ToArray();
        var definition=InstructionKey.From(Wire.One(node,2));
        var rules=Binding(definition)?.Choices ?? [];
        var saved=Proto.Records(node,4).ToDictionary(p=>Port.Read(Wire.One(p,1)));
        var eligible = rules.Where(r=>r.Length==generic.Length+1).Where(row=>
        {
            for(int i=0;i<generic.Length;i++)
            {
                var spec=generic[i];
                if((uint)row[i+1]>=(uint)spec.Choices.Length) return false;
                ulong selected=Wire.Num(spec.Choices[row[i+1]],4);
                if(spec.Slot==target && selected!=code) return false;
                if(!saved.TryGetValue(spec.Slot,out var pin)) continue;
                ulong old=Wire.Num(pin,4);
                if(old!=0 && old!=selected &&
                    (linkedOutputs.Contains(spec.Slot) || Proto.Records(pin,5).Any() ||
                    (spec.Slot!=target && !GenericPlaceholder(pin)))) return false;
            }
            return true;
        }).ToArray();
        if(eligible.Length!=1)
            throw new InvalidDataException(eligible.Length==0 ? "没有兼容的泛型组合，请检查定义、已有常量和连线" : "无法唯一确定泛型组合");
        var chosen=eligible[0];
        var edits=new Dictionary<Port,byte[]>();
        for(int i=0;i<generic.Length;i++)
        {
            var spec=generic[i];
            int ordinal=chosen[i+1];
            var type=spec.Choices[ordinal];
            ulong selected=Wire.Num(type,4);
            var pin=saved.GetValueOrDefault(spec.Slot)??NewPin(spec,client);
            if(Port.Read(Wire.One(pin,2))!=spec.Key) throw new InvalidDataException("存档引脚与定义不对应");
            bool rewrite=Wire.Num(pin,4)!=selected || !Proto.Records(pin,3).Any() || (spec.Slot==target && value!=null);
            if(rewrite)
            {
                var literal=Literal(client,type,spec.Slot==target?value:null);
                pin=Wire.Edit(pin,3,_=>null,WrapChoice(ordinal,literal));
                pin=SetNumber(pin,4,selected);
            }
            edits.Add(spec.Slot,pin);
        }
        var updated=Wire.Edit(node,3,_=>SignalNodeKey(definition.Family,(ulong)chosen[0],true));
        updated=Wire.Edit(updated,4,p=>edits.Remove(Port.Read(Wire.One(p,1)),out var changed)?changed:p);
        return Wire.Join(updated,Wire.Join(edits.Values.Select(p=>Wire.Blob(4,p)).ToArray()));
    }
    private static byte[] ChangeDeclaredLink(byte[] graph, byte[] section, ulong family, JsonNode args, bool connect)
    {
        var nodes=CompoundNodes(graph);
        var owner=ulong.Parse(McpControl.Text(args,"nodeId"),CultureInfo.InvariantCulture);
        var storedLink=Convert.FromBase64String(McpControl.Text(args,"linkBase64"));
        var peer=Wire.Num(storedLink,1);
        var source=Port.Read(Convert.FromBase64String(McpControl.Text(args,"pinKeyBase64")));
        var target=Port.Read(Wire.One(storedLink,2));
        if(!nodes.ContainsKey(owner) || !nodes.ContainsKey(peer))
            throw new InvalidDataException("未知连线端点");
        if(!connect)
        {
            var changed=Wire.Edit(nodes[owner],4,p=>Port.Read(Wire.One(p,1))!=source ? p :
                Wire.Edit(p,5,link=>Wire.Num(link,1)==peer && Port.Read(Wire.One(link,2))==target?null:link));
            return Wire.Edit(graph,3,n=>Wire.Num(n,1)==owner?changed:n);
        }
        PinSpec Spec(ulong node, Port pin)
        {
            CheckNodeFamily(family,Wire.One(nodes[node],2));
            return PinSpecs(NodeConfig(section,nodes[node])).SingleOrDefault(p=>p.Slot==pin)
                ?? throw new InvalidDataException($"节点 {node} 没有槽位 {pin.Kind}/{pin.Index}");
        }
        var declaration=Spec(owner,source);
        var peerDeclaration=Spec(peer,target);
        var pin=Proto.Records(nodes[owner],4).SingleOrDefault(p=>Port.Read(Wire.One(p,1))==source)
            ?? NewPin(declaration,GraphFamilies.IsClient(family));
        if(Port.Read(Wire.One(pin,2))!=declaration.Key)
            throw new InvalidDataException("已有引脚的画布序号与定义编号不匹配");
        var existing=Proto.Records(pin,5).ToList();
        if(existing.Any(link=>Wire.Num(link,1)==peer && Port.Read(Wire.One(link,2))==target))
            return graph;
        if(source.Kind==3 && existing.Count!=0)
            throw new InvalidDataException("输入引脚已有连线，请先断开");
        var updated=Wire.Join(pin,Wire.Blob(5,Wire.Edit(storedLink,3,_=>peerDeclaration.Key.Key())));
        nodes[owner]=Wire.Edit(nodes[owner],4,p=>Port.Read(Wire.One(p,1))==source?null:p,updated);
        return Wire.Edit(graph,3,n=>Wire.Num(n,1)==owner?nodes[owner]:n);
    }

    // A graph edit can resolve a chain of multiply/add nodes. Walk only the
    // affected component. Each visit either binds a previously unknown type
    // or makes no change. Data links are physically stored on their inputs.
    private static byte[] InferLinkedTypes(byte[] graph,byte[] section,ulong family,ulong seed)
    {
        var nodes=CompoundNodes(graph);
        var edges=new Dictionary<ulong,List<(Endpoint A,Endpoint B)>>();
        foreach(var (id,node) in nodes)
        foreach(var pin in Proto.Records(node,4))
        {
            var slot=Port.Read(Wire.One(pin,1));
            if(slot.Kind!=3) continue;
            foreach(var link in Proto.Records(pin,5))
            {
                var peer=new Endpoint(Wire.Num(link,1),Port.Read(Wire.One(link,2)));
                if(peer.Pin.Kind!=4) continue;
                var here=new Endpoint(id,slot);
                if(!edges.TryGetValue(id,out var from)) edges.Add(id,from=[]);
                if(!edges.TryGetValue(peer.Node,out var to)) edges.Add(peer.Node,to=[]);
                from.Add((here,peer));
                to.Add((peer,here));
            }
        }
        if(!edges.ContainsKey(seed)) return graph;
        var specs=new Dictionary<ulong,PinSpec[]>();
        var queue=new Queue<ulong>();
        var changed=new HashSet<ulong>();
        bool client=GraphFamilies.IsClient(family);
        (ulong Code,PinSpec Spec) Read(Endpoint endpoint)
        {
            ulong id=endpoint.Node;
            if(!nodes.TryGetValue(id,out var record)) throw new InvalidDataException("未找到相连节点");
            if(!specs.TryGetValue(id,out var ports)) specs[id]=ports=PinSpecs(NodeConfig(section,record));
            var spec=ports.SingleOrDefault(p=>p.Slot==endpoint.Pin)
                ?? throw new InvalidDataException($"未找到节点 {id} 的引脚声明");
            var saved=Proto.Records(record,4).SingleOrDefault(p=>Port.Read(Wire.One(p,1))==endpoint.Pin);
            if(saved!=null && Port.Read(Wire.One(saved,2))!=spec.Key)
                throw new InvalidDataException("相连引脚的编号与定义不对应");
            ulong code=saved==null?0:Wire.Num(saved,4);
            return (code!=0?code:spec.Code,spec);
        }
        void Bind(Endpoint endpoint,ulong code)
        {
            if(!changed.Add(endpoint.Node)) throw new InvalidDataException("相连泛型引脚约束不一致");
            nodes[endpoint.Node]=BindVariant(nodes[endpoint.Node],specs[endpoint.Node],endpoint.Pin,
                code,client,null,LinkedOutputs(nodes,endpoint.Node));
            queue.Enqueue(endpoint.Node);
        }
        queue.Enqueue(seed);
        while(queue.TryDequeue(out var current))
        foreach(var (a,b) in edges[current])
        {
            var (x,left)=Read(a);
            var (y,right)=Read(b);
            if(x==y)continue;
            if(x==0 && left.Generic && y!=0) Bind(a,y);
            else if(y==0 && right.Generic && x!=0) Bind(b,x);
            else if(x!=0 && y!=0 && (left.Generic || right.Generic))
                throw new InvalidDataException($"泛型连线类型冲突：节点 {a.Node} 类型 {x}，节点 {b.Node} 类型 {y}");
        }
        return changed.Count==0?graph:Wire.Edit(graph,3,n=>nodes[Wire.Num(n,1)]);
    }

    private static byte[] InstantiateNode(byte[] section, ulong family, ulong id, byte[] rawKey, string? valueType)
    {
        CheckNodeFamily(family,rawKey);
        var key=InstructionKey.From(rawKey);
        var rule=Binding(key);
        if(rule?.Dynamic==true)
            throw new InvalidDataException("该节点需要绑定到具体信号或结构体定义，请使用关卡中的自定义定义键");
        var baseKey=rawKey;
        ulong revision=0;
        if(key.Type==22001)
        {
            var header=Proto.Records(section,2).Select(DefinitionHeader)
                .SingleOrDefault(h=>InstructionKey.From(Wire.One(h,1))==key)
                ?? throw new InvalidDataException("关卡中没有该自定义定义");
            baseKey=Wire.One(header,2);
            revision=Wire.Num(header,5);
        }
        else if(rule?.Base is ulong fixedId)
        {
            baseKey=fixedId==0?Wire.Join(Wire.Raw(rawKey).Where(x=>x.Field!=5).Select(x=>x.Bytes).ToArray())
                :SignalNodeKey(key.Family,fixedId,true);
        }
        else if(rule?.Choices.Length>0)
            baseKey=SignalNodeKey(key.Family,(ulong)rule.Choices[0][0],true);
        var node=Wire.Join(Wire.UInt(1,id),Wire.Blob(2,rawKey),Wire.Blob(3,baseKey));
        var config=NodeConfig(section,node)??throw new InvalidDataException("缺少节点定义");
        var specs=PinSpecs(config);
        bool client=GraphFamilies.IsClient(family);
        using var stream=new MemoryStream();
        stream.Write(node);
        foreach(var spec in specs) Proto.Blob(stream,4,NewPin(spec,client));
        foreach(var action in Proto.Records(config,107))
            if(Wire.Num(action,1) is 6 or 7) Proto.Blob(stream,8,action);
        if(revision!=0) Proto.UInt(stream,9,revision);
        node=stream.ToArray();
        if(valueType==null) return node;
        var primary=specs.FirstOrDefault(p=>p.Generic)
            ??throw new InvalidDataException("该节点未声明泛型引脚，无需指定 valueType");
        return BindVariant(node,specs,primary.Slot,ScalarCode(client,valueType),client,null,[]);
    }

    private static HashSet<Port> LinkedOutputs(Dictionary<ulong,byte[]> nodes, ulong id) =>
        nodes.Values.SelectMany(n=>Proto.Records(n,4)).SelectMany(p=>Proto.Records(p,5))
            .Where(l=>Wire.Num(l,1)==id).Select(l=>Port.Read(Wire.One(l,2))).ToHashSet();

    private static byte[] ChangePin(byte[] section, Dictionary<ulong,byte[]> nodes, ulong family, ulong id, string op, JsonNode args)
    {
        var node=nodes[id];
        bool client=GraphFamilies.IsClient(family);
        bool raw=op=="pin.set" && args["valueBase64"]!=null;
        bool byIndex=args["pinKeyBase64"]==null;
        if(op=="pin.set" && (raw==(args["value"]!=null) || (raw && args["valueType"]!=null)))
            throw new InvalidDataException("请传入 value 和可选的 valueType，或只传 valueBase64");
        var requested=byIndex ? new Port(args["kind"]?.GetValue<ulong>()??3,args["index"]?.GetValue<ulong>()
            ??throw new InvalidDataException("缺少引脚索引")) : Port.Read(Convert.FromBase64String(McpControl.Text(args,"pinKeyBase64")));
        var saved=Proto.Records(node,4).ToArray();
        var old=saved.SingleOrDefault(p=>Port.Read(Wire.One(p,1))==requested);
        var specs=Array.Empty<PinSpec>();
        PinSpec? spec=null;
        if(byIndex || (op=="pin.set" && !raw))
        {
            CheckNodeFamily(family,Wire.One(node,2));
            specs=PinSpecs(NodeConfig(section,node));
            spec=specs.SingleOrDefault(p=>(byIndex?p.Key:p.Slot)==requested)
                ??throw new InvalidDataException("节点定义未声明此类型和编号的引脚");
            var bySlot=saved.SingleOrDefault(p=>Port.Read(Wire.One(p,1))==spec.Slot);
            var byKey=saved.SingleOrDefault(p=>Proto.Records(p,2).SingleOrDefault() is {} mapped &&
                Port.Read(mapped)==spec.Key);
            if(!ReferenceEquals(bySlot,byKey))
                throw new InvalidDataException("已有引脚的画布序号与定义编号不匹配，请核对 pin.list");
            old=bySlot;
        }
        if(op=="pin.add" && old!=null) return node;
        if(op=="pin.reset" && old==null) return node;
        var key=spec?.Slot.Key()??requested.Key();
        var pin=old??(spec==null?Wire.Join(Wire.Blob(1,key),Wire.Blob(2,key)):NewPin(spec,client));
        if(op=="pin.set" && !raw)
        {
            if(spec!.Key.Kind!=3) throw new InvalidDataException("只有数据输入引脚可以写常量");
            if(Proto.Records(pin,5).Any()) throw new InvalidDataException("输入引脚已连接，请先断开连线");
            var value=args["value"]!;
            string? explicitType=args["valueType"]?.GetValue<string>();
            ulong code=spec.Generic ? Wire.Num(pin,4) : spec.Code;
            if(explicitType!=null)
            {
                var requestedType=ScalarCode(client,explicitType);
                if(!spec.Generic && code!=requestedType) throw new InvalidDataException("valueType 与声明类型不一致");
                code=requestedType;
            }
            if(spec.Generic)
            {
                if(code==0) code=ScalarCode(client,value.GetValueKind() switch {
                    JsonValueKind.String=>"string", JsonValueKind.True or JsonValueKind.False=>"bool",
                    JsonValueKind.Number when value.AsValue().TryGetValue<int>(out _) &&
                        spec.Choices.Any(o=>Wire.Num(o,4)==3)=>"int",
                    JsonValueKind.Number=>"float", _=>throw new InvalidDataException("常量应为数字、字符串或布尔值")
                });
                return BindVariant(node,specs,spec.Slot,code,client,value,LinkedOutputs(nodes,id));
            }
            if(Wire.Num(pin,4)!=0 && Wire.Num(pin,4)!=code) throw new InvalidDataException("存档引脚类型与定义冲突");
            pin=Wire.Edit(pin,3,_=>null,Literal(client,spec.Type,value));
            pin=SetNumber(pin,4,code);
        }
        else if(op=="pin.set")
            pin=Wire.Edit(pin,3,_=>null,Convert.FromBase64String(McpControl.Text(args,"valueBase64")));
        else if(op=="pin.reset")
        {
            var prev=Proto.Records(pin,3).SingleOrDefault();
            if(prev!=null && Wire.Num(prev,1)==10000 && Proto.Records(prev,110).Any())
                pin=Wire.Edit(pin,3,v=>Wire.Edit(v,110,c=>Wire.Edit(c,2,l=>Wire.Join(
                    Wire.Raw(l).Where(p=>p.Field<100 && p.Field!=2).Select(p=>p.Bytes).ToArray()))));
            else pin=Wire.Edit(pin,3,_=>null);
        }
        return Wire.Edit(node,4,p=>old!=null && p.AsSpan().SequenceEqual(old)?pin:p,old==null?pin:null);
    }

    internal static JsonObject ListPins(byte[] root, JsonNode args)
    {
        ulong Id(string name)=>ulong.Parse(McpControl.Text(args,name),CultureInfo.InvariantCulture);
        ulong family=Id("family"), id=Id("id"), nodeId=Id("nodeId");
        var section=Wire.One(root,10);
        var graph=Proto.Records(section,1).Concat(Proto.Records(section,4)).SingleOrDefault(r=>Key(r)==(family,id))
            ?? throw new InvalidDataException("未找到节点图");
        var node=Proto.Records(Wire.One(graph,1),3).SingleOrDefault(n=>Wire.Num(n,1)==nodeId)
            ?? throw new InvalidDataException("当前图中没有此节点");
        var definition=Proto.Records(node,2).SingleOrDefault();
        var specs=PinSpecs(definition==null?null:NodeConfig(section,node));
        var binding=definition==null?null:Binding(InstructionKey.From(definition));
        bool validFamily=definition!=null && Wire.Num(definition,2)==GraphFamilies.Base(family)
            && (Wire.Num(definition,3)==22001 || binding!=null);
        bool client=GraphFamilies.IsClient(family);
        var rows=new JsonArray();
        var declared=new JsonArray();
        var saved=Proto.Records(node,4).ToArray();
        static JsonObject KeyRow(byte[] key)
        {
            var port=Port.Read(key);
            return new JsonObject{["kind"]=port.Kind,["index"]=port.Index,["pinKeyBase64"]=Convert.ToBase64String(key)};
        }
        foreach(var raw in saved)
        {
            var slot=Wire.One(raw,1);
            var row=KeyRow(slot);
            var mapped=Proto.Records(raw,2).SingleOrDefault();
            var spec=specs.SingleOrDefault(p=>p.Slot==Port.Read(slot));
            var links=new JsonArray();
            foreach(var link in Proto.Records(raw,5))
            {
                var target=KeyRow(Wire.One(link,2));
                target["nodeId"]=Wire.Num(link,1).ToString();
                links.Add(target);
            }
            row["slotIndex"]=Port.Read(slot).Index;
            row["declaredIndex"]=mapped==null?null:Port.Read(mapped).Index;
            row["declaredKeyBase64"]=mapped==null?null:Convert.ToBase64String(mapped);
            row["links"]=links;
            row["type"]=Wire.Num(raw,4).ToString();
            row["recordBase64"]=Convert.ToBase64String(raw);
            Describe(row,spec,raw,links.Count>0);
            rows.Add(row);
        }
        foreach(var spec in specs)
        {
            var pin=saved.SingleOrDefault(p=>Port.Read(Wire.One(p,1))==spec.Slot);
            var row=KeyRow(spec.Slot.Key());
            row["index"]=spec.Key.Index;
            row["slotIndex"]=spec.Slot.Index;
            row["declaredIndex"]=spec.Key.Index;
            row["declaredKeyBase64"]=Convert.ToBase64String(spec.Key.Key());
            row["type"]=spec.Code.ToString();
            row["saved"]=pin!=null;
            Describe(row,spec,pin,pin!=null && Proto.Records(pin,5).Any());
            declared.Add(row);
        }
        return new JsonObject { ["items"]=rows,["total"]=rows.Count,["declared"]=declared,["declaredTotal"]=declared.Count };

        void Describe(JsonObject row,PinSpec? spec,byte[]? pin,bool linked)
        {
            ulong code=pin==null?0:Wire.Num(pin,4);
            if(code==0 && spec!=null)code=spec.Code;
            string? scalar=ScalarName(client,code);
            string[] options=spec==null?[]:spec.Choices.Select(c=>ScalarName(client,Wire.Num(c,4)))
                .OfType<string>().Distinct().ToArray();
            bool mismatch=spec!=null && pin!=null && (Proto.Records(pin,2).SingleOrDefault() is not {} mapped ||
                Port.Read(mapped)!=spec.Key || (spec.Code!=0 && spec.Code!=code));
            string reason=!validFamily?"节点定义与图族不匹配":spec==null?"缺少节点或引脚定义":
                spec.Key.Kind!=3?"只支持数据输入":linked?"已有输入连线":mismatch?"存档引脚与定义不符":
                spec.Generic && (binding==null || binding.Choices.Length==0)?"需指定复合类型参数，不能仅用标量推断":
                scalar==null && options.Length==0?"该类型暂不支持标量常量":"";
            row["valueType"]=scalar;
            row["canSetValue"]=reason.Length==0;
            row["valueHint"]=reason.Length!=0?reason:scalar??"通过 value 或 valueType 选择泛型";
            row["generic"]=spec?.Generic??false;
            row["valueTypes"]=JsonSerializer.SerializeToNode(options.Length>0?options:scalar==null?Array.Empty<string>():[scalar]);
            if(pin!=null && !mismatch && !linked && scalar!=null && SavedScalar(pin,client,code) is {} value)
                row["value"]=value;
        }
    }
}
