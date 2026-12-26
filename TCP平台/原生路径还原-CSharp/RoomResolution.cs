using System.Security.Cryptography;
using System.Text;

// Decisions belong to one authenticated participant and to one exact
// base/local/remote triple. A new change invalidates that triple, never silently
// reusing a button click for a different version of a field.
internal sealed class RoomResolution(string peer)
{
    internal sealed record Item(string id,string peer,string key,string path,string label,string basis,string local,string remote);
    internal sealed record Move(string key,string peer,string from,string to);
    internal sealed class Waiting : Exception { }
    private readonly object gate=new();
    private readonly string salt=Guid.NewGuid().ToString("N");
    private readonly Dictionary<string,bool> accepted=new();
    private Item[] pending=[];
    internal Item[] Pending {get {lock(gate)return pending;}}
    internal bool HasPending {get{lock(gate)return pending.Length!=0;}}
    internal void Resolve(string id,bool incoming)
    {
        lock(gate)
        {
            if(!pending.Any(x=>x.id==id))throw new InvalidOperationException("该项内容已更新，请重新核对。");
            accepted[id]=incoming;
            pending=pending.Where(x=>x.id!=id).ToArray();
        }
    }
    internal void Clear()
    {
        lock(gate){pending=[];accepted.Clear();}
    }
    private static string Digest(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Digest(byte[]? data)=>data==null?"-":Convert.ToHexString(SHA256.HashData(data));
    internal sealed class Plan
    {
        private readonly RoomResolution book;
        private readonly Dictionary<string,Item> questions=[];
        private readonly HashSet<string> seen=[];
        internal readonly List<Move> Remapped=[];
        internal Plan(RoomResolution book)=>this.book=book;
        internal Func<string,string,string,string,string,bool> For(string key,byte[]? before,byte[]? local,byte[]? remote)
        {
            var iteration=$"{book.salt}/{key}/{Digest(before)}/{Digest(local)}/{Digest(remote)}";
            return (path,label,prior,left,right)=>
            {
                var id=Digest(iteration+"/"+path+"/"+label);
                seen.Add(id);
                lock(book.gate)
                {
                    if(book.accepted.TryGetValue(id,out var answer))return answer;
                }
                questions[id]=new(id,book.Peer,key,path,label,prior,left,right);
                return false;
            };
        }
        internal byte[] Graph(string key,byte[] before,byte[] left,byte[] right)
        {
            var decide=For(key,before,left,right);
            var batch=new Dictionary<ulong,ulong>();
            var merged=Guest
                ? RoomGraphMerge.Merge(before,right,left,
                    (path,label,prior,host,guest)=>!decide(path,label,prior,guest,host),
                    batch.Add)
                : RoomGraphMerge.Merge(before,left,right,decide,batch.Add);
            if(batch.Count>0)
            {
                // Disk and WPF draft merges run in succession. A guest who
                // sent ID 3 needs the final result (e.g. 5), not both 3->4
                // and 4->5 in a single simultaneous substitution.
                var earlier=Remapped.Where(m=>m.key==key).ToDictionary(m=>ulong.Parse(m.from),m=>ulong.Parse(m.to));
                var combined=RoomGraphMerge.Compose(earlier,batch);
                Remapped.RemoveAll(m=>m.key==key);
                foreach(var (a,b) in combined)
                    Remapped.Add(new(key,Guest?"本机":book.Peer,a.ToString(),b.ToString()));
            }
            return merged;
        }
        internal void Check(bool final=false)
        {
            lock(book.gate)
            {
                if(final)
                    foreach(var key in book.accepted.Keys.Where(k=>!seen.Contains(k)).ToArray())
                        book.accepted.Remove(key);
                book.pending=questions.Values.Where(x=>!book.accepted.ContainsKey(x.id)).Take(512).ToArray();
                if(questions.Count!=0)throw new Waiting();
            }
        }
        internal bool Guest {get;init;}
    }
    private string Peer=>peer;
}
