using System.Collections;
using System.Security.Cryptography;
using System.Text.Json;
using static EditorCommands;
using static OnlineQueries;

// 7.3 directory commands run on the existing WPF dispatcher. The native category
// owns 1011/1013; graphCodec owns the graph service's create/modifyname/delete.
// A change observed in a WPF model never establishes that the game saved a GIL.
internal static class OnlineDirectory
{
    internal static bool Handles(string action) => action is
        "folder.create" or "folder.rename" or "folder.move" or "folder.delete" or "folder.duplicate" or
        "graph.create" or "graph.rename" or "graph.duplicate" or "graph.move" or "graph.delete" or
        "script.move" or "resource.move";

    private static uint Number(JsonElement args, string key)
    {
        uint n = Id(Text(args, key));
        return n > 0 ? n : throw new ArgumentException($"{key} 必须是正整数编号");
    }

    private static string NewName(JsonElement args) => ValidateName(Text(args, "name"));

    private static string Digest(object graph) => Convert.ToHexString(SHA256.HashData(GraphExport.Serialize(graph, null)));

    private static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 30 || name.Any(char.IsControl))
            throw new ArgumentException("名称须为 1 至 30 个字符，不能含控制字符或全为空白");
        return name;
    }

    private static void Verify(JsonElement args, string? name, uint? parentId, bool deleting)
    {
        string? expected = Text(args, "expectedName");
        if (deleting && expected == null)
            throw new ArgumentException("删除前请传入刚读到的 expectedName");
        if (expected != null && name != expected ||
            Text(args, "expectedFolderId") is string folder && Id(folder) != parentId)
            throw CollaborationNotice.Conflict("名称或所属目录已变化，请重新读取实时资源。");
    }

    private static void NativeEnumCall(object model, string binding, uint ordinal, params object?[] rest)
    {
        string name = EditorProfile.Get(binding);
        var method = model.GetType().GetMethod(name, Instance) ?? throw new MissingMethodException(name);
        var type = method.GetParameters()[0].ParameterType;
        method.Invoke(model, [Enum.ToObject(type, ordinal), ..rest]);
    }

    private static uint FolderId(object folder) => (uint)Field(folder, "onlineFolderId");
    private static object? Parent(object folder) => folder.GetType().GetField("parent", Instance)!.GetValue(folder);
    private static uint? ParentId(object folder) => Parent(folder) is {} parent ? FolderId(parent) : null;
    private static string FolderName(object folder) =>
        (string?)folder.GetType().GetField("categoryName", Instance)!.GetValue(folder) ?? "";
    private static IDictionary Contents(object folder) => (IDictionary)Field(folder, "onlineFolderEntries");

    private sealed class DirectoryView(uint category)
    {
        // Re-resolve on every poll. Applying the game's 1010 can replace a whole category.
        internal object Model { get; } = ((IDictionary)Field(Loaded("onlineFolderManager"), "onlineCategories"))[checked((int)category)]
            ?? throw new InvalidOperationException($"当前会话没有载入分类 {category}");
        internal IDictionary Folders => (IDictionary)Field(Model, "onlineFolders");
        internal object Folder(uint id) => Folders[id] ?? throw new ArgumentException($"目录 {category}/{id} 不存在");
        internal object Root => Field(Model, "onlineFolderRoot");
        internal object Uncategorized => Field(Model, "onlineFolderUncategorized");

        internal object Destination(uint id, bool forFolder)
        {
            var value = Folder(id);
            if (forFolder && ReferenceEquals(value, Uncategorized)) throw new ArgumentException("未分类目录不能包含子文件夹");
            if (!forFolder && ReferenceEquals(value, Root)) throw new ArgumentException("请选择普通文件夹或未分类目录");
            return value;
        }

        internal uint? Locate(uint page, uint id)
        {
            uint? found = null;
            foreach (object folder in Folders.Values)
            foreach (object item in Contents(folder).Values)
            {
                if ((uint)Field(item, "onlineEntryId") != id ||
                    Convert.ToUInt32(item.GetType().GetField("itemType", Instance)!.GetValue(item)) != page) continue;
                if (found != null) throw new InvalidOperationException($"资源 {page}/{id} 有多个目录引用，请先核实");
                found = FolderId(folder);
            }
            return found;
        }
    }

    private static void CheckParent(DirectoryView view, object parent, object? moving, string name)
    {
        var seen = new HashSet<uint>();
        for (object? current = parent; current != null; current = Parent(current))
        {
            if (ReferenceEquals(current, moving) || !seen.Add(FolderId(current)))
                throw new ArgumentException("目录不能移入自身或其子目录");
        }
        if (view.Folders.Values.Cast<object>().Any(row => !ReferenceEquals(row, moving)
            && ReferenceEquals(Parent(row), parent) && FolderName(row) == name))
            throw new ArgumentException("目标目录下已有同名文件夹");
    }

    private static bool EditFolder(string action, JsonElement args, DirectoryView view, ref uint id, out string name, out uint parent)
    {
        if (action == "folder.create")
        {
            parent = Number(args, "parentId");
            name = NewName(args);
            var target = view.Destination(parent, true);
            CheckParent(view, target, null, name);
            var created = Call(view.Model, EditorProfile.Get("onlineCreateFolder"), name, target, -1, false)
                ?? throw new InvalidOperationException("WPF 未创建文件夹");
            id = FolderId(created);
            return true;
        }
        var folder = view.Folder(id);
        if (ReferenceEquals(folder, view.Root) || ReferenceEquals(folder, view.Uncategorized) || Parent(folder) == null)
            throw new ArgumentException("系统根目录和未分类目录不可更改");
        var oldName = FolderName(folder);
        name = oldName;
        var oldParent = Parent(folder)!;
        parent = FolderId(oldParent);
        Verify(args, oldName, parent, action == "folder.delete");
        object? accepted;
        if (action == "folder.delete")
        {
            // The native delete command can also relocate descendants. A single
            // delete must never silently move somebody else's work.
            if (Contents(folder).Count != 0 || view.Folders.Values.Cast<object>().Any(f => ReferenceEquals(Parent(f),folder)))
                throw CollaborationNotice.Conflict("仅允许删除空文件夹，请先核实目录内容。");
            accepted = Call(view.Model, EditorProfile.Get("onlineDeleteFolder"), id);
        }
        else if (action == "folder.rename")
        {
            name = NewName(args);
            if (name == oldName) return false;
            CheckParent(view, oldParent, folder, name);
            accepted = Call(view.Model, EditorProfile.Get("onlineRenameFolder"), id, name, false);
        }
        else
        {
            if (Text(args, "name") is string supplied && supplied != oldName)
                throw new ArgumentException("移动目录时保留原名，请另外执行 folder.rename");
            parent = Number(args, "parentId");
            var target = view.Destination(parent, true);
            if (ReferenceEquals(target, oldParent)) return false;
            CheckParent(view, target, folder, oldName);
            accepted = Call(view.Model, EditorProfile.Get("onlineMoveFolder"), id, target, false);
        }
        if (accepted is not true) throw new InvalidOperationException("WPF 拒绝了目录操作");
        return true;
    }

    private static IDictionary Graphs(uint family) => Entries(Families()?[family]) ?? new Hashtable();

    private static object SourceGraph(string action, JsonElement args, uint family, uint id)
    {
        var graph = Graphs(family)[id] ?? throw new InvalidOperationException($"节点图 {family}/{id} 不存在");
        CheckKey(graph, family, id);
        foreach (var canvas in LiveRefresh.OpenCanvases().Distinct(ReferenceEqualityComparer.Instance))
        {
            if (EditorProfile.Graph(canvas) is not {} draft) continue;
            var key = LiveGraph.Identity(canvas);
            if (key.Compound || key.Family != family.ToString() || key.Id != id.ToString()) continue;
            if (action is "graph.delete" or "graph.rename")
                throw CollaborationNotice.Conflict("节点图有打开的页签，请先核实草稿并关闭该图再删除或改名。");
            if (action == "graph.duplicate" || args.TryGetProperty("expectedGraphSha256", out _))
            {
                CheckKey(draft, family, id);
                graph = draft;
            }
        }
        if (Text(args, "expectedGraphSha256") is string expected &&
            !expected.Equals(Digest(graph), StringComparison.OrdinalIgnoreCase))
            throw CollaborationNotice.Conflict("节点图正文已经变化，请重新读取 graph.read。");
        return graph;
    }

    private sealed record CopyItem(uint Id, uint Parent, string Name, uint Family = 0, string? Digest = null);

    // A folder has no atomic native clone command. Resolve the entire source
    // tree before the first edit. The plan contains IDs and hashes, never WPF
    // objects that might become stale after a callback replaces the registry.
    private static List<CopyItem> Plan(DirectoryView view, uint source, uint category, CancellationToken token)
    {
        var result = new List<CopyItem>();
        var children = view.Folders.Values.Cast<object>().ToLookup(ParentId);
        var seen = new HashSet<uint>();
        var queue = new Queue<uint>();
        var empty = JsonSerializer.SerializeToElement(new { });
        queue.Enqueue(source);
        while (queue.TryDequeue(out var id))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(id)) throw new ArgumentException("目录存在循环或重复引用");
            var folder = view.Folder(id);
            uint parent = ParentId(folder) ?? throw new ArgumentException("不能复制系统根目录或未分类目录");
            string name = FolderName(folder);
            if (id != source) ValidateName(name);
            result.Add(new(id, parent, name));
            var names = new HashSet<string>();
            foreach (var child in children[id])
            {
                if (!names.Add(FolderName(child))) throw new ArgumentException("同级子目录重名，无法安全复制");
                queue.Enqueue(FolderId(child));
            }
            foreach (object row in Contents(folder).Values)
            {
                token.ThrowIfCancellationRequested();
                uint page = Convert.ToUInt32(row.GetType().GetField("itemType", Instance)!.GetValue(row));
                uint family = checked((uint)GraphFamilies.FromPage(page));
                uint graph = (uint)Field(row, "onlineEntryId");
                if (family == 0 || GraphFamilies.Directory(family).Category != category || view.Locate(page, graph) != id)
                    throw new ArgumentException($"文件夹内存在不支持的资源或目录引用 {page}/{graph}");
                var model = SourceGraph("graph.duplicate", empty, family, graph);
                result.Add(new(graph, id, ValidateName(Name(model)), family, Digest(model)));
            }
        }
        return result;
    }

    private static async Task<object> Duplicate(JsonElement args, uint category, uint source, DirectoryView view,
        OnlineSession.Current session, CancellationToken token)
    {
        if (!GraphFamilies.IsGraphCategory(category))
            throw new ArgumentException("文件夹复制仅适用于普通节点图目录，客户端脚本需要独立的路径映射");
        var folder = view.Folder(source);
        uint parent = Number(args, "parentId");
        string name = NewName(args);
        Verify(args, FolderName(folder), ParentId(folder), false);
        CheckParent(view, view.Destination(parent, true), folder, name);
        if (ParentId(folder) == parent && FolderName(folder) == name)
            throw new ArgumentException("复制到原目录时请为副本指定新名称");
        var plan = Plan(view, source, category, token);
        var mapped = new Dictionary<uint, (uint Id, string Name, uint Parent)>();
        var items = new List<object>();
        object? failed = null;
        string? error = null;
        bool submitted = false;
        long started = Environment.TickCount64;
        foreach (var item in plan)
        {
            bool directory = item.Family == 0;
            bool root = directory && item.Id == source;
            string operation = directory ? "folder.create" : "graph.duplicate";
            uint destination = root ? parent : mapped[item.Parent].Id;
            string label = root ? name : item.Name;
            bool invoked = false;
            JsonElement? reply = null;
            try
            {
                if (token.IsCancellationRequested || Environment.TickCount64 - started > 65_000)
                    throw new InvalidOperationException("已接近请求时限，停止复制，请核对已有副本");
                if (OnlineSession.Read()?.Token != session.Token)
                    throw new InvalidOperationException("复制过程中切换了关卡");
                OnlineCanvasEdits.RequireEditable();
                var current = new DirectoryView(category);
                if (!root)
                {
                    var expected = mapped[item.Parent];
                    var target = current.Folder(expected.Id);
                    if (FolderName(target) != expected.Name || ParentId(target) != expected.Parent)
                        throw new InvalidOperationException("新建的目标目录已变化");
                }
                if (directory)
                {
                    var from = current.Folder(item.Id);
                    if (FolderName(from) != item.Name || ParentId(from) != item.Parent)
                        throw new InvalidOperationException("源目录已变化");
                }
                var request = directory
                    ? JsonSerializer.SerializeToElement(new { category = category.ToString(), parentId = destination.ToString(), name = label })
                    : JsonSerializer.SerializeToElement(new { family = item.Family.ToString(), id = item.Id.ToString(),
                        name = label, folderId = destination.ToString(), expectedName = item.Name,
                        expectedGraphSha256 = item.Digest, expectedFolderId = item.Parent.ToString() });
                invoked = true;
                var status = JsonSerializer.SerializeToElement(await Invoke(operation, request, token));
                reply = status;
                if (!status.GetProperty("observed").GetBoolean())
                    throw new InvalidOperationException("未能观察到新增项，请先重新读取目录，避免重复提交");
                uint fresh = Number(status, "id");
                if (directory) mapped.Add(item.Id, (fresh, label, destination));
                submitted = true;
                items.Add(new { operation, source = item.Id.ToString(), family = directory ? null : item.Family.ToString(),
                    name = label, id = fresh.ToString(), parentId = destination.ToString() });
            }
            catch (Exception ex)
            {
                failed = new { operation, source = item.Id.ToString(), name = label, parentId = destination.ToString(),
                    submissionUncertain = invoked && reply == null, reply };
                submitted |= reply?.GetProperty("submitted").GetBoolean() == true;
                error = ex.GetBaseException().Message;
                break;
            }
        }
        return new { action = "folder.duplicate", category = category.ToString(), name, parentId = parent.ToString(),
            id = mapped.TryGetValue(source, out var rootCopy) ? rootCopy.Id.ToString() : null,
            submitted, observed = failed == null, complete = failed == null, partial = failed != null && items.Count > 0,
            saved = false, total = plan.Count, items, failed,
            detail = error ?? "已在 WPF 中逐项核对目录和节点图副本。关卡落盘由游戏负责。" };
    }

    internal static async Task<object> Invoke(string action, JsonElement args, CancellationToken token)
    {
        if (!Handles(action) || args.ValueKind != JsonValueKind.Object ||
            args.TryGetProperty("recordBase64", out _) || args.TryGetProperty("save", out _))
            throw new ArgumentException("不支持该目录操作或参数");
        var session = OnlineSession.Read() ?? throw new InvalidOperationException("当前没有在线关卡");
        token.ThrowIfCancellationRequested();

        bool folder = action.StartsWith("folder.", StringComparison.Ordinal);
        bool adding = action is "graph.create" or "graph.duplicate";
        bool moving = action is "graph.move" or "resource.move" or "script.move";
        bool deleting = action is "graph.delete" or "folder.delete";
        uint id = action is "graph.create" or "folder.create" ? 0 : Number(args, "id");
        uint family = 0, page = 0, category;
        if (folder || action == "resource.move")
        {
            category = Number(args, "category");
            if (!GraphFamilies.IsGraphCategory(category) && category != 69)
                throw new ArgumentException("目录编辑仅支持节点图和客户端脚本分类");
            if (!folder)
            {
                page = Number(args, "page");
                family = checked((uint)GraphFamilies.FromPage(page));
                if (family == 0 ? category != 69 || page != 7900 : GraphFamilies.Directory(family).Category != category)
                    throw new ArgumentException("资源页与分类不一致");
            }
        }
        else if (action == "script.move")
        {
            category = 69;
            page = 7900;
        }
        else
        {
            family = Number(args, "family");
            var binding = GraphFamilies.Directory(family);
            category = checked((uint)binding.Category);
            page = checked((uint)binding.Page);
        }

        var view = new DirectoryView(category);
        if (action == "folder.duplicate") return await Duplicate(args, category, id, view, session, token);
        bool submitted = true;
        uint destination = 0;
        string? name = null;
        HashSet<uint>? prior = null;
        if (folder)
        {
            submitted = EditFolder(action, args, view, ref id, out name, out destination);
        }
        else
        {
            object? source = id != 0 && family != 0 ? SourceGraph(action, args, family, id) : null;
            uint? previous = id == 0 ? null : view.Locate(page, id);
            if (id != 0 && previous == null) throw new InvalidOperationException("资源缺少对应目录引用，请先检查分类和编号");
            if (source != null) name = Name(source);
            else if (family == 0) name = OnlineScripts.NameForMove(id);
            Verify(args, name, previous, deleting);
            if (moving || adding)
            {
                destination = Number(args, "folderId");
                view.Destination(destination, false);
            }
            else destination = previous!.Value;
            if (moving)
            {
                submitted = destination != previous;
                if (submitted) NativeEnumCall(view.Model, "onlineMoveEntry", page, id, destination);
            }
            else
            {
                var codec = Loaded("graphCodec");
                if (adding)
                {
                    name = NewName(args);
                    prior = Graphs(family).Keys.Cast<uint>().ToHashSet();
                    NativeEnumCall(codec, "onlineCreateGraph", family, name, destination, source);
                    id = 0; // Only the game may assign an ID, even for a copy.
                }
                else if (deleting)
                    NativeEnumCall(codec, "onlineDeleteGraph", family, id);
                else
                {
                    var next = NewName(args);
                    submitted = name != next;
                    name = next;
                    if (submitted) Call(codec, EditorProfile.Get("onlineRenameGraph"), source, name);
                }
            }
        }

        // Exactly one submission. Poll for a matching live update without blocking
        // incoming TCP callbacks. Do not infer a created ID from the highest key.
        bool observed = !submitted;
        bool categoryReloaded = false;
        if (submitted)
        {
            for (int i = 0; i < 50; ++i)
            {
                await Task.Delay(100, token);
                if (OnlineSession.Read()?.Token != session.Token)
                    throw new InvalidOperationException("请求已提交，但关卡已切换。请重新查询，不要重复提交。");
                var current = new DirectoryView(category);
                categoryReloaded = !ReferenceEquals(current.Model, view.Model);
                if (folder)
                {
                    var row = current.Folders[id];
                    observed = deleting ? row == null : row != null && FolderName(row) == name && ParentId(row) == destination;
                }
                else if (moving) observed = current.Locate(page, id) == destination;
                else if (adding)
                {
                    var graphs = Graphs(family);
                    var matches = graphs.Keys.Cast<uint>().Where(k => !prior!.Contains(k)
                        && Name(graphs[k]!) == name && current.Locate(page, k) == destination).Take(2).ToArray();
                    if (matches.Length == 1)
                    {
                        id = matches[0];
                        observed = true;
                    }
                }
                else
                {
                    var row = Graphs(family)[id];
                    observed = deleting ? row == null && current.Locate(page, id) == null
                        : row != null && Name(row) == name;
                }
                // 1013 updates the local object optimistically. Give the incoming
                // 1010 a chance to replace it before issuing a dependent request.
                if (observed && (!folder || categoryReloaded || i >= 9)) break;
            }
        }
        return new
        {
            action, submitted, observed, categoryReloaded, saved = false,
            id = id == 0 ? null : id.ToString(), name, category = category.ToString(),
            family = family == 0 ? null : family.ToString(), page = page == 0 ? null : page.ToString(),
            parentId = folder ? destination.ToString() : null, folderId = folder ? null : destination.ToString(),
            detail = observed ? "已核实 WPF 当前模型，关卡落盘由游戏负责。" :
                "原生方法已调用，尚未观察到预期更新。请重新查询实时目录和图列表，不要重复提交。"
        };
    }
}
