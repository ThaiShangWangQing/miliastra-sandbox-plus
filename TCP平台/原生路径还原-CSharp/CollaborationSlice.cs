using System.Buffers.Binary;
using System.Globalization;
using System.Text;

// Build a fresh, deterministic GIL from the selected records. Never copy the
// original root, source directory names, account fields or external Lua paths.
internal static class CollaborationSlice
{
    internal const uint LevelId = 0x40000001;
    private static readonly int[] SignalRoles = [1,2,7,9];
    private static readonly int[] PinTags = [100,101,102,103,106];
    private static readonly string[] CategoryNames = ["实体节点图","布尔过滤器节点图","角色技能节点图",
        "状态节点图","职业节点图","道具节点图","整数过滤器节点图","造物状态决策节点图","造物技能节点图",
        "造物状态节点图","角色操控技能节点图"];

    private sealed class Entry(string key,string group,string category,string name,ulong family,ulong id)
    {
        internal readonly string Key=key;
        internal readonly string Group=group;
        internal readonly string Category=category;
        internal readonly string Name=name;
        internal readonly ulong Family=family, Id=id;
        internal readonly HashSet<string> Dependencies=new(StringComparer.Ordinal);
        internal readonly HashSet<string> Errors=new(StringComparer.Ordinal);
        internal readonly List<(int Field,string Part,byte[] Body)> Parts=[];
        internal ulong Directory,Page;
        internal object Describe() => new {
            key=Key,group=Group,category=Category,name=Name,id=Id.ToString(CultureInfo.InvariantCulture),
            family=Family.ToString(CultureInfo.InvariantCulture),
            dependencies=Dependencies.Order(StringComparer.Ordinal).ToArray(),
            warning=Errors.Count==0?null:string.Join("、",Errors)
        };
    }
    private sealed class Index
    {
        internal readonly Dictionary<string,Entry> Entries=new(StringComparer.Ordinal);
        internal readonly Dictionary<string,string> Owners=new(StringComparer.Ordinal);
        internal readonly Dictionary<InstructionKey,Entry> Definitions=new();

        internal Entry Add(string key,string group,string category,string name,ulong family,ulong id)
        {
            var entry=new Entry(key,group,category,name,family,id);
            if(!Entries.TryAdd(key,entry))
                throw new InvalidDataException($"存档中有重复资源键 {key}，无法确认共享范围。");
            return entry;
        }
        internal void Attach(Entry entry,int field,byte[] bytes)
        {
            var key=field is 1 or 50 ? entry.Key : PartKey(field,bytes)
                ?? throw new InvalidDataException($"无法标识 {entry.Key} 的资源记录");
            if(!Owners.TryAdd(key,entry.Key))
                throw new InvalidDataException($"存档中有重复登记 {key}，无法确认共享范围。");
            entry.Parts.Add((field,key,bytes));
        }
        internal void Link(Entry entry,string key)
        {
            if(key==entry.Key)return;
            if(Entries.ContainsKey(key))entry.Dependencies.Add(key);
            else entry.Errors.Add("缺少资源 "+key);
        }
        internal void Reference(Entry entry,InstructionKey key)
        {
            if(key.Id==0 || key.Type!=22001)return;
            if(Definitions.TryGetValue(key,out var owner))Link(entry,owner.Key);
            else entry.Errors.Add($"缺少节点定义 {key.Family}/{key.Id}");
        }
        internal HashSet<string> Expand(IReadOnlySet<string> selected)
        {
            if(selected==null || selected.Count==0)throw new InvalidDataException("有限协作至少选择一项资源。");
            var keep=new HashSet<string>(StringComparer.Ordinal);
            var pending=new Stack<string>(selected);
            while(pending.TryPop(out string? key))
            {
                if(!keep.Add(key))continue;
                if(!Entries.TryGetValue(key,out var entry))
                    throw new InvalidDataException($"资源 {key} 已不存在，请刷新后重新选择。");
                if(entry.Errors.Count>0)
                    throw new InvalidDataException($"资源 {entry.Key} {string.Join("、",entry.Errors)}，请核对原存档。");
                foreach(string dep in entry.Dependencies)pending.Push(dep);
            }
            return keep;
        }
    }

    // Native record identities are independent across namespaces. In particular
    // a definition and an implementation can have the same numeric ID.
    internal static string? PartKey(int field,byte[] row)
    {
        if(field==3)return "categories";
        if(field==6)
        {
            var id=Wire.Num(First(row,1),1);
            return id==0?null:$"struct/{id}";
        }
        var source=field switch{
            2=>First(First(First(row,1),4),1),
            4 or 1=>First(First(row,1),1),
            52=>row,
            53=>First(row,1),
            _=>null
        };
        if(source==null)return null;
        var key=InstructionKey.From(source);
        if(key.Id is 0 or >uint.MaxValue)return null;
        return field switch {
            1=>$"g/{key.Family}/{key.Id}",
            2=>$"def/{key.Family}/{key.Id}",
            4=>$"impl/{key.Family}/{key.Id}",
            52=>$"reg/{key.Family}/{key.Id}",
            53=>$"signal/{key.Id}",
            _=>null
        };
    }

    internal static object[] Catalog(byte[] gil) => Build(gil).Entries.Values
        .OrderBy(r=>r.Group,StringComparer.Ordinal).ThenBy(r=>r.Family).ThenBy(r=>r.Id)
        .Select(r=>r.Describe()).ToArray();

    internal static Dictionary<string,string> MapParts(byte[] gil) => Build(gil).Owners;
    internal static HashSet<string> Expand(byte[] gil,IReadOnlySet<string> selected) => Build(gil).Expand(selected);
    internal static byte[] Project(byte[] gil,IReadOnlySet<(ulong Family,ulong Id)> selected) =>
        Project(gil,selected.Select(key=>$"g/{key.Family}/{key.Id}").ToHashSet(StringComparer.Ordinal));

    internal static byte[] Project(byte[] gil,IReadOnlySet<string> selected)
    {
        var index=Build(gil);
        return Write(index,index.Expand(selected));
    }

    // Data in a running room must stay inside the exact, already-confirmed
    // closure. Use one read of the source for validation, ownership and output.
    internal static byte[] ProjectConfirmed(byte[] gil,IReadOnlySet<string> scope,out Dictionary<string,string> owners)
    {
        var index=Build(gil);
        var closure=index.Expand(scope);
        if(!closure.SetEquals(scope))
            throw new InvalidDataException("依赖超出开房确认范围，已暂停传输。请结束房间并重新确认共享清单。");
        owners=index.Owners.Where(pair=>closure.Contains(pair.Value))
            .ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal);
        return Write(index,closure);
    }

    private static byte[] Write(Index index,HashSet<string> closure)
    {
        var chosen=closure.Select(k=>index.Entries[k]).OrderBy(e=>e.Key,StringComparer.Ordinal).ToArray();
        using var root=new MemoryStream();
        Proto.UInt(root,1,LevelId);
        Proto.Text(root,2,"有限协作副本");
        using var directories=new MemoryStream();
        foreach(var group in chosen.Where(e=>e.Directory!=0).GroupBy(e=>e.Directory).OrderBy(g=>g.Key))
        {
            using var leaves=new MemoryStream();
            foreach(var e in group.OrderBy(e=>e.Id))
                Proto.Blob(leaves,5,Wire.Join(Wire.UInt(1,e.Page),Wire.UInt(2,e.Id)));
            var top=Wire.Join(Wire.Blob(1,"root"u8.ToArray()),Wire.UInt(3,1));
            var other=Wire.Join(Wire.Blob(1,"未分类页签"u8.ToArray()),Wire.UInt(3,2),leaves.ToArray());
            Proto.Blob(directories,1,Wire.Join(Wire.UInt(1,group.Key),Wire.Blob(2,top),Wire.Blob(3,other)));
        }
        Proto.Blob(root,6,directories.ToArray());
        using var section=new MemoryStream();
        using var signals=new MemoryStream();
        using var scripts=new MemoryStream();
        var parts=chosen.SelectMany(r=>r.Parts).OrderBy(p=>p.Field).ThenBy(p=>p.Part,StringComparer.Ordinal);
        foreach(var (field,_,row) in parts)
        {
            if(field==50)Proto.Blob(scripts,1,row);
            else if(field is 52 or 53)Proto.Blob(signals,field-50,row);
            else Proto.Blob(section,field,row);
        }
        if(chosen.Any(e=>e.Group=="复合节点"))
            Proto.Blob(section,3,Wire.Join(Wire.UInt(1,2),Wire.Blob(2,Wire.Blob(1,"复合节点"u8.ToArray()))));
        if(signals.Length>0)Proto.Blob(section,5,signals.ToArray());
        Proto.Blob(root,10,section.ToArray());
        if(scripts.Length>0)
        {
            ulong serial=chosen.Where(e=>e.Group=="客户端脚本" && e.Id is >0x40000000 and <0x40400000)
                .Select(e=>e.Id-0x40000000).DefaultIfEmpty(0UL).Max();
            if(serial>0)Proto.UInt(scripts,2,serial);
            Proto.Blob(root,50,scripts.ToArray());
        }
        int length=checked((int)root.Length);
        byte[] output=new byte[checked(length+24)];
        BinaryPrimitives.WriteInt32BigEndian(output,output.Length-4);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(4),1);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(8),806);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(12),2);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(16),length);
        root.GetBuffer().AsSpan(0,length).CopyTo(output.AsSpan(20));
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(output.Length-4),1657);
        return output;
    }

    private static IEnumerable<byte[]> Rows(byte[] bytes,int field)
    {
        foreach(var f in Wire.Layout(bytes))
            if(f.Field==field && (bytes[f.Start]&7)==2)yield return bytes[f.Payload..f.End];
    }
    private static byte[] First(byte[] bytes,int field) => Rows(bytes,field).FirstOrDefault()??[];
    private static string Label(byte[] bytes,int field)=>Encoding.UTF8.GetString(First(bytes,field));
    private static bool Invalid(Exception e)=>e is InvalidDataException or InvalidOperationException or OverflowException;
    private static Index Build(byte[] gil)
    {
        if(gil.Length<24 || BinaryPrimitives.ReadUInt32BigEndian(gil.AsSpan(16))!=gil.Length-24)
            throw new InvalidDataException("关卡封装长度无效。");
        var index=new Index();
        var rows=new List<(int Field,byte[] Bytes)>();
        foreach(var f in Wire.Layout(gil,20,gil.Length-4))
        {
            if(f.Field is not (10 or 50))continue;
            var part=gil[f.Payload..f.End];
            if(f.Field==50)
            {
                // Do not transport paths or external side files. The saved
                // source and declared fields continue to work as inline Lua.
                try
                {
                    foreach(var script in Rows(part,1))
                    {
                        ulong id=Wire.Num(script,1);
                        if(id==0)continue;
                        var entry=index.Add($"s/{id}","客户端脚本","脚本",Label(script,2),0,id);
                        entry.Directory=69;entry.Page=7900;
                        // Renaming appends f2 in the native record, whereas
                        // merging it back keeps its old slot. Canonical field
                        // order prevents a spurious edit on every later poll.
                        index.Attach(entry,50,Wire.Join(Wire.Raw(script).Where(x=>x.Field is 1 or 2 or 5 or 7 or 8)
                            .OrderBy(x=>x.Field).Select(x=>x.Bytes).ToArray()));
                    }
                }
                catch(InvalidDataException) when(!index.Entries.Values.Any(e=>e.Group=="客户端脚本")){ }
                continue;
            }
            foreach(var r in Wire.Layout(part))
            {
                if(r.Field is not (1 or 2 or 4 or 5 or 6) || (part[r.Start]&7)!=2)continue;
                var bytes=part[r.Payload..r.End];
                if(r.Field==5)
                {
                    try
                    {
                        foreach(var reg in Wire.Layout(bytes))
                            if(reg.Field is 2 or 3 && (bytes[reg.Start]&7)==2)
                                rows.Add((50+reg.Field,bytes[reg.Payload..reg.End]));
                    }
                    catch(InvalidDataException){ }
                }
                else rows.Add((r.Field,bytes));
            }
        }
        var impls=new Dictionary<InstructionKey,byte[]>();
        var definitions=new Dictionary<InstructionKey,byte[]>();
        var signals=new Dictionary<ulong,byte[]>();
        var registers=new Dictionary<InstructionKey,byte[]>();
        foreach(var (field,row) in rows)
        {
            string? part;
            try{part=PartKey(field,row);}
            catch(Exception ex) when(Invalid(ex)){continue;}
            if(part==null)continue;
            if(field is 1 or 4)
            {
                var body=First(row,1);
                var key=InstructionKey.From(First(body,1));
                if(key.Domain!=10000 || !GraphFamilies.IsKnown(key.Family))continue;
                if(field==4 && key.Type==21002)
                {
                    if(!impls.TryAdd(key,Wire.Blob(1,body)))throw new InvalidDataException($"重复实现图 {key.Id}");
                }
                else if(field==1 && key.Type==21001)
                {
                    var family=key.Family;
                    var e=index.Add(part,GraphFamilies.IsServer(family)?"服务器节点图":"客户端节点图",
                        CategoryNames[checked((int)family-20000)],Label(body,2),family,key.Id);
                    (e.Directory,e.Page)=GraphFamilies.Directory(family);
                    index.Attach(e,1,Wire.Blob(1,body));
                }
            }
            else if(field==2)
            {
                var body=First(row,1);
                var key=InstructionKey.From(First(First(body,4),1));
                if(!definitions.TryAdd(key,body))throw new InvalidDataException($"重复节点定义 {key.Id}");
            }
            else if(field==6)
            {
                var template=First(row,1);
                var id=Wire.Num(template,1);
                bool saved=Wire.Num(template,2)==2;
                var entry=index.Add(part,"结构体",saved?"局内存档结构体":"普通结构体",Label(template,501),0,id);
                (entry.Directory,entry.Page)=saved?(33UL,4600UL):(29UL,4100UL);
                var projected=Wire.Join(Wire.Raw(row).Where(x=>x.Field is >=1 and <=5).Select(x=>x.Bytes).ToArray());
                if(Rows(projected,1).Concat(Rows(projected,2)).Any(t=>Wire.Num(t,1)!=id))
                    entry.Errors.Add("结构体编辑版和发布版的编号不一致");
                index.Attach(entry,6,projected);
            }
            else if(field==52)
            {
                var key=InstructionKey.From(row);
                if(!registers.TryAdd(key,row))throw new InvalidDataException($"重复信号登记键 {key.Id}");
            }
            else if(field==53)
            {
                ulong id=Wire.Num(First(row,1),5);
                if(!signals.TryAdd(id,row))throw new InvalidDataException($"重复信号 {id}");
            }
        }
        AttachDefinitions(index,definitions,impls,signals,registers);
        foreach(var e in index.Entries.Values)
        foreach(var (field,_,row) in e.Parts)
        {
            if(field is 1 or 4)ScanGraph(index,e,First(row,1));
            if(field==2)ScanDefinition(index,e,First(row,1));
            if(field==6)ScanStructure(index,e,row);
        }
        return index;
    }

    private static void AttachDefinitions(Index index,Dictionary<InstructionKey,byte[]> defs,
        Dictionary<InstructionKey,byte[]> impls,Dictionary<ulong,byte[]> signals,Dictionary<InstructionKey,byte[]> registers)
    {
        var signalGroups=new Dictionary<ulong,List<InstructionKey>>();
        foreach(var (key,body) in defs)
        {
            var meta=First(body,107);
            ulong op=Wire.Num(meta,1);
            Entry? owner=null;
            if(op==1000)
            {
                owner=index.Add($"compound/{key.Family}/{key.Id}","复合节点","自定义复合节点",Label(body,200),key.Family,key.Id);
                var impl=InstructionKey.From(First(First(body,4),4));
                if(impls.TryGetValue(impl,out var graph))index.Attach(owner,4,graph);
                else owner.Errors.Add($"缺少实现图 {impl.Id}");
            }
            else if(op is 1003 or 1004 or 1005)
            {
                ulong id=Wire.Num(First(meta,(int)op-899),1);
                index.Entries.TryGetValue($"struct/{id}",out owner);
            }
            else if(op is 1001 or 1002 or 1006)
            {
                var payload=First(meta,op==1001?101:op==1002?102:108);
                // Locate the server sender by the peer list, not the display
                // name. Names can collide and are editable within the room.
                var sender=(op==1001 && key.Family==20000)?key:
                    new[]{2,3,4}.SelectMany(f=>Rows(payload,f)).Select(InstructionKey.From)
                    .FirstOrDefault(k=>k.Family==20000 && defs.TryGetValue(k,out var n) && Wire.Num(First(n,107),1)==1001);
                if(sender.Id>0)
                {
                    if(!signalGroups.TryGetValue(sender.Id,out var group))signalGroups[sender.Id]=group=[];
                    group.Add(key);
                    continue;
                }
            }
            owner??=index.Add($"definition/{key.Family}/{key.Id}","节点定义","其他自定义定义",Label(body,200),key.Family,key.Id);
            index.Attach(owner,2,Wire.Blob(1,body));
            index.Definitions.Add(key,owner);
        }

        foreach(var (id,group) in signalGroups)
        {
            var sender=group.First(k=>k.Family==20000 && Wire.Num(First(defs[k],107),1)==1001);
            string name=Label(First(First(defs[sender],107),101),1);
            var entry=index.Add($"signal/{id}","信号","服务器信号",name,20000,id);
            foreach(var k in group)
            {
                index.Attach(entry,2,Wire.Blob(1,defs[k]));
                index.Definitions.Add(k,entry);
            }
            bool original=signals.TryGetValue(id,out var registration);
            if(!original)
            {
                try{registration=LevelEdits.RegistrationForSlice(group.Select(k=>defs[k]).ToList(),name);}
                catch(Exception ex) when(Invalid(ex)){entry.Errors.Add("缺少完整信号登记");continue;}
            }
            index.Attach(entry,53,registration!);
            foreach(var slot in SignalRoles)
            foreach(var raw in Rows(registration!,slot))
            {
                var k=InstructionKey.From(raw);
                if(!group.Contains(k))entry.Errors.Add("信号登记关联不一致");
                index.Attach(entry,52,registers.GetValueOrDefault(k,raw));
            }
        }
    }

    private static void ScanGraph(Index index,Entry owner,byte[] graph)
    {
        foreach(var node in Rows(graph,3))
        {
            foreach(var field in new[]{2,3})
            foreach(var key in Rows(node,field))index.Reference(owner,InstructionKey.From(key));
            foreach(var reference in Rows(node,10))Structure(index,owner,reference,100,1);
            foreach(var pin in Rows(node,4))
            {
                // See ImportReferences.ResolveGraphResources: only traverse
                // these typed paths, never arbitrary IDs in literals or text.
                if(Wire.Num(pin,4)==26)
                {
                    Structure(index,owner,pin,3,110,2,4,100,100,1);
                    Structure(index,owner,pin,3,110,5,100,1,101,1);
                }
            }
        }
        foreach(var reference in Rows(graph,7))
        {
            Structure(index,owner,reference,1,100,1);
            foreach(int tag in PinTags)
            {
                Structure(index,owner,reference,3,tag,4,104,2);
                Structure(index,owner,reference,3,tag,4,102,1,104,2);
            }
        }
    }
    private static void ScanStructure(Index index,Entry owner,byte[] template)
    {
        // A structure (25) or a structure list (26) carries a typed template
        // reference in both the declaration and its optional default value.
        // The owner may itself be referenced by another template.
        foreach(var version in Rows(template,1).Concat(Rows(template,2)))
        foreach(var member in Rows(version,3))
        {
            if(Wire.Num(First(member,1),1) is not (25 or 26) && Wire.Num(member,502) is not (25 or 26))continue;
            Structure(index,owner,member,1,2,2);
            Structure(index,owner,member,3,2,2,2);
            Structure(index,owner,member,3,35,501);
            Structure(index,owner,member,3,36,501);
        }
    }
    private static void ScanDefinition(Index index,Entry owner,byte[] node)
    {
        foreach(var key in Rows(First(node,4),2))index.Reference(owner,InstructionKey.From(key));
        foreach(var tag in PinTags)
        {
            Structure(index,owner,node,tag,4,104,2);
            Structure(index,owner,node,tag,4,102,1,104,2);
        }
    }
    private static void Structure(Index index,Entry owner,byte[] row,params int[] path)
    {
        void Visit(byte[] body,int depth)
        {
            if(depth==path.Length-1)
            {
                var id=Wire.Num(body,path[depth]);
                if(id!=0)index.Link(owner,"struct/"+id);
                return;
            }
            foreach(var child in Rows(body,path[depth]))Visit(child,depth+1);
        }
        Visit(row,0);
    }
}

// Reuse the native 3-role/4-role validation from the import path. An older
// GIL may retain all definitions but lack the registration document.
internal sealed partial class LevelEdits
{
    internal static byte[] RegistrationForSlice(List<byte[]> nodes,string name)=> BuildSignalRegistration(nodes,name);
}
