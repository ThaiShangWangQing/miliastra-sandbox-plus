using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Key = (ulong Family, ulong Id);

internal sealed partial class LevelEdits
{
    // A compound tab owns a 21004 draft, not the saved 21002 graph.
    // Never treat a definition id as an ordinary graph id or replace a
    // draft implicitly when changing its definition or implementation.
    internal static string[] ChangedCompounds(byte[] original,byte[] proposed)
    {
        var before=Proto.Records(original,10).SingleOrDefault() ?? [];
        var after=Proto.Records(proposed,10).SingleOrDefault() ?? [];
        var prior=Proto.Records(before,4).ToDictionary(Key);
        if(prior.Count==0) return [];
        var current=Proto.Records(after,4).ToDictionary(Key);
        var definitions=Compounds(after).ToDictionary(c=>c.Key);
        return Compounds(before).Where(c=>
            !definitions.TryGetValue(c.Key,out var d) || !d.Record.AsSpan().SequenceEqual(c.Record) ||
            !current.TryGetValue((c.Graph.Family,c.Graph.Id),out var graph) ||
            !graph.AsSpan().SequenceEqual(prior.GetValueOrDefault((c.Graph.Family,c.Graph.Id))))
            .Select(c=>$"{c.Key.Family}/{c.Key.Id}").ToArray();
    }
}

// All calls other than the notification are made under the existing business gate.
// The WPF pipe is never awaited while the file lock is held.
internal sealed partial class McpControl
{
    internal System.Collections.Concurrent.ConcurrentDictionary<Guid,PeerGraphEdits> PeerViews {get;}=new();
    private string? lastConflict;
    private sealed class LiveEdit
    {
        internal int Pid;
        internal JsonArray Updates {get;} = new();
        internal Dictionary<Key,byte[]> Expected {get;} = new();
        internal Dictionary<Key,byte[]> Projected {get;} = new();
    }

    internal void NotifyConflict(string detail)
    {
        lastConflict = detail;
        Console.Error.WriteLine("编辑冲突：" + detail);
        int? pid = EditorLifetime.ConnectedEditor?.Id;
        if (pid != null) _ = NotifyAsync(pid.Value,detail);
    }

    private static async Task NotifyAsync(int pid,string detail)
    {
        try { await CanvasRequest(pid,"sync.notice",new JsonObject { ["message"]=detail }); }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        { Console.Error.WriteLine("冲突提示未送达：" + ex.Message); }
    }

    private static Dictionary<Key,byte[]> Ordinary(byte[] root)
        => Proto.Records(root,10).SelectMany(s=>Proto.Records(s,1)).ToDictionary(LevelEdits.Key);

    private static Key ReadIdentity(JsonNode entry)
        => (ulong.Parse(Text(entry,"family")),ulong.Parse(Text(entry,"id")));

    private static async Task<JsonArray> Capture(int pid,IEnumerable<Key> keys,string[]? compounds=null)
    {
        try
        {
            var targets=new JsonArray();
            foreach(var key in keys)targets.Add($"{key.Family}/{key.Id}");
            var response=await CanvasRequest(pid,"sync.capture",new JsonObject { ["targets"]=targets,
                ["compoundTargets"]=System.Text.Json.JsonSerializer.SerializeToNode(compounds ?? []) });
            return response["graphs"]?.AsArray() ?? throw new InvalidDataException("没有收到打开图的列表");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        { throw new GraphConflictException($"无法确认人工编辑状态，本次修改未提交。请确认已使用新版 WPF。{ex.Message}"); }
    }

    // The native decoder supplies defaults and drops absent, non-displayable
    // fields. Compare what it would display, while retaining full GIL records.
    private static async Task<byte[]> Project(int pid, Key key, byte[] inner, byte[] current)
    {
        var item=new JsonObject { ["family"]=key.Family.ToString(), ["id"]=key.Id.ToString(),
            ["expectedSha256"]=Hex(SHA256.HashData(current)),
            ["nativeGraphBase64"]=Convert.ToBase64String(inner) };
        var reply=await CanvasRequest(pid,"sync.prepare",new JsonObject {["graphs"]=new JsonArray(item)});
        var row=reply["graphs"]?.AsArray().SingleOrDefault();
        if(row==null || ReadIdentity(row)!=key)throw new GraphConflictException("画布已切换，无法核对本次编辑。");
        var projected=Convert.FromBase64String(Text(row,"nativeGraphBase64"));
        if(LevelEdits.Key(Wire.Blob(1,projected))!=key) throw new GraphConflictException("编辑器返回了不同的图号，已停止写入。");
        return projected;
    }

    // Merge only open graphs that this transaction actually changes. Never flush
    // an unrelated tab, and never silently remove a tab under a person editing it.
    private async Task<byte[]> MergeLive(LiveEdit live,byte[] original,byte[] candidate,JsonObject result,
        RoomResolution.Plan? room=null,RoomResolution.Move[]? mappings=null)
    {
        if (Peers.IsEmpty || EditorLifetime.ConnectedEditor is not {} editor ||
            original.AsSpan().SequenceEqual(candidate)) return candidate;
        var before=Ordinary(original);
        var next=Ordinary(candidate);
        var touched=before.Where(p=>!next.TryGetValue(p.Key,out var n) || !n.AsSpan().SequenceEqual(p.Value))
            .Select(p=>p.Key).ToHashSet();
        var compounds=LevelEdits.ChangedCompounds(original,candidate);
        if (touched.Count==0 && compounds.Length==0) return candidate;
        live.Pid=editor.Id;
        var merges=new Dictionary<Key,byte[]>();
        var mergedIds=new JsonArray();
        foreach (var item in await Capture(live.Pid,touched,compounds))
        {
            if(item==null) continue;
            var key=ReadIdentity(item);
            if(!touched.Contains(key)) continue;
            if(!next.TryGetValue(key,out var proposed))
                throw new GraphConflictException($"图 {key.Family}/{key.Id} 正在编辑，已阻止删除。请核对修改，保存并关闭此图后再删除。");
            var prior=before[key];
            var body=Convert.FromBase64String(Text(item,"nativeGraphBase64"));
            var observed=Wire.Edit(prior,1,_=>body);
            if(LevelEdits.Key(observed)!=key || !live.Expected.TryAdd(key,body))
                throw new GraphConflictException($"图 {key.Family}/{key.Id} 存在多个画布或标识已变化，请核对后重试。");
            var initial = prior;
            if(!prior.AsSpan().SequenceEqual(observed))
            {
                var projected=await Project(live.Pid,key,Wire.One(prior,1),body);
                initial=Wire.Edit(prior,1,_=>projected);
            }
            var manual = LevelEdits.MergeVisibleGraph(prior,initial,observed);
            string label=$"g/{key.Family}/{key.Id}";
            List<RoomResolution.Move>? displaced=null;
            if(mappings!=null && mappings.Any(m=>m.key==label))
            {
                var ids=mappings.Where(m=>m.key==label).ToDictionary(m=>ulong.Parse(m.from),m=>ulong.Parse(m.to));
                var expanded=RoomGraphMerge.ExpandRemap(manual,ids,proposed);
                displaced=expanded.Where(p=>!ids.ContainsKey(p.Key)).Select(p=>
                    new RoomResolution.Move(label,"本机",p.Key.ToString(),p.Value.ToString())).ToList();
                manual=RoomGraphMerge.Remap(manual,expanded);
                prior=RoomGraphMerge.Remap(prior,ids);
            }
            var combined = room==null?GraphMerge.Merge(prior,manual,proposed):
                room.Graph($"g/{key.Family}/{key.Id}",prior,manual,proposed);
            if(displaced!=null)room!.Remapped.AddRange(displaced);
            var inner=Wire.One(combined,1);
            live.Projected[key]=await Project(live.Pid,key,inner,body);
            if (!manual.AsSpan().SequenceEqual(prior))
            {
                merges[key]=combined;
                mergedIds.Add($"{key.Family}/{key.Id}");
            }
            live.Updates.Add(new JsonObject {
                ["family"]=key.Family.ToString(), ["id"]=key.Id.ToString(),
                ["expectedSha256"]=Hex(SHA256.HashData(body)),
                ["nativeGraphBase64"]=Convert.ToBase64String(inner) });
        }
        if (merges.Count==0) return candidate;
        result["mergedCanvasGraphs"]=mergedIds;
        return Wire.Edit(candidate,10,s=>Wire.Edit(s,1,r=>merges.GetValueOrDefault(LevelEdits.Key(r),r)));
    }

    private static async Task RecheckLive(LiveEdit live)
    {
        if(live.Expected.Count==0) return;
        var keys=live.Expected.Keys.ToHashSet();
        foreach(var row in await Capture(live.Pid,keys))
        {
            if(row==null) continue;
            var key=ReadIdentity(row);
            if(!keys.Remove(key))continue;
            if(!Convert.FromBase64String(Text(row,"nativeGraphBase64")).AsSpan().SequenceEqual(live.Expected[key]))
                throw new GraphConflictException($"图 {key.Family}/{key.Id} 在准备提交期间又发生修改，本次未写入。请刷新后重试。");
        }
        if (keys.Count!=0) throw new GraphConflictException("目标画布已关闭或切换，本次未写入。请刷新后重试。");
    }

    private async Task RefreshLive(LiveEdit live,JsonObject result,bool delivered)
    {
        var ack=await CanvasRequest(live.Pid,"sync.apply",new JsonObject { ["graphs"]=live.Updates });
        var updated=new JsonArray();
        var remaining=live.Expected.Keys.ToHashSet();
        foreach(var row in ack["graphs"]?.AsArray() ?? [])
        {
            if(row==null) continue;
            var key=ReadIdentity(row);
            if(!remaining.Contains(key))continue;
            var status=row["status"]?.ToString() ?? "";
            if(status is not ("applied" or "unchanged" or "verified")) continue;
            var actual=Convert.FromBase64String(Text(row,"nativeGraphBase64"));
            var sent=live.Updates.Single(u=>ReadIdentity(u!)==key)!;
            var requested=Convert.FromBase64String(Text(sent,"nativeGraphBase64"));
            if(!live.Projected[key].AsSpan().SequenceEqual(actual) && !requested.AsSpan().SequenceEqual(actual))
                throw new InvalidDataException($"图 {key.Family}/{key.Id} 刷新后回读不符");
            remaining.Remove(key);
            if(PeerViews.Count==1)
                foreach(var view in PeerViews.Values) view.Applied(key,requested,actual);
            updated.Add(new JsonObject { ["family"]=key.Family.ToString(), ["id"]=key.Id.ToString(), ["status"]=status,
                ["historyReset"]=row["historyReset"]?.GetValue<bool>()??false, ["sha256"]=Hex(SHA256.HashData(actual)) });
        }
        result["canvasUpdates"]=updated;
        if(remaining.Count!=0) throw new InvalidOperationException("存在未刷新的画布。"+ack["message"]?.ToString());
        result["uiSync"]=delivered?"applied":"reload_required";
    }
}
