using System.Text.Json.Nodes;
using Key=(ulong Family,ulong Id);

// Ring of changes since revisions actually observed by this host; never trust
// arbitrary on-disk revisions or replay scripts, imports or allocating operations.
internal sealed class RevisionHistory
{
    private sealed record Change(string Parent,string Revision,Dictionary<Key,byte[]?> Old,long Bytes);
    private readonly LinkedList<Change> changes=new();
    private long bytes;
    internal void Clear() { changes.Clear(); bytes=0; }

    // Scan only length-delimited envelopes and tiny graph keys. Do not
    // retain even one whole GIL for an edit that moved a single node.
    private static Dictionary<Key,ReadOnlyMemory<byte>> Rows(byte[] root)
    {
        var rows=new Dictionary<Key,ReadOnlyMemory<byte>>();
        var table=Wire.Layout(root).SingleOrDefault(f=>f.Field==10);
        if(table.End==0) return rows;
        foreach(var item in Wire.Layout(root,table.Payload,table.End).Where(f=>f.Field==1))
        {
            var graph=Wire.Layout(root,item.Payload,item.End).Single(f=>f.Field==1);
            var key=Wire.Layout(root,graph.Payload,graph.End).Single(f=>f.Field==1);
            var header=root[key.Payload..key.End];
            rows.Add((Wire.Num(header,2),Wire.Num(header,5)),root.AsMemory(item.Payload,item.End-item.Payload));
        }
        return rows;
    }
    private static string Hex(byte[] data)=>Convert.ToHexStringLower(data);
    internal void Observe(byte[] previousHash,byte[] nextHash,byte[] previousRoot,byte[] nextRoot)
    {
        try
        {
            var a=Rows(previousRoot);var b=Rows(nextRoot);
            var prior=new Dictionary<Key,byte[]?>();
            long size=0;
            foreach(var key in a.Keys.Union(b.Keys))
            {
                var existed=a.TryGetValue(key,out var old);
                if(existed && b.TryGetValue(key,out var row) && row.Span.SequenceEqual(old.Span)) continue;
                size+=64+old.Length;
                if(size>64L*1024*1024) { Clear(); return; }
                prior[key]=existed ? old.ToArray() : null;
            }
            changes.AddLast(new Change(Hex(previousHash),Hex(nextHash),prior,size));
            bytes+=size;
            while(changes.Count>16 || bytes>64L*1024*1024)
            {
                bytes-=changes.First!.Value.Bytes;
                changes.RemoveFirst();
            }
        }
        catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException)
        { changes.Clear(); bytes=0; Console.Error.WriteLine("清空协作历史 "+ex.Message); }
    }
    internal byte[] Rebase(string expected,byte[] currentHash,byte[] currentRoot,JsonArray steps,JsonArray results,LevelEdits level)
    {
        static IOException Reject()=>new("关卡已被另一会话修改，缺少安全的比较基准或该操作不能自动合并。请读取最新状态。");
        var touched=new HashSet<Key>();
        foreach(var step in steps)
        {
            if(step?["operation"]?.ToString()=="graph.delete")
                throw new GraphConflictException($"图 {step["arguments"]?["family"]}/{step["arguments"]?["id"]} 的删除请求基于旧修订，未执行。请先核对当前图。");
            if(step?["operation"]?.ToString() is not ("node.move" or "node.add" or "node.remove" or "node.instantiate"
                or "pin.set" or "pin.add" or "pin.reset" or "edge.link" or "edge.unlink" or "graph.rename"))throw Reject();
            var a=step["arguments"];
            if(!ulong.TryParse(a?["family"]?.ToString(),out var f) || !ulong.TryParse(a?["id"]?.ToString(),out var i)) throw Reject();
            touched.Add((f,i));
        }
        var now=Rows(currentRoot);
        var saved=new Dictionary<Key,byte[]>();
        string at=Hex(currentHash);
        for(var n=changes.Last;n!=null;n=n.Previous)
        {
            var change=n.Value;
            if(at!=change.Revision)break;
            foreach(var key in touched)
            {
                if(!change.Old.TryGetValue(key,out var row))continue;
                if(row==null)throw Reject();
                if(!now.ContainsKey(key))throw new GraphConflictException($"图 {key.Family}/{key.Id} 已删除或重新创建");
                saved[key]=row;
            }
            at=change.Parent;
            if(string.Equals(expected,at,StringComparison.OrdinalIgnoreCase))break;
        }
        if(!string.Equals(expected,at,StringComparison.OrdinalIgnoreCase)||touched.Count==0||!touched.All(now.ContainsKey))throw Reject();
        byte[] oldRoot=Wire.Edit(currentRoot,10,s=>Wire.Edit(s,1,g=>saved.GetValueOrDefault(LevelEdits.Key(g),g)));
        var proposal=level.ApplyMcpChanges(oldRoot,steps,results);
        return Wire.Edit(proposal,10,s=>Wire.Edit(s,1,g=>{
            var key=LevelEdits.Key(g);
            return saved.TryGetValue(key,out var basis)?GraphMerge.Merge(basis,now[key].ToArray(),g):g;
        }));
    }
}
