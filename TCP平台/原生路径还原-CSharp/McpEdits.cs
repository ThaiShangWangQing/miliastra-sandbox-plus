using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    internal byte[] ApplyMcpChanges(byte[] root,JsonArray changes,JsonArray results) =>
        Transform(root, changes, results, this);

    // The online adapter can only supply a live graph and a list of graph edits.
    // It has no file owner, commit path or backup manager.
    internal static byte[] ProjectCanvas(byte[] source, byte[] graph, JsonArray changes, JsonArray results)
    {
        var header=Wire.One(graph,1);
        var key=Key(Wire.Blob(1,graph));
        if(!GraphFamilies.IsKnown(key.Family) || key.Id==0 || Wire.Num(header,3)!=21001 ||
            changes.Count is <1 or >256)throw new InvalidDataException("仅允许同一普通图上的 1 到 256 项编辑");
        foreach(var row in changes)
        {
            string op=McpControl.Text(row!,"operation");
            if(op is not ("node.move" or "node.add" or "node.instantiate" or "node.replace" or "node.remove"
                or "pin.add" or "pin.set" or "pin.reset" or "edge.connect" or "edge.disconnect" or "edge.link" or "edge.unlink"
                or "variable.add" or "variable.replace" or "variable.remove" or "graph.properties.set" or "graph.replace" or "signal.place"))
                throw new InvalidDataException("不支持的画布编辑 "+op);
            var args=row!["arguments"]!.AsObject();
            if (McpControl.Text(args,"family")!=key.Family.ToString() || McpControl.Text(args,"id")!=key.Id.ToString() ||
                args["nodeId"] is {} node && (!uint.TryParse(node.ToString(),out var id) || id==0))
                throw new InvalidDataException("图或节点编号不匹配");
        }
        using var section=new MemoryStream();
        Proto.Blob(section,1,Wire.Blob(1,graph));
        // Only the definition and signal tables may come from the matched GIL.
        foreach(var table in Proto.Records(source,10))
        foreach(int field in new[]{2,5})
        foreach(var record in Proto.Records(table,field))Proto.Blob(section,field,record);
        var root=Transform(Wire.Blob(10,section.ToArray()),changes,results,null);
        var updated=Wire.One(Wire.One(Wire.One(root,10),1),1);
        if(!Wire.One(updated,1).AsSpan().SequenceEqual(header))throw new InvalidDataException("图标识不能变更");
        return updated;
    }

    private static byte[] Transform(byte[] root,JsonArray changes,JsonArray results,LevelEdits? fileOwner)
    {
        var bindings=new Dictionary<string,JsonObject>(StringComparer.Ordinal);
        var touchedGraphs=new HashSet<(ulong Family,ulong Id)>();
        JsonNode Resolve(JsonNode value)
        {
            if(value is JsonObject reference && reference.Count==1 && reference["$ref"] is JsonValue path)
            {
                var parts=path.ToString().Split('.',2);
                if(parts.Length!=2 || !bindings.TryGetValue(parts[0],out var result) || result[parts[1]] is not JsonNode bound)
                    throw new InvalidDataException("Unknown transaction reference: "+path);
                return bound.DeepClone();
            }
            if(value is JsonObject map)
            {
                var copy=new JsonObject();
                foreach(var (key,v) in map) copy[key]=v==null?null:Resolve(v);
                return copy;
            }
            if(value is JsonArray array) return new JsonArray(array.Select(v=>v==null?null:Resolve(v)).ToArray());
            return value.DeepClone();
        }
        foreach(var step in changes)
        {
            var item=step??throw new InvalidDataException("Missing transaction step");
            var op=McpControl.Text(item,"operation");
            var a=Resolve(item["arguments"]??throw new InvalidDataException("Missing operation arguments"));
            ulong Id(string key)=>ulong.Parse(McpControl.Text(a,key),NumberStyles.None,CultureInfo.InvariantCulture);
            byte[] Str(string key)=>Encoding.UTF8.GetBytes(McpControl.Text(a,key));
            byte[] Raw(string key)=>Convert.FromBase64String(McpControl.Text(a,key));
            var output=new JsonObject();
            if(op is "edge.link" or "edge.unlink")
            {
                var from=a["from"]!;var to=a["to"]!;
                var pair=(from["kind"]!.GetValue<int>(),to["kind"]!.GetValue<int>());
                if(pair is not ((2,1) or (4,3))) throw new InvalidDataException("Invalid edge direction");
                var (owner,other)=pair==(2,1)?(from,to):(to,from);
                static byte[] Port(JsonNode endpoint)
                {
                    var index=endpoint["index"]!.GetValue<ulong>();
                    return Wire.Join(Wire.UInt(1,endpoint["kind"]!.GetValue<ulong>()),index==0?[]:Wire.UInt(2,index));
                }
                var target=Port(other);
                a["nodeId"]=McpControl.Text(owner,"nodeId");
                a["pinKeyBase64"]=Convert.ToBase64String(Port(owner));
                a["linkBase64"]=Convert.ToBase64String(Wire.Join(Wire.UInt(1,ulong.Parse(McpControl.Text(other,"nodeId"))),
                    Wire.Blob(2,target),Wire.Blob(3,target)));
                op=op=="edge.link"?"edge.connect":"edge.disconnect";
            }
            switch(op)
            {
                case "graph.duplicate":
                    byte[] copy;
                    if (a["recordBase64"] != null) copy=Raw("recordBase64");
                    else
                    {
                        var requested = (Id("family"), Id("id"));
                        copy = Wire.One(Proto.Records(Wire.One(root,10),1).Single(r => Key(r) == requested),1);
                    }
                    var source=Wire.One(copy,1);
                    if (a["family"] != null && (Wire.Num(source,2),Wire.Num(source,5)) != (Id("family"),Id("id")))
                        throw new InvalidDataException("源图标识与正文不一致");
                    if(Wire.Num(source,3)!=21001 || !Proto.Records(Wire.One(root,10),1).Any(r=>Key(r)==(Wire.Num(source,2),Wire.Num(source,5))))
                        throw new InvalidDataException("未找到源节点图");
                    var newName=McpControl.Text(a,"name");
                    if(string.IsNullOrWhiteSpace(newName)||newName.Length>30)throw new InvalidDataException("节点图名称长度无效");
                    copy=Wire.Edit(copy,1,k=>Wire.Join(Wire.Raw(k).Where(f=>f.Field!=5).SelectMany(f=>f.Bytes).ToArray()));
                    copy=Wire.Edit(copy,2,_=>null,Str("name"));
                    root=CreateGraph(root,[Wire.Blob(17,Wire.Blob(1,copy)),Wire.UInt(12,Id("folderId"))],out var duplicateId);
                    output["id"]=duplicateId.ToString();
                    output["family"]=Wire.Num(source,2).ToString();break;
                case "graph.create":
                    ulong family=Id("family");
                    root=EnsureImportCategory(root,DirectoryFor(family).Category);
                    var header=Wire.Join(Wire.UInt(1,10000),Wire.UInt(2,family),Wire.UInt(3,21001));
                    var graph=Wire.Blob(1,Wire.Join(Wire.Blob(1,header),Wire.Blob(2,Str("name"))));
                    root=CreateGraph(root,[Wire.Blob(17,graph),Wire.UInt(12,Id("folderId"))],out var graphId);
                    output["id"]=graphId.ToString();output["family"]=family.ToString();break;
                case "graph.rename":
                    root=Rename(root,[Wire.UInt(16,Id("family")),Wire.UInt(12,Id("id")),Wire.Blob(15,Str("name"))]);break;
                case "graph.delete":
                    root=DeleteResource(root,Id("family"),Id("id"),DirectoryFor(Id("family")));break;
                case "folder.create": case "folder.rename": case "folder.move": case "folder.delete":
                    ulong category=Id("category");
                    ulong folder;
                    if(op=="folder.create")
                    {
                        root=EnsureImportCategory(root,category);
                        var cat=Proto.Records(Wire.One(root,6),1).Single(c=>Wire.Num(c,1)==category);
                        ulong MaxId(byte[] f)=>Math.Max(Wire.Num(f,3),Proto.Records(f,4).Select(MaxId).DefaultIfEmpty().Max());
                        folder=checked(1+Math.Max(MaxId(Wire.One(cat,2)),MaxId(Wire.One(cat,3))));
                    }
                    else folder=Id("id");
                    var request=Wire.Join(Wire.UInt(1,category),Wire.UInt(2,folder));
                    if(op=="folder.delete")
                    {
                        _ = FolderName(root,category,folder);
                        root=DeleteFolder(root,request);
                    }
                    else
                    {
                        byte[] folderName=op=="folder.move" && a["name"]==null
                            ? FolderName(root,category,folder) : Str("name");
                        if (op=="folder.move" && Id("parentId")==0)
                            throw new InvalidDataException("目标父目录无效");
                        root=EditFolder(root,Wire.Join(request,Wire.UInt(3,op=="folder.rename"?0:Id("parentId")),
                            Wire.Blob(4,folderName),Wire.UInt(5,op=="folder.create"?6UL:3UL)));
                    }
                    output["id"]=folder.ToString();break;
                case "folder.duplicate":
                    root=DuplicateFolder(root,Id("category"),Id("id"),Id("parentId"),Str("name"),output);
                    break;
                case "script.move":
                    root=MoveGraph(root,Wire.Join(Wire.UInt(1,69),Wire.UInt(2,Id("folderId")),
                        Wire.UInt(3,7900),Wire.UInt(4,Id("id"))));
                    break;
                case "resource.move":
                    root=MoveGraph(root,Wire.Join(Wire.UInt(1,Id("category")),Wire.UInt(2,Id("folderId")),Wire.UInt(3,Id("page")),Wire.UInt(4,Id("id"))));break;
                case "graph.move":
                    var location=DirectoryFor(Id("family"));
                    root=MoveGraph(root,Wire.Join(Wire.UInt(1,location.Category),Wire.UInt(2,Id("folderId")),
                        Wire.UInt(3,location.Page),Wire.UInt(4,Id("id"))));
                    break;
                case "script.create":
                    root=EditScript(root,"create",[Wire.Blob(15,Str("name")),Wire.UInt(12,Id("folderId")),[],Wire.Blob(15,[])],out var scriptId);
                    output["id"]=scriptId.ToString();break;
                case "script.rename": case "script.path":
                    root=EditScript(root,op=="script.rename"?"modifyname":"modifypath",[Wire.UInt(12,Id("id")),Wire.Blob(15,Str(op=="script.rename"?"name":"path"))],out _);break;
                case "script.write":
                    var current=Proto.Records(Wire.One(root,50),1).Single(r=>Wire.Num(r,1)==Id("id"));
                    if(Proto.Records(current,3).Any(p=>p.Length>0)) throw new InvalidDataException("Linked script: edit the linked source or detach its path first");
                    var updated=Wire.Edit(current,5,_=>null,Str("source"));
                    root=(fileOwner??throw new InvalidOperationException("需要离线宿主")).SaveScripts(root,Wire.Blob(1,Wire.Blob(1,updated)),1,false);break;
                case "script.delete":root=DeleteResource(root,0,Id("id"),(69,7900));break;
                case "resource.replace":
                    var (table,slot,idField)=(Id("kind"),Id("subtype")) switch {
                        (25,0)=>(18,1,1),(1,23)=>(30,1,1),(1,8)=>(9,502,501),
                        _=>throw new InvalidDataException("This resource has a dedicated editor or is a runtime projection")};
                    var data=Wire.One(root,table);
                    var replacement=Raw("recordBase64");
                    ulong target=Id("id");
                    if(Proto.Number(replacement,idField)!=target) throw new InvalidDataException("Resource ID mismatch");
                    var prior=Proto.Records(data,slot).Single(r=>Proto.Number(r,idField)==target);
                    if(table==9 && !Wire.Raw(prior).Where(p=>p.Field is 503 or 504).SelectMany(p=>p.Bytes)
                        .SequenceEqual(Wire.Raw(replacement).Where(p=>p.Field is 503 or 504).SelectMany(p=>p.Bytes)))
                        throw new InvalidDataException("Widget parent/children must be updated together through asset import");
                    root=ReplaceSection(root,table,Wire.Edit(data,slot,r=>Proto.Number(r,idField)==target?replacement:r));break;
                case "mount.set":
                    ulong sub=Id("subtype"),mountId=Id("id");
                    if(sub is not (1 or 2)) throw new InvalidDataException("Unknown mount subtype");
                    using(var slots=new MemoryStream())
                    {
                        foreach(var list in a["groups"]!.AsArray())
                        {
                            using var slotData=new MemoryStream();
                            foreach(var reference in list!.AsArray())
                                Proto.Blob(slotData,1,Wire.Join(Wire.UInt(1,ulong.Parse(McpControl.Text(reference!,"kind"))),
                                    Wire.UInt(2,ulong.Parse(McpControl.Text(reference!,"id"))),Wire.UInt(501,ulong.Parse(McpControl.Text(reference!,"family")))));
                            Proto.Blob(slots,1,slotData.ToArray());
                        }
                        var mk=Wire.Join(Wire.UInt(2,1),Wire.UInt(3,sub),Wire.UInt(4,mountId));
                        var raw=Wire.Join(Wire.UInt(1,mountId),Wire.Blob(sub==1?7:6,Wire.Join(Wire.UInt(1,3),Wire.Blob(13,slots.ToArray()))));
                        var doc=Wire.Join(Wire.Blob(1,mk),Wire.Blob(sub==1?11:12,Wire.Blob(1,raw)));
                        root=SaveMounts(root,Wire.Blob(2,Wire.Blob(2,doc)));
                    }
                    break;
                case "mount.apply":root=SaveMounts(root,Raw("requestBase64"));break;
                case "signal.apply":
                    var edits=Raw("definitionsBase64");
                    var applied=AppliedSignals(Raw("requestBase64"))??throw new InvalidDataException("Signal draft is not applied");
                    root=SaveDefinitions(root,edits,true);
                    root=SaveSignals(root,applied,edits,out bool complete);
                    if(!complete) throw new InvalidDataException("Incomplete signal definitions");break;
                case "signal.create": case "signal.edit": case "signal.rename": case "signal.delete": case "signal.place":
                    root=EditSignal(root,op,a,output,touchedGraphs);break;
                case "compound.create": case "compound.edit": case "compound.delete": case "compound.bind":
                case "compound.extract": case "graph.properties.set":
                    root=EditCompound(root,op,a,output,touchedGraphs);break;
                case "graph.replace": case "node.move": case "node.add": case "node.instantiate": case "node.replace": case "node.remove":
                case "pin.add": case "pin.set": case "pin.reset": case "edge.connect": case "edge.disconnect":
                case "variable.add": case "variable.replace": case "variable.remove":
                    var editedKey=(Id("family"),Id("id"));
                    root=McpGraphEdit(root,op,a,editedKey);
                    touchedGraphs.Add(editedKey);break;
                default:throw new InvalidDataException("Unsupported transaction operation "+op);
            }
            results.Add(output);
            if(item["bindResultAs"] is JsonNode alias) bindings.Add(alias.GetValue<string>(),output);
        }
        if(touchedGraphs.Count!=0)
        {
            var section=Wire.One(root,10);
            ValidateCompoundCalls(section, touchedGraphs);
            foreach(var graph in Proto.Records(section,1).Concat(Proto.Records(section,4)).Where(g=>touchedGraphs.Contains(Key(g))))
            {
                var nodes=Proto.Records(Wire.One(graph,1),3).ToDictionary(n=>Proto.Number(n,1));
                foreach(var node in nodes.Values)
                foreach(var link in Proto.Records(node,4).SelectMany(p=>Proto.Records(p,5)))
                    if(!nodes.ContainsKey(Proto.Number(link,1))) throw new InvalidDataException("Dangling graph edge endpoint");
            }
        }
        return root;
    }

    private static byte[] FolderName(byte[] root, ulong category, ulong id)
    {
        byte[] name = [];
        Folder(root, category, id, folder =>
        {
            name = Proto.Records(folder,1).SingleOrDefault() ?? [];
            return folder;
        });
        return name;
    }

    private static byte[] DuplicateFolder(byte[] root, ulong category, ulong id, ulong parent,
        byte[] name, JsonObject output)
    {
        if (id <= 2 || name.Length == 0) throw new InvalidDataException("只能复制命名文件夹");
        byte[] source = [];
        Folder(root, category, id, folder => source = folder);
        var cat = Proto.Records(Wire.One(root,6),1).Single(c => Wire.Num(c,1) == category);
        static ulong MaxId(byte[] f) => Math.Max(Wire.Num(f,3), Proto.Records(f,4).Select(MaxId).DefaultIfEmpty().Max());
        ulong last = Math.Max(MaxId(Wire.One(cat,2)),MaxId(Wire.One(cat,3)));
        var created = new JsonArray();
        ulong Clone(byte[] folder, ulong destination, byte[] label)
        {
            ulong fresh = checked(++last);
            root = EditFolder(root,Wire.Join(Wire.UInt(1,category),Wire.UInt(2,fresh),
                Wire.UInt(3,destination),Wire.Blob(4,label),Wire.UInt(5,6)));
            foreach (var leaf in Proto.Records(folder,5))
            {
                ulong page = Wire.Num(leaf,1), original = Wire.Num(leaf,2);
                ulong assigned;
                if (category == 69 && page == 7900)
                {
                    var entry = Proto.Records(Wire.One(root,50),1).Single(s => Wire.Num(s,1) == original);
                    if (Proto.Records(entry,3).Any(p => p.Length > 0))
                        throw new InvalidDataException("外链脚本需要独立映射路径，请先复制或解除脚本映射");
                    root = EditScript(root,"create",[Wire.Blob(15,Wire.One(entry,2)),Wire.UInt(12,fresh),[],Wire.Blob(15,[])],out assigned);
                    ulong newScript = assigned;
                    root = Wire.Edit(root,50,s => Wire.Edit(s,1,r => Wire.Num(r,1)==newScript
                        ? SetNumber(entry,1,newScript) : r));
                }
                else
                {
                    var graph = Proto.Records(Wire.One(root,10),1).SingleOrDefault(g => {
                        var key = Key(g);
                        return key.Id == original && DirectoryFor(key.Family) == (category,page);
                    }) ?? throw new InvalidDataException($"文件夹内含无法作为普通节点图复制的资源 {page}/{original}");
                    var copy = Wire.Edit(graph,1,g => Wire.Edit(g,1,k => Wire.Join(
                        Wire.Raw(k).Where(x => x.Field!=5).Select(x => x.Bytes).ToArray())));
                    root = CreateGraph(root,[Wire.Blob(17,copy),Wire.UInt(12,fresh)],out assigned);
                }
                created.Add(new JsonObject { ["page"]=page.ToString(), ["source"]=original.ToString(), ["id"]=assigned.ToString() });
            }
            foreach (var child in Proto.Records(folder,4)) Clone(child,fresh,Wire.One(child,1));
            return fresh;
        }
        output["id"]=Clone(source,parent,name).ToString();
        output["resources"]=created;
        return root;
    }

    private static byte[] McpGraphEdit(byte[] root,string op,JsonNode a,(ulong Family,ulong Id) requested)
    {
        var section=Wire.One(root,10);
        int slot=Proto.Records(section,1).Any(g=>Key(g)==requested)?1:4;
        var record=Proto.Records(section,slot).Single(g=>Key(g)==requested);
        byte[] Bytes(string k)=>Convert.FromBase64String(McpControl.Text(a,k));
        ulong Num(string k)=>ulong.Parse(McpControl.Text(a,k),CultureInfo.InvariantCulture);
        var g=Wire.One(record,1);
        if(op=="graph.replace")
        {
            var incoming=Bytes("recordBase64");
            if(Key(incoming)!=requested || !Wire.One(Wire.One(incoming,1),1).AsSpan().SequenceEqual(Wire.One(g,1)))
                throw new InvalidDataException("Replacement graph identity differs");
            foreach(var node in Proto.Records(Wire.One(incoming,1),3))
                CheckNodeFamily(requested.Family,Wire.One(node,2));
            record=incoming;
        }
        else
        {
            if(op.StartsWith("variable.",StringComparison.Ordinal))
            {
                int i=0,index=op=="variable.add"?0:a["index"]!.GetValue<int>();
                if(op!="variable.add" && (index<0 || index>=Proto.Records(g,6).Count())) throw new InvalidDataException("Variable index out of range");
                g=Wire.Edit(g,6,v=>op!="variable.add" && i++==index?(op=="variable.remove"?null:Bytes("recordBase64")):v,op=="variable.add"?Bytes("recordBase64"):null);
            }
            else if((op is "edge.connect" or "edge.disconnect") && a["from"]!=null && a["to"]!=null)
            {
                g=ChangeDeclaredLink(g,section,requested.Family,a,op=="edge.connect");
                if(op=="edge.connect" && a["to"]!["kind"]!.GetValue<int>()==3)
                    g=InferLinkedTypes(g,section,requested.Family,Num("nodeId"));
            }
            else
            {
                var nodes=Proto.Records(g,3).ToDictionary(n=>Proto.Number(n,1));
                ulong id=Num("nodeId");
                bool adding=op is "node.add" or "node.instantiate";
                if(adding && nodes.ContainsKey(id) || !adding && !nodes.ContainsKey(id))
                    throw new InvalidDataException("Node identity conflict");
                byte[]? replacement=null;
                if(op=="node.instantiate")
                    replacement=InstantiateNode(section,requested.Family,id,Bytes("definitionKeyBase64"),a["valueType"]?.GetValue<string>());
                else if(op is "pin.add" or "pin.set" or "pin.reset")
                    replacement=ChangePin(section,nodes,requested.Family,id,op,a);
                else if(op is "node.add" or "node.replace")
                {
                    replacement=Bytes("recordBase64");
                    if(Proto.Number(replacement,1)!=id) throw new InvalidDataException("Node ID differs from record");
                    CheckNodeFamily(requested.Family,Wire.One(replacement,2));
                }
                else if(op=="node.move")
                {
                    var pos=a["position"]??throw new InvalidDataException("Missing position");
                    byte[] Coordinate(int field,string name)
                    {
                        float value=pos[name]!.GetValue<float>();
                        if(!float.IsFinite(value)) throw new InvalidDataException("Invalid coordinate");
                        var raw=new byte[5];raw[0]=(byte)(field*8+5);BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(1),value);return raw;
                    }
                    var n=nodes[id];
                    var old=Wire.Raw(n).Where(f=>f.Field is 5 or 6).SelectMany(f=>f.Bytes).ToArray();
                    replacement=Wire.MergeFields(n,old,Wire.Join(Coordinate(5,"x"),Coordinate(6,"y")));
                }
                else if(op!="node.remove")
                {
                    var n=nodes[id];
                    var pinKey=Bytes("pinKeyBase64");
                    bool Match(byte[] p)=>Wire.One(p,1).AsSpan().SequenceEqual(pinKey);
                    var old=Proto.Records(n,4).SingleOrDefault(Match);
                    var pin=old??Wire.Join(Wire.Blob(1,pinKey),Wire.Blob(2,pinKey));
                    var link=Bytes("linkBase64");
                    if(!nodes.ContainsKey(Proto.Number(link,1))) throw new InvalidDataException("Unknown link endpoint");
                    pin=Wire.Edit(pin,5,l=>l.AsSpan().SequenceEqual(link)?null:l,op=="edge.connect"?link:null);
                    replacement=Wire.Edit(n,4,p=>Match(p)?pin:p,old==null?pin:null);
                }
                g=Wire.Edit(g,3,n=>{
                    if(Proto.Number(n,1)==id) return replacement;
                    return op=="node.remove"?Wire.Edit(n,4,p=>Wire.Edit(p,5,l=>Wire.Num(l,1)==id?null:l)):n;
                },adding?replacement:null);
                if(op=="pin.set" && a["value"]!=null)
                    g=InferLinkedTypes(g,section,requested.Family,id);
            }
            record=Wire.Edit(record,1,_=>g);
        }
        _=Proto.Records(Wire.One(record,1),3).ToDictionary(n=>Proto.Number(n,1));
        return ReplaceSection(root,10,Wire.Edit(section,slot,r=>Key(r)==requested?record:r));
    }
}
