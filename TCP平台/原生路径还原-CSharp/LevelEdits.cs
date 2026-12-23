using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

// Copy whole wire fields when changing a GIL; fixed-width and unknown fields survive.
internal static class Wire
{
    internal static byte[] UInt(int field, ulong value)
    {
        using var s = new MemoryStream(); Proto.UInt(s, field, value); return s.ToArray();
    }
    internal static byte[] Blob(int field, byte[] value)
    {
        using var s = new MemoryStream(); Proto.Blob(s, field, value); return s.ToArray();
    }
    internal static byte[] Join(params byte[][] pieces) => pieces.SelectMany(x => x).ToArray();
    internal static byte[] One(byte[] msg, int field) => Proto.Records(msg, field).Single();
    internal static ulong Num(byte[] msg, int field) => Proto.Fields(msg).SingleOrDefault(x => x.Field == field && x.Body == null).Number;
    internal static string Text(byte[] msg, int field) => new UTF8Encoding(false, true).GetString(One(msg,field));

    private static IEnumerable<(int Field,int Start,int Payload,int End)> Layout(byte[] msg)
    {
        for (int i=0; i<msg.Length;)
        {
            int start=i;
            ulong tag=Proto.ReadUInt(msg,ref i);
            int payload=i;
            switch (tag & 7)
            {
                case 0: Proto.ReadUInt(msg,ref i); break;
                case 1: i=checked(i+8); break;
                case 5: i=checked(i+4); break;
                case 2:
                    int n=checked((int)Proto.ReadUInt(msg,ref i));
                    payload=i; i=checked(i+n); break;
                default: throw new InvalidDataException("Unsupported field type");
            }
            if (i>msg.Length || tag<8) throw new InvalidDataException("Invalid field");
            yield return (checked((int)(tag>>3)),start,payload,i);
        }
    }

    internal static IEnumerable<(int Field,byte[] Bytes)> Raw(byte[] msg) =>
        Layout(msg).Select(v=>(v.Field,msg[v.Start..v.End]));

    internal static byte[] MergeFields(byte[] stored,byte[] previous,byte[] incoming,int except=0)
    {
        var before=Raw(previous).ToLookup(v=>v.Field,v=>v.Bytes);
        var after=Raw(incoming).ToLookup(v=>v.Field,v=>v.Bytes);
        byte[] Concat(IEnumerable<byte[]> parts)=>parts.SelectMany(p=>p).ToArray();
        var changed=before.Select(g=>g.Key).Union(after.Select(g=>g.Key)).Where(f=>
            f!=except && !Concat(before[f]).AsSpan().SequenceEqual(Concat(after[f]))).ToHashSet();
        using var output=new MemoryStream();
        var written=new HashSet<int>();
        foreach(var (field,bytes) in Raw(stored))
        {
            if(!changed.Contains(field)) output.Write(bytes);
            else if(written.Add(field)) output.Write(Concat(after[field]));
        }
        foreach(int field in changed.Where(f=>!written.Contains(f))) output.Write(Concat(after[field]));
        return output.ToArray();
    }

    internal static byte[] Edit(byte[] msg,int field,Func<byte[],byte[]?> transform,byte[]? append=null)
    {
        using var s=new MemoryStream();
        foreach(var item in Layout(msg))
        {
            if(item.Field!=field) s.Write(msg,item.Start,item.End-item.Start);
            else if(transform(msg[item.Payload..item.End]) is byte[] replacement) Proto.Blob(s,field,replacement);
        }
        if (append!=null) Proto.Blob(s,field,append);
        return s.ToArray();
    }
}

internal sealed partial class LevelEdits(string path)
{
    private readonly string file = Path.GetFullPath(path);
    private readonly LevelBackups backups=new(Path.GetFullPath(path));
    private readonly object gate = new();
    internal SaveSessionReceipt? SaveObservation { get; init; }
    internal volatile string? RecoveryError;
    internal string? AccountDirectory
    {
        get
        {
            for (var d=new FileInfo(file).Directory; d!=null; d=d.Parent)
                if (d.Name=="Beyond_Local_Save_Level" && d.Parent!=null)
                    return d.Parent.FullName;
            return null;
        }
    }
    internal (List<(ushort Command,byte[] Body)> Packets, byte[] Revision) Open()
    {
        lock(gate)
        {
            byte[] data=File.ReadAllBytes(file);
            return (Snapshot.Load(file,data),SHA256.HashData(data));
        }
    }

    internal byte[] Commit(byte[] revision, Func<byte[],byte[]> change,bool preview=false)
        =>WithFileLock(()=>CommitLocked(revision,change,preview));

    private T WithFileLock<T>(Func<T> action)
    {
        var name=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToUpperInvariant())));
        using var mutex=new Mutex(false,"Local\\BeyondOfflineGil_"+name);
        try { mutex.WaitOne(); } catch(AbandonedMutexException) { /* Recheck disk revision below. */ }
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }

    internal async Task MaintainBackups(CancellationToken token)
    {
        while(!token.IsCancellationRequested){
            var delay=LevelBackups.Interval;
            try{if(RecoveryError==null) delay=WithFileLock(()=>backups.Checkpoint(DateTimeOffset.UtcNow));}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){Console.Error.WriteLine($"关卡备份维护失败 {ex.Message}");}
            try{await Task.Delay(delay,token);}catch(OperationCanceledException) when(token.IsCancellationRequested){break;}
        }
    }

    private byte[] CommitLocked(byte[] revision, Func<byte[],byte[]> change,bool preview)
    {
        lock(gate)
        {
            using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            var data=new byte[checked((int)input.Length)];
            input.ReadExactly(data);
            if (!SHA256.HashData(data).AsSpan().SequenceEqual(revision))
                throw new IOException("关卡已被另一会话修改，请重新载入");
            if (data.Length<24 || BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16))!=data.Length-24)
                throw new InvalidDataException("Invalid GIL container");
            byte[] root=change(data[20..^4]);
            if (data.AsSpan(20,data.Length-24).SequenceEqual(root)) return revision;
            byte[] output=new byte[checked(root.Length+24)];
            data.AsSpan(0,20).CopyTo(output);
            root.CopyTo(output,20);
            data.AsSpan(data.Length-4).CopyTo(output.AsSpan(output.Length-4));
            BinaryPrimitives.WriteInt32BigEndian(output,output.Length-4);
            BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(16),root.Length);
            try { _=Snapshot.Load(file,output); }
            catch (InvalidDataException ex)
            {
                if (!preview) SaveObservation?.Publish(revision, false, "关卡未写入，" + ex.Message);
                throw;
            }
            if(preview) return SHA256.HashData(output);
            string id=Guid.NewGuid().ToString("N");
            string tmp=file+"."+id+".tmp";
            try
            {
                using (var writer=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    writer.Write(output);
                    writer.Flush(true);
                }
                backups.ReplaceLevel(tmp,DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SaveObservation?.Publish(revision, false, ex.Message);
                throw;
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
            var savedRevision = SHA256.HashData(output);
            SaveObservation?.Publish(savedRevision, true, "已完成写入、刷新和原子替换，回执与当前内容哈希一致。");
            return savedRevision;
        }
    }

    internal static (ulong Family, ulong Id) Key(byte[] record)
    {
        byte[] k=Wire.One(Wire.One(record,1),1);
        return (Proto.Number(k,2),Wire.Num(k,5));
    }

    internal static byte[] SaveGraphs(byte[] root, byte[] request, Dictionary<(ulong,ulong),byte[]>? clientView=null)
    {
        var changed=Proto.Records(request,1).Select(r=>Wire.One(r,2)).ToDictionary(Key);
        if (changed.Count==0) return root;
        byte[] graphs=Wire.One(root,10);
        graphs=Wire.Edit(graphs,1,old=>
        {
            if (!changed.Remove(Key(old),out var replacement)) return old;
            if (old.AsSpan().SequenceEqual(replacement)) return old;
            if(clientView!=null && clientView.TryGetValue(Key(old),out var previous))
                return MergeVisibleGraph(old,previous,replacement);
            // This 7.2 WPF drops unavailable client pin definitions during a full sync.
            // Accept this projection as unchanged only if it explains the entire diff.
            if (MissingClientPins(old,replacement)) return old;
            return replacement;
        });
        if (changed.Count!=0) throw new InvalidDataException("Unregistered graph key");
        return Wire.Edit(root,10,_=>graphs);
    }

    private static byte[] MergeVisibleGraph(byte[] stored,byte[] previous,byte[] incoming)
    {
        if(stored.AsSpan().SequenceEqual(previous)) return incoming;
        byte[] oldGraph=Wire.One(stored,1), seen=Wire.One(previous,1), edited=Wire.One(incoming,1);
        var before=Proto.Records(seen,3).ToDictionary(n=>Proto.Number(n,1));
        var after=Proto.Records(edited,3).ToDictionary(n=>Proto.Number(n,1));
        var retained=new HashSet<ulong>();
        byte[] merged=Wire.Edit(oldGraph,3,n=>
        {
            ulong id=Proto.Number(n,1);
            retained.Add(id);
            if(!before.TryGetValue(id,out var visible)) return n;
            if(!after.TryGetValue(id,out var updated)) return null;
            return visible.AsSpan().SequenceEqual(updated) ? n : Wire.MergeFields(n,visible,updated);
        });
        using var nodes=new MemoryStream();
        foreach(var (id,node) in after)
            if(!retained.Contains(id)) Proto.Blob(nodes,3,node);
        merged=Wire.Join(merged,nodes.ToArray());
        // Use the edited graph's surviving layout only for fields changed by WPF.
        merged=Wire.MergeFields(merged,seen,edited,3);
        return Wire.Edit(stored,1,_=>merged);
    }

    // Build only the observed representation differences of the 7.2 WPF serializer.
    // Real changes in the first bulk save must survive even if it is also the initial echo.
    internal static byte[] InitialView(byte[] stored,byte[] incoming)
    {
        if(stored.AsSpan().SequenceEqual(incoming) || MissingClientPins(stored,incoming)) return incoming;
        byte[] original=Wire.One(stored,1), edited=Wire.One(incoming,1);
        var after=Proto.Records(edited,3).ToDictionary(n=>Proto.Number(n,1));
        var missingTemplates=Proto.Records(original,7).Where(t=>
            !Proto.Records(edited,7).Any(v=>v.AsSpan().SequenceEqual(t))).ToArray();
        var omitted=new List<byte[]>();
        byte[] projected=Wire.Edit(original,3,node=>
        {
            if(!after.TryGetValue(Proto.Number(node,1),out var visible)) return node;
            ulong version=Wire.Num(node,9);
            if(version is 3 or 4 && Wire.Num(visible,9)==version-1)
                node=Wire.MergeFields(node,Wire.UInt(9,version),Wire.UInt(9,version-1));
            foreach(var template in missingTemplates)
            {
                var refs=Proto.Records(template,1).ToArray();
                if(!refs.Any(r=>Proto.Records(node,10).Any(t=>t.AsSpan().SequenceEqual(r)))) continue;
                if(Proto.Records(visible,10).Any()) continue;
                // WPF omits the unresolved native template, its reference and its type-26 pins.
                var pins=Proto.Records(visible,4).ToArray();
                node=Wire.Edit(node,10,t=>refs.Any(r=>r.AsSpan().SequenceEqual(t))?null:t);
                node=Wire.Edit(node,4,p=>Wire.Num(p,4)==26 && !pins.Any(v=>v.AsSpan().SequenceEqual(p))?null:p);
                omitted.Add(template);
            }
            return node;
        });
        if(omitted.Count!=0) projected=Wire.Edit(projected,7,t=>omitted.Any(v=>v.AsSpan().SequenceEqual(t))?null:t);
        return Wire.Edit(stored,1,_=>projected);
    }
    private static bool MissingClientPins(byte[] original,byte[] incoming)
    {
        var nodes=Proto.Records(Wire.One(incoming,1),3).ToDictionary(n=>Proto.Number(n,1));
        var missing=Proto.Records(Wire.One(original,1),3)
            .Where(n=>!nodes.ContainsKey(Proto.Number(n,1)) &&
                Proto.Records(n,2).Any(k=>Wire.Num(k,2)==20002 && Wire.Num(k,3)==22001))
            .Select(n=>Proto.Number(n,1)).ToHashSet();
        if(missing.Count==0) return false;
        var normalized=Wire.Edit(original,1,g=>Wire.Edit(g,3,node=>
        {
            ulong id=Proto.Number(node,1);
            if (missing.Contains(id)) return null;
            if (!nodes.TryGetValue(id,out var target)) return node;
            var kept=Proto.Records(target,4).ToArray();
            return Wire.Edit(node,4,pin=>Proto.Records(pin,5).Any(link=>missing.Contains(Wire.Num(link,1))) && !kept.Any(k=>k.AsSpan().SequenceEqual(pin)) ? null : pin);
        }));
        return normalized.AsSpan().SequenceEqual(incoming);
    }

    // Folder records are category.f2 (root), category.f3 (uncategorized), and nested f4.
    private static byte[] Folder(byte[] root, ulong category, ulong id, Func<byte[],byte[]> edit)
    {
        int matches=0;
        byte[] Walk(byte[] tree)
        {
            if (Wire.Num(tree,3)==id) { matches++; return edit(tree); }
            return Wire.Edit(tree,4,Walk);
        }
        byte[] dirs=Wire.Edit(Wire.One(root,6),1,cat=>Wire.Num(cat,1)==category
            ? Wire.Edit(Wire.Edit(cat,2,Walk),3,Walk) : cat);
        if(matches!=1) throw new InvalidDataException("Folder not uniquely identified");
        return Wire.Edit(root,6,_=>dirs);
    }
    // Graph documents are keyed by (server/client group, id), not by the
    // category displayed by the file manager. Do not reuse a dangling leaf's
    // ID for a newly created document in the same group.
    private static IEnumerable<(ulong Category, ulong Page, ulong Id)> GraphLeaves(byte[] root)
    {
        static IEnumerable<byte[]> Leaves(byte[] tree)
        {
            foreach (var leaf in Proto.Records(tree,5)) yield return leaf;
            foreach (var child in Proto.Records(tree,4))
            foreach (var leaf in Leaves(child)) yield return leaf;
        }
        foreach (var dirs in Proto.Records(root,6))
        foreach (var category in Proto.Records(dirs,1))
        {
            ulong key = Wire.Num(category,1);
            foreach (var tree in Proto.Records(category,2).Concat(Proto.Records(category,3)))
            foreach (var leaf in Leaves(tree))
            {
                ulong page = Wire.Num(leaf,1);
                if (GraphFamilies.FromPage(page) != 0) yield return (key, page, Wire.Num(leaf,2));
            }
        }
    }
    internal static byte[] MoveGraph(byte[] root,byte[] request)
    {
        ulong category=Proto.Number(request,1), destination=Proto.Number(request,2);
        ulong page=Proto.Number(request,3), id=Proto.Number(request,4);
        ulong family=GraphFamilies.FromPage(page);
        if(family!=0)
        {
            if(DirectoryFor(family).Category!=category)
                throw new InvalidDataException($"节点图页 {page} 与分类 {category} 不匹配");
            bool server=GraphFamilies.IsServer(family);
            var matches=Proto.Records(root,10).SelectMany(s=>Proto.Records(s,1)).Select(Key)
                .Where(k=>k.Id==id && GraphFamilies.IsKnown(k.Family) && GraphFamilies.IsServer(k.Family)==server).ToArray();
            if(matches.Length!=1 || matches[0].Family!=family)
                throw new InvalidDataException($"节点图 {family}/{id} 的正文缺失、重复或图族不匹配，无法移动");
            if(GraphLeaves(root).Any(l=>l.Id==id && (l.Category,l.Page)!=(category,page)
                && GraphFamilies.IsServer(GraphFamilies.FromPage(l.Page))==server))
                throw new InvalidDataException($"节点图 {family}/{id} 在其他图族目录中存在冲突引用");
            root=EnsureImportCategory(root,category);
        }

        var tree=Proto.Records(Wire.One(root,6),1).Single(c=>Wire.Num(c,1)==category);
        (ulong Parent,byte[] Leaf)? source=null;
        int targets=0;
        bool IsGraph(byte[] leaf)=>Wire.Num(leaf,1)==page && Wire.Num(leaf,2)==id;
        void Locate(byte[] folder)
        {
            ulong parent=Wire.Num(folder,3);
            if(parent==destination) targets++;
            foreach(var leaf in Proto.Records(folder,5).Where(IsGraph))
            {
                if(source.HasValue) throw new InvalidDataException("节点图存在多个目录引用");
                source=(parent,leaf);
            }
            foreach(var child in Proto.Records(folder,4)) Locate(child);
        }
        foreach(var folder in Proto.Records(tree,2).Concat(Proto.Records(tree,3))) Locate(folder);
        if(targets!=1) throw new InvalidDataException("目标目录不存在或 ID 不唯一");
        if(source==null && family==0) throw new InvalidDataException("目录中没有对应类型和 ID 的条目");
        if(source?.Parent==destination) return root;

        // Carry the original leaf verbatim, including any fields unknown to the editor.
        if(source is { } previous)
            root=Folder(root,category,previous.Parent,folder=>Wire.Edit(folder,5,leaf=>IsGraph(leaf)?null:leaf));
        byte[] entry=source?.Leaf ?? Wire.Join(Wire.UInt(1,page),Wire.UInt(2,id));
        return Folder(root,category,destination,folder=>Wire.Join(folder,Wire.Blob(5,entry)));
    }

    private static byte[] RelocateFolder(byte[] root,ulong category,ulong id,ulong destination,byte[] name)
    {
        byte[]? subtree=null;
        ulong originalParent=0;
        byte[] Detach(byte[] parent) => Wire.Edit(parent,4,child=>{
            if(Wire.Num(child,3)!=id) return Detach(child);
            if(subtree!=null) throw new InvalidDataException("Duplicate folder ID");
            subtree=child;
            originalParent=Wire.Num(parent,3);
            return null;
        });
        var dirs=Wire.Edit(Wire.One(root,6),1,cat=>Wire.Num(cat,1)==category
            ? Wire.Edit(Wire.Edit(cat,2,Detach),3,Detach) : cat);
        if(subtree==null) throw new InvalidDataException("Unknown folder");
        byte[] RenameFolder(byte[] folder)=>Wire.One(folder,1).AsSpan().SequenceEqual(name)
            ? folder : Wire.Edit(folder,1,_=>name);
        if(destination==0 || destination==originalParent) return Folder(root,category,id,RenameFolder);
        // A descendant is no longer reachable from the detached tree.
        return Folder(Wire.Edit(root,6,_=>dirs),category,destination,
            parent=>Wire.Join(parent,Wire.Blob(4,RenameFolder(subtree))));
    }

    internal static byte[] EditFolder(byte[] root,byte[] request)
    {
        ulong category=Wire.Num(request,1),id=Proto.Number(request,2),op=Wire.Num(request,5);
        byte[] name=Wire.One(request,4);
        if (id<=2 || name.Length==0) throw new InvalidDataException("Invalid folder");
        if (op==3) return RelocateFolder(root,category,id,Wire.Num(request,3),name);
        if (op!=6) throw new InvalidDataException("Unsupported folder operation");
        ulong parent=Proto.Number(request,3);
        var cat=Proto.Records(Wire.One(root,6),1).Single(c=>Wire.Num(c,1)==category);
        bool Exists(byte[] tree) => Wire.Num(tree,3)==id || Proto.Records(tree,4).Any(Exists);
        var existing=Proto.Records(cat,2).Concat(Proto.Records(cat,3)).Any(Exists);
        byte[] child=Wire.Join(Wire.Blob(1,name),Wire.UInt(3,id));
        return Folder(root,category,parent,f=>
        {
            if (existing && !Proto.Records(f,4).Any(x=>x.AsSpan().SequenceEqual(child)))
                throw new InvalidDataException("Folder ID conflict");
            return existing ? f : Wire.Join(f,Wire.Blob(4,child));
        });
    }
    internal static byte[] Rename(byte[] root,byte[][] args)
    {
        if(args.Length!=3) throw new InvalidDataException("Invalid rename arguments");
        var key=(Wire.Num(args[0],16),Wire.Num(args[1],12));
        byte[] name=Wire.One(args[2],15);
        if(name.Length==0) throw new InvalidDataException("Missing graph name");
        byte[] section=Wire.One(root,10);
        var old=Proto.Records(section,1).Single(g=>Key(g)==key);
        byte[] changed=Wire.Edit(old,1,doc=>Wire.Edit(doc,2,_=>null,name));
        return SaveGraphs(root,Wire.Blob(1,Wire.Blob(2,changed)));
    }
    internal static (ulong Category,ulong Page) DirectoryFor(ulong family) => GraphFamilies.Directory(family);

    // Only the definition key (node.f2) identifies the node family. Its
    // implementation key in f3 may refer to a different instruction.
    internal static void CheckDefinitions(ulong family, byte[] record)
    {
        ulong expected = GraphFamilies.Base(family);
        foreach (var node in Proto.Records(Wire.One(record, 1), 3))
        foreach (var key in Proto.Records(node, 2))
        {
            ulong actual = Wire.Num(key, 2);
            if (actual != expected)
                throw new InvalidDataException($"图族 {family} 需要 {expected} 的节点定义，节点 {Wire.Num(node,1)} 使用了 {actual}");
        }
    }

    internal static byte[] CreateGraph(byte[] root,byte[][] args,out ulong id)
    {
        if(args.Length!=2) throw new InvalidDataException("Invalid create arguments");
        var rec=Wire.One(args[0],17);
        var key=Key(rec);
        if(key.Id!=0) throw new InvalidDataException("New graph already has an ID");
        CheckDefinitions(key.Family,rec);
        var directory=DirectoryFor(key.Family);
        ulong first=GraphFamilies.IsServer(key.Family) ? 0x40000001UL : 0x40800001UL;
        ulong end=first+0x3fffff;
        var graphs=Proto.Records(root,10).SingleOrDefault() ?? [];
        var ids=Proto.Records(graphs,1).Select(g=>Key(g).Id).Where(x=>x>=first && x<end);
        ulong allocated=ids.DefaultIfEmpty(first-1).Max()+1;
        var reserved=GraphLeaves(root).Select(l=>l.Id).Where(x=>x>=allocated && x<end).ToHashSet();
        while(reserved.Contains(allocated)) allocated++;
        if(allocated>=end) throw new InvalidDataException("Graph ID range exhausted");
        id=allocated;
        var doc=Wire.Edit(rec,1,d=>Wire.Edit(d,1,k=>Wire.Join(k,Wire.UInt(5,allocated))));
        byte[] leaf=Wire.Join(Wire.UInt(1,directory.Page),Wire.UInt(2,allocated));
        root=EnsureImportCategory(root,directory.Category);
        byte[] updated=Folder(root,directory.Category,Proto.Number(args[1],12),folder=>Wire.Join(folder,Wire.Blob(5,leaf)));
        return ReplaceSection(updated,10,Wire.Join(graphs,Wire.Blob(1,doc)));
    }
}
