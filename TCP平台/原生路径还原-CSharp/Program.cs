using static EditorUpdates;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;

if(args is ["--online-read", ..]) return OnlineRead.Command(args);
if(args is ["--online-backup",_]) return OnlineRead.Command(args);
if(args is ["--validate-saved-readonly",var savedPath]) return await ContentValidation.Command(savedPath,onlineRead:true);
if(args is ["--check-editor",var dll,var profile])return EditorCompatibility.Check(dll,profile);
if(args is ["--check-level", var inputLevel])
{
    try
    {
        var checkedLevel=new LevelEdits(inputLevel).Open();
        Console.WriteLine($"关卡快照协议校验通过，{checkedLevel.Packets.Count} 个数据包。");
        return 0;
    }
    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or
        InvalidOperationException or OverflowException or ArgumentException)
    { Console.Error.WriteLine(ex.Message); return 2; }
}
if(args.Length > 0 && args[0] == "--inspect-trial-archive")
{
    if(args is [_,var archive]) return TrialRuntimeArchive.Command(archive);
    Console.Error.WriteLine("NativeSession --inspect-trial-archive <archive.gir>");
    return 2;
}
if(args.Length > 0 && args[0] == "--validate-content")
{
    if (args is [_, var levelPath]) return await ContentValidation.Command(levelPath);
    if (args is [_, var serverLevel, "--server", var portText, var pidText] &&
        int.TryParse(portText, out int requestedPort) && requestedPort is > 0 and <= 65535 &&
        int.TryParse(pidText, out int hostPid) && hostPid > 0)
        return await ContentValidation.Command(serverLevel, requestedPort, hostPid);
    Console.Error.WriteLine("NativeSession --validate-content <level.gil> [--server <loopback-port> <host-pid>]");
    return 2;
}
SessionLog.Start();
if (args.Length is < 1 or > 3 || (args.Length == 3 && args[2] != "--publish-port"))
{
    Console.Error.WriteLine("NativeSession <level.gil> [port] [--publish-port]");
    return 2;
}
int port = args.Length >= 2 ? int.Parse(args[1]) : 0;
using var saveReceipt = SaveSessionReceipt.ForHost(args[0]);
var level = new LevelEdits(args[0]) { SaveObservation = saveReceipt };
level.RecoverRestore();
try
{
    _ = level.Open();
}
catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or
    InvalidOperationException or OverflowException or ArgumentException)
{
    Console.Error.WriteLine($"关卡无法载入，请检查存档副本或恢复备份。{ex.Message}");
    if (args is not [_, "0"] || ex is not InvalidDataException) return 2;
    // A headless MCP session can still list and restore a validated backup.
    level.RecoveryError = ex.Message;
}
using var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
try
{
    server.Bind(new IPEndPoint(IPAddress.Loopback,port));
    server.Listen(1);
}
catch(SocketException error)
{
    string hint=port==0 ? "请检查系统的本地 TCP 连接配置。" : "请省略 -Port 参数，让 Windows 分配空闲端口。";
    Console.Error.WriteLine($"本机 TCP 监听失败 127.0.0.1:{port}（Socket {error.NativeErrorCode}）。{error.Message} {hint}");
    return 3;
}
int actualPort = ((IPEndPoint)server.LocalEndPoint!).Port;
if (args.Length == 3)
    Registry.SetValue(@"HKEY_CURRENT_USER\Software\miHoYo\BeyondAssistEditor","port_h2088097884",actualPort,RegistryValueKind.DWord);
Console.WriteLine(actualPort);
using var shutdown = new CancellationTokenSource();
var lifetime = EditorLifetime.FollowAsync(shutdown);
var control=new McpControl(level,Path.GetFullPath(args[0]),actualPort,shutdown);
var controlTask=control.RunAsync();
var roomTask=new RoomService(control,Path.GetFullPath(args[0]),shutdown.Token).Run();
var backupsTask=Task.Run(()=>level.MaintainBackups(shutdown.Token));
var clients = new List<(Socket Socket, Task Session)>();
try
{
    while (!shutdown.IsCancellationRequested)
    {
        var accepting = server.AcceptAsync(shutdown.Token).AsTask();
        if (await Task.WhenAny(accepting,lifetime)==lifetime) { await lifetime; break; }
        Socket client = await accepting;
        clients.RemoveAll(c=>c.Session.IsCompleted);
        clients.Add((client,Serve(client)));
    }
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
server.Close();
// Let the editor's last buffered requests complete before closing any idle secondary clients.
var drained = Task.WhenAll(clients.Select(c=>c.Session));
if (await Task.WhenAny(drained,Task.Delay(2000))!=drained)
{
    foreach (var client in clients) client.Socket.Dispose();
}
await drained;
await lifetime;
await controlTask;
await roomTask;
await backupsTask;
return 0;

async Task Serve(Socket socket)
{
    await using var stream = new SessionTransport(socket);
    bool ready = false;
    byte[] revision = [];
    ulong callbackSeq=0;
    using var replies=new SessionReceiptStore();
    var published=new Dictionary<(ulong Family,ulong Id),byte[]>();
    var clientView=new Dictionary<(ulong Family,ulong Id),byte[]>();
    var definitionSync=new LevelEdits.DefinitionSync();
    bool awaitingInitialSync=true;
    bool callbacksActive=false;
    byte[]? requestedSync=null;
    byte[]? pendingSignals=null;
    AssetLibrary? library=null;
    var previews=new PrefabPreview();
    var peerId=Guid.NewGuid();
    var pendingEdits=new PeerGraphEdits();
    var deletedGraphs=new HashSet<(ulong Family, ulong Id)>();
    try
    {
        await foreach(var (cmd,body,receivedAt) in stream.Requests())
        {
            if (!ready && cmd == LocalValidationChannel.RequestCommand)
            {
                await LocalValidationChannel.Reply(stream,body,Path.GetFullPath(args[0]),shutdown.Token);
                return;
            }
            using var dispatch=await control.EnterAsync();
            // Only a callback-capable client answers the startup 1018. Basic
            // request/reply peers expect 1015 even for repeated identical saves.
            if(ready && cmd==1019) callbacksActive=true;
            if(cmd is not (0 or 1014 or 1016 or 1019)) requestedSync=null;
            if (!ready)
            {
                if (cmd != 1001) return;
                if (level.RecoveryError != null) return;
                var opened=level.Open();
                revision=opened.Revision;
                definitionSync.Observe(opened.Packets);
                foreach(var packet in opened.Packets.Where(p=>p.Command==1017))
                    foreach(var group in Proto.Records(packet.Body,1))
                        foreach(var doc in Proto.Records(group,3))
                            foreach(var payload in Proto.Records(doc,20))
                            {
                                var graph=Wire.One(payload,1);
                                if(Wire.Num(Wire.One(Wire.One(graph,1),1),3)!=21002)
                                    published.Add(LevelEdits.Key(graph),graph);
                            }
                await Send(stream,1002,[]);
                ready = true;
                // Snapshot.Load already checked these exact bytes before the handshake.
                foreach (var packet in opened.Packets) await stream.SendAsync(packet.Command,packet.Body);
                var context=Wire.One(opened.Packets.Single(p=>p.Command==1022).Body,1);
                library=new AssetLibrary(Wire.Text(context,3));
                await Send(stream,1020,library.Refresh());
                await Send(stream,3003,level.LogSettings());
                await Send(stream,1018,Wire.Join(Wire.UInt(1,++callbackSeq),
                    Wire.Blob(2,"wpfApplicationService"u8.ToArray()),Wire.Blob(3,"closeondisconnect"u8.ToArray()),
                    Wire.Blob(4,Wire.Join(Wire.UInt(1,3),Wire.UInt(11,1)))));
                await SendRecords(stream,level.AccountDirectory,"Beyond_Debug_Log",3006);
                control.PeerViews[peerId]=pendingEdits;
                control.Peers[peerId]=async (previous,next,packets,deleted,graphs)=>{
                    if(!revision.AsSpan().SequenceEqual(previous)) return false;
                    definitionSync.Observe(packets);
                    foreach(var key in deleted)
                    {
                        deletedGraphs.Add(key);
                        pendingEdits.Remove(key);
                        published.Remove(key);
                        clientView.Remove(key);
                    }
                    foreach(var graph in graphs)
                    {
                        if(Wire.Num(Wire.One(Wire.One(graph,1),1),3)==21002) continue;
                        var key=LevelEdits.Key(graph);
                        deletedGraphs.Remove(key);
                        if(published.TryGetValue(key,out var prior))
                            pendingEdits.Sent(key,clientView.GetValueOrDefault(key,prior),graph);
                        published[key]=graph;
                    }
                    foreach(var packet in packets) await Send(stream,packet.Command,packet.Command==1020?library.Refresh():packet.Body);
                    revision=next;
                    return true;
                };
            }
            else if(cmd==1025)
            {
                if(Wire.Num(body,5)==1)
                {
                    // Re-read on each window query so imports and restores update the thresholds.
                    LoadLimits limits;
                    try { limits = LoadLimits.Read(ContentValidation.ReadFile(args[0])); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { limits = new(null, "read-failed"); }
                    Console.Error.WriteLine($"1025 limits grade={limits.Grade} source={limits.Source}");
                    await Send(stream,1025,limits.Control());
                    await SendRecords(stream,level.AccountDirectory,"Beyond_Performance_Report",1026);
                }
            }
            else if(cmd==1028)
                revision=level.Commit(revision,root=>level.SaveScripts(root,body,1,true));
            else if(cmd==3001)
                level.SetLogSettings(body);
            else if(cmd==1024)
            {
                var signal=LevelEdits.AppliedSignals(body);
                if(signal!=null) pendingSignals=signal;
                if(Proto.Records(body,2).SelectMany(c=>Proto.Records(c,2)).Any(d=>Wire.Num(Wire.One(d,1),2)==1))
                    revision=level.Commit(revision,root=>LevelEdits.SaveMounts(root,body));
            }
            else if(cmd==1014)
            {
                // 7.3 also responds to 1015 with another full 1014. Do not
                // request another sync for a byte-identical immediate echo.
                var fingerprint=callbacksActive?System.Security.Cryptography.SHA256.HashData(body):null;
                bool echo=fingerprint!=null && requestedSync!=null && requestedSync.AsSpan().SequenceEqual(fingerprint);
                requestedSync=echo?null:fingerprint;
                var received=Proto.Records(body,1).Select(w=>Wire.One(w,2)).ToDictionary(LevelEdits.Key);
                // A full initialization (1017 flag 3) triggers an automatic rebuild in WPF.
                // Its first full echo is the client's representation, prior to user edits.
                bool initial=awaitingInitialSync && received.Count==published.Count && received.Keys.All(published.ContainsKey);
                using var delta=new MemoryStream();
                var baselines=new Dictionary<(ulong,ulong),byte[]>(clientView);
                foreach(var (key,graph) in received)
                {
                    if(deletedGraphs.Contains(key)) continue;
                    if(pendingEdits.IsApplied(key,graph)) continue;
                    if(pendingEdits.Baseline(key,receivedAt) is {} basis) baselines[key]=basis;
                    if(initial && !baselines.ContainsKey(key)) baselines[key]=LevelEdits.InitialView(published[key],graph);
                    if(baselines.TryGetValue(key,out var previous) && graph.AsSpan().SequenceEqual(previous)) continue;
                    Proto.Blob(delta,1,Wire.Blob(2,graph));
                }
                if(delta.Length>0 || pendingSignals!=null || Proto.Fields(body).Any(f=>f.Field is 3 or 4 or 6 or 8))
                {
                    bool signalsComplete=false;
                    try { revision=level.Commit(revision,root=>{
                        var result=LevelEdits.SaveGraphs(root,delta.ToArray(),baselines,pendingEdits,receivedAt);
                        result=definitionSync.Save(result,body,pendingSignals!=null);
                        result=level.SaveScripts(result,body,8,false);
                        if(pendingSignals==null) return result;
                        return LevelEdits.SaveSignals(result,pendingSignals,body,out signalsComplete);
                    }); }
                    catch(GraphConflictException conflict)
                    {
                        level.SaveObservation?.Publish(revision,false,conflict.Message);
                        control.NotifyConflict("画布保存冲突，磁盘内容未覆盖。"+conflict.Message);
                        if(!echo) await Send(stream,1015,[]);
                        continue;
                    }
                    if(signalsComplete) pendingSignals=null;
                }
                if(initial) { awaitingInitialSync=false; Console.WriteLine($"Initial graph sync: {received.Count} graphs, {delta.Length} edit bytes"); }
                foreach(var (key,graph) in received)
                    if(!deletedGraphs.Contains(key))
                    {
                        pendingEdits.Saved(key,graph,receivedAt);
                        clientView[key]=graph;
                        published.TryAdd(key,graph);
                    }
                if(!echo) await Send(stream,1015,[]);
            }
            else if(cmd==1011 && Wire.Num(body,5)==3)
            {
                try
                {
                    revision=level.Commit(revision,root=>LevelEdits.MoveGraph(root,body));
                    await Send(stream,1011,body);
                }
                catch(InvalidDataException ex) { Console.Error.WriteLine($"1011 Modify: {ex.Message}"); }
            }
            else if(cmd==1013)
            {
                if(Wire.Num(body,5) is not (3 or 6 or 7)) continue;
                try { revision=level.Commit(revision,root=>{
                    var op=Wire.Num(body,5);
                    if(op==6) root=LevelEdits.EnsureImportCategory(root,Wire.Num(body,1));
                    return op==7 ? LevelEdits.DeleteFolder(root,body) : LevelEdits.EditFolder(root,body);
                }); }
                catch(InvalidDataException ex) { Console.Error.WriteLine($"1013: {ex.Message}"); }
                var tree=level.Open().Packets.Where(p=>p.Command==1010)
                    .Single(p=>Wire.Num(Wire.One(p.Body,1),1)==Wire.Num(body,1));
                await Send(stream,1010,tree.Body);
            }
            else if(cmd==1018)
            {
                var seq=Wire.Num(body,1);
                string sequence=seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var requestHash=System.Security.Cryptography.SHA256.HashData(body);
                if(replies.Read(sequence) is {} cached && requestHash.AsSpan().SequenceEqual(cached.AsSpan(0,32)))
                {
                    await Send(stream,1019,cached[32..]);
                    continue;
                }
                string service=Wire.Text(body,2),method=Wire.Text(body,3);
                bool success=false;
                try
                {
                    if((service,method)==("beyondExportService","ImportAllDebugLog"))
                    {
                        await SendRecords(stream,level.AccountDirectory,"Beyond_Debug_Log",3006);
                        await Send(stream,1018,Wire.Join(Wire.UInt(1,++callbackSeq),
                            Wire.Blob(2,"wpfAudioService"u8.ToArray()),Wire.Blob(3,"EndLoadAllDebugLog"u8.ToArray())));
                        success=true;
                    }
                    else if(method=="delete" && service is "beyondInstructionGraphService" or "beyondClientScriptService")
                    {
                        var args=Proto.Records(body,4).ToArray();
                        bool graph=service=="beyondInstructionGraphService";
                        if(args.Length!=(graph?2:1)) throw new InvalidDataException("Invalid deletion arguments");
                        ulong family=graph?Proto.Number(args[0],16):0;
                        ulong id=Proto.Number(args[^1],12);
                        var directory=graph?LevelEdits.DirectoryFor(family):(Category:69UL,Page:7900UL);
                        revision=level.Commit(revision,root=>LevelEdits.DeleteResource(root,family,id,directory));
                        if(graph)
                        {
                            deletedGraphs.Add((family,id));
                            published.Remove((family,id)); clientView.Remove((family,id));
                        }
                        var packets=level.Open().Packets;
                        var resourceKey=graph ? (GraphFamilies.IsServer(family) ? Wire.UInt(2,5) : Wire.Join(Wire.UInt(2,1),Wire.UInt(3,3))) : Wire.UInt(2,30);
                        var remaining=packets.Where(p=>p.Command==1017).SelectMany(p=>Proto.Records(p.Body,1))
                            .SingleOrDefault(g=>Wire.One(g,1).AsSpan().SequenceEqual(resourceKey));
                        byte[] group=remaining==null ? Wire.Blob(1,resourceKey) : Wire.Edit(remaining,3,_=>null);
                        await Send(stream,1017,Wire.Join(Wire.Blob(1,group),Wire.Blob(2,[])));
                        foreach(var tree in packets.Where(p=>p.Command==1010 && Wire.Num(Wire.One(p.Body,1),1)==directory.Category))
                            await Send(stream,1010,tree.Body);
                        success=true;
                    }
                    else if(service=="beyondInstructionGraphService" && method is "create" or "modifyname")
                    {
                        var rpcArgs=Proto.Records(body,4).ToArray();
                        ulong graphId=0;
                        if(method=="create")
                            revision=level.Commit(revision,root=>LevelEdits.CreateGraph(root,rpcArgs,out graphId));
                        else
                        {
                            graphId=Wire.Num(rpcArgs[1],12);
                            revision=level.Commit(revision,root=>LevelEdits.Rename(root,rpcArgs));
                        }
                        var packets=level.Open().Packets;
                        ulong family=method=="create" ? LevelEdits.Key(Wire.One(rpcArgs[0],17)).Family : Wire.Num(rpcArgs[0],16);
                        if(method=="create") deletedGraphs.Remove((family,graphId));
                        byte[] sync=GraphUpdate(packets,graphId,family);
                        await Send(stream,1017,sync);
                        if(method=="create")
                        {
                            var tree=packets.Single(p=>p.Command==1010 && Wire.Num(Wire.One(p.Body,1),1)==LevelEdits.DirectoryFor(family).Category);
                            await Send(stream,1010,tree.Body);
                        }
                        success=true;
                    }
                    else if(service=="beyondClientScriptService" && method is "create" or "modifyname" or "modifypath")
                    {
                        var rpcArgs=Proto.Records(body,4).ToArray();
                        ulong id=0;
                        revision=level.Commit(revision,root=>LevelEdits.EditScript(root,method,rpcArgs,out id));
                        var packets=level.Open().Packets;
                        await Send(stream,1017,DocumentUpdate(packets,30,0,id));
                        if(method=="create")
                            await Send(stream,1010,packets.Single(p=>p.Command==1010 && Wire.Num(Wire.One(p.Body,1),1)==69).Body);
                        success=true;
                    }
                    else if((service,method)==("beyondEditObjService","RequestPrefabInstance"))
                    {
                        ulong id=Proto.Number(Proto.Records(body,4).Single(),12);
                        var snapshot=level.Open().Packets.Single(p=>p.Command==1017).Body;
                        var result=previews.Request(snapshot,id);
                        var doc=Wire.One(Wire.One(result.Update,1),3);
                        if(result.Created && Wire.Num(Wire.One(Wire.One(doc,12),3),8)==1402)
                            foreach(var (category,folder) in new[]{(2UL,3UL),(3UL,2UL)})
                                await Send(stream,1011,Wire.Join(Wire.UInt(1,category),Wire.UInt(2,folder),
                                    Wire.UInt(3,400),Wire.UInt(4,result.Id),Wire.UInt(5,3)));
                        await Send(stream,1017,result.Update);
                        success=true;
                    }
                    else if((service,method)==("beyondExportService","DoExportClientScript"))
                    {
                        var rpcArgs=Proto.Records(body,4).ToArray();
                        if(rpcArgs.Length!=2) throw new InvalidDataException("Invalid export arguments");
                        var id=Proto.Number(rpcArgs[0],12);
                        var opened=level.Open();
                        var payload=DocumentUpdate(opened.Packets,30,0,id);
                        var doc=Wire.One(Wire.One(payload,1),3);
                        var context=Wire.One(opened.Packets.Single(p=>p.Command==1022).Body,1);
                        AssetLibrary.Export(Wire.Text(rpcArgs[1],15),Wire.One(Wire.One(doc,30),1),Wire.Num(context,4),Wire.Num(context,2));
                        await Send(stream,1020,library!.Refresh());
                        success=true;
                    }
                    else if((service,method)==("beyondExportService","DoImport"))
                    {
                        var package=library!.SelectPackage(Proto.Records(body,4).ToArray());
                        var imported=level.ImportPackage(revision,package);
                        revision=imported.Revision;
                        foreach(var update in EditorUpdates.Import(level.Open().Packets,imported))
                            await Send(stream,update.Command,update.Body);
                        success=true;
                    }
                }
                catch(Exception ex) when(ex is InvalidDataException or IOException or InvalidOperationException or IndexOutOfRangeException or UnauthorizedAccessException or ArgumentException)
                {
                    Console.Error.WriteLine($"{service}.{method}: {ex.Message}");
                }
                byte[] ack=success ? Wire.Join(Wire.UInt(1,seq),Wire.UInt(2,1)) : Wire.UInt(1,seq);
                replies.Put(sequence,Wire.Join(requestHash,ack));
                await Send(stream,1019,ack);
            }
        }
    }
    catch (Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or OverflowException)
    { Console.Error.WriteLine(ex.Message); }
    catch (SocketException) { /* Peer disconnected. */ }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    catch (ObjectDisposedException) when (shutdown.IsCancellationRequested) { }
    finally { control.Peers.TryRemove(peerId,out _); control.PeerViews.TryRemove(peerId,out _); }
}

static async Task SendRecords(SessionTransport stream,string? account,string subdirectory,ushort command)
{
    if(account==null) return;
    string directory=Path.Combine(account,subdirectory);
    if(!Directory.Exists(directory)) return;
    foreach(string path in Directory.EnumerateFiles(directory,"*.gia").Order(StringComparer.Ordinal))
    {
        byte[] record;
        try
        {
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            byte[] header=new byte[8];
            input.ReadExactly(header);
            int n=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            if(n<=0 || n>67108854 || n>input.Length-8) throw new InvalidDataException("Invalid log length");
            record=new byte[n];
            input.ReadExactly(record);
            EditorWire.Check(command,record);
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { Console.Error.WriteLine($"跳过 {command} {Path.GetFileName(path)}: {ex.Message}"); continue; }
        await Send(stream,command,record);
    }
}

static Task Send(SessionTransport stream,ushort command,byte[] body,int? control=null)
{
    // Incremental resource updates (including prefab previews) can be composed
    // after Snapshot.Load. Validate the actual frame before dispatch too.
    if (command is 1017 or 1010) EditorWire.Check(command,body);
    return stream.SendAsync(command,body,control);
}
