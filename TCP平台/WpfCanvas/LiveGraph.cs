using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using static EditorCommands;
using static GraphValidationManifest;

// Read-only dispatcher operations. Use the tab already displayed by WPF, never the
// last saved .gil or the first entry in the resource registry.
internal static class LiveGraph
{
    internal readonly record struct GraphKey(string Family, string Id, string Kind);
    internal readonly record struct Document(string Family, string Id, bool Compound, GraphKey Working);
    internal sealed record Target(object Canvas, Document Document, string Token, bool Focused, bool Active);

    private static object? FieldOf(object owner, string binding) =>
        owner.GetType().GetField(EditorProfile.Get(binding), Instance)?.GetValue(owner);

    private static GraphKey ReadKey(object model)
    {
        var key = Call(model, EditorProfile.Get("canvasKeyGetter"))
            ?? throw new InvalidOperationException("画布尚未关联资源键");
        return new GraphKey(Call(key, EditorProfile.Get("keyFamily"))!.ToString()!,
            Property(key, "id").ToString()!, Call(key, EditorProfile.Get("keyKind"))!.ToString()!);
    }

    internal static Document Identity(object canvas)
    {
        var graph = FieldOf(canvas, "graphField") ?? throw new InvalidOperationException("画布尚未加载节点图");
        var working = ReadKey(graph);
        var definition = FieldOf(canvas, "compoundGraphField");
        if (definition == null) return new(working.Family, working.Id, false, working);

        // CN 7.3 H9XwhaxOdCBJ9fO7Wqkr.riixO4lIi8J retains the original
        // definition separately from the editable clone and its 21004 draft.
        var tabType = canvas.GetType().Assembly.GetType(EditorProfile.Get("compoundTab"), true)!;
        var tab = canvas.GetType().GetMethod(EditorProfile.Get("ancestor"), Instance)?
            .MakeGenericMethod(tabType).Invoke(canvas, null);
        var source = tab == null ? null : Call(tab, EditorProfile.Get("sourceCompound"));
        var key = ReadKey(source ?? definition);
        return new(key.Family, key.Id, true, working);
    }

    internal static Target Current(JsonElement args)
    {
        string? token = Text(args,"canvas"), family = Text(args,"family"), id = Text(args,"id");
        bool? compound = args.TryGetProperty("compound",out var flag) ? flag.GetBoolean() : null;
        if ((family == null) != (id == null)) throw new ArgumentException("family 和 id 须同时提供");
        if (family != null && compound == null) compound = false;
        var targets = Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Roots)
            .Where(v => FieldOf(v.DataContext, "graphField") != null)
            .GroupBy(v => v.DataContext, ReferenceEqualityComparer.Instance)
            .Where(g => token == null || token == CanvasSelection.Token(g.Key))
            .Select(g => new Target(g.Key, Identity(g.Key), CanvasSelection.Token(g.Key),
                g.Any(v => v.IsKeyboardFocusWithin), g.Any(v => Window.GetWindow(v)?.IsActive == true)))
            .Where(t => (family == null || (family == t.Document.Family && id == t.Document.Id)) &&
                (!compound.HasValue || compound.Value == t.Document.Compound)).ToArray();
        if (targets.Length == 0)
            throw new InvalidOperationException("没有匹配的可见节点图。请先用 ui.open 打开目标页，或重新查询可见画布。");
        if (targets.Length == 1) return targets[0];
        var focused = targets.Where(t => t.Focused).ToArray();
        if (focused.Length == 1) return focused[0];
        var active = targets.Where(t => t.Active).ToArray();
        if (active.Length == 1) return active[0];
        throw new InvalidOperationException("有多个可见画布，请用 canvas 标识指定目标。");
    }

    internal static async Task<object> Query(string action, JsonElement args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = Current(args);
        var canvas = target.Canvas;
        var key = target.Document;
        var graph = FieldOf(canvas, "graphField")!;
        var nodes = Collection(canvas, "vmNodes").ToDictionary(n => (uint)Property(n,"id"));
        if (action == "graph.comment.read") return CanvasComments.Execute("graph.comment.list", canvas, nodes, args);
        var selected = CanvasSelection.Selected(canvas);
        var result = new JsonObject
        {
            ["family"] = key.Family, ["id"] = key.Id, ["compound"] = key.Compound,
            ["canvas"] = target.Token, ["name"] = Property(Property(graph,"name"), "Value").ToString(),
            ["nodeCount"] = nodes.Count, ["selected"] = JsonSerializer.SerializeToNode(selected),
            ["workingGraph"] = new JsonObject { ["family"] = key.Working.Family, ["id"] = key.Working.Id, ["kind"] = key.Working.Kind }
        };
        if (action == "graph.current") return result;
        if (action == "graph.capture" && Text(args,"destination") is string path)
        {
            await CapturePng(target, path, result, token);
            return result;
        }
        var bytes = GraphExport.Serialize(graph, FieldOf(canvas, "compoundGraphField"));
        result["bytes"] = bytes.Length;
        result["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (action == "graph.capture")
        {
            // This is the inner native graph message, not the enclosing GIL row.
            result["nativeGraphBase64"] = Convert.ToBase64String(bytes);
            return result;
        }
        Inspect(bytes, nodes, args, result, token);
        return result;
    }

    private static async Task CapturePng(Target target, string path, JsonObject result, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png",StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Contains(':'))
            throw new ArgumentException("请指定完整的 PNG 文件路径");
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("导出目标已存在");
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var size = await GraphPicture.Write(stream, target.Canvas);
                result["width"] = size.Width;
                result["height"] = size.Height;
                result["bytes"] = stream.Length;
                stream.Position = 0;
                result["sha256"] = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
            }
            token.ThrowIfCancellationRequested();
            if (!Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Canvases)
                .Any(c => ReferenceEquals(c,target.Canvas) && CanvasSelection.Token(c) == target.Token))
                throw new InvalidOperationException("截图期间画布已切换");
            File.Move(tmp, path, overwrite:false);
            result["destination"] = path;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static uint Num(Field[] fields, int tag) => checked((uint)fields.FirstOrDefault(f => f.Tag == tag && f.Type == 0).Number);
    private static ReadOnlyMemory<byte> Blob(Field[] fields, int tag) => fields.FirstOrDefault(f => f.Tag == tag && f.Type == 2).Data;
    private static IEnumerable<ReadOnlyMemory<byte>> Rows(ReadOnlyMemory<byte> bytes, int tag) =>
        Fields(bytes).Where(f => f.Tag == tag && f.Type == 2).Select(f => f.Data);

    internal static void Inspect(byte[] bytes, Dictionary<uint,object> nodes, JsonElement args, JsonObject result, CancellationToken token)
    {
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 100;
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("offset 须非负，limit 须在 1 至 500 之间");
        HashSet<uint>? filter = args.TryGetProperty("nodeIds", out var ids)
            ? ids.EnumerateArray().Select(s => Id(s.GetString())).ToHashSet() : null;
        if (filter != null && !filter.IsSubsetOf(nodes.Keys)) throw new ArgumentException("当前画布中没有指定的节点");
        var page = new JsonArray();
        result["nodes"] = page;
        result["offset"] = offset;
        result["limit"] = limit;
        int total = filter?.Count ?? nodes.Count;
        result["total"] = total;
        var ordered = (filter ?? nodes.Keys.AsEnumerable()).Order().Skip(offset).Take(limit).ToArray();
        result["nextOffset"] = offset + ordered.Length < total ? offset + ordered.Length : null;
        if (ordered.Length == 0) return;
        // Decode full wire fields only for requested nodes. Native node order can
        // change between saves, so paging always uses the saved node IDs.
        var wanted = ordered.ToHashSet();
        var body = new Dictionary<uint,ReadOnlyMemory<byte>>();
        foreach (var raw in Rows(bytes,3))
        {
            token.ThrowIfCancellationRequested();
            var id = checked((uint)Fields(raw).FirstOrDefault(f => f is {Tag:1, Type:0}).Number);
            if (wanted.Contains(id)) body.Add(id,raw);
            if (body.Count == ordered.Length) break;
        }
        foreach (uint id in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (!body.TryGetValue(id, out var raw))
                throw new InvalidDataException($"原生序列化结果缺少画布节点 {id}");
            var view = nodes[id];
            var record = Fields(raw).ToArray();
            var definition = Blob(record,2);
            var key = Fields(definition).ToArray();
            page.Add(JsonSerializer.SerializeToNode(new {
                id = id.ToString(), name = view.GetType().GetProperty("name",Instance)?.GetValue(view)?.ToString() ?? "",
                position = new {x=Property(view,"xPos"), y=Property(view,"yPos")},
                definition = new {family=Num(key,2).ToString(), kind=Num(key,3).ToString(), id=Num(key,5).ToString()},
                definitionKeyBase64 = Convert.ToBase64String(definition.Span),
                pins = Pins(view, raw)
            }));
        }
    }

    private readonly record struct Port(int Kind, int Index)
    {
        internal static Port FromView(object key) =>
            new(Convert.ToInt32(FieldOf(key,"pinDirection")), Convert.ToInt32(FieldOf(key,"pinIndexField")));
        internal string Encode()
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write7BitEncodedInt(8);
            writer.Write7BitEncodedInt(Kind);
            if (Index != 0) { writer.Write7BitEncodedInt(16); writer.Write7BitEncodedInt(Index); }
            return Convert.ToBase64String(bytes.ToArray());
        }
    }

    private static object[] Pins(object view, ReadOnlyMemory<byte> raw)
    {
        // CN 7.3 Olnj1J1pUBO writes VM.index to f1 and the definition key to
        // f2. Match labels by (kind, slot), never by a shared declared index.
        var labels = new Dictionary<Port,(string? Name,Port Declared)>();
        foreach (var source in new[] { "vmInPinList","vmOutPinList","vmInParamList","vmOutParamList","vmExtraParamList" })
        {
            var list = view.GetType().GetProperty(source, Instance)?.GetValue(view);
            if (list?.GetType().GetProperty(EditorProfile.Get("pinList"),Instance)?.GetValue(list) is not IEnumerable pins) continue;
            foreach (var pin in pins.Cast<object>())
            {
                var slot = Port.FromView(Property(pin, "index"));
                if (slot.Kind == 0) continue;
                var config = Call(pin,EditorProfile.Get("pinViewDefinition"));
                var wrapper = config == null ? null : Call(config,EditorProfile.Get("pinDeclaredKey"));
                var declared = wrapper == null ? slot : Port.FromView(Property(wrapper,"Value"));
                var name = pin.GetType().GetProperty(EditorProfile.Get("pinConnectorName"),Instance)?.GetValue(pin)?.ToString();
                if (string.IsNullOrWhiteSpace(name) && config != null)
                {
                    var title = Property(config, "name");
                    name = title.GetType().GetProperty("Value",Instance)?.GetValue(title)?.ToString();
                }
                labels[slot] = (name, declared.Kind == 0 ? slot : declared);
            }
        }
        var result = new List<object>();
        foreach (var pin in Rows(raw,4))
        {
            var fields = Fields(pin).ToArray();
            var encoded = Blob(fields,1);
            var key = Fields(encoded).ToArray();
            int kind = checked((int)Num(key,1)), index = checked((int)Num(key,2));
            var declared = fields.Any(f=>f is {Tag:2,Type:2}) ? Blob(fields,2) : encoded;
            int declaredIndex = checked((int)Num(Fields(declared).ToArray(),2));
            labels.Remove(new Port(kind,index),out var label);
            var links = Rows(pin,5).Select(l => {
                var link = Fields(l).ToArray();
                var endpoint = Fields(Blob(link,2)).ToArray();
                return new {nodeId=Num(link,1).ToString(), kind=Num(endpoint,1), index=Num(endpoint,2)};
            }).ToArray();
            result.Add(new { kind, index, slotIndex=index, declaredIndex, name=label.Name, type=Num(fields,4).ToString(), links,
                pinKeyBase64=Convert.ToBase64String(encoded.Span),
                declaredKeyBase64=Convert.ToBase64String(declared.Span),
                valueBase64=fields.Any(f=>f is {Tag:3,Type:2}) ? Convert.ToBase64String(Blob(fields,3).Span) : null });
        }
        foreach (var (slot,label) in labels)
            result.Add(new {kind=slot.Kind,index=slot.Index,slotIndex=slot.Index,declaredIndex=label.Declared.Index,
                name=label.Name,viewOnly=true,pinKeyBase64=slot.Encode(),declaredKeyBase64=label.Declared.Encode()});
        return result.ToArray();
    }
}
