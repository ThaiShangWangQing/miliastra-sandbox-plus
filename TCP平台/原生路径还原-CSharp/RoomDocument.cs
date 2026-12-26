using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Key = (ulong Family, ulong Id);
using Parts = System.Collections.Generic.Dictionary<string,byte[]>;

// Keys are derived from the editor records, never from remote file paths.
// The authorized set is the fixed dependency closure confirmed by the host.
internal sealed partial class RoomDocument
{
    internal readonly Parts Data;
    private readonly IReadOnlySet<string>? scope;
    private readonly Dictionary<string,string> owners;
    private static string Graph(Key key)=>$"g/{key.Family}/{key.Id}";
    private static readonly int[] Fields=[2,3,4,6,52,53];
    private static string Part(int field,byte[] row) =>
        CollaborationSlice.PartKey(field,row)??throw new InvalidDataException($"无法确定资源 {field} 的编号");

    internal static byte[] Visible(byte[] gil,IReadOnlySet<string>? scope)
    {
        return scope==null?gil:CollaborationSlice.ProjectConfirmed(gil,scope,out _);
    }
    internal RoomDocument(byte[] gil,IReadOnlySet<string>? scope)
    {
        this.scope=scope;
        Data=new(StringComparer.Ordinal);
        owners=scope==null?CollaborationSlice.MapParts(gil):new();
        var visible=scope==null?gil:CollaborationSlice.ProjectConfirmed(gil,scope,out owners);
        var root=Snapshot.ReadRoot(visible);
        foreach(var section in Proto.Records(root,10))
        {
            foreach(var record in Proto.Records(section,1))
                Data.Add(Graph(LevelEdits.Key(record)),Wire.Blob(1,Wire.One(record,1)));
            foreach(var field in Fields)
            {
                if(field==3 && scope!=null)continue;
                var group=field>50?Proto.Records(section,5).SingleOrDefault()??[]:section;
                foreach(var row in Proto.Records(group,field%10))Data.Add(Part(field,row),row);
            }
        }
        if(scope==null)
            foreach(var folders in Proto.Records(root,6))
            foreach(var cat in Proto.Records(folders,1))Data.Add($"d/{Wire.Num(cat,1)}",cat);
        foreach(var group in Proto.Records(root,50))
            foreach(var script in Proto.Records(group,1))Data.Add($"s/{Wire.Num(script,1)}",script);
    }
    private RoomDocument(Parts data,RoomDocument source){Data=data;scope=source.scope;owners=source.owners;}
    internal static bool Same(byte[]? x,byte[]? y)=>
        ReferenceEquals(x,y)||x!=null&&y!=null&&x.AsSpan().SequenceEqual(y);
    internal bool EqualsData(RoomDocument other)=>ReferenceEquals(this,other) ||
        Data.Count==other.Data.Count && Data.All(p=>Same(p.Value,other.Data.GetValueOrDefault(p.Key)));
    internal Edit[] Changes(RoomDocument previous)
    {
        if(ReferenceEquals(this,previous))return [];
        return Data.Keys.Union(previous.Data.Keys).Where(k=>!Same(Data.GetValueOrDefault(k),previous.Data.GetValueOrDefault(k)))
            .Select(k=>MakeEdit(k,previous.Data.GetValueOrDefault(k),Data.GetValueOrDefault(k))).ToArray();
    }
    internal RoomDocument Renumber(RoomResolution.Move[] moves)
    {
        if(moves.Length==0)return this;
        var result=new Parts(Data,StringComparer.Ordinal);
        foreach(var g in moves.GroupBy(m=>m.key))
        {
            if(!(g.Key.StartsWith("g/")||g.Key.StartsWith("impl/")) || !result.TryGetValue(g.Key,out var body))
                throw new InvalidDataException("编号重排目标无效");
            result[g.Key]=RoomGraphMerge.Remap(body,g.ToDictionary(m=>ulong.Parse(m.from),m=>ulong.Parse(m.to)));
        }
        return new(result,this);
    }

    // These IDs were vacant in the transmitted snapshot but could have
    // been used locally while the host was resolving the previous request.
    internal RoomResolution.Move[] ExpandLocal(RoomResolution.Move[] moves,RoomDocument authoritative,
        List<RoomResolution.Move> displaced)
    {
        var all=new List<RoomResolution.Move>();
        foreach(var group in moves.GroupBy(m=>m.key))
        {
            // A whole graph deleted after send must reach the normal
            // delete/edit conflict path instead of failing the renumber pass.
            if(!Data.TryGetValue(group.Key,out var body))continue;
            var ids=group.ToDictionary(m=>ulong.Parse(m.from),m=>ulong.Parse(m.to));
            var expanded=RoomGraphMerge.ExpandRemap(body,ids,authoritative.Data.GetValueOrDefault(group.Key));
            all.AddRange(group);
            foreach(var (from,to) in expanded.Where(v=>!ids.ContainsKey(v.Key)))
            {
                var entry=new RoomResolution.Move(group.Key,"本机",from.ToString(),to.ToString());
                all.Add(entry);
                displaced.Add(entry);
            }
        }
        return all.ToArray();
    }

    private static int Tag(string key)=>key.Split('/')[0] switch {
        "def"=>2,"categories"=>3,"impl"=>4,"struct"=>6,"reg"=>52,"signal"=>53,_=>0
    };
    private static void Validate(string key,byte[]? old,byte[] incoming)
    {
        if(key.StartsWith("g/"))
        {
            var k=LevelEdits.Key(incoming);
            var hdr=Wire.One(Wire.One(incoming,1),1);
            if(Graph(k)!=key || !GraphFamilies.IsKnown(k.Family) || k.Id is 0 or >uint.MaxValue ||
                Wire.Num(hdr,3)!=21001 || !Wire.Blob(1,Wire.One(incoming,1)).AsSpan().SequenceEqual(incoming))
                throw new InvalidDataException("普通图标识不匹配");
            if(old!=null && !Wire.One(Wire.One(old,1),1).AsSpan().SequenceEqual(hdr))
                throw new InvalidDataException("禁止更换原图资源键");
            RoomGraphMerge.Validate(incoming);
        }
        else if(Tag(key) is >0 and var tag)
        {
            if(Part(tag,incoming)!=key)throw new InvalidDataException("资源编号不匹配");
            if(tag==4)RoomGraphMerge.Validate(incoming);
        }
        else if(key!=$"d/{Wire.Num(incoming,1)}" && key!=$"s/{Wire.Num(incoming,1)}")
            throw new InvalidDataException("目录或脚本标识不匹配");
    }
    private static string Show(byte[]? data)
    {
        if(data==null)return "不存在或已删除";
        if(data.Length<=512)
        {
            try
            {
                var t=new UTF8Encoding(false,true).GetString(data);
                if(t.Length>0 && !t.Any(char.IsControl))return t;
            }
            catch(DecoderFallbackException){}
        }
        return $"{data.Length} 字节 · {Fingerprint(data)[..12]}";
    }
    private static byte[] MergeScript(string key,byte[] old,byte[] here,byte[] incoming,RoomResolution.Plan plan)
    {
        static Dictionary<int,byte[]> Index(byte[] body)=>Wire.Raw(body).GroupBy(f=>f.Field)
            .ToDictionary(g=>g.Key,g=>Wire.Join(g.Select(x=>x.Bytes).ToArray()));
        var a=Index(old);var b=Index(here);var c=Index(incoming);
        var choose=plan.For(key,old,here,incoming);
        using var result=new MemoryStream();
        foreach(var field in b.Keys.Union(c.Keys).Union(a.Keys))
        {
            var before=a.GetValueOrDefault(field);
            var local=b.GetValueOrDefault(field);
            var remote=c.GetValueOrDefault(field);
            byte[]? value=local;
            if(Same(local,before))value=remote;
            else if(!Same(remote,before)&&!Same(local,remote))
            {
                string label=field switch {2=>"脚本名称",3=>"文件绑定",5=>"脚本正文",_=>"脚本字段 "+field};
                string Describe(byte[]? data)
                {
                    if(data==null || field is not (2 or 3 or 5))return Show(data);
                    string s=Encoding.UTF8.GetString(Wire.One(data,field));
                    return s.Length>180?s[..180]+"… · "+Show(data):s;
                }
                if(choose(key+" / "+label,label,Describe(before),Describe(local),Describe(remote)))value=remote;
            }
            if(value!=null)result.Write(value);
        }
        return result.ToArray();
    }
    internal RoomDocument Merge(RoomDocument basis,Edit[] changes,RoomResolution.Plan? plan=null)
    {
        if(changes.Length==0)return this;
        var result=new Parts(Data,StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var patch=new Dictionary<string,byte[]?>(StringComparer.Ordinal);
        long budget=96L*1024*1024;
        foreach(var edit in changes)
        {
            if(edit==null||edit.Key is not {Length:>0 and <100} key||!seen.Add(key))
                throw new InvalidDataException("无效或重复的资源编号");
            if(scope!=null && (!Data.ContainsKey(key)||edit.Value==null||!scope.Contains(owners.GetValueOrDefault(key,key))))
                throw new InvalidDataException("有限协作不允许修改未授权资源或删除共享项");
            var old=basis.Data.GetValueOrDefault(key);
            var incoming=Expand(edit,old,ref budget);
            if(old==null && incoming==null)throw new InvalidDataException("删除目标不存在");
            if(incoming!=null)Validate(key,old,incoming);
            patch[key]=incoming;
        }
        var handled=ResolveGroups(basis,patch,result,plan);
        foreach(var (key,value) in patch)
        {
            if(handled.Contains(key))continue;
            var old=basis.Data.GetValueOrDefault(key);
            var local=Data.GetValueOrDefault(key);
            var incoming=value;
            if(Same(local,incoming)||Same(old,incoming))continue;
            if(!Same(local,old))
            {
                if(plan==null)throw new InvalidDataException("协作基线不一致");
                if((key.StartsWith("g/")||key.StartsWith("impl/")) && incoming!=null && old!=null && local!=null)
                    incoming=plan.Graph(key,old,local,incoming);
                else if(key.StartsWith("s/") && incoming!=null && old!=null && local!=null)
                    incoming=MergeScript(key,old,local,incoming,plan);
                else
                {
                    string label=local==null||incoming==null?"删除与编辑":old==null?"同号资源":"资源内容";
                    if(!plan.For(key,old,local,incoming)(key,label,Show(old),Show(local),Show(incoming)))continue;
                }
            }
            if(incoming==null)result.Remove(key);
            else result[key]=incoming;
        }
        return new(result,this);
    }

    internal byte[] Apply(byte[] root,RoomDocument previous)
    {
        var edits=Data.Keys.Union(previous.Data.Keys).Where(k=>!Same(Data.GetValueOrDefault(k),previous.Data.GetValueOrDefault(k)))
            .ToDictionary(k=>k,k=>Data.GetValueOrDefault(k));
        static byte[] Replace(byte[] body,int tag,byte[] child)=>Wire.Edit(body,tag,_=>null,child);
        byte[] Rows(byte[] body,int field,Func<byte[],string> key,Func<string,bool> match)
        {
            if(!edits.Keys.Any(match))return body;
            var next=Wire.Edit(body,field,r=>{
                string id=key(r);
                if(!edits.Remove(id,out var change))return r;
                if(change==null)return null;
                if(id.StartsWith("g/"))return Wire.Edit(r,1,_=>Wire.One(change,1));
                if(scope!=null && (id.StartsWith("def/")||id.StartsWith("impl/")))
                    return Wire.Edit(r,1,_=>Wire.One(change,1));
                if(scope!=null && id.StartsWith("struct/"))
                {
                    byte[] VisibleFields(byte[] data)=>Wire.Join(Wire.Raw(data)
                        .Where(f=>f.Field is >=1 and <=5).Select(f=>f.Bytes).ToArray());
                    return Wire.MergeFields(r,VisibleFields(r),VisibleFields(change));
                }
                if(scope!=null && id.StartsWith("s/"))
                {
                    byte[] Allowed(byte[] x)=>Wire.Join(Wire.Raw(x).Where(f=>f.Field is 1 or 2 or 5 or 7 or 8).Select(f=>f.Bytes).ToArray());
                    if(!Same(change,Allowed(change)))throw new InvalidDataException("不允许替换脚本外部路径");
                    return Wire.MergeFields(r,Allowed(r),change);
                }
                return change;
            });
            using var buffer=new MemoryStream();buffer.Write(next);
            foreach(var id in edits.Keys.Where(match).ToArray())
            {
                if(edits[id] is {} created)Proto.Blob(buffer,field,created);
                edits.Remove(id);
            }
            return buffer.ToArray();
        }
        if(edits.Keys.Any(k=>k.StartsWith("g/")||Tag(k)>0))
        {
            var section=Proto.Records(root,10).SingleOrDefault()??[];
            section=Rows(section,1,r=>Graph(LevelEdits.Key(r)),k=>k.StartsWith("g/"));
            foreach(var tag in Fields)
            {
                if(!edits.Keys.Any(k=>Tag(k)==tag))continue;
                var group=tag>50?Proto.Records(section,5).SingleOrDefault()??[]:section;
                var changed=Rows(group,tag%10,r=>Part(tag,r),k=>Tag(k)==tag);
                section=tag>50?Replace(section,5,changed):changed;
            }
            root=Replace(root,10,section);
        }
        foreach(var (n,prefix) in new[]{(6,"d/"),(50,"s/")})
        {
            if(!edits.Keys.Any(k=>k.StartsWith(prefix)))continue;
            var current=Proto.Records(root,n).SingleOrDefault()??[];
            root=Replace(root,n,Rows(current,1,r=>prefix+Wire.Num(r,1),k=>k.StartsWith(prefix)));
        }
        if(edits.Count!=0)throw new InvalidDataException("含有未知协作区段");
        return root;
    }
}

internal sealed partial class McpControl
{
    private RoomDocument? cachedRoom;
    private (long Length,long Ticks) stamp;
    private IReadOnlySet<string>? cachedSelection;

    internal void ForgetRoom(){cachedRoom=null;cachedSelection=null;}
    internal void RoomBackup(string revision)=>level.Backup(revision,"多人协作开始前");

    // Called under the same business gate as WPF saves and local transactions.
    internal RoomDocument CurrentRoom(IReadOnlySet<string>? selection)
    {
        var file=new FileInfo(levelPath);
        var now=(file.Length,file.LastWriteTimeUtc.Ticks);
        if(cachedRoom==null || now!=stamp || !ReferenceEquals(selection,cachedSelection))
        {
            cachedRoom=new RoomDocument(ContentValidation.ReadFile(levelPath),selection);
            cachedSelection=selection;
            stamp=now;
        }
        return cachedRoom;
    }

    internal async Task<RoomDocument> ApplyRoom(IReadOnlySet<string>? selection,RoomDocument basis,
        RoomDocument.Edit[] changes,RoomResolution.Plan plan,RoomResolution.Move[]? mappings=null)
    {
        var current=CurrentRoom(selection);
        if(changes.Length==0 && !(mappings?.Length>0))return current;
        var displaced=new List<RoomResolution.Move>();
        if(mappings?.Length>0)
            mappings=current.ExpandLocal(mappings,basis.Merge(basis,changes),displaced);
        var mapped=mappings?.Length>0?current.Renumber(mappings):current;
        var merged=mapped.Merge(basis,changes,plan);
        plan.Check();
        if(merged.EqualsData(current))return current;
        var before=level.Open();
        byte[] gil=ContentValidation.ReadFile(levelPath);
        if(!SHA256.HashData(gil).AsSpan().SequenceEqual(before.Revision))
            throw new IOException("关卡已改变，请重试");
        var original=Snapshot.ReadRoot(gil);
        if(!new RoomDocument(gil,selection).EqualsData(current))
        {
            ForgetRoom();
            throw new GraphConflictException("同步期间文件已变化");
        }
        var live=new LiveEdit();
        var status=new JsonObject();
        // Also carry guest-side collisions discovered during the disk
        // merge into the captured WPF draft. Host-side moves apply only
        // to the remote branch, never to the host's own editor.
        if(plan.Guest && plan.Remapped.Count>0)
            mappings=(mappings??[]).Concat(plan.Remapped).ToArray();
        var nextRoot=await MergeLive(live,original,merged.Apply(original,current),status,plan,mappings);
        plan.Remapped.AddRange(displaced);
        plan.Check(final:true);
        var projected=Wire.Join(gil[..20],nextRoot,gil[^4..]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(projected,projected.Length-4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(projected.AsSpan(16),projected.Length-24);
        var committed=new RoomDocument(projected,selection);
        current.VerifyOwnership(committed);
        await RecheckLive(live);
        var next=level.Commit(before.Revision,_=>nextRoot);
        ForgetRoom();
        // After the atomic replace, a failed UI refresh must not trigger
        // another merge of the same request or a second node allocation.
        if(!Peers.IsEmpty)try
        {
            var after=level.Open();
            if(!after.Revision.AsSpan().SequenceEqual(next))throw new IOException("同步后关卡版本已变化");
            var (packets,deleted,graphs)=Delta(before.Packets,after.Packets);
            bool delivered=true;
            foreach(var peer in Peers.Values)
                delivered&=await peer(before.Revision,next,packets,deleted,graphs);
            if(live.Updates.Count!=0)await RefreshLive(live,status,delivered);
            if(!delivered)throw new IOException("对端内容已保存，本地窗口需要重开");
        }
        catch(Exception ex)
        {
            NotifyConflict("协作版本已写入存档，当前窗口刷新未确认。请重开副本并核对。"+ex.GetBaseException().Message);
        }
        return committed;
    }
}
