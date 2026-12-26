using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

// Both launcher modes share the editor extension. Only offline mode owns the save host.
public static class StartupHook
{
    private static int initialized;
    internal static int HistoryLimit => int.TryParse(Environment.GetEnvironmentVariable("BEYOND_HISTORY_LIMIT"),out var steps)
        ? Math.Clamp(steps,20,4096) : 256;
    public static void Initialize()
    {
        if (Interlocked.Exchange(ref initialized,1)!=0) return;
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "BeyondEditor.exe", StringComparison.OrdinalIgnoreCase)
            || !Environment.GetCommandLineArgs().Contains("-sourcepid")) return;
        // Node creation/deserialization and pan constraints both read this setting.
        // Initialize it before the editor can load a graph and echo clipped positions.
        if(OnlineSession.Enabled || !string.IsNullOrEmpty(OnlineSession.OfflineFile)){
            var settings=Assembly.Load("BeyondEditor").GetType(EditorProfile.Get("coordinateSettings"),true)!;
            var name=EditorProfile.Get("coordinateExtent");
            var extent=settings.GetField(name,BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic);
            if(extent?.FieldType!=typeof(double) || extent.IsInitOnly)
                throw new MissingFieldException(settings.FullName,name);
            extent.SetValue(null,(double)float.MaxValue);
            // CN 7.3 evicts the first native step on overflow. Keep long histories
            // usable without retaining every graph snapshot for the life of this tab.
            var historyType=Assembly.Load("BeyondEditor").GetType(EditorProfile.Get("historyType"),true)!;
            var limit=historyType.GetField(EditorProfile.Get("historyLimit"),
                BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic);
            if(limit?.FieldType==typeof(int) && !limit.IsInitOnly) limit.SetValue(null,HistoryLimit);
        }
        _ = Task.Run(CanvasSelection.Serve);
        _ = Task.Run(EditorEvents.Start);
        HistoryPager.Install();
    }
}

internal static class CanvasSelection
{
    private static string CanvasType => EditorProfile.Get("canvas");
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class Identity { internal readonly string Id = Guid.NewGuid().ToString("N"); }
    private static readonly ConditionalWeakTable<object,Identity> Tokens = new();
    private sealed record Request(string Action, string? Canvas, string[]? Nodes, JsonElement Arguments = default, string? Session = null);

    internal static async Task Serve()
    {
        while (true)
        {
            using var pipe = new NamedPipeServerStream((OnlineSession.Enabled ? "MiliastraOnline-" : "OfflineCanvas-")+Environment.ProcessId, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                byte[] header = new byte[4];
                await pipe.ReadExactlyAsync(header, timeout.Token);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size is <=0 or >67108864) continue;
                byte[] bytes = new byte[size];
                await pipe.ReadExactlyAsync(bytes, timeout.Token);
                object reply;
                Window? closeTarget = null;
                try
                {
                    var request = JsonSerializer.Deserialize<Request>(bytes) ?? throw new InvalidDataException("缺少请求");
                    var app = Application.Current ?? throw new InvalidOperationException("WPF 尚未启动");
                    if (OnlineSession.Enabled)
                    {
                        reply = await app.Dispatcher.InvokeAsync(async () =>
                        {
                            var current = OnlineSession.Read();
                            if (request.Action != "session.info" && (current == null || request.Session != current.Token))
                                throw new InvalidOperationException("游戏关卡已切换或正在重新连接，请重新读取在线会话。");
                            if (request.Action is "session.info" or "session.check")
                                return (object)new { online=true, pid=Environment.ProcessId, session=current?.Token,
                                    levelId=current?.Level.ToString(), uid=current?.Uid.ToString(),
                                    savedLevelAvailable=current?.FileName!=null, savedLevelPath=current?.FileName,
                                    version=EditorProfile.Get("testedVersion") };
                            if (request.Action == "canvas.project")
                                return await OnlineCanvasEdits.Apply(request.Arguments,timeout.Token);
                            if (OnlineScripts.Handles(request.Action))
                                return await OnlineScripts.Invoke(request.Action,request.Arguments,timeout.Token);
                            if (request.Action=="asset.import.open")
                                return await OnlineImport.Invoke(request.Arguments,timeout.Token);
                            if (OnlineDirectory.Handles(request.Action) || OnlineDefinitions.Handles(request.Action))
                            {
                                OnlineCanvasEdits.RequireEditable();
                                return OnlineDirectory.Handles(request.Action)
                                    ? await OnlineDirectory.Invoke(request.Action,request.Arguments,timeout.Token)
                                    : await OnlineDefinitions.Invoke(request.Action,request.Arguments,timeout.Token);
                            }
                            if (request.Action is "graph.list" or "graph.read" or "folder.list" or "graph.comment.read"
                                or "ui.window" or "ui.selection" or "ui.windows")
                                return await OnlineQueries.Query(request.Action, request.Arguments, timeout.Token);
                            if (request.Action is "ui.focus" or "ui.select" or "ui.expand" or "ui.collapse")
                                return OnlineNavigation.Invoke(request.Action,request.Arguments);
                            if (request.Action == "ui.canvas.get") return Execute(app,request with { Action = "get" });
                            if (request.Action is "get" or "set") return Execute(app,request);
                            if(request.Action=="editor.close")throw new InvalidOperationException("请在游戏中关闭在线编辑器。");
                            return await EditorCommands.Invoke(request.Action, request.Arguments,timeout.Token);
                        }, System.Windows.Threading.DispatcherPriority.Normal,timeout.Token).Task.Unwrap();
                    }
                    else if (request.Action is "sync.capture" or "sync.prepare" or "sync.apply" or "sync.notice" &&
                        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL")))
                    {
                        reply = await app.Dispatcher.InvokeAsync(() => request.Action switch {
                            "sync.capture" => (object)LiveRefresh.Capture(request.Arguments),
                            "sync.prepare" => LiveRefresh.Prepare(request.Arguments),
                            "sync.apply" => LiveRefresh.Apply(request.Arguments),
                            _ => CollaborationNotice.Show(request.Arguments.GetProperty("message").GetString()!)
                        }, System.Windows.Threading.DispatcherPriority.Normal, timeout.Token);
                    }
                    else if (request.Action == "editor.close" &&
                        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL")))
                    {
                        closeTarget = await app.Dispatcher.InvokeAsync(ContentValidation.MainWindow,
                            System.Windows.Threading.DispatcherPriority.Normal, timeout.Token);
                        reply = new { closing = true };
                    }
                    else if (request.Action is "get" or "set")
                        reply = await app.Dispatcher.InvokeAsync(() => Execute(app,request),
                            System.Windows.Threading.DispatcherPriority.Normal, timeout.Token);
                    else
                    {
                        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_LEVEL")))
                            throw new InvalidOperationException("请打开离线沙箱关卡");
                        reply = await app.Dispatcher.InvokeAsync(
                            () => EditorCommands.Invoke(request.Action, request.Arguments, timeout.Token),
                            System.Windows.Threading.DispatcherPriority.Normal, timeout.Token).Task.Unwrap();
                    }
                }
                catch (Exception ex) { reply = new { error = ex.GetBaseException().Message }; }
                byte[] output;
                try
                {
                    output = JsonSerializer.SerializeToUtf8Bytes(reply);
                    if (output.Length > 67108864) throw new InvalidDataException("画布结果超过管道的 64 MiB 上限");
                }
                catch (Exception ex) { output = JsonSerializer.SerializeToUtf8Bytes(new { error = ex.GetBaseException().Message }); }
                BinaryPrimitives.WriteInt32LittleEndian(header,output.Length);
                await pipe.WriteAsync(header,timeout.Token);
                await pipe.WriteAsync(output,timeout.Token);
                if (closeTarget != null)
                {
                    // Closing the real editor window preserves its native save prompts.
                    // Process.CloseMainWindow can otherwise target a floating resource pane.
                    await pipe.FlushAsync(timeout.Token);
                    _ = closeTarget.Dispatcher.InvokeAsync(closeTarget.Close,
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    // Only visible graph canvases are eligible. Multiple controls can share a DataContext.
    internal static IEnumerable<object> Canvases(DependencyObject visual) =>
        Roots(visual).Select(element => element.DataContext);

    internal static IEnumerable<FrameworkElement> Roots(DependencyObject visual)
    {
        if (visual is UIElement {IsVisible:false}) yield break;
        if (visual is FrameworkElement {DataContext: {} model} && model.GetType().FullName==CanvasType)
        {
            yield return (FrameworkElement)visual;
            yield break;
        }
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(visual);i++)
            foreach(var root in Roots(VisualTreeHelper.GetChild(visual,i))) yield return root;
    }

    internal static string Token(object canvas)
    {
        var graph = EditorProfile.Graph(canvas) ?? throw new InvalidOperationException("画布尚未加载");
        return Tokens.GetOrCreateValue(canvas).Id + Tokens.GetOrCreateValue(graph).Id;
    }

    internal static object SelectNode(object canvas, uint nodeId) =>
        Execute(Application.Current, new Request("set", Token(canvas), [nodeId.ToString()]));

    internal static void RestoreSelection(object canvas,string[] nodes)
    {
        if(nodes.Length==0 || !Application.Current.Windows.Cast<Window>().SelectMany(Canvases)
            .Any(c=>ReferenceEquals(c,canvas))) return;
        var existing=NodeIds(canvas).Keys.Select(id=>id.ToString()).ToHashSet();
        Execute(Application.Current,new Request("set",Token(canvas),nodes.Where(existing.Contains).ToArray()));
    }

    private static Dictionary<uint,uint> NodeIds(object canvas)
    {
        var ids=new Dictionary<uint,uint>();
        foreach (var node in EditorCommands.Collection(canvas,"vmNodes"))
            ids.Add((uint)EditorCommands.Property(node,"id"),(uint)EditorCommands.Call(node,EditorProfile.Get("runtimeId"))!);
        return ids;
    }

    private static object Selection(object canvas) =>
        canvas.GetType().GetField(EditorProfile.Get("selectionField"),InstancePrivate)!.GetValue(canvas)!;

    private static HashSet<uint> Read(object manager) =>
        new((HashSet<uint>)EditorCommands.Call(manager,EditorProfile.Get("readSelection"))!);

    private static string[] Selected(Dictionary<uint,uint> ids, HashSet<uint> selected) =>
        ids.Where(n=>selected.Contains(n.Value)).Select(n=>n.Key).Order().Select(n=>n.ToString()).ToArray();

    internal static string[] Selected(object canvas) => Selected(NodeIds(canvas), Read(Selection(canvas)));

    private static object Execute(Application app, Request request)
    {
        var views = app.Windows.Cast<Window>().SelectMany(Canvases).Distinct(ReferenceEqualityComparer.Instance);
        var list = new List<object>();
        foreach (var canvas in views)
        {
            var graph = EditorProfile.Graph(canvas);
            if (graph==null) continue;
            var token = Token(canvas);
            if (request.Action=="set" && token!=request.Canvas) continue;
            var manager = Selection(canvas);
            var ids = NodeIds(canvas);
            var mt=manager.GetType();
            var original=Read(manager);
            if (request.Action=="set")
            {
                if (request.Nodes==null) throw new InvalidDataException("缺少节点列表");
                var desired=new HashSet<uint>();
                foreach(var id in request.Nodes)
                    if (uint.TryParse(id,out uint saved) && ids.TryGetValue(saved,out uint runtime)) desired.Add(runtime);
                    else throw new InvalidDataException($"当前画布中没有节点 {id}");
                void Apply(HashSet<uint> target)
                {
                    var current=Read(manager);
                    // The native rectangle-selection path updates each target's highlight,
                    // then raises one selection-changed callback for the entire set.
                    var change=mt.GetMethod(EditorProfile.Get("changeSelection"),InstancePrivate)!;
                    var state=change.GetParameters()[1].ParameterType;
                    var off=Enum.ToObject(state,0);
                    var on=Enum.ToObject(state,1);
                    foreach(uint id in current.Except(target)) change.Invoke(manager,[id,off]);
                    foreach(uint id in target.Except(current)) change.Invoke(manager,[id,on]);
                    mt.GetMethod(EditorProfile.Get("notifySelection"),InstancePrivate)!.Invoke(manager,null);
                }
                // Preserve selected non-node elements (for example, free comments).
                desired.UnionWith(original.Except(ids.Values));
                try
                {
                    Apply(desired);
                    if (!Read(manager).SetEquals(desired)) throw new InvalidOperationException("原生选区回读不一致");
                }
                catch { Apply(original); throw; }
            }
            else if (request.Action!="get") throw new InvalidDataException("未知画布操作");
            var identity=LiveGraph.Identity(canvas);
            var graphName=graph.GetType().GetProperty("name")!.GetValue(graph);
            list.Add(new {canvas=token, name=graphName?.GetType().GetProperty("Value")?.GetValue(graphName)?.ToString(),
                family=identity.Family, id=identity.Id, compound=identity.Compound,
                resource=graph.GetType().GetProperty("resourceItemTextGuid")!.GetValue(graph)?.ToString(),
                nodes=ids.Keys.Order().Select(n=>n.ToString()).ToArray(),
                selected=Selected(ids,Read(manager))});
        }
        if(request.Action=="set" && list.Count!=1) throw new InvalidOperationException("画布已关闭或切换，请重新读取");
        return new {canvases=list};
    }
}
