using Parts=System.Collections.Generic.Dictionary<string,byte[]>;

// The wire trace splits a signal across its registration and several roles.
// Never let a choice mix the sender from one signature with another listener.
// A compound's implementation alone is still a mergeable node graph.
internal sealed partial class RoomDocument
{
    internal void VerifyOwnership(RoomDocument projected)
    {
        if(scope==null)return;
        var after=projected.owners;
        if(!owners.OrderBy(p=>p.Key,StringComparer.Ordinal).SequenceEqual(after.OrderBy(p=>p.Key,StringComparer.Ordinal)))
            throw new InvalidDataException("资源与定义的归属已改变，请重新确认房间共享范围。");
    }

    private HashSet<string> ResolveGroups(RoomDocument basis,Dictionary<string,byte[]?> patch,
        Parts result,RoomResolution.Plan? plan)
    {
        var handled=new HashSet<string>(StringComparer.Ordinal);
        if(plan==null || !patch.Keys.Any(k=>Tag(k)>0))return handled;
        string Owner(string key)=>basis.owners.GetValueOrDefault(key)??owners.GetValueOrDefault(key)??key;
        var affected=patch.Keys.Where(k=>Tag(k)>0).Select(Owner).ToHashSet(StringComparer.Ordinal);
        foreach(var set in basis.Data.Keys.Union(Data.Keys).Union(patch.Keys).Where(k=>Tag(k)>0)
            .GroupBy(Owner).Where(group=>affected.Contains(group.Key)))
        {
            var keys=set.Order(StringComparer.Ordinal).ToArray();
            if(keys.Length<2)continue;
            byte[]? Remote(string key)=>patch.TryGetValue(key,out var data)?data:basis.Data.GetValueOrDefault(key);
            var localChanges=keys.Where(k=>!Same(basis.Data.GetValueOrDefault(k),Data.GetValueOrDefault(k))).ToArray();
            var remoteChanges=keys.Where(k=>!Same(basis.Data.GetValueOrDefault(k),Remote(k))).ToArray();
            if(localChanges.Length==0||remoteChanges.Length==0||keys.All(k=>Same(Data.GetValueOrDefault(k),Remote(k))))continue;
            if(localChanges.Union(remoteChanges).All(k=>k.StartsWith("impl/")))continue;
            byte[] Image(Func<string,byte[]?> lookup)
            {
                using var buffer=new MemoryStream();
                foreach(var k in keys)
                {
                    Proto.Text(buffer,1,k);
                    if(lookup(k) is {} value)Proto.Blob(buffer,2,value);
                }
                return buffer.ToArray();
            }
            string Describe(byte[] data,Func<string,byte[]?> lookup)
            {
                var label=keys.FirstOrDefault(k=>k.StartsWith("signal/"));
                var definition=keys.FirstOrDefault(k=>k.StartsWith("def/"));
                var display="";
                if(label!=null && lookup(label) is {} row)
                    display=Wire.Text(row,3);
                else if(definition!=null && lookup(definition) is {} def && Proto.Records(Wire.One(def,1),200).Any())
                    display=Wire.Text(Wire.One(def,1),200);
                int count=keys.Count(k=>lookup(k)!=null);
                if(display.Length>72)display=display[..72]+"…";
                return count==0?"已删除":$"{display} · {count} 项关联记录 · {Fingerprint(data)[..12]}";
            }
            byte[]? Prior(string k)=>basis.Data.GetValueOrDefault(k);
            byte[]? Current(string k)=>Data.GetValueOrDefault(k);
            var before=Image(Prior);var local=Image(Current);var remote=Image(Remote);
            string title=set.Key.Split('/')[0] switch{
                "signal"=>"信号与关联定义","struct"=>"结构体与关联定义",_=>"复合节点与实现图"};
            bool accept=plan.For(set.Key,before,local,remote)(set.Key,title,
                Describe(before,Prior),Describe(local,Current),Describe(remote,Remote));
            foreach(var key in keys)
            {
                handled.Add(key);
                if(!accept)continue;
                if(Remote(key) is {} v) result[key]=v; else result.Remove(key);
            }
        }
        return handled;
    }
}
