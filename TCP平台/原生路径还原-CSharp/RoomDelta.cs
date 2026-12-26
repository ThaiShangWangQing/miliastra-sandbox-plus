using System.Security.Cryptography;

// A patch is always relative to an acknowledged immutable record, never a
// filesystem offset. Unchanged runs are copied from that record on the receiver.
internal sealed partial class RoomDocument
{
    internal sealed record SpanRef(int At,int Size);
    internal sealed record Edit(string Key,byte[]? Value,string? Base=null,SpanRef[]? Runs=null);
    private static string Fingerprint(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));

    private static Edit MakeEdit(string key,byte[]? old,byte[]? next)
    {
        if(old==null || next==null || next.Length<320)return new(key,next);
        using var payload=new MemoryStream();
        var runs=new List<SpanRef>();
        void Add(int at,int size,int pos)
        {
            if(size==0)return;
            if(at==-1)payload.Write(next,pos,size);
            if(runs.Count>0 && (at==-1 ? runs[^1].At==-1 : runs[^1].At>=0 && runs[^1].At+runs[^1].Size==at))
                runs[^1]=new(runs[^1].At,runs[^1].Size+size);
            else runs.Add(new(at,size));
        }
        int start=0,tail=0,min=Math.Min(old.Length,next.Length);
        while(start<min && old[start]==next[start])start++;
        while(tail<min-start && old[^(tail+1)]==next[^(tail+1)])tail++;
        Add(0,start,0);
        int cursor=start;
        if(key.StartsWith("g/") && next.Length-start-tail>240)
        {
            // Match unchanged node records by ID, independent of their order
            // and of changes to the protobuf length prefixes.
            static IEnumerable<(ulong Id,int Start,int End)> Rows(byte[] bytes)
            {
                var graph=Wire.Layout(bytes).Single(q=>q.Field==1);
                foreach(var n in Wire.Layout(bytes,graph.Payload,graph.End).Where(x=>x.Field==3))
                    yield return (Wire.Num(bytes[n.Payload..n.End],1),n.Start,n.End);
            }
            var previous=Rows(old).ToDictionary(x=>x.Id);
            foreach(var n in Rows(next))
            {
                if(n.Start<cursor || n.End>next.Length-tail || n.End-n.Start<36 ||
                    !previous.TryGetValue(n.Id,out var prior) ||
                    !old.AsSpan(prior.Start,prior.End-prior.Start).SequenceEqual(next.AsSpan(n.Start,n.End-n.Start)))continue;
                Add(-1,n.Start-cursor,cursor);
                Add(prior.Start,n.End-n.Start,0);
                cursor=n.End;
            }
        }
        Add(-1,next.Length-tail-cursor,cursor);
        Add(old.Length-tail,tail,0);
        return runs.Count<8192 && payload.Length+32*runs.Count+100<next.Length
            ?new(key,payload.ToArray(),Fingerprint(old),runs.ToArray()):new(key,next);
    }

    private static byte[]? Expand(Edit edit,byte[]? old,ref long budget)
    {
        if(edit.Runs==null)
        {
            if(edit.Base!=null || (budget-=edit.Value?.Length??0)<0)throw new InvalidDataException("协作记录无效或过大");
            return edit.Value;
        }
        if(old==null || edit.Value==null || edit.Runs.Length is 0 or >8192 || edit.Base!=Fingerprint(old))
            throw new InvalidDataException("增量所需的基线不匹配");
        long length=0,raw=0;
        foreach(var r in edit.Runs)
        {
            if(r==null || r.Size<=0 || r.At< -1 || r.At>=0 && (long)r.At+r.Size>old.Length)
                throw new InvalidDataException("无效增量范围");
            length+=r.Size;
            if(r.At==-1)raw+=r.Size;
        }
        if(raw!=edit.Value.Length || (budget-=length)<0)throw new InvalidDataException("协作增量长度不匹配或超限");
        var result=new byte[(int)length];
        int offset=0,source=0;
        foreach(var r in edit.Runs)
        {
            if(r.At==-1){edit.Value.AsSpan(source,r.Size).CopyTo(result.AsSpan(offset));source+=r.Size;}
            else old.AsSpan(r.At,r.Size).CopyTo(result.AsSpan(offset));
            offset+=r.Size;
        }
        return result;
    }
}
