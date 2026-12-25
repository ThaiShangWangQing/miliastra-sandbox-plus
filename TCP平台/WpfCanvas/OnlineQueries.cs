using System.Collections;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using static EditorCommands;

// Read the live 7.3 models on their dispatcher. Never open a tab, change focus,
// refresh a pane, or invoke a native create-if-absent lookup for a missing key.
internal static class OnlineQueries
{
    internal static async Task<object> Query(string action, JsonElement args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("请提供查询参数");
        if (args.TryGetProperty("save", out _) || args.TryGetProperty("destination", out _))
            throw new ArgumentException("只读查询不接受保存或导出参数");
        return action switch
        {
            "ui.window" => new { windows = Windows() },
            "ui.selection" => new { canvases = Selection(), scope = "WPF.GraphExplorer", items = OnlineNavigation.Items() },
            "ui.windows" => new { windows = Windows(), canvases = Selection() },
            "graph.list" => Graphs(args, token),
            "graph.read" => await Read(args, token),
            "graph.comment.read" => await LiveGraph.Query(action, args, token),
            "folder.list" => Folders(args, token),
            _ => throw new ArgumentException("未知的在线查询")
        };
    }

    private static object[] Windows() => Application.Current.Windows.Cast<Window>().Select(w => new
    {
        title = w.Title, active = w.IsActive, visible = w.IsVisible,
        state = w.WindowState.ToString(), main = ReferenceEquals(w, Application.Current.MainWindow)
    }).ToArray();

    private static IEnumerable<IGrouping<object, FrameworkElement>> Visible() =>
        Application.Current.Windows.Cast<Window>().SelectMany(CanvasSelection.Roots)
            .Where(v => EditorProfile.Graph(v.DataContext) != null)
            .GroupBy(v => v.DataContext, ReferenceEqualityComparer.Instance);

    private static object[] Selection() => Visible().Select(g =>
    {
        var doc = LiveGraph.Identity(g.Key);
        return new
        {
            family = doc.Family, id = doc.Id, compound = doc.Compound, canvas = CanvasSelection.Token(g.Key),
            name = Name(EditorProfile.Graph(g.Key)!), nodeCount = Collection(g.Key, "vmNodes").Count(),
            selected = CanvasSelection.Selected(g.Key), active = g.Any(v => Window.GetWindow(v)?.IsActive == true),
            focused = g.Any(v => v.IsKeyboardFocusWithin), title = Window.GetWindow(g.First())?.Title
        };
    }).ToArray();

    // The native generic singleton getter constructs an empty model on first access.
    // Inspect the backing Lazy<T> so a request during startup cannot do that.
    internal static object Loaded(string type)
    {
        var editor = Assembly.Load("BeyondEditor");
        var model = editor.GetType(EditorProfile.Get(type), true)!;
        var holder = editor.GetType(EditorProfile.Get("onlineSingleton"), true)!.MakeGenericType(model);
        var field = EditorProfile.Get("onlineSingletonLazy");
        var lazy = holder.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
            ?? throw new MissingFieldException(holder.FullName, field);
        if (Property(lazy, "IsValueCreated") is not true)
            throw new InvalidOperationException("在线编辑器尚未载入资源，请稍后重试");
        return Property(lazy, "Value");
    }

    internal static object Field(object model, string key)
    {
        var name = EditorProfile.Get(key);
        var field = model.GetType().GetField(name, Instance) ?? throw new MissingFieldException(model.GetType().Name, name);
        return field.GetValue(model) ?? throw new InvalidOperationException("在线编辑器正在切换资源，请稍后重试");
    }

    private static IDictionary Children(object group) => (IDictionary)Field(group, "onlineRegistryChildren");

    // 10000 / family / 21001 is the ordinary graph branch. Walking the existing
    // tree includes client families omitted from the native server validation scan.
    internal static IDictionary? Families()
    {
        var root = Field(Loaded("onlineRegistry"), "onlineRegistryRoot");
        return Children(root)[10000u] is { } graphs ? Children(graphs) : null;
    }

    internal static IDictionary? Entries(object? family) =>
        family != null && Children(family)[21001u] is { } group ? (IDictionary)Field(group, "onlineRegistryEntries") : null;

    internal static string Name(object graph)
    {
        var name = Property(graph, "name");
        return name.GetType().GetProperty("Value", Instance)!.GetValue(name) as string ?? "";
    }

    internal static void CheckKey(object graph, uint family, uint id)
    {
        var key = Call(graph, EditorProfile.Get("canvasKeyGetter"))!;
        if (graph.GetType().FullName != EditorProfile.Get("graphModel") || (uint)Property(key, "id") != id ||
            (uint)Call(key, EditorProfile.Get("keyFamily"))! != family || (uint)Call(key, EditorProfile.Get("keyKind"))! != 21001)
            throw new InvalidDataException($"资源库中的图 {family}/{id} 与资源键不匹配，请稍后重试");
    }

    private static object Graphs(JsonElement args, CancellationToken token)
    {
        uint? filter = Text(args, "family") is string value ? Id(value) : null;
        var keyword = Text(args, "keyword") ?? "";
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 100;
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("offset 须非负，limit 须在 1 至 500 之间");
        var graphs = new List<object>();
        int total = 0;
        var families = Families();
        if (families != null)
        foreach (uint family in families.Keys.Cast<uint>().Order())
        {
            if (filter.HasValue && filter != family) continue;
            var entries = Entries(families[family]);
            if (entries == null) continue;
            foreach (uint id in entries.Keys.Cast<uint>().Order())
            {
                token.ThrowIfCancellationRequested();
                var model = entries[id]!;
                var name = Name(model);
                if (!name.Contains(keyword, StringComparison.OrdinalIgnoreCase) && !id.ToString().Contains(keyword)) continue;
                if (total++ < offset || graphs.Count == limit) continue;
                CheckKey(model, family, id);
                graphs.Add(new { family = family.ToString(), id = id.ToString(), kind = "21001", compound = false, name });
            }
        }
        int? nextOffset = offset + graphs.Count < total ? offset + graphs.Count : null;
        return new { source = "registry", graphs, total, offset, limit, nextOffset };
    }

    private static async Task<object> Read(JsonElement args, CancellationToken token)
    {
        if (args.TryGetProperty("compound", out var compound) && compound.GetBoolean())
            throw new ArgumentException("graph.read 仅支持普通节点图，复合图请使用可见画布查询");
        var family = Id(Text(args, "family"));
        var id = Id(Text(args, "id"));
        var target = new { family = family.ToString(), id = id.ToString(), compound = false };
        if (Visible().Select(g => LiveGraph.Identity(g.Key)).Any(d =>
                !d.Compound && d.Family == target.family && d.Id == target.id && d.Working.Kind == "21001"))
        {
            // Build fresh arguments so the capture path can never receive a destination.
            var result = (JsonObject)await LiveGraph.Query("graph.capture", JsonSerializer.SerializeToElement(target), token);
            result["source"] = "canvas";
            result["visible"] = true;
            result["kind"] = "21001";
            return result;
        }
        var graph = Entries(Families()?[family])?[id]
            ?? throw new InvalidOperationException($"在线编辑器未登记普通节点图 {family}/{id}");
        CheckKey(graph, family, id);
        var bytes = GraphExport.Serialize(graph, null);
        token.ThrowIfCancellationRequested();
        return new
        {
            target.family, target.id, target.compound, kind = "21001", source = "registry", visible = false,
            name = Name(graph), bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            nativeGraphBase64 = Convert.ToBase64String(bytes)
        };
    }

    private static object Folders(JsonElement args, CancellationToken token)
    {
        uint? filter = Text(args, "category") is string value ? Id(value) : null;
        var categories = (IDictionary)Field(Loaded("onlineFolderManager"), "onlineCategories");
        var folders = new List<object>();
        foreach (int category in categories.Keys.Cast<int>().Order())
        {
            if (filter.HasValue && filter != category) continue;
            var group = (IDictionary)Field(categories[category]!, "onlineFolders");
            foreach (uint id in group.Keys.Cast<uint>().Order())
            {
                token.ThrowIfCancellationRequested();
                var folder = group[id]!;
                var parent = folder.GetType().GetField("parent", Instance)!.GetValue(folder);
                var items = (IDictionary)Field(folder, "onlineFolderEntries");
                var entries = items.Values.Cast<object>().Select(entry => new
                {
                    page = Convert.ToUInt32(entry.GetType().GetField("itemType", Instance)!.GetValue(entry)).ToString(),
                    id = Field(entry, "onlineEntryId").ToString()
                }).ToArray();
                folders.Add(new
                {
                    category = category.ToString(), id = id.ToString(),
                    name = folder.GetType().GetField("categoryName", Instance)!.GetValue(folder) as string,
                    parentId = parent == null ? null : Field(parent, "onlineFolderId").ToString(), entries
                });
            }
        }
        return new { source = "registry", folders };
    }
}
