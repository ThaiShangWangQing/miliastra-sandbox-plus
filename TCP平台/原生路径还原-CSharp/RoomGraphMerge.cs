using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

// Room-only three-way reconciliation of wrapped 10.1 graph records. The
// offline MCP path keeps its original fail-fast policy in GraphMerge.
internal static class RoomGraphMerge
{
    private enum Scope { Record, Graph, Node, Pin, Variable, Comment }
    private enum Item { Node, Pin, Link, Binding, Variable, Comment }
    private readonly record struct Port(ulong Kind, ulong Index)
    {
        internal static Port Read(byte[] raw) => new(Proto.Number(raw,1), Wire.Num(raw,2));
        public override string ToString() => $"{Kind}/{Index}";
    }
    private readonly record struct Ref(bool Binding, ulong Owner, Port Local, Port Remote);
    private static bool Same(byte[]? a, byte[]? b) =>
        ReferenceEquals(a,b) || a!=null && b!=null && a.AsSpan().SequenceEqual(b);

    private static ulong Id(byte[] body,int tag=1)
    {
        // Number requires presence, even when a legacy source explicitly uses 0.
        ulong id=Proto.Number(body,tag);
        if(id>uint.MaxValue)throw new InvalidDataException("节点编号超出范围");
        return id;
    }

    internal static void Validate(byte[] record)
    {
        try { _=new Graph(record); }
        catch(Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        { throw new GraphConflictException("节点图记录缺少有效标识或端点。"+ex.Message); }
    }

    private sealed class Graph
    {
        internal readonly Dictionary<ulong,byte[]> Nodes=new();
        private readonly Dictionary<ulong,HashSet<Ref>> incoming=new();
        internal HashSet<Ref> Refs(ulong id)=>incoming.TryGetValue(id,out var refs)?refs:[];
        internal Graph(byte[] record)
        {
            var body=Wire.One(record,1);
            foreach(var row in Proto.Records(body,3))
            {
                ulong id=Id(row);
                if(!Nodes.TryAdd(id,row))throw new GraphConflictException($"节点编号 {id} 重复，不能确定连线端点");
            }
            void Add(ulong target, Ref reference)
            {
                if(!Nodes.ContainsKey(target))throw new GraphConflictException($"连线或复合引脚引用了不存在的节点 {target}");
                if(!incoming.TryGetValue(target,out var items))incoming[target]=items=[];
                if(!items.Add(reference))throw new GraphConflictException($"节点 {target} 存在重复连线");
            }
            foreach(var (id,row) in Nodes)
            {
                var slots=new HashSet<Port>();
                foreach(var pin in Proto.Records(row,4))
                {
                    Port local=Port.Read(Wire.One(pin,1));
                    if(!slots.Add(local))throw new GraphConflictException($"节点 {id} 存在重复引脚 {local}");
                    int count=0;
                    foreach(var edge in Proto.Records(pin,5))
                    {
                        Port remote=Port.Read(Wire.One(edge,2));
                        if((local.Kind,remote.Kind) is not ((2,1) or (3,4)))
                            throw new GraphConflictException($"节点 {id} 连线方向不合法");
                        if(local.Kind==3 && ++count>1)
                            throw new GraphConflictException($"节点 {id} 的输入引脚 {local} 同时连接多个数据源");
                        Add(Id(edge),new(false,id,local,remote));
                    }
                }
            }
            foreach(var row in Proto.Records(body,4))
                Add(Id(row,2),new(true,0,Port.Read(Wire.One(row,1)),Port.Read(Wire.One(row,3))));
        }
    }

    private static byte[] RewriteId(byte[] data,int tag,IReadOnlyDictionary<ulong,ulong> ids)
    {
        if(!ids.TryGetValue(Id(data,tag),out var replacement))return data;
        using var output=new MemoryStream();
        foreach(var f in Wire.Raw(data))
            if(f.Field==tag)Proto.UInt(output,tag,replacement);
            else output.Write(f.Bytes);
        return output.ToArray();
    }

    private static ulong Allocate(HashSet<ulong> reserved, ref ulong last)
    {
        // The room frame size is well below the number of encodable node IDs.
        do { last=last>=uint.MaxValue?1:last+1; } while(!reserved.Add(last));
        return last;
    }

    private static void CheckMap(IReadOnlyDictionary<ulong,ulong> ids)
    {
        if(ids.Keys.Any(x=>x>uint.MaxValue)||ids.Values.Any(x=>x is 0 or >uint.MaxValue)||
            ids.Values.Distinct().Count()!=ids.Count)
            throw new GraphConflictException("节点重排编号无效或目标不唯一");
    }

    // If a new local addition took an ID which was free when the request
    // was sent, reserve a fresh one for it. Apply this map simultaneously,
    // and only to the current local copy, never to the original sent basis.
    internal static Dictionary<ulong,ulong> ExpandRemap(byte[] current,
        IReadOnlyDictionary<ulong,ulong> requested,byte[]? authoritative=null)
    {
        if(requested.Count==0)return [];
        CheckMap(requested);
        var all=new Dictionary<ulong,ulong>(requested);
        var occupied=new Graph(current).Nodes.Keys.ToHashSet();
        var collisions=requested.Values.Where(x=>occupied.Contains(x)&&!requested.ContainsKey(x)).Order().ToArray();
        if(collisions.Length==0)return all;
        occupied.UnionWith(requested.Keys);
        occupied.UnionWith(requested.Values);
        if(authoritative!=null)occupied.UnionWith(new Graph(authoritative).Nodes.Keys);
        ulong last=occupied.Max();
        foreach(var id in collisions)all.Add(id,Allocate(occupied,ref last));
        return all;
    }

    // A batch uses simultaneous substitution. A second batch targets the
    // result of the first. 3->4 then 4->5 therefore returns only 3->5.
    internal static Dictionary<ulong,ulong> Compose(IReadOnlyDictionary<ulong,ulong> first,
        IReadOnlyDictionary<ulong,ulong> second)
    {
        CheckMap(first);CheckMap(second);
        var remapped=first.Values.ToHashSet();
        var result=new Dictionary<ulong,ulong>();
        foreach(var (source,target) in first)
        {
            ulong final=second.TryGetValue(target,out var moved)?moved:target;
            if(source!=final)result.Add(source,final);
        }
        foreach(var (source,target) in second)
        {
            if(remapped.Contains(source) || source==target)continue;
            if(first.ContainsKey(source))throw new GraphConflictException($"同一节点号 {source} 被不同对象重复使用");
            result.Add(source,target);
        }
        CheckMap(result);
        return result;
    }

    // WPF stores execution links on outputs and data links on inputs. Never
    // rewrite definition IDs, literal integers or slot numbers with equal values.
    internal static byte[] Remap(byte[] proposed,IReadOnlyDictionary<ulong,ulong> ids)
    {
        if(ids.Count==0)return proposed;
        CheckMap(ids);
        try
        {
            var original=new Graph(proposed);
            var used=new HashSet<ulong>();
            foreach(var id in original.Nodes.Keys)
            {
                ulong next=ids.TryGetValue(id,out var replacement)?replacement:id;
                if(next>uint.MaxValue || next==0 && id!=0 || !used.Add(next))
                    throw new GraphConflictException($"节点编号 {next} 无效或已被占用，请重新读取当前图");
            }
            var result=Wire.Edit(proposed,1,body=>{
                body=Wire.Edit(body,3,node=>Wire.Edit(RewriteId(node,1,ids),4,pin=>
                    Wire.Edit(pin,5,edge=>RewriteId(edge,1,ids))));
                return Wire.Edit(body,4,row=>RewriteId(row,2,ids));
            });
            _=new Graph(result);
            return result;
        }
        catch(Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        { throw new GraphConflictException("节点重编号失败，原始图缺少有效标识或端点。"+ex.Message); }
    }

    private static Dictionary<ulong,ulong> Collisions(Graph prior,Graph local,Graph incoming)
    {
        var shared=local.Nodes.Keys.Intersect(incoming.Nodes.Keys).Except(prior.Nodes.Keys).ToHashSet();
        if(shared.Count==0)return [];
        var split=shared.Where(id=>!Same(local.Nodes[id],incoming.Nodes[id]) ||
            !local.Refs(id).SetEquals(incoming.Refs(id))).ToHashSet();
        if(split.Count==0)return [];
        // A pair of identically shaped new nodes can point at different new
        // children with the same number. Split the entire shared component.
        var adjacent=new Dictionary<ulong,List<ulong>>();
        void Connect(ulong from,ulong to)
        {
            if(!adjacent.TryGetValue(from,out var list))adjacent[from]=list=[];
            list.Add(to);
        }
        foreach(var id in shared)
        foreach(var link in incoming.Refs(id).Concat(local.Refs(id)))
            if(!link.Binding && shared.Contains(link.Owner))
            {
                Connect(link.Owner,id);
                Connect(id,link.Owner);
            }
        var pending=new Queue<ulong>(split);
        while(pending.TryDequeue(out var id))
            if(adjacent.TryGetValue(id,out var others))
                foreach(var other in others)if(split.Add(other))pending.Enqueue(other);
        var reserved=prior.Nodes.Keys.Concat(local.Nodes.Keys).Concat(incoming.Nodes.Keys).ToHashSet();
        ulong candidate=reserved.Max();
        var map=new Dictionary<ulong,ulong>();
        foreach(var id in split.Order())map.Add(id,Allocate(reserved,ref candidate));
        return map;
    }

    internal static byte[] Merge(byte[] basis,byte[] current,byte[] proposed,
        Func<string,string,string,string,string,bool> choose, Action<ulong,ulong> remap)
    {
        string path="节点图";
        try
        {
            var key=LevelEdits.Key(basis);
            path=$"节点图 {key.Family}/{key.Id}";
            if(key!=LevelEdits.Key(current) || key!=LevelEdits.Key(proposed))
                throw new GraphConflictException(path+" 资源键已变更");
            var old=new Graph(basis);
            var left=new Graph(current);
            var right=new Graph(proposed);
            if(Same(current,proposed) || Same(proposed,basis))return current;
            if(Same(current,basis))return proposed;
            var map=Collisions(old,left,right);
            if(map.Count>0)
            {
                proposed=Remap(proposed,map);
                right=new Graph(proposed);
            }

            // Treat deletion and its implicit disconnects as a single decision.
            // Omitting the restored node from the merge base lets the surviving
            // branch reintroduce both the node and any links directed to it.
            var remove=new HashSet<ulong>();
            var restore=new HashSet<ulong>();
            foreach(var (id,row) in old.Nodes.OrderBy(x=>x.Key))
            {
                var a=left.Nodes.GetValueOrDefault(id);
                var b=right.Nodes.GetValueOrDefault(id);
                if(a!=null && b!=null)continue;
                var kept=a==null?right:left;
                bool modified=(a??b)!=null && (!Same(row,a??b) || !kept.Refs(id).IsSubsetOf(old.Refs(id)));
                if(modified)
                {
                    string Show(Graph graph,byte[]? n) => n==null?"已删除":NodeDescription(n)+$" · 被引用 {graph.Refs(id).Count} 次";
                    bool useRight=choose($"{path} / 节点 {id} / 删除或保留","删除与编辑",
                        Show(old,row),Show(left,a),Show(right,b));
                    if((useRight?b:a)!=null){restore.Add(id);continue;}
                }
                remove.Add(id);
            }
            if(remove.Count+restore.Count>0)
            {
                current=Prune(current,remove);
                proposed=Prune(proposed,remove);
                remove.UnionWith(restore);
                basis=Prune(basis,remove);
            }
            var result=new Combine(choose).Fields(Scope.Record,path,basis,current,proposed);
            _=new Graph(result);
            foreach(var (from,to) in map)remap(from,to);
            return result;
        }
        catch(Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        { throw new GraphConflictException($"{path} 无法合并。{ex.Message}"); }
    }

    private static byte[] Prune(byte[] record,HashSet<ulong> removed)
    {
        if(removed.Count==0)return record;
        return Wire.Edit(record,1,graph=>{
            graph=Wire.Edit(graph,3,node=>removed.Contains(Id(node))?null:
                Wire.Edit(node,4,pin=>Wire.Edit(pin,5,edge=>removed.Contains(Id(edge))?null:edge)));
            return Wire.Edit(graph,4,b=>removed.Contains(Id(b,2))?null:b);
        });
    }

    private static string Label(Scope scope,int field) => (scope,field) switch
    {
        (Scope.Graph,2)=>"图名称", (Scope.Graph,7)=>"依赖", (Scope.Graph,101)=>"筛选间隔",
        (Scope.Node,2)=>"节点定义与引脚", (Scope.Node,3)=>"执行指令", (Scope.Node,5)=>"节点位置",
        (Scope.Node,7)=>"节点注释", (Scope.Node,9)=>"定义版本",
        (Scope.Pin,2)=>"引脚定义", (Scope.Pin,3)=>"引脚常量与类型", (Scope.Pin,5)=>"数据来源",
        (Scope.Variable,2)=>"变量名", (Scope.Variable,3)=>"变量类型与默认值",
        (Scope.Comment,1)=>"注释正文", (Scope.Comment,2)=>"注释位置",
        _=>$"字段 {field}"
    };

    private static string Short(string text)
    {
        var s=text.Replace('\r',' ').Replace('\n',' ');
        return s.Length<=84?s:s[..84]+"…";
    }
    private static string Fingerprint(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes))[..12];
    private static string Binary(byte[] bytes)=>$"{bytes.Length} 字节 · {Fingerprint(bytes)}";
    private static uint FloatBits(byte[] body,int tag)
    {
        var f=Wire.Raw(body).SingleOrDefault(v=>v.Field==tag).Bytes;
        if(f==null)return 0;
        if(f.Length!=5 || (f[0]&7)!=5)throw new InvalidDataException("无效的坐标字段");
        return BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(1));
    }
    private static string Position(byte[] body,int first) =>
        FormattableString.Invariant($"({BitConverter.UInt32BitsToSingle(FloatBits(body,first))}, {BitConverter.UInt32BitsToSingle(FloatBits(body,first+1))})");
    private static string NodeDescription(byte[] node)
    {
        var def=Proto.Records(node,2).FirstOrDefault();
        return (def==null?"节点":"定义 "+Wire.Num(def,5))+" · "+Position(node,5)+" · "+Fingerprint(node);
    }
    private static string Literal(byte[] value)
    {
        if(Wire.Num(value,1)==10000)value=Wire.One(Wire.One(value,110),2);
        if(Wire.Num(value,2)!=1)return "未设置 · "+Binary(value);
        var type=Wire.Num(value,1);
        if(type is not (2 or 4 or 5 or 6))return Binary(value);
        var payload=Wire.One(value,100+(int)type);
        return type switch
        {
            2=>unchecked((int)Wire.Num(payload,1)).ToString(CultureInfo.InvariantCulture),
            4=>BitConverter.UInt32BitsToSingle(FloatBits(payload,1)).ToString(CultureInfo.InvariantCulture),
            5=>"“"+Short(Encoding.UTF8.GetString(Proto.Records(payload,1).SingleOrDefault()??[]))+"”",
            6=>Wire.Num(payload,1)==0?"假":"真",
            _=>Binary(value)
        };
    }
    private static string Describe(Scope scope,int tag,byte[]? data)
    {
        if(data==null)return "未设置";
        try
        {
            return (scope,tag) switch
            {
                (Scope.Graph,2) or (Scope.Comment,1) or (Scope.Variable,2)=>Short(Wire.Text(data,tag)),
                (Scope.Node,5) or (Scope.Comment,2)=>Position(data,tag),
                (Scope.Graph,101)=>BitConverter.UInt32BitsToSingle(FloatBits(data,101)).ToString(CultureInfo.InvariantCulture),
                (Scope.Node,2) or (Scope.Node,3)=>$"定义 {Wire.Num(Wire.One(data,tag),5)} · {Fingerprint(data)}",
                (Scope.Pin,3)=>Literal(Wire.One(data,3))+" · "+Fingerprint(data),
                (Scope.Pin,5)=>"节点 "+Id(Wire.One(data,5))+" / "+Port.Read(Wire.One(Wire.One(data,5),2)),
                (Scope.Variable,3)=>$"类型 {Wire.Num(data,3)} · "+Literal(Wire.One(data,4)),
                _=>Binary(data)
            };
        }
        catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException or OverflowException)
        { return Binary(data); }
    }

    private sealed class Combine(Func<string,string,string,string,string,bool> choose)
    {
        internal byte[] Fields(Scope scope,string path,byte[] a,byte[] b,byte[] c)
        {
            if(Same(b,c) || Same(a,c))return b;
            if(Same(a,b))return c;
            // Coordinates describe a single drag. A definition substitution and
            // its old slots are also inseparable, as are typed constants.
            bool replaced=scope==Scope.Node && (!Same(Proto.Records(b,2).SingleOrDefault(),Proto.Records(c,2).SingleOrDefault())
                || !Same(Proto.Records(b,3).SingleOrDefault(),Proto.Records(c,3).SingleOrDefault()));
            int Group(int f)=>(scope,f) switch
            {
                (Scope.Node,6)=>5, (Scope.Comment,3)=>2,
                (Scope.Node,3 or 4 or 8 or 9 or 10 or 11) when replaced=>2,
                (Scope.Pin,4)=>3, (Scope.Variable,4 or 7 or 8)=>3,
                _=>f
            };
            Dictionary<int,byte[]> Split(byte[] x)=>Wire.Raw(x).GroupBy(v=>Group(v.Field))
                .ToDictionary(g=>g.Key,g=>Wire.Join(g.Select(v=>v.Bytes).ToArray()));
            var prior=Split(a);
            var local=Split(b);
            var remote=Split(c);
            var changes=new Dictionary<int,byte[]>();
            foreach(int f in prior.Keys.Union(remote.Keys).Order())
            {
                byte[]? old=prior.GetValueOrDefault(f), now=local.GetValueOrDefault(f), offered=remote.GetValueOrDefault(f);
                if(Same(old,offered) || Same(now,offered))continue;
                if(Same(old,now)){changes[f]=offered??[];continue;}
                changes[f]=(scope,f) switch
                {
                    (Scope.Record,1)=>Wire.Blob(1,Fields(Scope.Graph,path,Wire.One(a,1),Wire.One(b,1),Wire.One(c,1))),
                    (Scope.Graph,3)=>Items(Item.Node,path,f,old,now,offered),
                    (Scope.Graph,4)=>Items(Item.Binding,path,f,old,now,offered),
                    (Scope.Graph,5)=>Items(Item.Comment,path,f,old,now,offered),
                    (Scope.Graph,6)=>Items(Item.Variable,path,f,old,now,offered),
                    (Scope.Node,4)=>Items(Item.Pin,path,f,old,now,offered),
                    (Scope.Pin,5) when Port.Read(Wire.One(b,1)).Kind==2=>Items(Item.Link,path,f,old,now,offered),
                    _=>PickField(scope,path,f,old,now,offered)
                };
            }
            if(changes.Count==0)return b;
            using var output=new MemoryStream();
            var written=new HashSet<int>();
            foreach(var item in Wire.Raw(b))
            {
                var f=Group(item.Field);
                if(!changes.TryGetValue(f,out var value))output.Write(item.Bytes);
                else if(written.Add(f))output.Write(value);
            }
            foreach(var (f,value) in changes)if(!written.Contains(f))output.Write(value);
            return output.ToArray();
        }
        private byte[] PickField(Scope scope,string path,int field,byte[]? a,byte[]? b,byte[]? c)
        {
            var title=Label(scope,field);
            return (choose(path+" / "+title,title,Describe(scope,field,a),Describe(scope,field,b),Describe(scope,field,c))?c:b)??[];
        }

        private static string Key(Item kind,byte[] body)=>kind switch
        {
            Item.Node=>"节点 "+Id(body),
            Item.Pin=>"引脚 "+Port.Read(Wire.One(body,1)),
            Item.Link=>$"连线至节点 {Id(body)} / {Port.Read(Wire.One(body,2))}",
            Item.Binding=>$"复合端口 {Port.Read(Wire.One(body,1))} → {Id(body)} / {Port.Read(Wire.One(body,3))}",
            Item.Variable=>"变量 "+Wire.Text(body,2),
            Item.Comment=>"注释 "+Position(body,2),
            _=>throw new InvalidOperationException("未知图内记录")
        };

        private static Dictionary<string,byte[]> Index(Item kind,int tag,byte[]? bytes)
        {
            var map=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            foreach(var row in Proto.Records(bytes??[],tag))
                if(!map.TryAdd(Key(kind,row),row))throw new GraphConflictException("同图内重复的"+Short(Key(kind,row)));
            return map;
        }

        // Notes have no persistent IDs. Pair a unique moved note by its
        // unchanged text, or a renamed variable by its unchanged type/value.
        private static void Align(Item kind,Dictionary<string,byte[]> basis,Dictionary<string,byte[]> side)
        {
            if(kind is not (Item.Variable or Item.Comment))return;
            string Identity(byte[] row)=>Convert.ToBase64String(Wire.Join(Wire.Raw(row)
                .Where(f=>kind==Item.Comment?f.Field is not (2 or 3):f.Field!=2).Select(f=>f.Bytes).ToArray()));
            var missing=basis.Where(kv=>!side.ContainsKey(kv.Key)).ToLookup(kv=>Identity(kv.Value),StringComparer.Ordinal);
            var added=side.Where(kv=>!basis.ContainsKey(kv.Key)).ToLookup(kv=>Identity(kv.Value),StringComparer.Ordinal);
            foreach(var group in missing)
            {
                var matches=added[group.Key];
                if(group.Count()!=1 || matches.Count()!=1)continue;
                var renamed=matches.Single();
                side.Remove(renamed.Key);
                side.Add(group.Single().Key,renamed.Value);
            }
        }

        private byte[] Items(Item kind,string path,int field,byte[]? a,byte[]? b,byte[]? c)
        {
            var old=Index(kind,field,a);
            var now=Index(kind,field,b);
            var next=Index(kind,field,c);
            Align(kind,old,now);
            Align(kind,old,next);
            using var output=new MemoryStream();
            var unique=new HashSet<string>(StringComparer.Ordinal);
            foreach(var key in now.Keys.Union(next.Keys))
            {
                byte[]? before=old.GetValueOrDefault(key),left=now.GetValueOrDefault(key),right=next.GetValueOrDefault(key);
                string display=key.Length<100?key:Short(key)+" · "+Fingerprint(Encoding.UTF8.GetBytes(key));
                string rowPath=path+" / "+display;
                byte[]? row;
                if(Same(left,right) || Same(before,right))row=left;
                else if(Same(before,left))row=right;
                else if(kind==Item.Pin && left!=null && right!=null &&
                    Same(Proto.Records(left,2).SingleOrDefault(),Proto.Records(right,2).SingleOrDefault()))
                    row=Fields(Scope.Pin,rowPath,before??[],left,right);
                else if(before!=null && left!=null && right!=null && kind is Item.Node or Item.Variable or Item.Comment)
                    row=Fields(kind==Item.Node?Scope.Node:kind==Item.Variable?Scope.Variable:Scope.Comment,rowPath,before,left,right);
                else
                {
                    string Value(byte[]? raw)=>raw==null?"不存在":kind==Item.Comment?
                        Short(Wire.Text(raw,1))+" "+Position(raw,2):Binary(raw);
                    string label=before==null?"同时新增":left==null||right==null?"删除与编辑":"记录内容";
                    row=choose(rowPath+" / "+label,label,Value(before),Value(left),Value(right))?right:left;
                }
                if(row==null)continue;
                if(!unique.Add(Key(kind,row)))throw new GraphConflictException($"选择结果含有重复的{display}，请调整冲突项");
                Proto.Blob(output,field,row);
            }
            return output.ToArray();
        }
    }
}
