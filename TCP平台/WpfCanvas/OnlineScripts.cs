using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using static EditorCommands;
using static OnlineQueries;

// All editor objects and callbacks stay on the dispatcher. Do not put file
// contents in a script model: 7.3 exposes name and path, not a source editor.
internal static class OnlineScripts
{
    internal static bool Handles(string action) => action is
        "script.list" or "script.get" or "script.create" or "script.rename" or
        "script.path" or "script.delete" or "script.reload" or "script.write" or
        "debug.watch.live" or "debug.watch.set";

    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed record Script(uint Id, string Name, string Path, uint? Folder, object Model)
    {
        internal object Describe() => new
        {
            id = Id.ToString(), name = Name, path = Path, folderId = Folder?.ToString(),
            category = "69", page = "7900"
        };
    }

    // 1017 script documents are registered under 10008 / 24000 / script id.
    // 1010 supplies the (separate) folder association under 69 / 7900.
    private static Dictionary<uint, Script> Scripts(out object? category, out Dictionary<uint, uint?> locations)
    {
        category = ((IDictionary)Field(Loaded("onlineFolderManager"), "onlineCategories"))[69];
        locations = new();
        if (category != null)
        foreach (object folder in ((IDictionary)Field(category, "onlineFolders")).Values)
        foreach (object entry in ((IDictionary)Field(folder, "onlineFolderEntries")).Values)
        {
            if (Convert.ToUInt32(entry.GetType().GetField("itemType", Instance)!.GetValue(entry)) != 7900) continue;
            uint id = (uint)Field(entry, "onlineEntryId");
            if (!locations.TryAdd(id, (uint)Field(folder, "onlineFolderId"))) locations[id] = null;
        }
        var all = new Dictionary<uint, Script>();
        var root = Field(Loaded("onlineRegistry"), "onlineRegistryRoot");
        if (((IDictionary)Field(root, "onlineRegistryChildren"))[10008u] is not { } group) return all;
        foreach (object family in ((IDictionary)Field(group, "onlineRegistryChildren")).Values)
        {
            var items = (IDictionary)Field(family, "onlineRegistryEntries");
            foreach (uint slot in items.Keys)
            {
                object model = items[slot]!;
                if (model.GetType().FullName != EditorProfile.Get("onlineScriptModel")) continue;
                // The script resource key, not a view-specific display number
                // or the owning dictionary's slot, carries the service ID.
                var key = Call(model, EditorProfile.Get("canvasKeyGetter"))!;
                uint id = (uint)Property(key, "id");
                if (id == 0) continue;
                if (id != slot && locations.ContainsKey(slot) && !locations.ContainsKey(id))
                    throw new InvalidOperationException($"脚本登记项 {slot} 和资源键 {id} 不一致，请等待同步。");
                var path = Property(model, "path");
                var value = path.GetType().GetProperty("Value", Instance)!.GetValue(path) as string ?? "";
                if (!all.TryAdd(id, new(id, Name(model), value, locations.GetValueOrDefault(id), model)))
                    throw new InvalidOperationException("多份脚本共用编号，无法安全定位");
            }
        }
        return all;
    }

    internal static string NameForMove(uint id) => Scripts(out _, out _).GetValueOrDefault(id) is { Folder: not null } row
        ? row.Name : throw new InvalidOperationException("脚本不存在或没有唯一目录引用，请重新读取 script.list。");

    private static string NewName(JsonElement args)
    {
        string? name = Text(args, "name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 30 || name.Any(char.IsControl))
            throw new ArgumentException("脚本名称须为 1 至 30 个字符，不能含控制字符或全为空白");
        return name;
    }

    private static uint Number(JsonElement args, string key) => Id(Text(args, key)) is > 0 and var id
        ? id : throw new ArgumentException($"{key} 必须为正整数编号");

    // A binding can refer only to an existing level file. Only script.write
    // may replace its text, and it never accepts a caller-supplied path.
    private static string LuaPath(OnlineSession.Current session, string raw)
    {
        if (raw.Length == 0) return "";
        if (session.FileName == null)
            throw new InvalidOperationException("未匹配当前关卡的外部脚本目录");
        string relative = raw.Replace('\\', '/');
        var parts = relative.Split('/');
        if (Path.IsPathRooted(relative) || parts.Any(s => s is "" or "." or ".." ||
             s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.EndsWith('.') || s.EndsWith(' ')) ||
             !Path.GetExtension(relative).Equals(".lua", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请指定本关卡 external_lua_file 下的 .lua 相对路径");
        string root = Path.Combine(Path.GetDirectoryName(session.FileName)!, "external_lua_file");
        string path = Path.GetFullPath(relative, root);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path))
            throw new ArgumentException("关卡脚本不存在或路径无效");
        for (FileSystemInfo? p = new FileInfo(path); p != null; p = Directory.GetParent(p.FullName))
            if (p.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("脚本路径不能经过链接或目录联接");
        return relative;
    }

    private const int MaxSourceBytes = 4 * 1024 * 1024;
    private static readonly Encoding[] Encodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true)
    ];

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // A script is a regular file in the session's existing external_lua_file.
    // Pin every directory against rename while opening and replacing by name.
    private sealed class LocalFile : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoData
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        private readonly List<SafeFileHandle> locks = new();
        private readonly string level, path;
        private readonly SafeFileHandle original;
        private readonly FileInfoData identity;
        internal readonly byte[] Bytes;
        internal readonly Encoding Codec;
        internal readonly string Source;
        internal readonly string Sha256;

        private static SafeFileHandle Open(string name, bool folder, out FileInfoData data)
        {
            const uint existing = 3, noFollow = 0x00200000, backupSemantics = 0x02000000;
            var h = CreateFileW(name, folder ? 0u : 0x80000000u,
                folder ? FileShare.ReadWrite : FileShare.Read | FileShare.Delete, IntPtr.Zero, existing,
                noFollow | (folder ? backupSemantics : 0u), IntPtr.Zero);
            try
            {
                if (h.IsInvalid || !GetFileInformationByHandle(h, out data))
                    throw new IOException("无法独占核对脚本位置或文件，请检查权限或等待其他编辑器完成写入。");
                if (data.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    data.Attributes.HasFlag(FileAttributes.Directory) != folder || !folder && data.Links != 1)
                    throw new IOException("不允许目录联接、重解析点、硬链接或非常规脚本文件。");
                if (!folder)
                {
                    var canonical = new StringBuilder(32768);
                    uint count = GetFinalPathNameByHandleW(h, canonical, (uint)canonical.Capacity, 0);
                    if (count == 0 || count >= canonical.Capacity ||
                        !canonical.ToString().Equals(@"\\?\" + name, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("脚本路径与实际文件位置不一致。");
                }
                return h;
            }
            catch { h.Dispose(); throw; }
        }

        internal LocalFile(OnlineSession.Current session, string link)
        {
            if (link.Length == 0)
                throw new InvalidOperationException("此脚本没有绑定外部文件。在线 WPF 不支持直接改写 GIL 内联源码。");
            string relative = LuaPath(session, link);
            level = Path.GetDirectoryName(session.FileName!)!;
            path = Path.GetFullPath(relative, Path.Combine(level, "external_lua_file"));
            if (!Path.IsPathFullyQualified(level) || level.StartsWith(@"\\", StringComparison.Ordinal))
                throw new IOException("仅支持本机当前关卡的外部脚本。");
            try
            {
                Stack<string> parents = new();
                for (var p = Directory.GetParent(path); p?.Parent != null; p = p.Parent) parents.Push(p.FullName);
                foreach (var directory in parents) locks.Add(Open(directory, true, out _));
                original = Open(path, false, out identity);
                locks.Add(original);
                Bytes = Read(original);
                Sha256 = Hash(Bytes);
                Codec = Encodings.FirstOrDefault(e => Bytes.AsSpan().StartsWith(e.GetPreamble())) ?? new UTF8Encoding(false, true);
                Source = Codec.GetString(Bytes.AsSpan(Codec.GetPreamble().Length));
                if (Source.Contains('\0')) throw new InvalidDataException("脚本包含空字符，无法按文本编辑。");
            }
            catch { Dispose(); throw; }
        }

        private static byte[] Read(SafeFileHandle h)
        {
            long size = RandomAccess.GetLength(h);
            if (size > MaxSourceBytes) throw new InvalidDataException("外部脚本文本超过在线单次读写上限 4 MiB。");
            var bytes = new byte[(int)size];
            int n = 0;
            while (n < size)
            {
                int count = RandomAccess.Read(h, bytes.AsSpan(n), n);
                if (count == 0) throw new EndOfStreamException("读取期间脚本已变化。");
                n += count;
            }
            return bytes;
        }

        internal object Save(uint id, string text, string expected, CancellationToken token)
        {
            if (!string.Equals(expected, Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("EDIT_CONFLICT 外部脚本已变化，请重新获取 script.get。");
            if (text.Contains('\0') || text.StartsWith('\uFEFF'))
                throw new ArgumentException("请传不含 BOM 和空字符的脚本文本，原有编码及 BOM 由编辑器保留。");
            if (Codec.GetByteCount(text) + Codec.GetPreamble().Length > MaxSourceBytes)
                throw new InvalidDataException("外部脚本文本超过在线单次读写上限 4 MiB。");
            byte[] next = [.. Codec.GetPreamble(), .. Codec.GetBytes(text)];
            bool changed = !next.AsSpan().SequenceEqual(Bytes);
            string? backup = null;
            if (changed)
            {
                var store = Path.Combine(level, "TCP平台备份");
                Directory.CreateDirectory(store);
                locks.Add(Open(store, true, out _));
                var stamp = $"script-{id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
                backup = Path.Combine(store, stamp + ".lua.bak");
                var stage = Path.Combine(Path.GetDirectoryName(path)!, stamp + ".tmp");
                bool staged = false;
                try
                {
                    using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        staged = true;
                        output.Write(next);
                        output.Flush(true);
                    }
                    using (var temp = Open(stage, false, out _))
                        if (!Read(temp).AsSpan().SequenceEqual(next))
                            throw new IOException("临时文件校验失败。");
                    using var target = Open(path, false, out var current);
                    if (identity.Volume != current.Volume || identity.IndexHigh != current.IndexHigh ||
                        identity.IndexLow != current.IndexLow || !Read(target).AsSpan().SequenceEqual(Bytes))
                        throw new IOException("EDIT_CONFLICT 替换前脚本文件已发生变化，已取消写入。");
                    token.ThrowIfCancellationRequested();
                    File.Replace(stage, path, backup);
                    staged = false;
                    using var updated = Open(path, false, out _);
                    using var previous = Open(backup, false, out _);
                    if (!Read(updated).AsSpan().SequenceEqual(next) || !Read(previous).AsSpan().SequenceEqual(Bytes))
                        throw new IOException($"文件已替换，回读结果不一致。请检查备份 {Path.GetFileName(backup)}。");
                }
                finally { if (staged) File.Delete(stage); }
            }
            return new { action = "script.write", id = id.ToString(), changed, externalFileSaved = true,
                submitted = false, observed = true, saved = false, sourceSha256 = Hash(next), previousSha256 = Sha256,
                backup = backup == null ? null : Path.GetRelativePath(level, backup).Replace('\\', '/'),
                detail = "仅核对外部 Lua 文件。未执行脚本、未请求原生同步，未保存关卡。" };
        }

        public void Dispose()
        {
            foreach (var h in locks) h.Dispose();
            locks.Clear();
        }
    }

    private static object ReadScript(OnlineSession.Current session, Script row)
    {
        string? source = null, sourceSha256 = null, encoding = null, reason = null;
        bool bom = false;
        try
        {
            using var file = new LocalFile(session, row.Path);
            source = file.Source;
            sourceSha256 = file.Sha256;
            encoding = file.Codec.WebName;
            bom = file.Codec.GetPreamble().Length != 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException) { reason = ex.Message; }
        return new { id = row.Id.ToString(), name = row.Name, path = row.Path, folderId = row.Folder?.ToString(),
            category = "69", page = "7900", source, sourceSha256, encoding, bom, sourceAvailable = source != null,
            sourceOrigin = source == null ? null : "external_lua_file", reason };
    }

    // These are the exact 7.3 delegates invoked by the resource row's rename
    // and link/unlink commands. Both take (codec, script ID, string).
    private static void SetText(object codec, string binding, uint id, string value)
    {
        var parts = EditorProfile.Get(binding).Split('/');
        var type = codec.GetType().Assembly.GetType(parts[0], true)!;
        var edit = (Delegate)type.GetField(parts[1], Static)!.GetValue(null)!;
        edit.DynamicInvoke(codec, id, value);
    }

    private static void CheckSession(OnlineSession.Current session)
    {
        if (OnlineSession.Read() != session)
            throw new InvalidOperationException("会话或关卡已变化，请重新查看操作结果，不要重复提交。");
    }

    internal static async Task<object> Invoke(string action, JsonElement args, CancellationToken token)
    {
        if (!Handles(action) || args.ValueKind != JsonValueKind.Object || args.TryGetProperty("save", out _) ||
            (action != "script.write" && args.TryGetProperty("source", out _)) || args.TryGetProperty("destination", out _) ||
            (action != "script.path" && args.TryGetProperty("path", out _)))
            throw new ArgumentException("不支持的脚本或监听操作参数");
        token.ThrowIfCancellationRequested();
        var session = OnlineSession.Read() ?? throw new InvalidOperationException("请先连接在线关卡");
        if (action is "debug.watch.live" or "debug.watch.set")
            return await Watch(action, args, session, token);
        var before = Scripts(out var category, out _);
        if (action == "script.list")
        {
            int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
            int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 100;
            if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("请检查分页参数");
            var scripts = before.Values.OrderBy(s => s.Id).Skip(offset).Take(limit).Select(s => s.Describe()).ToArray();
            int? nextOffset = offset + scripts.Length < before.Count ? offset + scripts.Length : null;
            return new { scripts, total = before.Count, offset, limit, nextOffset };
        }
        uint id = action == "script.create" ? 0 : Number(args, "id");
        var row = before.GetValueOrDefault(id);
        if (id != 0 && row == null) throw new ArgumentException("未找到对应的在线脚本");
        if (action == "script.get") return ReadScript(session, row!);
        if (row != null && row.Folder == null) throw new InvalidOperationException("脚本没有唯一的目录引用");
        if (action == "script.delete" && Text(args, "expectedName") == null)
            throw new ArgumentException("删除脚本前请传入刚读取的 expectedName");
        if (Text(args, "expectedName") is string prev && prev != row?.Name ||
            Text(args, "expectedPath") is string link && link != row?.Path)
            throw CollaborationNotice.Conflict("脚本名称或路径已变化，请先重新读取该脚本。");

        uint folder = row?.Folder ?? Number(args, "folderId");
        string name = action is "script.create" or "script.rename" ? NewName(args) : row!.Name;
        string path = row?.Path ?? "";
        if (action is "script.create" or "script.rename" && before.Values.Any(s => s.Id != id && s.Name == name))
            throw new ArgumentException("脚本名称已存在");
        OnlineCanvasEdits.RequireEditable();
        object codec = Loaded("graphCodec");
        bool submitted = true;
        switch (action)
        {
            case "script.create":
                if (category == null || ((IDictionary)Field(category, "onlineFolders"))[folder] is not { } dest ||
                    ReferenceEquals(dest, Field(category, "onlineFolderRoot")))
                    throw new ArgumentException("请选择客户端脚本目录（分类 69 下的非根目录）");
                // The unlinked variant uses the native default script subtype.
                var create = codec.GetType().GetMethod(EditorProfile.Get("onlineCreateScript"), Instance)!;
                create.Invoke(codec, [name, folder, Enum.ToObject(create.GetParameters()[2].ParameterType, 0)]);
                break;
            case "script.rename":
                submitted = row!.Name != name;
                if (submitted) SetText(codec, "onlineRenameScript", id, name);
                break;
            case "script.delete":
                Call(codec, EditorProfile.Get("onlineDeleteScript"), id);
                break;
            case "script.write":
                if (before.Values.Any(r => r.Id != id && path.Length != 0 &&
                    r.Path.Replace('\\', '/').Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("同一外部文件被多个脚本引用，请先核对绑定。");
                using (var file = new LocalFile(session, path))
                {
                    CheckSession(session);
                    return file.Save(id, Text(args, "source") ?? throw new ArgumentException("缺少 source"),
                        Text(args, "expectedSourceSha256") ?? throw new ArgumentException("请先用 script.get 读取文件摘要"), token);
                }
            case "script.path":
                path = (Text(args, "path") ?? throw new ArgumentException("缺少脚本相对路径")).Replace('\\', '/');
                if (path.Length != 0) using (new LocalFile(session, path)) { }
                submitted = row!.Path.Replace('\\', '/') != path;
                if (submitted) SetText(codec, "onlineScriptPath", id, path);
                break;
            case "script.reload":
                using (new LocalFile(session, path)) { }
                Call(row!.Model, EditorProfile.Get("onlineScriptReload"));
                CheckSession(session);
                return new { action, submitted = true, observed = false, saved = false, id = id.ToString(),
                    name, path, gameConfirmed = false,
                    detail = "已请求原生脚本同步。请在游戏内保存后用 script.read 核对正文。当前结果无法确认脚本执行或写盘。" };
        }

        bool observed = !submitted;
        for (int i = 0; !observed && i < 50; i++)
        {
            await Task.Delay(100, token);
            CheckSession(session);
            var current = Scripts(out var updatedCategory, out var locations);
            if (action == "script.create")
            {
                var matches = current.Values.Where(s => !before.ContainsKey(s.Id) && s.Name == name && s.Folder == folder)
                    .Take(2).ToArray();
                if (matches.Length == 1) { id = matches[0].Id; observed = true; }
            }
            else if (action == "script.delete")
                observed = updatedCategory != null && !current.ContainsKey(id) && !locations.ContainsKey(id);
            else if (current.TryGetValue(id, out var fresh))
                observed = action == "script.rename" ? fresh.Name == name : fresh.Path.Replace('\\', '/') == path;
        }
        return new { action, submitted, observed, saved = false, id = id == 0 ? null : id.ToString(),
            name, path, folderId = folder.ToString(), detail = observed
                ? "已核对 WPF 脚本模型，关卡保存由游戏负责。"
                : "原生调用已返回，脚本更新尚未确认。请复查 script.list，不要重复提交。" };
    }

    // Window reads never create a hidden log pane. A watch revision describes
    // the currently displayed filter, not settings from an unrelated GIL.
    private static object LogPane()
    {
        var panels = Application.Current.Windows.Cast<Window>().Where(w => w.IsVisible)
            .SelectMany(GraphPicture.Children<FrameworkElement>)
            .Where(e => e.IsVisible && e.DataContext?.GetType().FullName == EditorProfile.Get("onlineLogModel"))
            .Select(e => e.DataContext).Distinct(ReferenceEqualityComparer.Instance).Take(2).ToArray();
        if (panels.Length != 1)
            throw new InvalidOperationException("请先通过 ui.open 的 resource=logs 显示当前在线日志面板");
        return panels[0]!;
    }

    private sealed record WatchState(uint[] Server, uint[] Client, bool Enabled, bool Scripts, bool Pending)
    {
        internal int ServerCount { get; init; } = Server.Length;
        internal int ClientCount { get; init; } = Client.Length;
        internal bool ScriptChecked { get; init; } = Scripts;
        internal string Revision => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)))
            .ToLowerInvariant();
        internal object Describe()
        {
            static object[] Rows(uint[] ids) => ids.Select(id => new { type = "1", id = id.ToString() }).ToArray();
            return new { settingsRevision = Revision, enabled = Enabled, includeClientScripts = Scripts,
                pendingChanges = Pending, server = Rows(Server), client = Rows(Client),
                serverCount = ServerCount, clientCount = ClientCount, scriptChecked = ScriptChecked };
        }
        internal bool Selected(WatchState other) => ServerCount == other.Server.Length && ClientCount == other.Client.Length &&
            ScriptChecked == other.Scripts && Scripts == other.Scripts &&
            Server.SequenceEqual(other.Server) && Client.SequenceEqual(other.Client);
        internal bool Matches(WatchState other) => !Pending && Enabled == other.Enabled && Selected(other);
    }

    private static object? ScriptRoot(object filter)
    {
        var category = Property(Property(filter, "vmGraphFilterExplorer"), "vmCategory");
        if (category.GetType().FullName != EditorProfile.Get("onlineWatchCategory"))
            throw new InvalidOperationException("当前日志目录类型不符");
        return Call(category, EditorProfile.Get("onlineWatchScriptRoot"));
    }

    private static WatchState ReadWatch(object panel, object filter)
    {
        uint[] Ids(string key) => ((IEnumerable<uint>)Field(filter, key)).Order().ToArray();
        return new(Ids("onlineServerWatch"), Ids("onlineClientWatch"), (bool)Property(panel, "vmLogEnabled"),
            (bool)Property(filter, "isClientScriptChecked"), (bool)Property(filter, "vmSelectGraphChanged"))
        {
            ServerCount = (int)Property(filter, "vmSelectServerGraphCount"),
            ClientCount = (int)Property(filter, "vmSelectClientGraphCount"),
            ScriptChecked = ScriptRoot(filter) is { } root && Property(root, "isCheck") is true
        };
    }

    private static WatchState RequestedWatch(JsonElement args, WatchState previous)
    {
        bool enabled = !args.TryGetProperty("enabled", out var e) || e.GetBoolean();
        bool scripts = args.TryGetProperty("includeClientScripts", out var s) ? s.GetBoolean() : enabled && previous.Scripts;
        var server = new SortedSet<uint>();
        var client = new SortedSet<uint>();
        var families = Families() ?? throw new InvalidOperationException("WPF 尚未载入节点图");
        foreach (var item in args.GetProperty("graphs").EnumerateArray())
        {
            uint family = Number(item, "family"), id = Number(item, "id");
            if (!GraphFamilies.IsKnown(family) || Entries(families[family])?[id] is not { } graph)
                throw new ArgumentException($"未找到当前 WPF 节点图 {family}/{id}");
            CheckKey(graph, family, id);
            bool isServer = GraphFamilies.IsServer(family);
            var side = isServer ? server : client;
            // The native filter sends only a side and an ID, never a family.
            if (!side.Add(id) || families.Keys.Cast<uint>().Any(other => other != family && GraphFamilies.IsKnown(other)
                && GraphFamilies.IsServer(other) == isServer && Entries(families[other])?[id] != null))
                throw new ArgumentException($"同一侧的监听图编号 {id} 重复");
            if (server.Count > 10 || client.Count > 99)
                throw new ArgumentException("服务端最多监听 10 张图，客户端最多 99 张图");
        }
        if (!enabled && (scripts || server.Count + client.Count > 0))
            throw new ArgumentException("原生关闭日志会清空筛选，请传空 graphs 并关闭脚本监听");
        return new(server.ToArray(), client.ToArray(), enabled, scripts, false);
    }

    // In 7.3 the send method does not update the selection. Use the same
    // operation as event 106, then native event 108 to refresh the tree,
    // including rows whose controls have not yet been materialised.
    private static void SelectWatch(object panel, object filter, WatchState target)
    {
        object? script = ScriptRoot(filter);
        if (target.Scripts && script == null)
            throw new InvalidOperationException("当前日志树不含客户端脚本开关");
        Call(filter, EditorProfile.Get("onlineWatchClear"));
        foreach (uint id in target.Server.Concat(target.Client))
            Call(filter, EditorProfile.Get("onlineWatchSelect"), true, id);
        if (target.Scripts)
            script!.GetType().GetProperty("isCheck", Instance)!.SetValue(script, true);
        Call(filter, EditorProfile.Get("onlineWatchSync"));
        if (!ReadWatch(panel, filter).Selected(target))
            throw new InvalidOperationException("原生监听选择或计数不匹配，未发送监听命令，请核查日志面板。");
    }

    private static async Task<object> Watch(string action, JsonElement args, OnlineSession.Current session, CancellationToken token)
    {
        var panel = LogPane();
        var filter = Property(panel, "vmGraphLogFilter");
        if (filter.GetType().FullName != EditorProfile.Get("onlineLogFilter"))
            throw new InvalidOperationException("当前日志面板与适配的 7.3 过滤器类型不符");
        var before = ReadWatch(panel, filter);
        if (action == "debug.watch.live") return before.Describe();
        if (before.Pending || Text(args, "settingsRevision") != before.Revision)
            throw CollaborationNotice.Conflict("监听选区已有人工修改或修订已变化，请先核对 debug.watch.live。");
        var target = RequestedWatch(args, before);
        bool submitted = !before.Matches(target);
        var current = before;
        if (submitted)
        {
            OnlineCanvasEdits.RequireEditable();
            try { SelectWatch(panel, filter, target); }
            catch
            {
                CheckSession(session);
                SelectWatch(panel, filter, before);
                filter.GetType().GetProperty("vmSelectGraphChanged", Instance)!.SetValue(filter, before.Pending);
                throw;
            }
            CheckSession(session);
            if (target.Enabled)
            {
                // The native Filter button sends the actual selected rows.
                Call(filter, EditorProfile.Get("onlineWatchCommit"));
            }
            else
            {
                // The switch's transport handler and local UI callback are
                // separate in 7.3. Clear has already deselected all rows.
                Call(panel, EditorProfile.Get("onlineWatchDisable"), false);
                filter.GetType().GetProperty("vmSelectGraphChanged", Instance)!.SetValue(filter, false);
            }
            // The switch and the panel's enabled binding are separate. The
            // native button's update method publishes PropertyChanged without
            // invoking the command a second time. No server ack is inferred.
            var button = Property(panel, "vmBtnLogSwitch");
            Call(button, EditorProfile.Get("onlineWatchSwitchUpdate"), target.Enabled);
            panel.GetType().GetProperty("vmLogEnabled", Instance)!.SetValue(panel, target.Enabled);
            // The native apply command may return before the UI receives a
            // refresh. Never overwrite the filter's local selection by hand.
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(100, token);
                CheckSession(session);
                if (!ReferenceEquals(LogPane(), panel)) throw new InvalidOperationException("日志面板已切换，请核对监听结果");
                current = ReadWatch(panel, filter);
                if (current.Matches(target) || current.Pending) break;
            }
        }
        bool observed = current.Matches(target) && (bool)Property(Property(panel, "vmBtnLogSwitch"), "isChecked") == target.Enabled;
        return new { action, submitted, observed, gameConfirmed = false, saved = false, settingsRevision = current.Revision,
            current = current.Describe(), requested = target.Describe(),
            detail = observed ? "已核对原生日志面板选区、数量和开关。游戏实际采样另行确认。" : "已调用原生监听命令，面板尚未确认刷新，请勿重复提交。" };
    }
}
