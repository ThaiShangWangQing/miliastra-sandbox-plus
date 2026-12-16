using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

internal static class NativeGraphContentValidation
{
    private const string Title = "存在跨逻辑子图的运算流连线";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed record Graph(int Family, uint Id, string Name, object Model);

    private static ValidationRow Row(string status, string detail, string id = "", string name = "", int family = 0, string? nodeId = null) =>
        new("risk", status, "1", Title, detail, id, name, family == 0 ? null : family.ToString(), nodeId);

    // Locate the live model by (family, id) and ask the editor's own window manager to open it.
    // Manually scanning the same registry the risk check reads keeps this aligned with the
    // currently loaded level instead of relying on a saved-file index.
    internal static bool TryOpenGraph(int family, uint id, out string? error)
    {
        error = null;
        try
        {
            var editor = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "BeyondEditor");
            var binding = new Bindings(editor);
            var familyList = (IEnumerable)binding.Invoke("validationFamilies")!;
            var nativeFamily = familyList.Cast<object?>().FirstOrDefault(f => Convert.ToInt32(f) == family);
            if (nativeFamily == null) { error = $"当前编辑器没有资源族 {family}。"; return false; }
            var registry = binding.Invoke("validationRegistry");
            if (registry == null) { error = "WPF 关卡资源库尚未加载。"; return false; }
            var graph = binding.ById(family, id, 21001)
                ?? binding.Graphs(family, registry, nativeFamily).FirstOrDefault(g => g.Id == id);
            if (graph == null) { error = $"当前编辑器没有登记节点图 {id}（资源族 {family}）。"; return false; }
            var managerType = editor.GetType(EditorProfile.Get("windowManager"), true)!;
            var manager = managerType.GetMethod(EditorProfile.Get("windowInstance"), BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
            var method = graph.Model.GetType().FullName == EditorProfile.Get("compoundModel") ? "openCompound" : "openGraph";
            managerType.GetMethod(EditorProfile.Get(method), Any)!.Invoke(manager, [graph.Model, graph.Name, true, null]);
            EditorEvents.Log("validation", "Jump", $"family={family}; id={id}; name={graph.Name}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            EditorEvents.Log("validation", "JumpError", error);
            return false;
        }
    }

    internal static async Task<List<ValidationRow>> RunAsync(CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return [Row("unavailable", "尚未建立编辑器界面。")];
        try
        {
            var level = OnlineSession.LevelPath;
            var manifest = await Task.Run(() => OnlineSession.Enabled && level==null
                ? new Dictionary<(int,uint), GraphValidationManifest.Entry>()
                : GraphValidationManifest.Load(level, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return await dispatcher.InvokeAsync(() => ScanAsync(manifest, cancellationToken),
                DispatcherPriority.Background, cancellationToken).Task.Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return [Row("unavailable", "无法完整读取当前关卡或编辑器模型。" + ex.GetBaseException().Message)]; }
    }

    private static object Property(object obj, string property) =>
        obj.GetType().GetProperty(property, Any)?.GetValue(obj) ?? throw new MissingMemberException(obj.GetType().Name, property);

    private sealed class Bindings(Assembly editor)
    {
        public readonly Type GraphType = editor.GetType(EditorProfile.Get("graphModel"), true)!;
        private readonly Dictionary<(string, string), Delegate> delegates = new();
        public object? Invoke(string binding, params object?[] args)
        {
            var pair = EditorProfile.Get(binding).Split('/');
            if (pair.Length != 2) throw new InvalidDataException("代理绑定格式不正确：" + binding);
            var (type, field) = (pair[0], pair[1]);
            if (!delegates.TryGetValue((type, field), out var function))
            {
                function = editor.GetType(type, true)!.GetField(field, Any)?.GetValue(null) as Delegate
                    ?? throw new MissingFieldException(type, field);
                delegates.Add((type, field), function);
            }
            return function.DynamicInvoke(args);
        }

        public Graph? ById(int family, uint id, int kind)
        {
            if (kind is not (21001 or 21002)) return null;
            var g = EditorCommands.LookupGraph(checked((uint)family), id, kind);
            if (g == null || !GraphType.IsInstanceOfType(g)) return null;
            var identity = Invoke("validationGraphKey", g);
            if (Property(Property(identity, "Value"), "id") is not uint actual || actual != id)
                return null;
            return new Graph(family, id, Property(Property(g, "name"), "Value") as string ?? "", g);
        }

        public List<Graph> Graphs(int family, object registry, object nativeFamily)
        {
            var key = Invoke("validationFamilyKey", nativeFamily);
            var group = Invoke("validationGroup", registry, key);
            var cursor = (IEnumerator)Invoke("validationGroupCursor", group)!;
            var graphs = new List<Graph>();
            try
            {
                while (cursor.MoveNext())
                {
                    var g = cursor.Current;
                    if (!GraphType.IsInstanceOfType(g)) continue;
                    var identity = Invoke("validationGraphKey", g)!;
                    if (Property(Property(identity, "Value"), "id") is not uint id)
                        throw new InvalidDataException("当前画布缺少节点图 ID。");
                    var name = Property(Property(g, "name"), "Value") as string ?? "";
                    graphs.Add(new(family, id, name, g));
                }
            }
            finally { (cursor as IDisposable)?.Dispose(); }
            return graphs;
        }

        // Mirrors the native graph loader using its factory, key conversion and body reader. Owning the
        // temporary model before populating it lets us recycle partial models on every exit.
        public void WithSavedGraph(GraphValidationManifest.Entry saved, uint id, Action<object> check)
        {
            var codec = editor.GetType(EditorProfile.Get("graphCodec"), true)!;
            var load = codec.GetMethod(EditorProfile.Get("loadGraph"), Any)!;
            var wireType = load.GetParameters()[0].ParameterType;
            var wire = Activator.CreateInstance(wireType, nonPublic: true)!;
            var merge = wireType.GetMethods(Any).Single(m => m.Name == "MergeFrom" &&
                m.GetParameters() is [{ ParameterType: var t }] && t != wireType && t.GetConstructor([typeof(byte[])]) != null);
            merge.Invoke(wire, [Activator.CreateInstance(merge.GetParameters()[0].ParameterType, [saved.GraphBody.ToArray()])]);
            var rawKey = Invoke("validationWireKey", wire);
            var identity = Invoke("validationDecodeKey", rawKey)!;
            if (Property(identity, "id") is not uint graphId || graphId != id)
                throw new InvalidDataException("保存的节点图 ID 与索引不一致。");
            var factory = GraphType.BaseType!.GetMethod(EditorProfile.Get("newGraphModel"), Any)!.MakeGenericMethod(GraphType);
            var model = factory.Invoke(null, [Activator.CreateInstance(factory.GetParameters()[0].ParameterType)])!;
            try
            {
                var key = Invoke("validationGraphKey", model)!;
                key.GetType().GetProperty("Value", Any)!.SetValue(key, identity);
                load.Invoke(null, [wire, model]);
                check(model);
            }
            finally { GraphType.GetMethod("Recycle", Any)!.Invoke(model, null); }
        }

        private static object? Property(object? value, string name) =>
            value?.GetType().GetProperty(name, Any)?.GetValue(value);
        private static object? Field(object? value, string name) =>
            value?.GetType().GetField(name, Any)?.GetValue(value);
        private static string Text(object? value) => Unwrap(value)?.ToString() ?? "";
        private static string Pick(object? value, params string[] names)
        {
            if (value == null) return "";
            foreach (var name in names)
            {
                try
                {
                    var property = value.GetType().GetProperty(name, Any);
                    var text = Text(property?.GetValue(value));
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                catch (Exception) { }
            }
            return "";
        }
        private static uint Number(object? value, string name)
        {
            var found = Unwrap(Property(value, name));
            return found is IConvertible ? Convert.ToUInt32(found) : 0;
        }
        private static IEnumerable<object> Items(object? value) =>
            value is IEnumerable list ? list.Cast<object?>().Where(x => x != null).Select(x => x!) : [];
        private static object? Unwrap(object? value)
        {
            for (int i = 0; i < 3 && value != null; i++)
            {
                var wrapper = Property(value, "Value");
                if (wrapper == null) break;
                value = wrapper;
            }
            return value;
        }
        private static IEnumerable<object> Nodes(object graph, out Dictionary<uint, object> byId)
        {
            byId = new Dictionary<uint, object>();
            var map = graph.GetType().GetMethod(EditorProfile.Get("graphNodes"), Any)?.Invoke(graph, null);
            if (map == null) return [];
            var keys = map.GetType().GetMethod(EditorProfile.Get("graphNodesKeys"), Any)?.Invoke(map, null) as IEnumerable;
            var index = map.GetType().GetProperties(Any).FirstOrDefault(p => p.Name == "Item" && p.GetIndexParameters().Length == 1);
            if (keys == null || index == null) return [];
            var list = new List<object>();
            foreach (var key in keys)
            {
                var parameter = index.GetIndexParameters()[0].ParameterType;
                var argument = key.GetType() == parameter ? key : Convert.ChangeType(key, parameter);
                var node = index.GetValue(map, [argument]);
                if (node == null) continue;
                byId[Number(node, "id")] = node;
                list.Add(node);
            }
            return list;
        }
        private static IEnumerable<object> PinViews(object node, bool input)
        {
            var list = Property(node, input ? EditorProfile.Get("nodeInPins") : EditorProfile.Get("nodeOutPins"));
            var pins = Items(Property(list, EditorProfile.Get("pinList"))).ToArray();
            if (pins.Length != 0) return pins;
            // Saved temporary models do not always build the per-direction view lists
            // until a tab is shown. The node itself enumerates all of its pin view models.
            return Items(node).Where(pin => input ? PinKind(pin) is 1 or 3 : PinKind(pin) is 2 or 4);
        }
        private static int PinKind(object pin)
        {
            var value = Unwrap(Property(pin, EditorProfile.Get("pinType")));
            return value is IConvertible ? Convert.ToInt32(value) : 0;
        }
        private static string PinName(object pin) => Text(Property(pin, EditorProfile.Get("pinConnectorName")));
        private static (uint Node, int Pin)? Endpoint(object pin)
        {
            var data = pin.GetType().GetMethod(EditorProfile.Get("pinData"), Any)?.Invoke(pin, null);
            var endpoint = Unwrap(data?.GetType().GetMethod(EditorProfile.Get("pinEndpoint"), Any)?.Invoke(data, null));
            if (endpoint == null) return null;
            uint node = Convert.ToUInt32(Field(endpoint, EditorProfile.Get("pinPeerNodeId")) ?? 0u);
            if (node == 0) return null;
            var index = Field(endpoint, EditorProfile.Get("pinEndpointKey"));
            int pinIndex = index == null ? 0 : Convert.ToInt32(Field(index, EditorProfile.Get("pinIndexField")) ?? 0);
            return (node, pinIndex);
        }
        private static string NodeName(object node)
        {
            var name = Text(Property(node, "name"));
            if (name.Length != 0) return name;
            try
            {
                var definition = node.GetType().GetMethod(EditorProfile.Get("nodeDefinition"), Any)?.Invoke(node, null);
                name = Text(Property(definition, "name"));
                if (name.Length == 0) name = Text(Property(definition, "resourceItemName"));
            }
            catch (Exception) { }
            return name.Length == 0 ? "未命名节点" : name;
        }
        private static string PinPart(Dictionary<uint, object> nodes, Dictionary<string, string> cache,
            uint nodeId, int pinIndex, object? pinKey = null, bool input = false)
        {
            string key = nodeId + ":" + pinIndex + ":" + (pinKey?.GetHashCode() ?? 0) + ":" + input;
            if (cache.TryGetValue(key, out var cached)) return cached;
            string? name = null;
            int kind = Convert.ToInt32(Field(pinKey, EditorProfile.Get("pinDirection")) ?? 0);
            try
            {
                if (nodes.TryGetValue(nodeId, out var node))
                {
                    // Node.GetPin(pinKey) resolves the native pin view; the pin key carries
                    // both the pin container type and index, so it must be the original key.
                    var getPin = node.GetType().GetMethods(Any).FirstOrDefault(m =>
                        m.Name == "GetPin" && m.GetParameters().Length == 1 &&
                        m.GetParameters()[0].ParameterType.GetField(EditorProfile.Get("pinIndexField"), Any) != null);
                    if (getPin != null)
                    {
                        object argument = pinKey != null && getPin.GetParameters()[0].ParameterType == pinKey.GetType()
                            ? pinKey
                            : MakePinKey(getPin.GetParameters()[0].ParameterType, pinIndex);
                        var view = getPin.Invoke(node, [argument]);
                        if (view != null && kind == 0) kind = PinKind(view);
                        var pin = view?.GetType().GetMethod(EditorProfile.Get("pinDefinition"), Any)?.Invoke(view, null);
                        name = Pick(pin, "name", "desc");
                        if (string.IsNullOrWhiteSpace(name)) name = Pick(view, "connectorName", "name", "desc");
                    }
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        var definition = node.GetType().GetMethod(EditorProfile.Get("nodeDefinition"), Any)?.Invoke(node, null);
                        var method = definition?.GetType().GetMethods(Any).FirstOrDefault(m =>
                            m.Name == "GetPin" && m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType.GetField(EditorProfile.Get("pinIndexField"), Any) != null);
                        if (method != null)
                        {
                            var type = method.GetParameters()[0].ParameterType;
                            var argument = pinKey != null && pinKey.GetType() == type ? pinKey : MakePinKey(type, pinIndex);
                            var pin = method.Invoke(definition, [argument]);
                            name = Pick(pin, "name", "desc");
                        }
                    }
                }
            }
            catch (Exception) { }
            string part;
            if (!string.IsNullOrWhiteSpace(name))
                part = input ? $"的入引脚「{name}」" : $"的出引脚「{name}」";
            else if (kind is 3 or 4)
                part = input ? $"的运算入引脚（索引 {pinIndex}）" : $"的运算出引脚（索引 {pinIndex}）";
            else
            {
                // Flow/exec pins have no display name in the native graph; name them by their
                // role, and number them when the node has more than one logical pin per side.
                int rank = 0, total = 0;
                if (nodes.TryGetValue(nodeId, out var node))
                {
                    var pins = Items(node)
                        .Where(pin => input ? PinKind(pin) is 1 : PinKind(pin) is 2)
                        .Select(pin => (Pin: pin, Index: PinNumber(pin)))
                        .Where(row => row.Index >= 0).OrderBy(row => row.Index).ToList();
                    total = pins.Count;
                    rank = pins.FindIndex(row => row.Index == pinIndex) + 1;
                }
                string suffix = total > 1 && rank > 0 ? $"（第{rank}个）" : "";
                part = input ? $"的逻辑入引脚{suffix}" : $"的逻辑出引脚{suffix}";
            }
            cache[key] = part;
            return part;
        }
        private static int PinNumber(object pin)
        {
            var value = Unwrap(Property(pin, "index"));
            return value is IConvertible number ? Convert.ToInt32(number) : -1;
        }
        private static object MakePinKey(Type type, int index)
        {
            var key = Activator.CreateInstance(type)!;
            type.GetField(EditorProfile.Get("pinIndexField"), Any)?.SetValue(key, index);
            return key;
        }
        private static (uint Node, int Pin, object? Key) EndpointOf(object? endpoint)
        {
            uint node = Convert.ToUInt32(Field(endpoint, EditorProfile.Get("pinPeerNodeId")) ?? 0u);
            var key = Field(endpoint, EditorProfile.Get("pinEndpointKey"));
            int pin = key == null ? 0 : Convert.ToInt32(Field(key, EditorProfile.Get("pinIndexField")) ?? 0);
            return (node, pin, key);
        }
        // The data-level link map exists even when a saved model has no pin view models.
        // The raw pin key is kept so the node can resolve the exact native pin view later.
        private static List<(uint From, int FromPin, object? FromKey, uint To, int ToPin, object? ToKey)> Links(object graph)
        {
            var result = new List<(uint, int, object?, uint, int, object?)>();
            var map = graph.GetType().GetMethod(EditorProfile.Get("graphLinks"), Any)?.Invoke(graph, null);
            var rowsObject = map?.GetType().GetMethod(EditorProfile.Get("graphLinksEnumerator"), Any)?.Invoke(map, null);
            if (rowsObject == null) return result;
            var rows = rowsObject as IEnumerable ?? Enumerate(rowsObject as IEnumerator);
            foreach (var row in rows)
            {
                var key = Property(row, "Key");
                if (key == null) continue;
                var from = EndpointOf(Field(key, EditorProfile.Get("edgeFrom")));
                var to = EndpointOf(Field(key, EditorProfile.Get("edgeTo")));
                if (from.Node == 0 || to.Node == 0) continue;
                result.Add((from.Node, from.Pin, from.Key, to.Node, to.Pin, to.Key));
            }
            return result;
        }
        private static IEnumerable<object> Enumerate(IEnumerator? cursor)
        {
            if (cursor == null) yield break;
            while (cursor.MoveNext()) if (cursor.Current != null) yield return cursor.Current;
        }
        private static string Label(Dictionary<uint, object> nodes, uint id) =>
            nodes.TryGetValue(id, out var node) ? $"{NodeName(node)}（id={id}）" : $"节点 id={id}";
        private static int FuncType(object node)
        {
            var type = Unwrap(Property(node, "funcType"));
            if (type is IConvertible value && Convert.ToInt32(value) != 0) return Convert.ToInt32(value);
            try
            {
                var definition = node.GetType().GetMethod(EditorProfile.Get("nodeDefinition"), Any)?.Invoke(node, null);
                type = Unwrap(Property(definition, "funcType"));
            }
            catch (Exception) { }
            return type is IConvertible fallback ? Convert.ToInt32(fallback) : 0;
        }

        // Ob0lsxtplW1 walks both pin collections of every node (gl7RZiyMiSM and
        // EEbRZQHSEwn), so two nodes belong to the same logical subgraph whenever any
        // connection joins them. JJrlsvXOZC2 marks each visited node with the root that
        // reached it and reports the graph as soon as a node is reached by another root.
        // Mirroring that as connectivity lets us name the exact edge that joins two roots.
        public List<(string NodeId, string NodeName, string Detail)> Issues(object graph)
        {
            var result = new List<(string, string, string)>();
            var nodes = Nodes(graph, out var byId).ToArray();
            var links = Links(graph);
            var pinNames = new Dictionary<string, string>();
            var roots = nodes.Where(node => FuncType(node) == 2)
                .Select(node => Number(node, "id")).Where(id => id != 0).Distinct().ToArray();
            if (roots.Length < 2) return result;
            var outgoing = new Dictionary<uint, HashSet<uint>>();
            foreach (var link in links)
            {
                if (!outgoing.TryGetValue(link.From, out var set)) outgoing[link.From] = set = [];
                set.Add(link.To);
            }
            // Record every logical root that can reach each node. Native marks a node with
            // the root that visited it first and flags the next root that arrives, so an
            // edge between nodes whose root sets differ is exactly a connection between
            // logical subgraphs. Both sides of a shared node are reported, which is why one
            // graph can legitimately show more than one line.
            var reach = new Dictionary<uint, HashSet<uint>>();
            foreach (uint root in roots)
            {
                var visited = new HashSet<uint>();
                var pending = new Stack<uint>();
                pending.Push(root);
                while (pending.TryPop(out uint node))
                {
                    if (!visited.Add(node)) continue;
                    if (!reach.TryGetValue(node, out var set)) reach[node] = set = [];
                    set.Add(root);
                    if (outgoing.TryGetValue(node, out var next))
                        foreach (uint neighbour in next) pending.Push(neighbour);
                }
            }
            var exempt = graph.GetType().GetMethod(EditorProfile.Get("riskSharedNodeExempt"), Any)
                ?? throw new MissingMethodException("未找到原生跨逻辑子图共用节点判断");
            var reported = new HashSet<(uint, object?, uint, object?)>();
            foreach (var link in links)
            {
                if (!reach.TryGetValue(link.From, out var fromRoots) ||
                    !reach.TryGetValue(link.To, out var toRoots) || fromRoots.SetEquals(toRoots)) continue;
                // Ob0lsxtplW1 permits a repeated target when the editor's own
                // uj0ls2I9GkG predicate exempts it. Keep parallel pin pairs distinct.
                if (!byId.TryGetValue(link.To, out var target) || exempt.Invoke(graph, [target]) is true) continue;
                if (!reported.Add((link.From, link.FromKey, link.To, link.ToKey))) continue;
                string name = byId.TryGetValue(link.From, out var source) ? NodeName(source) : "";
                result.Add((link.From.ToString(), name,
                    $"{Label(byId, link.From)} {PinPart(byId, pinNames, link.From, link.FromPin, link.FromKey)}" +
                    $" → {Label(byId, link.To)} {PinPart(byId, pinNames, link.To, link.ToPin, link.ToKey, true)}"));
            }
            return result;
        }

        // JJrlsvXOZC2 skips unresolved definitions and nested graph references. Audit the same
        // dependencies so a partial load cannot masquerade as a clean graph.
        public (int NodeCount, string? Issue) Dependencies(object model, CancellationToken token)        {
            var pending = new Stack<object>();
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            pending.Push(model);
            int topNodes = 0;
            while (pending.TryPop(out var graph))
            {
                if (!visited.Add(graph)) continue;
                var map = GraphType.GetMethod(EditorProfile.Get("graphNodes"), Any)!.Invoke(graph, null)!;
                var keys = (IEnumerable)map.GetType().GetMethod(EditorProfile.Get("graphNodesKeys"), Any)!.Invoke(map, null)!;
                var lookup = map.GetType().GetProperty("Item", Any)!;
                foreach (var id in keys)
                {
                    token.ThrowIfCancellationRequested();
                    if (ReferenceEquals(model, graph)) topNodes++;
                    var node = lookup.GetValue(map, [id]);
                    var definition = node?.GetType().GetMethod(EditorProfile.Get("nodeDefinition"), Any)!.Invoke(node, null);
                    if (definition == null) return (topNodes, $"节点 id={id} 的定义尚未加载。");
                    if (Convert.ToInt32(Property(Property(definition, "funcType"), "Value")) != 6) continue;
                    var reference = Invoke("validationCompoundKey", definition)!;
                    var identity = Property(reference, "Value");
                    var subgraph = Invoke("validationCompoundGraph", identity);
                    if (subgraph == null) return (topNodes, $"节点 id={id} 引用的复合图 {Property(identity, "id")} 尚未加载。");
                    pending.Push(subgraph);
                }
            }
            return (topNodes, null);
        }
    }

    private static async Task<List<ValidationRow>> ScanAsync(
        Dictionary<(int Family, uint Id), GraphValidationManifest.Entry> manifest, CancellationToken token)
    {
        var output = new List<ValidationRow>();
        var editor = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "BeyondEditor");
        var binding = new Bindings(editor);
        var familyList = (IEnumerable)binding.Invoke("validationFamilies")!;
        var registry = binding.Invoke("validationRegistry");
        if (registry == null) return [Row("unavailable", "WPF 关卡资源库尚未加载。")];
        var predicate = binding.GraphType.GetMethod(EditorProfile.Get("graphRiskPredicate"), Any)!;
        var seen = new HashSet<(int, uint)>();
        var families = new HashSet<int>();
        int valid = 0, hits = 0, detached = 0;
        void Check(Graph g, bool saved = false, bool trySaved = false)
        {
            var (nodes, issue) = binding.Dependencies(g.Model, token);
            if (issue == null && manifest.TryGetValue((g.Family, g.Id), out var entry))
            {
                if (saved && nodes != entry.Nodes)
                    issue = $"存档有 {entry.Nodes} 个节点，原生只读模型仅解析到 {nodes} 个。";
                else if (nodes == 0 && entry.Nodes > 0)
                    issue = $"存档有 {entry.Nodes} 个节点，当前编辑器模型为空，无法确认图正文已加载。";
            }
            // Unopened tabs keep an empty or definition-less live model. Load the saved body
            // into the native temporary model instead of reporting every such graph as
            // "unavailable", so the risk predicate can still be evaluated.
            if (issue != null && !saved && trySaved && manifest.TryGetValue((g.Family, g.Id), out var savedEntry))
            {
                bool loaded = false;
                try
                {
                    binding.WithSavedGraph(savedEntry, g.Id, model =>
                    {
                        Check(new Graph(g.Family, g.Id, g.Name, model), saved: true);
                        loaded = true;
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    output.Add(Row("unavailable", "存档临时只读模型加载失败。" + ex.GetBaseException().Message,
                        g.Id.ToString(), g.Name, g.Family));
                }
                if (loaded) return;
            }
            if (issue != null) output.Add(Row("unavailable", $"资源族 {g.Family}。{issue}", g.Id.ToString(), g.Name, g.Family));
            if ((bool)predicate.Invoke(g.Model, null)!)
            {
                hits++;
                var source = saved ? "存档临时只读模型" : "当前编辑器模型";
                List<(string NodeId, string NodeName, string Detail)> details;
                try { details = binding.Issues(g.Model); }
                catch (Exception ex) { details = []; EditorEvents.Log("validation", "IssueDetailFailed", ex.GetBaseException().Message); }
                if (details.Count == 0)
                    output.Add(Row("warning", $"资源族 {g.Family} 的原生 WPF 图级检查返回风险（{source}），但未能解析具体节点。", g.Id.ToString(), g.Name, g.Family));
                else
                    foreach (var detail in details)
                        output.Add(Row("warning",
                            detail.Detail,
                            g.Id.ToString(), g.Name, g.Family, detail.NodeId));
            }
            if (issue == null) valid++;
        }
        foreach (var nativeFamily in familyList)
        {
            token.ThrowIfCancellationRequested();
            int family = Convert.ToInt32(nativeFamily);
            families.Add(family);
            List<Graph> graphs;
            try { graphs = binding.Graphs(family, registry, nativeFamily); }
            catch (Exception ex)
            {
                output.Add(Row("unavailable", $"无法列举资源族 {family}。{ex.GetBaseException().Message}"));
                continue;
            }
            foreach (var g in graphs)
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add((family, g.Id))) continue;
                if (seen.Count % 6 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                try { Check(g, trySaved: true); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { output.Add(Row("unavailable", ex.GetBaseException().Message, g.Id.ToString(), g.Name, g.Family)); }
            }
        }
        foreach (var (key, value) in manifest.Where(p => !seen.Contains(p.Key)).OrderBy(p => p.Key))
        {
            token.ThrowIfCancellationRequested();
            // A graph resolved by the editor's key lookup need not appear in the
            // category enumeration. Prefer its live model, including unsaved edits.
            if (seen.Count % 6 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
            try
            {
                if (binding.ById(key.Family, key.Id, value.Kind) is { } registered)
                {
                    seen.Add(key);
                    Check(registered, trySaved: true);
                    continue;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                output.Add(Row("unavailable", "按资源键校验失败。" + ex.GetBaseException().Message,
                    key.Id.ToString(), value.Name, key.Family));
                continue;
            }
            if (value.Nodes == 0)
            {
                output.Add(Row("unavailable", $"资源族 {key.Family} 的图未在当前编辑器登记，存档记录也没有节点正文，不能确认是否为完整空图。", key.Id.ToString(), value.Name, key.Family));
                continue;
            }
            await Dispatcher.Yield(DispatcherPriority.Background);
            try
            {
                binding.WithSavedGraph(value, key.Id, g => Check(new(key.Family, key.Id, value.Name, g), saved: true));
                detached++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { output.Add(Row("unavailable", "存档临时只读模型加载失败。" + ex.GetBaseException().Message, key.Id.ToString(), value.Name, key.Family)); }
        }
        if (!families.SetEquals([20000, 20003, 20004, 20005])) output.Add(Row("unavailable", "当前编辑器的风险资源族与当前校验器登记的图族不一致。"));
        bool complete = !output.Any(r => r.Status == "unavailable");
        if(OnlineSession.Enabled && OnlineSession.LevelPath==null)
            output.Add(Row("info",$"已检查 WPF 中可读取的 {valid} 张图，命中 {hits} 张。没有同关卡存档用于核对完整性。"));
        else if (complete && seen.Count == 0 && detached == 0)
            output.Add(Row("info", "当前关卡在四个适用资源族中均没有节点图。"));
        else
            output.Add(Row(complete && hits == 0 ? "passed" : "info",
                $"已完整检查 {valid} 张节点图，命中 {hits} 张。当前存档含 {manifest.Count} 张适用节点图。" +
                (detached > 0 ? $"其中 {detached} 张由存档临时加载。" : "")));
        return output;
    }
}
