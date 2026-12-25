using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class McpControl(LevelEdits level,string levelPath,int port,CancellationTokenSource lifetime)
{
    internal delegate Task<bool> Sync(byte[] previous,byte[] next,List<(ushort Command,byte[] Body)> packets,
        List<(ulong Family,ulong Id)> deleted,List<byte[]> graphs);
    internal ConcurrentDictionary<Guid,Sync> Peers {get;}=new();
    private readonly string instance=Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly Dictionary<string,(string Hash,JsonObject Result)> receipts=new(StringComparer.Ordinal);
    private sealed class Lease(SemaphoreSlim semaphore):IDisposable { public void Dispose()=>semaphore.Release(); }
    internal async Task<IDisposable> EnterAsync() { await gate.WaitAsync(); return new Lease(gate); }
    private static string Hex(byte[] bytes)=>Convert.ToHexString(bytes).ToLowerInvariant();
    internal static string Text(JsonNode node,string name)=>node[name]?.GetValue<string>()??throw new InvalidDataException("Missing "+name);
    private static JsonObject Ok(object data,string session,string revision)=>new(){
        ["status"]="ok",["session"]=session,["revision"]=revision,["data"]=data as JsonObject??JsonSerializer.SerializeToNode(data)};
    private static JsonObject Error(string code,string message)=>new(){["status"]="error",["error"]=new JsonObject{["code"]=code,["message"]=message}};
    private string CurrentRevision()
    {
        using var input=new FileStream(levelPath,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        return Hex(SHA256.HashData(input));
    }

    internal async Task RunAsync()
    {
        var token=lifetime.Token;
        while(!token.IsCancellationRequested)
        {
            await using var pipe=new NamedPipeServerStream("BeyondOfflineMcp-"+instance,PipeDirection.InOut,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(token);
                byte[] length=new byte[4];
                await pipe.ReadExactlyAsync(length,token);
                int count=BinaryPrimitives.ReadInt32LittleEndian(length);
                if(count<=0 || count>67108864) continue;
                byte[] bytes=new byte[count];
                await pipe.ReadExactlyAsync(bytes,token);
                JsonObject result;
                bool close=false;
                try
                {
                    var request=JsonNode.Parse(bytes)?.AsObject()??throw new InvalidDataException("Expected object");
                    // A WPF automation provider can dispatch TCP work on its UI thread.
                    // Leave the business gate available while asking that provider for state.
                    string action = Text(request,"action");
                    using var dispatch=IsEditorAction(action) || action=="close" ? null : await EnterAsync();
                    result=await Execute(request,Hex(SHA256.HashData(bytes)));
                    close=Text(request,"action")=="close" && result["status"]!.ToString()=="ok" && Peers.IsEmpty;
                }
                catch(EditorUi.ForegroundDeniedException ex) { result=Error("FOREGROUND_DENIED",ex.Message); }
                catch(GraphConflictException ex)
                {
                    NotifyConflict(ex.Message);
                    result=Error("EDIT_CONFLICT",ex.Message);
                    result["revision"]=CurrentRevision();
                }
                catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or FormatException or
                    JsonException or ArgumentException or OverflowException or UnauthorizedAccessException or KeyNotFoundException or
                    System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or
                    System.Windows.Automation.ElementNotEnabledException)
                {
                    var conflict=ex is IOException && ex.Message.Contains("另一会话");
                    if(conflict) NotifyConflict(ex.Message);
                    result=Error(conflict?"REVISION_CONFLICT":"OPERATION_FAILED",ex.Message);
                }
                byte[] output=JsonSerializer.SerializeToUtf8Bytes(result);
                BinaryPrimitives.WriteInt32LittleEndian(length,output.Length);
                await pipe.WriteAsync(length,token);
                await pipe.WriteAsync(output,token);
                await pipe.FlushAsync(token);
                if(close) lifetime.Cancel();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested) {break;}
            catch(IOException) { /* A disconnected caller can retry its request ID. */ }
        }
    }

    private static bool IsEditorAction(string action) => action.StartsWith("ui.",StringComparison.Ordinal) ||
        action.StartsWith("validation.",StringComparison.Ordinal) && action != "validation.run" ||
        action is "graph.current" or "graph.capture" or "graph.introspect" or
            "graph.layout" or "graph.comment.list" or "graph.comment.create" or "graph.comment.update" or
            "graph.comment.delete" or "graph.undo" or "graph.redo" or "graph.save" or "graph.export";

    private static bool ChangesCanvas(string action) => action is "graph.layout" or "graph.comment.create" or
        "graph.comment.update" or "graph.comment.delete" or "graph.undo" or "graph.redo" or "graph.save";

    private async Task<JsonObject> Execute(JsonObject req,string fingerprint)
    {
        string action=Text(req,"action");
        if(action=="info")
        {
            var gil = req["withLoadLimits"]?.GetValue<bool>() == true ? ContentValidation.ReadFile(levelPath) : null;
            var info = Ok(new{instance,levelPath,accountDirectory=level.AccountDirectory,port,pid=Environment.ProcessId,
                connections=Peers.Count,wpfRegistered=EditorLifetime.ConnectedEditor!=null,canvasProtocol=3,
                pinProtocol=2,graphInventory=true,collaborationProtocol=1,lastConflict,backend="r3.25"},
                instance,gil == null ? CurrentRevision() : ContentValidation.Digest(gil));
            if (level.RecoveryError != null) info["data"]!["recoveryError"] = level.RecoveryError;
            if (gil != null)
                info["data"]!["loadLimits"] = JsonSerializer.SerializeToNode(LoadLimits.Read(gil).Describe());
            return info;
        }
        string rev=CurrentRevision();
        if(action=="close")
        {
            if(!Peers.IsEmpty)
            {
                var editor = EditorLifetime.ConnectedEditor;
                if (editor == null) return Error("EDITOR_BUSY","当前连接尚未登记编辑器");
                try { await CanvasRequest(editor.Id,"editor.close",req); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    if (!EditorLifetime.RequestClose()) return Error("EDITOR_BUSY",ex.Message);
                }
            }
            return Ok(new{closing=true},instance,rev);
        }
        string? requestId=req["requestId"]?.GetValue<string>();
        bool mutation=action is "transaction" or "import" or "export" or "setLogSettings" or "setWatches" or
            "backup.create" or "backup.restore" || IsEditorAction(action) &&
            action is not ("ui.window" or "ui.selection" or "ui.canvas.get" or "graph.comment.list" or "validation.get"
                or "graph.current" or "graph.introspect") && (action != "graph.capture" || req["destination"] != null);
        if(mutation)
        {
            if(string.IsNullOrEmpty(requestId)) return Error("INVALID_ARGUMENT","Missing requestId");
            if(receipts.TryGetValue(requestId,out var previous))
                return previous.Hash==fingerprint?previous.Result:Error("REQUEST_ID_REUSED","Request ID has different arguments");
        }
        var expected=req["expectedRevision"]?.ToString();
        bool stale=expected!=null && !string.Equals(expected,rev,StringComparison.OrdinalIgnoreCase);
        if(stale && action!="transaction")
        {
            if (mutation) NotifyConflict("关卡已更新，未执行 "+action+"。请重新读取对应资源。");
            return Error("REVISION_CONFLICT","当前修订为 "+rev);
        }
        if(mutation && req["expectedRevision"]==null) return Error("INVALID_ARGUMENT","Missing expectedRevision");
        if (action is "backup.list" or "backup.get")
            return Ok(level.BackupCatalog(action=="backup.get" ? Text(req,"id") : null), instance, rev);
        if (action == "backup.create")
        {
            var receipt = Ok(level.Backup(rev, req["label"]?.GetValue<string>() ?? "手动备份"), instance, rev);
            receipts.Add(requestId!, (fingerprint,receipt));
            return receipt;
        }
        // A broken current snapshot must not prevent checking or restoring a sound backup.
        if (level.RecoveryError is string reason)
        {
            if (action != "backup.restore") return Error("RECOVERY_REQUIRED", reason);
            bool preview = req["preview"]?.GetValue<bool>() ?? false;
            var restored = level.Restore(rev,Text(req,"id"),preview);
            if (!preview) level.RecoveryError = null;
            restored["uiSync"]="no_peer";
            var receipt = Ok(restored,instance,preview ? rev : Text(restored,"candidateRevision"));
            receipts.Add(requestId!, (fingerprint,receipt));
            return receipt;
        }
        if (action == "graph.inventory")
        {
            // Include unregistered graph families: the published 1017 view alone
            // cannot distinguish an absent row from an unpublished document.
            var file = ContentValidation.ReadFile(levelPath);
            if (ContentValidation.Digest(file) != rev) return Error("REVISION_CONFLICT","读取图索引时关卡已变化");
            var rows = new JsonArray();
            foreach (var section in Proto.Records(Snapshot.ReadRoot(file),10))
            foreach (var record in Proto.Records(section,1))
            {
                var graph = Wire.One(record,1);
                var key = Wire.One(graph,1);
                rows.Add(new JsonObject {
                    ["slot"]=1, ["family"]=Wire.Num(key,2).ToString(), ["kind"]=Wire.Num(key,3).ToString(),
                    ["id"]=Wire.Num(key,5).ToString(), ["name"]=Encoding.UTF8.GetString(Proto.Records(graph,2).FirstOrDefault() ?? [])
                });
            }
            if (CurrentRevision() != rev) return Error("REVISION_CONFLICT","读取图索引时关卡已变化");
            return Ok(new JsonObject {["items"]=rows},instance,rev);
        }
        if (action == "pin.list")
        {
            var file = ContentValidation.ReadFile(levelPath);
            if (ContentValidation.Digest(file) != rev) return Error("REVISION_CONFLICT","读取引脚时关卡已变化");
            var pinRoot = Snapshot.ReadRoot(file);
            var source = "saved";
            var mode = req["view"]?.ToString() ?? "auto";
            if (mode!="saved" && EditorLifetime.ConnectedEditor is {} worker && !Peers.IsEmpty)
            {
                try
                {
                    var capture=await CanvasRequest(worker.Id,"graph.capture",req);
                    var body=Convert.FromBase64String(Text(capture,"nativeGraphBase64"));
                    var identity=LevelEdits.Key(Wire.Blob(1,body));
                    if (identity!=(ulong.Parse(Text(req,"family")),ulong.Parse(Text(req,"id"))))
                        throw new InvalidDataException("画布图号发生变化，请重新读取");
                    pinRoot=Wire.Edit(pinRoot,10,s=>Wire.Edit(s,1,r=>LevelEdits.Key(r)==identity?Wire.Edit(r,1,_=>body):r));
                    source="live";
                }
                catch(InvalidOperationException) when(mode=="auto") { /* Not open in WPF. */ }
            }
            else if(mode=="live")return Error("NO_WPF","需要已打开的画布");
            var pins = LevelEdits.ListPins(pinRoot, req);
            pins["source"]=source;
            if (CurrentRevision() != rev) return Error("REVISION_CONFLICT","读取引脚时关卡已变化");
            return Ok(pins,instance,rev);
        }
        if (action == "validation.run")
        {
            byte[] file = ContentValidation.ReadFile(levelPath);
            if (ContentValidation.Digest(file) != rev) return Error("REVISION_CONFLICT","读取时关卡已变化");
            var report = ContentValidation.Scan(levelPath,file,rev,Environment.ProcessId);
            if (CurrentRevision() != rev) return Error("REVISION_CONFLICT","校验期间关卡已变化");
            return Ok(JsonSerializer.SerializeToNode(report,ContentValidation.Json)!.AsObject(),instance,rev);
        }
        if(IsEditorAction(action))
        {
            var editor=EditorLifetime.ConnectedEditor;
            if(editor==null || Peers.IsEmpty) return Error("NO_WPF","当前实例没有已连接的 WPF 窗口");
            var saved = ChangesCanvas(action) ? level.Backup(rev, action) : null;
            var state=action is "ui.window" or "ui.focus" or "ui.selection" or "ui.select" or "ui.expand" or "ui.collapse"
                ? await EditorUi.Execute(editor,action,req["element"]?.GetValue<string>())
                : await CanvasRequest(editor.Id,action,req);
            var reply=Ok(state,instance,CurrentRevision());
            if (saved != null) reply["data"]!["backup"]=saved;
            if(mutation) receipts.Add(requestId!, (fingerprint,reply));
            return reply;
        }
        var before=level.Open();
        if(Hex(before.Revision)!=rev) return Error("REVISION_CONFLICT","读取时发生关卡变更");
        if(action=="snapshot")
            return Ok(new{packets=before.Packets.Select(p=>new{command=p.Command,body=Convert.ToBase64String(p.Body)})},instance,rev);
        if(action=="logSettings")
        {
            var settings=level.LogSettings();
            return Ok(new{requestBase64=Convert.ToBase64String(settings),settingsRevision=Hex(SHA256.HashData(settings))},instance,rev);
        }
        var context=Wire.One(before.Packets.Single(p=>p.Command==1022).Body,1);
        string directory=Wire.Text(context,3);
        var data=new JsonObject();
        var live = new LiveEdit();
        byte[] next;
        PackageChanges? import=null;
        if (action == "backup.restore")
        {
            bool preview = req["preview"]?.GetValue<bool>() ?? false;
            var id=Text(req,"id");
            string? confirmed=null;
            if(!preview && !Peers.IsEmpty && EditorLifetime.ConnectedEditor!=null)
            {
                byte[] candidate=[];
                var check=level.Restore(rev,id,true,bytes=>candidate=Snapshot.ReadRoot(bytes));
                confirmed=Text(check,"candidateRevision");
                var original=ContentValidation.ReadFile(levelPath);
                if(ContentValidation.Digest(original)!=rev) return Error("REVISION_CONFLICT","检查备份时关卡已变化");
                await MergeLive(live,Snapshot.ReadRoot(original),candidate,data);
                if(data["mergedCanvasGraphs"]!=null)
                    throw new GraphConflictException("画布有未保存的修改，恢复备份可能覆盖它们。本次未还原，请先保存或导出。");
                await RecheckLive(live);
            }
            data = level.Restore(rev,id,preview,confirmed:confirmed);
            if (preview)
            {
                var receipt = Ok(data, instance, rev);
                receipts.Add(requestId!, (fingerprint,receipt));
                return receipt;
            }
            next = Convert.FromHexString(Text(data,"candidateRevision"));
        }
        else if(action is "catalog" or "import")
        {
            var files=Directory.Exists(directory)?Directory.EnumerateFiles(directory,"*.gia").Order(StringComparer.OrdinalIgnoreCase)
                .Select(f=>new{name=Path.GetFileName(f),sha256=HashFile(f),size=new FileInfo(f).Length}).ToArray():[];
            string catalog=Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(files)));
            if(action=="catalog") return Ok(new{catalogRevision=catalog,files},instance,rev);
            if(Text(req,"catalogRevision")!=catalog) return Error("CATALOG_CHANGED","资产目录已变化");
            string hash=Text(req,"sha256");
            string path;
            if(req["uploaded"]?.GetValue<bool>()==true)
            {
                if(hash.Length!=64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid blob hash");
                string dataDirectory=Environment.GetEnvironmentVariable("BEYOND_MCP_DATA") ??
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BeyondEditorMCP","data");
                path=Path.Combine(dataDirectory,"blobs",hash.ToLowerInvariant());
            }
            else path=Path.Combine(directory,files.First(f=>f.sha256==hash).name);
            var package=AssetLibrary.ReadPackage(path,Convert.FromHexString(hash));
            var map=new Dictionary<ImportedAssetKey,ulong>();
            data["backup"]=level.Backup(rev,"MCP 资产导入前");
            var imported=level.ImportPackage(before.Revision,package,map);
            import=imported;
            next=imported.Revision;
            data["documents"]=package.Length;
            var priorDefinitions=before.Packets.Where(p=>p.Command==1017).SelectMany(p=>Proto.Records(p.Body,1))
                .Where(group=>Wire.Num(Wire.One(group,1),2)==23).SelectMany(group=>Proto.Records(group,3))
                .Select(doc=>Proto.Number(Wire.One(doc,1),4)).ToHashSet();
            data["resourceMap"]=JsonSerializer.SerializeToNode(map.Select(p=>new {
                kind=p.Key.Kind.ToString(),subtype=p.Key.Subtype.ToString(),source=p.Key.Id.ToString(),target=p.Value.ToString(),
                reusedDefinition=p.Key.Kind==23 && priorDefinitions.Contains(p.Value) }));
            data["addedGraphs"]=imported.Added.Count(g=>g.Family!=0);
            data["addedWidgets"]=imported.Widgets.Count;
            data["sha256"]=hash;
        }
        else if(action=="export")
        {
            ulong id=ulong.Parse(Text(req,"id"));
            var doc=Documents(before.Packets).Single(x=>x.Key==(30UL,0UL,id)).Value;
            string path=Text(req,"path");
            AssetLibrary.Export(path,Wire.One(Wire.One(doc,30),1),Wire.Num(context,4),Wire.Num(context,2));
            data["path"]=path;data["sha256"]=HashFile(path);
            next=before.Revision;
        }
        else if(action is "setLogSettings" or "setWatches")
        {
            if(Hex(SHA256.HashData(level.LogSettings()))!=Text(req,"settingsRevision"))
                return Error("REVISION_CONFLICT","日志设置已变化");
            var settings=action=="setWatches"?WatchSettings(before.Packets,level.LogSettings(),req):
                Convert.FromBase64String(Text(req,"requestBase64"));
            data["backup"]=level.Backup(rev,"MCP 日志设置前");
            level.SetLogSettings(settings);
            data["settingsRevision"]=Hex(SHA256.HashData(level.LogSettings()));
            next=before.Revision;
        }
        else if(action=="prefabPreview")
        {
            var preview=new PrefabPreview().Request(before.Packets.Single(p=>p.Command==1017).Body,ulong.Parse(Text(req,"id")));
            return Ok(new{updateBase64=Convert.ToBase64String(preview.Update)},instance,rev);
        }
        else if(action=="transaction")
        {
            var changes=req["changes"]?.AsArray()??throw new InvalidDataException("Missing changes");
            bool preview=req["preview"]?.GetValue<bool>()??false;
            var results=new JsonArray();
            var original=ContentValidation.ReadFile(levelPath);
            if(ContentValidation.Digest(original)!=rev) return Error("REVISION_CONFLICT","准备编辑时关卡已变化");
            byte[] root=Snapshot.ReadRoot(original);
            byte[] proposed=stale
                ? level.History.Rebase(expected!,before.Revision,root,changes,results,level)
                : level.ApplyMcpChanges(root,changes,results);
            if(stale) data["rebasedFrom"]=expected;
            proposed=await MergeLive(live,root,proposed,data);
            if (!preview) data["backup"]=level.Backup(rev,"MCP 事务前");
            if (!preview) await RecheckLive(live);
            next=level.Commit(before.Revision,_=>proposed,preview);
            data["results"]=results;
            if(preview)
            {
                data["candidateRevision"]=Hex(next);data["committed"]=false;
                var candidate=Ok(data,instance,rev);
                receipts.Add(requestId!, (fingerprint,candidate));
                return candidate;
            }
        }
        else return Error("UNSUPPORTED_OPERATION",action);
        data["committed"]=true;
        data["uiSync"]=Peers.IsEmpty?"no_peer":"pending";
        var result=Ok(data,instance,Hex(next));
        receipts.Add(requestId!, (fingerprint,result));
        try
        {
            if(!Peers.IsEmpty)
            {
                var after=level.Open();
                if(!after.Revision.AsSpan().SequenceEqual(next)) throw new IOException("关卡已再次变化");
                List<(ushort Command,byte[] Body)> packets;
                List<(ulong,ulong)> deleted;
                List<byte[]> graphs;
                if(import==null) (packets,deleted,graphs)=Delta(before.Packets,after.Packets);
                else
                {
                    packets=EditorUpdates.Import(after.Packets,import).ToList();
                    deleted=[];
                    graphs=packets.Where(p=>p.Command==1017).SelectMany(p=>Proto.Records(p.Body,1))
                        .SelectMany(g=>Proto.Records(g,3)).SelectMany(d=>Proto.Records(d,20)).Select(w=>Wire.One(w,1)).ToList();
                }
                if(action=="export") packets.Add((1020,new AssetLibrary(directory).Refresh()));
                if(action=="backup.restore") packets.Add((3003,level.LogSettings()));
                if(action is "setLogSettings" or "setWatches") packets.Add((3003,level.LogSettings()));
                bool delivered=true;
                foreach(var peer in Peers.Values)
                    try {delivered &= await peer(before.Revision,next,packets,deleted,graphs);}
                    catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException or System.Net.Sockets.SocketException) {delivered=false;}
                result["data"]!["uiSync"]=delivered?"sent":"reload_required";
                if (live.Updates.Count!=0) await RefreshLive(live,result["data"]!.AsObject(),delivered);
            }
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException
            or GraphConflictException or FormatException or OverflowException or JsonException)
        {
            result["data"]!["uiSync"]="reload_required";
            result["data"]!["syncError"]=ex.Message;
            NotifyConflict("存档已提交，画布同步未确认。请保留未保存编辑并核对最新内容。"+ex.Message);
        }
        return result;
    }
    private static byte[] WatchSettings(List<(ushort Command,byte[] Body)> packets,byte[] previous,JsonObject request)
    {
        var sides=new Dictionary<(ulong,ulong),int>();
        foreach(var g in Proto.Records(packets.Single(p=>p.Command==1017).Body,1))
        {
            var type=Wire.One(g,1);
            var side=(Wire.Num(type,2),Wire.Num(type,3)) switch {(5UL,0UL)=>3,(1UL,3UL)=>4,_=>0};
            if(side==0) continue;
            foreach(var doc in Proto.Records(g,3))
            foreach(var wrap in Proto.Records(doc,20)) sides[LevelEdits.Key(Wire.One(wrap,1))]=side;
        }
        var collisions=sides.GroupBy(entry=>(entry.Value,entry.Key.Item2)).Where(group=>group.Count()>1)
            .Select(group=>group.Key).ToHashSet();
        var selected=new Dictionary<int,List<ulong>> {{3,[]},{4,[]}};
        using var value=new MemoryStream();
        var prior=Wire.One(previous,1);
        foreach(var field in Wire.Raw(prior).Where(f=>f.Field is not (2 or 3 or 4 or 5)))
            value.Write(field.Bytes);
        if(request["enabled"]?.GetValue<bool>()??true) Proto.UInt(value,2,1);
        foreach(var graph in request["graphs"]!.AsArray())
        {
            ulong id=uint.Parse(Text(graph!,"id"));
            if(!sides.TryGetValue((uint.Parse(Text(graph!,"family")),id),out int side)) throw new InvalidDataException("未知监听图");
            var ids=selected[side];
            if(collisions.Contains((side,id)) || ids.Contains(id)) throw new InvalidDataException("同一侧的监听图编号重复");
            if(ids.Count>=(side==3?10:99)) throw new InvalidDataException("超过 WPF 监听图数量上限");
            ids.Add(id);
        }
        foreach(int side in new[]{3,4})
            foreach(ulong id in selected[side]) Proto.Blob(value,side,Wire.Join(Wire.UInt(1,1),Wire.UInt(2,id)));
        if(request["includeClientScripts"]?.GetValue<bool>()??(Wire.Num(prior,5)!=0)) Proto.UInt(value,5,1);
        return Wire.Blob(1,value.ToArray());
    }
    private static async Task<JsonObject> CanvasRequest(int pid,string action,JsonObject request)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(action.StartsWith("sync.",StringComparison.Ordinal)?12:90));
        using var pipe=new NamedPipeClientStream(".",$"OfflineCanvas-{pid}",PipeDirection.InOut,PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(3000,timeout.Token);
            string command=action switch { "ui.canvas.get"=>"get", "ui.canvas.select"=>"set", _=>action };
            byte[] body=JsonSerializer.SerializeToUtf8Bytes(new {Action=command,
                Canvas=request["canvas"],Nodes=request["nodeIds"],Arguments=request});
            byte[] header=new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header,body.Length);
            await pipe.WriteAsync(header,timeout.Token);
            await pipe.WriteAsync(body,timeout.Token);
            await pipe.ReadExactlyAsync(header,timeout.Token);
            int length=BinaryPrimitives.ReadInt32LittleEndian(header);
            if(length<=0 || length>67108864) throw new InvalidDataException("画布回执大小异常");
            byte[] response=new byte[length];
            await pipe.ReadExactlyAsync(response,timeout.Token);
            var reply=JsonNode.Parse(response)!.AsObject();
            if(reply["error"]!=null)
            {
                var message=reply["error"]!.ToString();
                if(message.StartsWith("EDIT_CONFLICT ",StringComparison.Ordinal))
                    throw new GraphConflictException(message["EDIT_CONFLICT ".Length..]);
                throw new InvalidOperationException(message);
            }
            return reply;
        }
        catch(Exception ex) when(ex is TimeoutException or OperationCanceledException)
        { throw new IOException("未收到已注册编辑器的画布回执",ex); }
    }
    private static string HashFile(string path)
    {
        using var file=File.OpenRead(path);
        return Hex(SHA256.HashData(file));
    }

    private static Dictionary<(ulong Kind,ulong Sub,ulong Id),byte[]> Documents(List<(ushort Command,byte[] Body)> packets)
    {
        var docs=new Dictionary<(ulong,ulong,ulong),byte[]>();
        foreach(var p in packets.Where(p=>p.Command==1017))
        foreach(var g in Proto.Records(p.Body,1))
        foreach(var d in Proto.Records(g,3))
        {
            var k=Wire.One(d,1);
            docs.Add((Wire.Num(k,2),Wire.Num(k,3),Proto.Number(k,4)),d);
        }
        return docs;
    }
    private static (List<(ushort Command,byte[] Body)>,List<(ulong,ulong)>,List<byte[]>) Delta(
        List<(ushort Command,byte[] Body)> previous,List<(ushort Command,byte[] Body)> current)
    {
        var old=Documents(previous);var now=Documents(current);
        var packets=new List<(ushort,byte[])>();var deleted=new List<(ulong,ulong)>();var graphs=new List<byte[]>();
        var grouped=new Dictionary<(ulong,ulong),List<byte[]>>();
        foreach(var (key,doc) in now)
        {
            if(old.TryGetValue(key,out var known) && known.AsSpan().SequenceEqual(doc)) continue;
            if(!grouped.TryGetValue((key.Kind,key.Sub),out var group)) grouped[(key.Kind,key.Sub)]=group=[];
            group.Add(doc);
            foreach(var graph in Proto.Records(doc,20)) graphs.Add(Wire.One(graph,1));
        }
        foreach(var (key,doc) in old.Where(p=>!now.ContainsKey(p.Key)))
        {
            grouped.TryAdd((key.Kind,key.Sub),[]);
            foreach(var graph in Proto.Records(doc,20)) deleted.Add(LevelEdits.Key(Wire.One(graph,1)));
        }
        var groupsByFlag=new Dictionary<int,MemoryStream>();
        foreach(var ((kind,sub),changed) in grouped)
        {
            var type=Wire.Join(kind==0?[]:Wire.UInt(2,kind),sub==0?[]:Wire.UInt(3,sub));
            using var group=new MemoryStream(); Proto.Blob(group,1,type);
            foreach(var (key,doc) in now.Where(p=>p.Key.Kind==kind && p.Key.Sub==sub)) Proto.Blob(group,2,Wire.One(doc,1));
            foreach(var doc in changed) Proto.Blob(group,3,doc);
            int flag=(kind,sub) switch {(1,1) or (1,2)=>1,(1,8)=>2,_=>0};
            if(!groupsByFlag.TryGetValue(flag,out var update)) groupsByFlag[flag]=update=new MemoryStream();
            Proto.Blob(update,1,group.ToArray());
        }
        foreach(var (flag,update) in groupsByFlag)
        {
            Proto.Blob(update,2,flag==0?[]:Wire.UInt(flag,1));
            packets.Add((1017,update.ToArray()));update.Dispose();
        }
        var trees=previous.Where(p=>p.Command==1010).ToDictionary(p=>Wire.Num(Wire.One(p.Body,1),1),p=>p.Body);
        foreach(var p in current.Where(p=>p.Command==1010))
            if(!trees.Remove(Wire.Num(Wire.One(p.Body,1),1),out var t)||!p.Body.AsSpan().SequenceEqual(t)) packets.Add(p);
        // A restored backup can predate the very first graph in a category.
        // Clear the old WPF tree without creating that category in the restored file.
        foreach(var category in trees.Keys.Where(GraphFamilies.IsGraphCategory))
        {
            var empty = LevelEdits.EnsureImportCategory([],category);
            var tree = Wire.One(Wire.One(empty,6),1);
            packets.Add((1010,Wire.Join(Wire.Blob(1,tree),Wire.UInt(2,5))));
        }
        return (packets,deleted,graphs);
    }
}
