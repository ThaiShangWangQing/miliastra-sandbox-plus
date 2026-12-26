using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Scope = System.Collections.Generic.HashSet<string>;

// The room channel accepts only typed deltas. All control commands and
// conflict choices are local to the owning user and never exposed over TLS.
internal sealed class RoomService(McpControl control,string path,CancellationToken shutdown)
{
    private sealed record Message(long id,string sender,string text);
    private sealed record Hello(int version,string name,string? ticket);
    private sealed record Download(byte[] gil,string ticket,string hash,string[]? selected);
    private sealed record Resume(string invitation,string name,string ticket,string hash,bool limited);
    private sealed record Greeting(bool accepted,string? problem);
    private sealed record Request(long serial,RoomDocument.Edit[] changes,string[] messages,long cursor,bool leave,bool drained);
    private sealed record Update(long serial,RoomDocument.Edit[] changes,Message[] messages,int count,
        RoomResolution.Move[] remaps,bool waiting,bool closing,bool final,string? problem=null);
    private sealed record Goodbye(long serial);
    private sealed class Seat(RoomDocument image,string user)
    {
        internal readonly RoomResolution Book=new(user);
        internal readonly string User=user;
        internal RoomDocument Basis=image;
        internal DateTime Expires=DateTime.UtcNow.AddMinutes(4);
        internal long Serial;
        internal Update? Last;
        internal bool Active,Joined,Finished;
        internal RoomDocument? Drained;
    }

    private readonly object state=new();
    private readonly Queue<Message> recent=new();
    private readonly Queue<RoomResolution.Move> remaps=new();
    private readonly Queue<string> outbox=new();
    private readonly Dictionary<string,Seat> seats=new();
    private readonly RoomResolution personal=new("房主");
    private readonly SemaphoreSlim wake=new(0,1);
    private long sequence,receivedChanges,transferred,skipped,reconnects;
    private int members,expired;
    private string name="",status="",role="",phase="";
    private Scope? selection;
    private RoomTransport? server;
    private CancellationTokenSource? session;
    private Task? agent;
    private bool ending,leave,remoteClosing,drained,finished,forced;
    private RoomDocument? sealedAt;
    private const int MaxFrame=96*1024*1024;

    private static string Safe(string? input,int max)
    {
        string s=input?.Trim()??"";
        if(s.Length==0||s.Length>max||s.Any(char.IsControl))throw new InvalidDataException($"请输入 1 到 {max} 个可见字符");
        return s;
    }

    private static Scope? Parse(string[]? labels)
    {
        if(labels==null)return null;
        if(labels.Length==0)throw new InvalidDataException("请选择需要共享的资源");
        var result=new Scope(StringComparer.Ordinal);
        foreach(var k in labels)
        {
            if(k==null||k.Length is 0 or >96)throw new InvalidDataException("无效的资源标识");
            result.Add(char.IsAsciiDigit(k[0])?"g/"+k:k);
        }
        return result;
    }
    private static async Task Send<T>(Stream channel,T value,CancellationToken ct)
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(value);
        if(data.Length>MaxFrame)throw new InvalidDataException("单次协作内容超过传输容量");
        byte[] header=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header,data.Length);
        await channel.WriteAsync(header,ct);
        await channel.WriteAsync(data,ct);
        await channel.FlushAsync(ct);
    }
    private static async Task<T> Receive<T>(Stream channel,int max,CancellationToken ct)
    {
        byte[] len=new byte[4];
        await channel.ReadExactlyAsync(len,ct);
        int size=BinaryPrimitives.ReadInt32LittleEndian(len);
        if(size<=0 || size>max)throw new InvalidDataException("协作消息大小无效");
        byte[] data=GC.AllocateUninitializedArray<byte>(size);
        await channel.ReadExactlyAsync(data,ct);
        return JsonSerializer.Deserialize<T>(data)??throw new InvalidDataException("协作消息为空");
    }
    private void Append(string from,string text)
    {
        lock(state)
        {
            recent.Enqueue(new(++sequence,from,text));
            while(recent.Count>100)recent.Dequeue();
        }
    }
    private void Note(RoomResolution.Move[] ids,RoomDocument.Edit[] changes)
    {
        foreach(var entry in ids){remaps.Enqueue(entry);while(remaps.Count>64)remaps.Dequeue();}
        receivedChanges+=changes.Length;
        foreach(var e in changes)
        {
            transferred+=e.Value?.Length??0;
            if(e.Runs!=null)skipped+=e.Runs.Where(x=>x.At>=0).Sum(x=>(long)x.Size);
        }
    }
    private void Reset(string user,string kind,Scope? scope)
    {
        name=user;role=kind;selection=scope;status="";members=1;phase="syncing";
        ending=leave=remoteClosing=drained=finished=forced=false;sealedAt=null;expired=0;
        recent.Clear();outbox.Clear();seats.Clear();personal.Clear();remaps.Clear();
        sequence=receivedChanges=transferred=skipped=reconnects=0;
        session=CancellationTokenSource.CreateLinkedTokenSource(shutdown);
    }
    private void Prune()
    {
        foreach(var pair in seats.Where(k=>!k.Value.Active && k.Value.Expires<=DateTime.UtcNow).ToArray())
        {
            if(pair.Value.Joined&&!pair.Value.Finished)
            {
                expired++;
                Append("系统",pair.Value.User+" 的断线保留时间已结束，需重新加入");
            }
            seats.Remove(pair.Key);
        }
    }
    private IEnumerable<RoomResolution> Books()=>seats.Values.Select(s=>s.Book).Append(personal);
    private bool Pending()=>Books().Any(b=>b.HasPending);
    private async Task Serve(SslStream channel,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var hello=await Receive<Hello>(channel,4096,timeout.Token);
        if(hello.version!=2)return;
        var user=Safe(hello.name,24);
        if(hello.ticket==null)
        {
            lock(state)if(ending || sealedAt!=null)return;
            byte[] data;
            RoomDocument image;
            using(await control.EnterAsync())
            {
                var file=ContentValidation.ReadFile(path);
                data=RoomDocument.Visible(file,selection);
                image=control.CurrentRoom(selection);
                if(!new RoomDocument(data,selection).EqualsData(image))throw new IOException("关卡发生变化，请重试");
            }
            var ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock(state)
            {
                Prune();
                if(ending || seats.Count>=24)return;
                seats.Add(ticket,new(image,user));
            }
            await Send(channel,new Download(data,ticket,ContentValidation.Digest(data),selection?.ToArray()),timeout.Token);
            return;
        }

        Seat? seat=null;
        string? error=null;
        lock(state)
        {
            Prune();
            if(!seats.TryGetValue(hello.ticket,out var slot)||slot.User!=user||slot.Finished||(!slot.Joined&&ending))
                error="交接或重连凭据已过期，请重新加入。";
            else if(slot.Active)error="busy";
            else
            {
                if(slot.Joined)reconnects++;
                seat=slot;
                seat.Active=true;members++;
                Append("系统",user+(seat.Joined?" 已重连":" 加入了协作"));
                seat.Joined=true;
            }
        }
        try
        {
            await Send(channel,new Greeting(error==null,error),timeout.Token);
            if(seat==null)return;
            while(!ct.IsCancellationRequested)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var req=await Receive<Request>(channel,MaxFrame,timeout.Token);
                if(req.changes==null || req.messages==null || req.messages.Length>32 || req.changes.Length>50000)
                    throw new InvalidDataException("请求过大");
                Update reply;
                if(req.serial==seat.Serial && seat.Last!=null)
                    reply=seat.Last; // lost reply: never repeat an edit, chat message or ID allocation
                else
                {
                    if(req.serial!=seat.Serial+1)throw new InvalidDataException("消息次序异常");
                    try{reply=await Exchange(seat,req);}
                    catch(RoomResolution.Waiting)
                    {
                        lock(state)reply=new(req.serial,[],[],members,[],true,ending,false);
                    }
                    catch(Exception ex)
                    {
                        string why=ex is GraphConflictException?"存在未保存的编辑，请先处理占用的页签。":
                            "共享范围或资源内容有变化，请核对依赖和本地副本。";
                        lock(state)
                        {
                            status=user+" 同步暂停。"+why;
                            reply=new(req.serial,[],[],members,[],true,ending,false,why);
                        }
                        Console.Error.WriteLine("协作同步暂停："+ex.GetBaseException().Message);
                    }
                }
                await Send(channel,reply,timeout.Token);
                if(reply.final)
                {
                    var ack=await Receive<Goodbye>(channel,128,timeout.Token);
                    if(ack.serial==reply.serial)
                    {
                        lock(state){seat.Finished=true;seat.Book.Clear();}
                    }
                    break;
                }
                await Task.Delay(75,ct);
            }
        }
        finally
        {
            if(seat!=null)lock(state)
            {
                members--;seat.Active=false;seat.Expires=DateTime.UtcNow.AddMinutes(4);
                if(seat.Finished)seats.Remove(hello.ticket);
                Append("系统",user+(seat.Finished?" 已同步退出":" 连接中断，正在等待重连"));
            }
        }
    }

    private async Task<Update> Exchange(Seat seat,Request req)
    {
        var lines=req.messages.Select(m=>Safe(m,500)).ToArray();
        var plan=new RoomResolution.Plan(seat.Book);
        using(await control.EnterAsync())
        {
            var next=await control.ApplyRoom(selection,seat.Basis,req.changes,plan);
            var delta=next.Changes(seat.Basis);
            var moves=plan.Remapped.Distinct().ToArray();
            lock(state)
            {
                seat.Book.Clear();
                if(status.StartsWith(seat.User+" 同步暂停",StringComparison.Ordinal))status="";
                foreach(var line in lines)Append(seat.User,line);
                Note(moves,req.changes);
                // Only acknowledge a final version the receiver already has on disk.
                // A late edit invalidates every older vote in the closing round.
                bool clean=delta.Length==0 && req.changes.Length==0 && lines.Length==0 && req.cursor==sequence;
                seat.Drained=ending && req.drained && clean ? next : null;
                if(ending && expired==0 && !Pending() && seats.Values.Where(s=>s.Joined&&!s.Finished)
                       .All(s=>s.Active && s.Drained?.EqualsData(next)==true))sealedAt=next;
                else if(sealedAt!=null && !sealedAt.EqualsData(next))sealedAt=null;
                bool final=clean && (req.leave || (ending && sealedAt!=null && req.drained));
                var result=new Update(req.serial,delta,recent.Where(m=>m.id>req.cursor).ToArray(),members,moves,false,ending,final);
                seat.Basis=next;seat.Serial=req.serial;seat.Last=result;
                return result;
            }
        }
    }

    private async Task<object> Prepare(string invitation,string user,string folder,CancellationToken ct)
    {
        if(!Path.IsPathFullyQualified(folder)||folder.StartsWith(@"\\",StringComparison.Ordinal))
            throw new ArgumentException("仅可保存至本机协作副本目录");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        await using var channel=await RoomTransport.Connect(invitation,timeout.Token);
        await Send(channel,new Hello(2,user,null),timeout.Token);
        var initial=await Receive<Download>(channel,MaxFrame,timeout.Token);
        if(initial.gil==null || initial.gil.Length<24 || ContentValidation.Digest(initial.gil)!=initial.hash)
            throw new InvalidDataException("接收的 GIL 未通过完整性校验");
        var scope=Parse(initial.selected);
        if(scope!=null && !RoomDocument.Visible(initial.gil,scope).AsSpan().SequenceEqual(initial.gil))
            throw new InvalidDataException("有限协作文件包含非共享内容");
        var root=Snapshot.ReadRoot(initial.gil);
        var id=Wire.Num(root,1);
        if(id is 0 or >uint.MaxValue)id=CollaborationSlice.LevelId;
        var dir=Path.Combine(folder,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..8],
            "1","Beyond_Local_Save_Level",id.ToString());
        var file=Path.Combine(dir,id+".gil");
        _=Snapshot.Load(file,initial.gil);
        Directory.CreateDirectory(dir);
        await using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            await output.WriteAsync(initial.gil,timeout.Token);
        // The launch handoff is via a process environment variable. No secrets in paths or argv.
        var resume=JsonSerializer.Serialize(new Resume(invitation,user,initial.ticket,initial.hash,scope!=null));
        return new {file,resume,limited=scope!=null,bytes=initial.gil.Length};
    }



    private async Task Follow(Resume join,CancellationToken ct)
    {
        var gil=ContentValidation.ReadFile(path);
        if(ContentValidation.Digest(gil)!=join.hash)throw new InvalidDataException("交接前副本已发生变化");
        var basis=new RoomDocument(gil,selection);
        RoomDocument sent=basis;
        Request? pending=null;
        long cursor=0,serial=1;
        int failures=0;
        bool connectedOnce=false;
        while(!ct.IsCancellationRequested)
        {
            try
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(22));
                await using var channel=await RoomTransport.Connect(join.invitation,timeout.Token);
                await Send(channel,new Hello(2,join.name,join.ticket),timeout.Token);
                var greeting=await Receive<Greeting>(channel,4096,timeout.Token);
                if(!greeting.accepted)
                {
                    if(greeting.problem=="busy")throw new IOException("正在切换连接");
                    throw new InvalidDataException("会话已过期，请保留副本并重新加入。");
                }
                lock(state)
                {
                    if(connectedOnce)reconnects++;
                    connectedOnce=true;
                    phase="syncing";status="正在核对关卡版本";
                }
                while(!ct.IsCancellationRequested)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(40));
                    if(pending==null)
                    {
                        using(await control.EnterAsync())sent=control.CurrentRoom(selection);
                        var edits=sent.Changes(basis);
                        lock(state)pending=new(serial,edits,outbox.ToArray(),cursor,leave,
                            remoteClosing && (drained || EditorLifetime.ConnectedEditor==null));
                    }
                    await Send(channel,pending,timeout.Token);
                    var reply=await Receive<Update>(channel,MaxFrame,timeout.Token);
                    if(reply.serial!=serial || reply.messages.Length>100 || reply.changes.Length>50000 || reply.remaps.Length>50000)
                        throw new InvalidDataException("同步响应的次序或大小无效");
                    failures=0;
                    if(reply.waiting)
                    {
                        lock(state)
                        {
                            status=reply.problem??"正在等待房主逐项确认冲突，修改仍保留在本机。";
                            phase=reply.problem==null?"conflict":"paused";
                        }
                        await wake.WaitAsync(650,ct);continue;
                    }

                    var next=basis.Merge(basis,reply.changes);
                    var rewritten=sent.Renumber(reply.remaps);
                    var diff=next.Changes(rewritten);
                    RoomResolution.Plan plan;
                    for(;;)
                    {
                        plan=new(personal){Guest=true};
                        try
                        {
                            if(diff.Length>0 || reply.remaps.Length>0)
                                using(await control.EnterAsync())
                                    await control.ApplyRoom(selection,rewritten,diff,plan,reply.remaps);
                            break;
                        }
                        catch(RoomResolution.Waiting)
                        {
                            lock(state){phase="conflict";status="请在多人协作窗口逐项确认本地冲突";}
                            await wake.WaitAsync(500,ct);
                        }
                        catch(GraphConflictException)
                        {
                            lock(state){phase="paused";status="请先保存并关闭冲突页签，再重试同步";}
                            await wake.WaitAsync(1000,ct);
                        }
                    }
                    personal.Clear();
                    basis=next;
                    lock(state)
                    {
                        foreach(var line in pending.messages)outbox.Dequeue();
                        members=reply.count;
                        remoteClosing=reply.closing;
                        Note(reply.remaps.Concat(plan.Remapped).ToArray(),reply.changes);
                        foreach(var item in reply.messages)
                        {
                            if(item.id<=cursor)continue;
                            recent.Enqueue(new(item.id,Safe(item.sender,24),Safe(item.text,500)));
                            while(recent.Count>100)recent.Dequeue();
                            cursor=item.id;
                        }
                        phase=(remoteClosing||leave)?"closing":"syncing";
                        status=remoteClosing?"房主正在结束房间，等待最后一次同步":leave?"正在提交并核对最终版本":"";
                    }
                    if(reply.final)
                    {
                        await Send(channel,new Goodbye(serial),timeout.Token);
                        lock(state){finished=true;role="disconnected";phase="closed";status="已完成最终同步，本机副本已保留";members=0;}
                        return;
                    }
                    pending=null;
                    serial++;
                    await wake.WaitAsync(reply.closing||leave?75:230,ct);
                }
            }
            catch(Exception ex) when(!ct.IsCancellationRequested && ex is IOException or System.Net.Sockets.SocketException
                or TimeoutException or OperationCanceledException or ObjectDisposedException)
            {
                int delay=500<<Math.Min(4,failures++);
                lock(state)
                {
                    members=0;phase="reconnecting";status=$"连接中断，正在重连（第 {failures} 次）。本地改动已保留。";
                }
                if(failures>=32)throw new InvalidOperationException("重连等待已超时，请重新加入。");
                await wake.WaitAsync(delay,ct);
            }
        }
    }
    private async Task WatchGuest(Resume join,CancellationToken ct)
    {
        try {await Follow(join,ct);}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)return;
            lock(state)
            {
                status=ex is InvalidDataException or GraphConflictException ? ex.Message :
                    "房间凭据已过期或无法同步，请保留本地副本并重新加入。";
                members=0;phase="paused";role="disconnected";
            }
            control.NotifyConflict(status);
        }
    }
    private object State()
    {
        lock(state)
        {
            Prune();
            var items=Books().SelectMany(b=>b.Pending).Take(512).ToArray();
            return new {role,status,name,members,phase=items.Length>0?"conflict":phase,limited=selection!=null,
                selected=selection?.ToArray(),invitation=server?.Invitation,recent=recent.ToArray(),
                conflicts=items,remaps=remaps.ToArray(),reconnects,receivedChanges,transferred,skipped,
                awaiting=seats.Values.Count(s=>s.Joined&&!s.Finished&&!s.Active),expired,remoteClosing,drained,finished,forced};
        }
    }

    private void Wake(){if(wake.CurrentCount==0)try{wake.Release();}catch(SemaphoreFullException){}}

    private async Task Stop()
    {
        if(session!=null)session.Cancel();
        if(server!=null)await server.DisposeAsync();
        if(agent!=null)try{await agent;}catch(OperationCanceledException){}
        using(await control.EnterAsync())control.ForgetRoom();
        server=null;agent=null;
        session?.Dispose();session=null;
        lock(state)
        {
            role="";name="";status="";selection=null;members=0;phase="closed";sealedAt=null;
            seats.Clear();recent.Clear();outbox.Clear();personal.Clear();remaps.Clear();
        }
    }

    private async Task Finish(bool force,CancellationToken ct)
    {
        if(session==null)return;
        if(!force && !finished)
        {
            lock(state)
            {
                if(Pending() || phase=="conflict")throw new InvalidOperationException("存在未确认的冲突，请先处理。");
                if(expired>0)throw new InvalidOperationException($"有 {expired} 位成员断线超时，无法确认其最终版本。请保留副本并核对后再强制退出。");
                if(role=="disconnected")throw new InvalidOperationException("未收到对方确认，本地副本已保留。");
                if(role=="guest")leave=true;
                else ending=true;
                phase="closing";
                status="正在收齐成员的最终版本…";
            }
            Wake();
            var until=DateTime.UtcNow.AddSeconds(14);
            while(true)
            {
                bool done;
                lock(state)
                {
                    if(Pending() || phase=="conflict")throw new InvalidOperationException("收尾时检测到冲突，需要确认。");
                    if(expired>0)throw new InvalidOperationException("有成员断线超时，无法确认最终同步。");
                    done=finished || ending && !seats.Values.Any(s=>s.Joined&&!s.Finished);
                }
                if(done)break;
                if(DateTime.UtcNow>=until)throw new TimeoutException("部分成员尚未确认最终同步。可等待重连后重试，或明确选择保留副本并强制退出。");
                await Task.Delay(90,ct);
            }
            using(await control.EnterAsync())
            {
                if(ending && sealedAt!=null && !control.CurrentRoom(selection).EqualsData(sealedAt))
                    throw new InvalidOperationException("最终确认后又出现了本机修改。请保留当前副本并核对。");
            }
            finished=true;
        }
        forced=force && !finished;
        await Stop();
    }

    private async Task<object> Local(JsonObject r,CancellationToken ct)
    {
        string command=McpControl.Text(r,"command");
        if(command=="state")return State();
        if(command is "stop" or "forceStop")
        {
            await Finish(command=="forceStop",ct);
            return State();
        }
        if(command=="drained")
        {
            lock(state)if(role=="guest" && remoteClosing)drained=true;
            Wake();return State();
        }
        if(command=="retry")
        {
            if(role=="disconnected")throw new InvalidOperationException("原会话已失效，请保留本机副本并用新邀请重新加入。");
            Wake();return State();
        }
        if(command=="resolve")
        {
            lock(state)
            {
                var answers=r["choices"]?.AsArray()??throw new ArgumentException("缺少冲突选择");
                if(answers.Count==0)throw new ArgumentException("请至少确认一项冲突。");
                var ids=new HashSet<string>();
                var all=Books().SelectMany(b=>b.Pending.Select(i=>(i.id,b))).ToDictionary(x=>x.id,x=>x.b);
                foreach(var a in answers)
                    if(a==null || !all.ContainsKey(Text(a,"id")) || !ids.Add(Text(a,"id")) ||
                        Text(a,"choice") is not ("local" or "remote"))
                        throw new InvalidDataException("冲突内容已变化，请重新核对。");
                foreach(var a in answers)all[Text(a!,"id")].Resolve(Text(a!,"id"),Text(a!,"choice")=="remote");
            }
            Wake();return State();
        }
        if(command=="chat")
        {
            string line=Safe(McpControl.Text(r,"text"),500);
            lock(state)
            {
                if(ending||leave||remoteClosing)throw new InvalidOperationException("房间正在结束");
                if(role=="host")Append(name,line);
                else if(role=="guest"&&outbox.Count<32)outbox.Enqueue(line);
                else throw new InvalidOperationException("未连接房间或聊天队列已满");
            }
            Wake();return State();
        }
        if(command=="catalog")
        {
            using(await control.EnterAsync())
            {
                var gil=ContentValidation.ReadFile(path);
                return new {graphs=CollaborationSlice.Catalog(gil),revision=ContentValidation.Digest(gil)};
            }
        }
        if(session!=null)throw new InvalidOperationException("请先结束当前协作");
        var user=Safe(McpControl.Text(r,"name"),24);
        if(command=="prepare")return await Prepare(McpControl.Text(r,"invitation"),user,McpControl.Text(r,"folder"),ct);
        if(command!="host")throw new ArgumentException("不支持的协作命令");
        var addr=IPAddress.Parse(McpControl.Text(r,"address"));
        var scope=Parse(r["selected"]?.Deserialize<string[]>());
        if(r["mode"]?.ToString()!=(scope==null?"full":"limited"))
            throw new InvalidDataException("模式与共享范围不一致");
        using(await control.EnterAsync())
        {
            var original=ContentValidation.ReadFile(path);
            var revision=ContentValidation.Digest(original);
            if(r["expectedRevision"]?.ToString() is string expected && expected!=revision)
                throw new InvalidOperationException("存档已变动，请重新打开多人协作并核对清单。");
            if(scope!=null)
            {
                var keys=CollaborationSlice.Expand(original,scope);
                var confirmed=Parse(r["confirmed"]?.Deserialize<string[]>())??scope;
                if(!confirmed.SetEquals(keys))throw new InvalidOperationException("需要确认新的依赖项，请重新选择共享范围。");
                scope=keys;
            }
            _=new RoomDocument(original,scope);
            control.RoomBackup(revision);
        }
        try
        {
            Reset(user,"host",scope);
            server=new RoomTransport(addr,r["port"]!.GetValue<int>(),Serve);
            Append("系统","已开启协作，邀请仅在本次房间有效");
            return State();
        }
        catch {await Stop();throw;}
    }

    // Local-only WPF control plane. No network is opened until hosting or joining.
    internal async Task Run()
    {
        var resume=Environment.GetEnvironmentVariable("BEYOND_ROOM_RESUME");
        Environment.SetEnvironmentVariable("BEYOND_ROOM_RESUME",null);
        if(!string.IsNullOrEmpty(resume))
        {
            try
            {
                var join=JsonSerializer.Deserialize<Resume>(resume)!;
                var scope=join.limited?JsonSerializer.SerializeToElement(CollaborationSlice.Catalog(ContentValidation.ReadFile(path)))
                    .EnumerateArray().Select(x=>x.GetProperty("key").GetString()!).ToHashSet():null;
                if(scope?.Count==0)throw new InvalidDataException("副本不含已选资源。");
                Reset(join.name,"guest",scope);
                status="正在连接";phase="reconnecting";
                var token=session!.Token;
                agent=Task.Run(()=>WatchGuest(join,token));
            }
            catch {role="disconnected";phase="paused";status="邀请无效，已保留副本";}
        }
        try
        {
            while(!shutdown.IsCancellationRequested)
            {
                await using var pipe=new NamedPipeServerStream("Miliastra.Room."+Environment.ProcessId,
                    PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(shutdown);
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                    timeout.CancelAfter(TimeSpan.FromSeconds(75));
                    object reply;
                    try {reply=new {ok=true,data=await Local(await Receive<JsonObject>(pipe,1024*1024,timeout.Token),timeout.Token)};}
                    catch(Exception e){reply=new {ok=false,error=e.GetBaseException().Message};}
                    await Send(pipe,reply,timeout.Token);
                }
                catch(Exception e) when(e is IOException or OperationCanceledException){}
            }
        }
        finally {await Stop();wake.Dispose();}
    }
    private static string Text(JsonNode item,string field)=>McpControl.Text(item,field);
}
