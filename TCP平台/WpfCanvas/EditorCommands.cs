using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

// All native editor objects stay on their owning Dispatcher. The pipe only receives
// identifiers and serializable values, never a caller-provided type or method name.
internal static class EditorCommands
{
    internal const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    internal static object Property(object model, string name) =>
        model.GetType().GetProperty(name, Instance)?.GetValue(model)
        ?? throw new MissingMemberException(model.GetType().Name, name);
    internal static object? Call(object model, string method, params object?[] values) =>
        (model.GetType().GetMethod(method, Instance) ?? throw new MissingMethodException(model.GetType().Name, method))
        .Invoke(model, values);
    internal static IEnumerable<object> Collection(object model, string name) =>
        ((IEnumerable)Property(model, name)).Cast<object>();
    internal static string? Text(JsonElement args, string name) =>
        args.TryGetProperty(name, out var field) ? field.GetString() : null;
    internal static uint Id(string? text) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id : throw new ArgumentException("编号必须为无符号十进制字符串");
    internal static object History(object canvas) => Call(canvas, EditorProfile.Get("historyGetter"))
        ?? throw new InvalidOperationException("当前画布没有可写历史");
    internal static int Index(object history) => (int)Call(history, EditorProfile.Get("historyIndex"))!;

    // Connecting the TCP socket precedes the first 1017 being applied to the registry.
    // Only wait for the first model, without blocking the WPF dispatcher or retrying an edit.
    private static bool registryReady;
    internal static object? LookupGraph(uint family, uint id, int kind)
    {
        var editor = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "BeyondEditor");
        var manager = editor.GetType(EditorProfile.Get("windowManager"), true)!;
        var keyType = manager.GetMethod(EditorProfile.Get("openGraphKey"))!.GetParameters()[0].ParameterType;
        var constructor = keyType.GetConstructors(Instance).Single(c => c.GetParameters().Length == 4);
        var part = constructor.GetParameters()[0].ParameterType;
        var key = constructor.Invoke([Enum.ToObject(part, kind == 22001 ? 10001 : 10000),
            Enum.ToObject(part, family), Enum.ToObject(part, kind), id]);
        return Call(key, EditorProfile.Get(kind == 22001 ? "definitionKeyLookup" : "graphKeyLookup"));
    }

    private static async Task<object> ResolveAsync(uint family, uint id, bool compound, CancellationToken token)
    {
        int kind = compound ? 22001 : 21001;
        var model = LookupGraph(family, id, kind);
        for (int attempt = 0; !registryReady && model == null && attempt < 40; attempt++)
        {
            await Task.Delay(200, token);
            model = LookupGraph(family, id, kind);
        }
        if (model == null) throw new InvalidOperationException($"当前编辑器中没有对应的{(compound ? "复合定义" : "节点图")} {family}/{id}");
        if (compound && Call(model, EditorProfile.Get("compoundImplementation")) == null)
            throw new InvalidDataException("该定义没有可编辑的复合实现图");
        registryReady = true;
        return model;
    }

    private static object OpenMenu(Window window, string resource)
    {
        string[] titles = resource switch
        {
            "signals" => ["服务器信号管理器", "服务端信号管理器", "信号管理器"],
            "serverGraphs" => ["资源管理器", "服务器节点图资源管理器", "服务端节点图资源管理器"],
            "clientGraphs" => ["客户端节点图资源管理器"],
            "clientScripts" => ["客户端脚本资源管理器"],
            "logs" => ["日志", "日志管理器", "日志面板"],
            "loadMonitor" => ["负载检测", "负载检测窗口"],
            "nodeManager" => ["节点管理器"],
            _ => throw new ArgumentException("不支持的原生窗口")
        };
        var header = GraphPicture.Children<Menu>(window).First(m =>
            m.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path == "vmMenu.vmItems");
        var models = header.Items.Cast<object>().SelectMany(m => Collection(m, "vmItems"));
        var entry = models.FirstOrDefault(m => titles.Contains(m.GetType().GetProperty("text")?.GetValue(m)?.ToString()))
            ?? throw new InvalidOperationException($"当前版本没有找到窗口菜单 {titles[0]}");
        if (Call(entry, EditorProfile.Get("menuClick")) is not Action open)
            throw new InvalidOperationException("该菜单在当前模式下不可用");
        open();
        return new { resource, title = Property(entry, "text").ToString(), invoked = true };
    }

    private static object? ExistingCanvas(object graph)
    {
        return Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Canvases)
            .FirstOrDefault(canvas => ReferenceEquals(EditorProfile.Graph(canvas), graph) ||
                ReferenceEquals(canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"), Instance)?.GetValue(canvas), graph));
    }

    internal static async Task<object> Save(object response, object canvas, object graph, uint family, uint id,
        bool compound, CancellationToken token)
    {
        var info = JsonSerializer.SerializeToNode(response)!.AsObject();
        info["saveRequested"] = false;
        info["saved"] = false;
        try
        {
            var path = OnlineSession.LevelPath;
            var definition = compound ? canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"), Instance)!.GetValue(canvas) : null;
            var expected = GraphExport.Serialize(EditorProfile.Graph(canvas)!, definition);
            // A compound tab edits a temporary 21004 clone. The native confirmation
            // routine commits it to the original implementation and sends 1014.f6.
            Call(canvas, EditorProfile.Get(compound ? "saveCompound" : "saveGraph"));
            info["saveRequested"] = true;
            if (OnlineSession.Enabled)
            {
                info["detail"]="已向游戏原生编辑器提交保存请求。请在游戏中保存关卡，确认写入结果。";
                return info;
            }
            if(path==null)throw new IOException("未找到离线存档。");
            if (compound)
            {
                var implementation = Call(graph, EditorProfile.Get("compoundImplementation"))!;
                var committed = GraphExport.Serialize(implementation, graph);
                id = GraphValidationManifest.CheckCompound(family, expected, committed);
                info["implementationId"] = id.ToString();
                expected = committed;
            }
            for (int i=0; i<15; i++)
            {
                await Task.Delay(i < 3 ? 100 : 300, token);
                string? revision;
                try
                {
                    revision = await Task.Run(() => GraphValidationManifest.VerifySave(path, family, id, expected, token), token);
                }
                catch (IOException) when (i < 14) { continue; }
                if (revision == null) continue;
                info["saved"] = true;
                info["verifiedLevelSha256"] = revision;
                return info;
            }
            info["detail"] = "已调用原生保存，但未读到与当前画布序列化完全一致的图数据。请复核落盘内容。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { info["detail"] = ex.GetBaseException().Message; }
        return info;
    }

    internal static async Task<object> Invoke(string action, JsonElement args, CancellationToken token)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("请提供操作参数");
        // Queries never open or focus another tab, hide validation, or issue a save.
        if (action is "graph.current" or "graph.introspect" or "graph.capture")
            return await LiveGraph.Query(action, args, token);
        var window = ContentValidation.MainWindow();
        string? resource = Text(args, "resource");
        if (action == "validation.close")
        {
            ContentValidation.Hide(window);
            return new { closed = true };
        }
        if (action is "validation.open" or "validation.refresh" or "validation.get" ||
            action == "ui.open" && resource == "validation")
        {
            int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
            int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 100;
            var pane=action=="validation.get" ? ContentValidation.ExistingPane(window) : ContentValidation.Pane(window);
            return await pane.ResultsAsync(action != "validation.get",
                Text(args, "category"), offset, limit, token);
        }
        if (action == "ui.open" && resource != null)
        {
            ContentValidation.Hide(window);
            return OpenMenu(window, resource);
        }
        uint family = Id(Text(args, "family")), id = Id(Text(args, "id"));
        bool compound = args.TryGetProperty("compound", out var isCompound) && isCompound.GetBoolean();
        var graph = await ResolveAsync(family, id, compound, token);
        ContentValidation.Hide(window);
        var canvas = ExistingCanvas(graph) ?? await GraphExport.Open(graph);
        await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, token);
        if (!Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Canvases).Any(c => ReferenceEquals(c,canvas)))
            throw new InvalidOperationException("请求的节点图已被切换");
        var nodes = Collection(canvas, "vmNodes").ToDictionary(n => (uint)Property(n, "id"));
        var result = new { family = family.ToString(), id = id.ToString(), compound,
            canvas = CanvasSelection.Token(canvas), name = Property(Property(graph, "name"), "Value").ToString(),
            nodeCount = nodes.Count };
        if (action is "ui.open" or "validation.jump" && Text(args, "nodeId") == null) return result;
        if (action is "ui.locate" or "validation.jump")
        {
            uint nodeId = Id(Text(args, "nodeId"));
            if (!nodes.TryGetValue(nodeId, out var node)) throw new ArgumentException($"当前图中没有节点 {nodeId}");
            await GraphLayout.Center(canvas, (Rect)Property(node, "Bounds"));
            var selection = CanvasSelection.SelectNode(canvas, nodeId);
            return new { graph = result, nodeId = nodeId.ToString(), selection };
        }
        if (action == "graph.export")
        {
            var path = Text(args, "destination") ?? "";
            var extension=Path.GetExtension(path).ToLowerInvariant();
            if (!Path.IsPathFullyQualified(path) || (extension!=".png" && !(OnlineSession.Enabled && extension is ".json" or ".gia")))
                throw new ArgumentException("请指定完整的导出路径和支持的扩展名。");
            if (File.Exists(path)) throw new IOException("导出目标已存在");
            await GraphExport.WriteFile(graph, canvas, path, overwrite:false);
            await using var image = File.OpenRead(path);
            return new { graph = result, destination = path, bytes = image.Length,
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(image, token)).ToLowerInvariant() };
        }
        var save = args.TryGetProperty("save", out var flag) && flag.GetBoolean();
        if (Text(args,"expectedCanvasSha256") is {} hash)
        {
            var working=EditorProfile.Graph(canvas)!;
            var definition=canvas.GetType().GetField(EditorProfile.Get("compoundGraphField"),Instance)?.GetValue(canvas);
            var actual=Convert.ToHexString(SHA256.HashData(GraphExport.Serialize(working,definition)));
            if (!actual.Equals(hash,StringComparison.OrdinalIgnoreCase))
                throw CollaborationNotice.Conflict($"画布 {family}/{id} 在读取后发生了变化。请重新查看画布后再操作。");
        }
        if (action == "graph.save") return await Save(result, canvas, graph, family, id, compound, token);
        if (action.StartsWith("graph.comment.", StringComparison.Ordinal))
        {
            var reply = CanvasComments.Execute(action, canvas, nodes, args);
            return save && action != "graph.comment.list"
                ? await Save(reply, canvas, graph, family, id, compound, token) : reply;
        }
        var history = History(canvas);
        int before = Index(history);
        switch (action)
        {
            case "node.move" when OnlineSession.Enabled:
            {
                var nodeId=Id(Text(args,"nodeId"));
                if(!nodes.TryGetValue(nodeId,out var node))
                    throw CollaborationNotice.Conflict($"图 {family}/{id} 中已找不到节点 {nodeId}。");
                if(args.TryGetProperty("expectedPosition",out var old) &&
                    (old.GetProperty("x").GetSingle()!=(float)Convert.ToDouble(Property(node,"xPos")) ||
                     old.GetProperty("y").GetSingle()!=(float)Convert.ToDouble(Property(node,"yPos"))))
                    throw CollaborationNotice.Conflict($"图 {family}/{id} 的节点 {nodeId} 已移动，保留当前坐标。");
                var point=args.GetProperty("position");
                CanvasMoves.Move(canvas,[(nodeId,point.GetProperty("x").GetSingle(),point.GetProperty("y").GetSingle())]);
                break;
            }
            case "graph.undo":
            case "graph.redo":
                Call(canvas, action == "graph.undo" ? "Undo" : "Redo");
                break;
            case "graph.layout":
                HashSet<uint>? selected = null;
                if (args.TryGetProperty("nodeIds", out var subset))
                {
                    selected = subset.EnumerateArray().Select(v => Id(v.GetString())).ToHashSet();
                    if (selected.Count == 0 || !selected.IsSubsetOf(nodes.Keys)) throw new ArgumentException("整理范围内存在未知节点或选区为空");
                }
                await GraphLayout.Arrange(canvas, selected: selected);
                break;
            default:
                throw new ArgumentException("未知 WPF 操作");
        }
        int after = Index(history);
        var edited = new { graph = result, historyBefore = before, historyAfter = after, changed = after != before };
        return save ? await Save(edited, canvas, graph, family, id, compound, token) : edited;
    }
}
