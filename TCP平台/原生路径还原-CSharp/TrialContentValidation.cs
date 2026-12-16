using System.Globalization;
using System.Text;

internal static class TrialContentValidation
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static List<ValidationRow> Run(byte[] root, string levelPath)
    {
        var rows = new List<ValidationRow>();
        var sections = Proto.Fields(root).Where(f => f.Body != null && f.Field is 4 or 9 or 10 or 11 or 15 or 25 or 31 or 35 or 50 or 54 or 55)
            .ToLookup(f => f.Field, f => f.Body!);

        void Check(string code, string title, Action<List<ValidationRow>> action)
        {
            // Keep independent checks available when one input section is malformed.
            var batch = new List<ValidationRow>();
            try { action(batch); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                OverflowException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                Add(rows, "unavailable", code, title, $"该组数据无法完整读取。{ex.Message}");
                return;
            }
            rows.AddRange(batch);
        }

        Check("6112", "脚本路径和资源", batch => Scripts(sections, levelPath, batch));
        Check("7101", "跨协作部分的子控件引用", batch => Widgets(sections, batch));
        Check("7102", "模板引用及网格视窗的控件引用", batch => WidgetProperties(sections, batch));
        Check("2000338", "道具引用的掉落物元件", batch => DropItems(sections, batch));
        Check("2000204", "出生点引用的预设点位", batch => SpawnPoints(sections, batch));
        Check("6107", "段位计分组的玩家数量", batch => TrialRankValidation.Check(root, sections, batch));
        Check("6108", "当前人数设置的分组", batch => TrialModeValidation.PlayerGroups(root, sections, batch));
        Check("6105/6106", "试玩消息大小", batch => TrialRuntimeArchive.CheckSizeBounds(sections, batch));
        Check("6101", "当前启用的局内存档模板用量", batch => TrialChipTemplateValidation.Check(sections, batch));
        Check("7301/7304", "玩家通知模板与结构", batch => Trial73.Notifications(sections, batch));
        Check("7302/7303", "镜像存档模板数量与用量", batch => Trial73.Mirrors(sections, batch));
        Check("6102", "多语言未翻译文本", batch => TrialLocalization.Check(sections[35], batch));
        Check("6109", "节点图适用玩法模式", batch => TrialModeValidation.Graphs(root, sections, batch));
        Check("LOCAL-GRAPH-REF", "节点图连线及自定义定义", batch => TrialGraphReferences.Check(sections[10], batch));
        Check("6110", "地图图片资源总量", batch => batch.Add(TrialMapValidation.Check(root)));
        Add(rows, "info", "6104", "可选上传关卡包体积",
            $"7.3 共享上传器的可选检查按 GIL 配置的 1.5 倍计算，上限 {Rules73.UploadMiB} MiB，包长严格大于才报错。本次没有可测的上传包。");
        foreach (var (code, title, reason) in PendingRules)
            Add(rows, "unavailable", code, title, reason);
        return rows;
    }

    private static void Add(List<ValidationRow> rows, string status, string code, string title,
        string detail, ulong? id = null, string? name = null) =>
        rows.Add(new("playtest", status, code, title, detail,
            id?.ToString(CultureInfo.InvariantCulture), string.IsNullOrEmpty(name) ? null : name));

    private static IEnumerable<byte[]> Nested(IEnumerable<byte[]> records, params int[] path)
    {
        foreach (int field in path) records = records.SelectMany(r => Proto.Records(r, field));
        return records;
    }

    private static string Text(byte[] record, int field) =>
        Utf8.GetString(Proto.Records(record, field).SingleOrDefault() ?? []);

    private static string Name(byte[] record, int componentField)
    {
        var basic = Proto.Records(record, componentField).Where(c => Wire.Num(c, 1) == 1);
        var name = Nested(basic, 11, 1).FirstOrDefault();
        return name == null ? "" : Utf8.GetString(name);
    }

    // UI widget rows keep their display name in component kind 15, f12/f501.
    private static string? WidgetName(byte[] widget)
    {
        foreach (var component in Proto.Records(widget, 505))
        {
            if (Wire.Num(component, 502) != 15) continue;
            foreach (var meta in Proto.Records(component, 12))
            foreach (var text in Proto.Records(meta, 501))
            {
                var name = Utf8.GetString(text);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }
        return null;
    }

    private static IEnumerable<ulong> Numbers(byte[] record, int field)
    {
        foreach (var part in Proto.Fields(record).Where(f => f.Field == field))
        {
            if (part.Body == null) yield return part.Number;
            else
                for (int offset = 0; offset < part.Body.Length;)
                    yield return Proto.ReadUInt(part.Body, ref offset);
        }
    }

    // 209799 filters before 624103. A double separator makes the key null, including
    // two originally adjacent dots. Empty after trimming is distinct from null.
    private static string? ScriptKey(string path)
    {
        if (!path.EndsWith(".lua", StringComparison.CurrentCulture)) return null;
        string key = path[..^4].Replace('\\', '/').Replace('.', '/');
        return key.Contains("//", StringComparison.Ordinal) ? null : key.Trim().Trim('/');
    }

    private static void Scripts(ILookup<int, byte[]> sections, string levelPath, List<ValidationRow> rows)
    {
        var scripts = Nested(sections[50], 1).Select(r =>
            (Id: Wire.Num(r, 1), Name: Text(r, 2), Path: Text(r, 3), Embedded: Proto.Records(r, 5).SingleOrDefault()))
            .ToArray();
        var ids = scripts.Select(s => s.Id).ToHashSet();
        var linked = scripts.Where(s => s.Path.Length != 0).ToArray();
        var groups = linked.Select(s => (Script: s, Key: ScriptKey(s.Path))).Where(p => p.Key != null)
            .GroupBy(p => p.Key!, StringComparer.Ordinal).ToArray();
        var duplicates = groups.Where(g => g.Count() >= 2).ToArray();
        foreach (var group in duplicates)
            Add(rows, "error", "6112", "脚本映射的引用路径重复",
                $"规范化路径「{group.Key}」对应 {group.Count()} 条关卡映射。"
                + string.Join("、", group.Select(s => $"{s.Script.Name} [{s.Script.Id}] {s.Script.Path}")));
        if (duplicates.Length == 0)
            Add(rows, groups.Length == 0 ? "info" : "passed", "6112", "脚本映射的引用路径",
                $"扫描 {scripts.Length} 条关卡映射，{groups.Sum(g => g.Count())} 条进入规范化键比较；没有重复键。");

        string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(levelPath))!, "external_lua_file");
        if (duplicates.Length != 0)
            Add(rows, "info", "6111", "脚本编译", "同批已检出 6112，原生 209799 在重复路径分支收尾，跳过之后的编译循环。");
        else
        {
            if (groups.Length == 0)
                Add(rows, "info", "6111", "脚本编译", "此关卡中没有取得有效规范化路径的 .lua 映射。");
            foreach (var group in groups)
            {
                var script = group.Single().Script;
                TrialLuaValidation.Check(rows, script.Id, script.Name, group.Key, script.Embedded,
                    LevelEdits.SafeLuaPath(folder, script.Path));
            }
        }

        int available = 0;
        foreach (var script in linked)
        {
            string? source = LevelEdits.SafeLuaPath(folder, script.Path);
            if (source != null && File.Exists(source)) { available++; continue; }
            Add(rows, "warning", "SCRIPT-FILE", "客户端脚本外部文件未定位",
                $"关卡映射「{script.Path}」。{(script.Embedded != null ? "存档内另有脚本正文字段。" : "存档内未找到内嵌正文字段。")}此项检查外部文件可用性。",
                script.Id, script.Name);
        }
        if (available != 0)
            Add(rows, "passed", "SCRIPT-FILE", "客户端脚本外部文件", $"{available} 条映射能够在本关 external_lua_file 下定位到文件。");
        foreach (ulong id in Nested(sections[11], 1).Select(c => Wire.Num(c, 28)).Where(id => id != 0).Distinct())
            Add(rows, ids.Contains(id) ? "passed" : "warning", "LEVEL-SCRIPT", "关卡配置的客户端脚本",
                ids.Contains(id) ? $"已在本关脚本表找到引用 {id}。" : $"关卡配置引用脚本 {id}，本关脚本表缺少对应记录。",
                id, scripts.FirstOrDefault(s => s.Id == id).Name);
    }

    private static void Widgets(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        var widgets = Nested(sections[9], 502).ToDictionary(w => Wire.Num(w, 501));
        int count = 0, missing = 0;
        foreach (var widget in widgets.Values)
        {
            ulong owner = WidgetOwner(widget);
            if (owner == 0) continue;
            var targets = Numbers(widget, 503).ToArray();
            count += targets.Length;
            var absent = targets.Where(id => id != 0 && ((id >> 16) & 63) != ((owner >> 16) & 63)
                && !widgets.ContainsKey(id)).Distinct().ToArray();
            if (absent.Length == 0) continue;
            missing++;
            Add(rows, "warning", "WIDGET-CHILD", "子控件索引跨协作部分且未找到",
                $"所属控件 {owner}（{WidgetName(widget) ?? "无名称"}）。本关控件表没有子索引 {string.Join(",", absent)}。读档时 97178 会跳过未解析子对象，不能从此存档引用断定运行时会报 7101。",
                owner, WidgetName(widget));
        }
        if (missing == 0)
            Add(rows, count == 0 ? "info" : "passed", "WIDGET-CHILD", "子控件协作部分索引预检",
                $"读取 {widgets.Count} 个控件、{count} 条受检子索引，本关索引中未发现跨部分悬空子项。");
        TrialWidgetReferences.CheckChildKeys(sections[9].SelectMany(s => Numbers(s, 501)),
            widgets, widget => Numbers(widget, 503), rows);
    }

    // 382226 obtains the persistent component's +0x34, and 452078 excludes
    // a missing component or a zero index before dispatching 7101 and 7102.
    private static ulong WidgetOwner(byte[] widget)
    {
        var persistence = Proto.Records(widget, 502).Where(c => Wire.Num(c, 502) == 5);
        var indices = Nested(persistence, 11).Select(r => Wire.Num(r, 501));
        return indices.SingleOrDefault();
    }

    private static void WidgetProperties(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        var allWidgets = Nested(sections[9], 502).ToArray();
        var names = allWidgets.Select(w => (Id: Wire.Num(w, 501), Name: WidgetName(w)))
            .Where(w => w.Id != 0).ToDictionary(w => w.Id, w => w.Name);
        var widgets = allWidgets.Select(w => (Owner: WidgetOwner(w), Widget: w))
            .Where(w => w.Owner != 0).ToArray();
        var localIndices = widgets.Select(w => w.Owner).ToHashSet();
        var resourceIds = allWidgets.Select(w => Wire.Num(w, 501)).ToHashSet();
        var unresolved = new Dictionary<ulong, List<ulong>>();
        var details = new Dictionary<ulong, List<string>>();
        int references = 0, styleReferences = 0;
        void Missing(ulong owner, ulong target, string description)
        {
            if (target == 0 || ((owner >> 16) & 63) == ((target >> 16) & 63)) return;
            if (!unresolved.TryGetValue(owner, out var indices)) unresolved.Add(owner, indices = []);
            if (!indices.Contains(target)) indices.Add(target);
            if (!details.TryGetValue(owner, out var items)) details.Add(owner, items = []);
            if (!items.Contains(description, StringComparer.Ordinal)) items.Add(description);
        }
        foreach (var (owner, widget) in widgets)
        {
            foreach (var component in Proto.Records(widget, 505))
            {
                ulong kind = Wire.Num(component, 502);
                foreach (var key in TrialWidgetReferences.StyleKeys(component, kind))
                {
                    if (key.Id == 0) continue;
                    styleReferences++;
                    if (!key.IsLocalWidget || !resourceIds.Contains(key.Id)) Missing(owner, key.Id, $"样式键 {key}");
                }
                if (kind is not (89 or 92)) continue;
                int detail = kind == 89 ? 77 : 80;
                foreach (var property in Proto.Records(component, 503))
                {
                    ulong target = WidgetPropertyTarget(property, detail, kind == 89 ? 501 : 506);
                    if (target == 0) continue;
                    references++;
                    if (!localIndices.Contains(target)) Missing(owner, target, kind == 89 ? "模板引用" : "网格视窗");
                }
            }
        }
        foreach (var (owner, missing) in unresolved)
            Add(rows, "warning", "7102", "控件存在未解析的跨部分引用",
                $"本关缺少跨协作部分的目标 {string.Join(",", missing)}。来自{string.Join("、", details[owner])}。样式引用按四段资源键核对，每个所属控件只列一行。",
                owner, names.GetValueOrDefault(owner));
        if (unresolved.Count == 0)
            Add(rows, references + styleReferences == 0 ? "info" : "passed", "7102", "控件子项与样式引用",
                $"读取 {references} 个非零模板或网格视窗索引、{styleReferences} 条非零样式完整资源键。当前存档内未发现跨协作部分的悬空引用。");
    }

    private static ulong WidgetPropertyTarget(byte[] property, int detail, int indexField)
    {
        ulong target = 0;
        foreach (var field in Proto.Fields(property))
        {
            if (field.Body == null || field.Field is < 11 or > 87) continue;
            // A different oneof member replaces the current message. Consecutive
            // occurrences of the same member merge their subfields.
            if (field.Field != detail) target = 0;
            else
                foreach (var index in Proto.Fields(field.Body))
                    if (index.Field == indexField && index.Body == null) target = index.Number;
        }
        return target;
    }

    private static void DropItems(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        var prefabs = Nested(sections[4], 1).ToDictionary(r => Proto.Number(r, 1));
        var items = Nested(sections[15], 1).Where(r => Wire.Num(r, 2) == 10);
        int tested = 0, matched = 0, skipped = 0, unresolved = 0, partial = 0, absent = 0;
        foreach (var item in items)
        {
            var properties = Proto.Records(item, 4).Where(r => Wire.Num(r, 1) == 39);
            var references = Nested(properties, 49, 1, 2, 1, 4)
                .Select(r => (Kind: Wire.Num(r, 1), Id: Wire.Num(r, 2))).Distinct().ToArray();
            ulong itemId = Proto.Number(item, 1);
            foreach (var (kind, id) in references)
            {
                if (kind != 1 || id == 0) { skipped++; continue; }
                string itemName = Name(item, 4);
                if (!prefabs.TryGetValue(id, out var prefab))
                {
                    unresolved++;
                    Add(rows, "unavailable", "DROP-TARGET", "掉落物元件未在本关解析",
                        $"道具 {itemName} [{itemId}] 指向元件 {id}。当前关卡元件表没有该 ID，无法核验其组件。", id);
                    continue;
                }
                tested++;
                var components = Proto.Records(prefab, 8).Select(c =>
                    (Type: Wire.Num(c, 1), HasData: Proto.Records(c, 47).Any())).ToArray();
                if (components.Any(c => c.Type == 36 && c.HasData)) { matched++; continue; }
                bool hasPartial = components.Any(c => c.Type == 36 || c.HasData);
                if (hasPartial) partial++; else absent++;
                string name = Name(prefab, 6);
                Add(rows, hasPartial ? "unavailable" : "warning", hasPartial ? "DROP-COMPONENT" : "2000338",
                    hasPartial ? "掉落物组件标记不完整" : "掉落物元件缺少内容组件",
                    $"离线结构预检。道具 {itemName} [{itemId}] 引用元件 {name} [{id}]。"
                    + (hasPartial ? "组件类型 36 与字段 47 未出现在同一条组件中。" : "元件中未找到类型 36 或对应载荷字段 47。"),
                    id, name);
            }
        }
        Add(rows, tested > 0 && tested == matched && skipped + unresolved == 0 ? "passed" : "info",
            "DROP-SUMMARY", "道具掉落物引用预检统计",
            $"已定位 {tested} 条道具到元件的引用，其中 {matched} 条具有内容组件、{absent} 条缺失、{partial} 条标记不全。"
            + $"另有 {unresolved} 个目标未解析、{skipped} 条引用未评估。此统计只覆盖当前关卡的已保存引用。");
    }

    private static void SpawnPoints(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        var points = Nested(sections[11], 5, 1).Select(p => Wire.Num(p, 1)).ToHashSet();
        var spawns = Nested(sections[11], 3, 2).Select(s =>
            (Id: Wire.Num(s, 1), Point: Wire.Num(s, 2), Name: Text(s, 501))).ToArray();
        int checkedCount = 0, absent = 0;
        foreach (var spawn in spawns.Where(s => s.Point != 0))
        {
            checkedCount++;
            if (points.Contains(spawn.Point)) continue;
            absent++;
            Add(rows, "warning", "2000204", "出生点引用的预设点位未找到",
                $"出生点序号 {spawn.Id} 引用预设点位 {spawn.Point}，当前关卡的点位表中没有该编号。此项为已保存引用的离线预检。",
                spawn.Point, spawn.Name);
        }
        if (absent == 0)
            Add(rows, checkedCount == 0 ? "info" : "passed", "2000204", "出生点引用的预设点位",
                $"在本关 {points.Count} 个预设点位中核对 {checkedCount} 条非零出生点引用，未发现悬空引用。");
    }

    internal static int PlayerCapacity(IEnumerable<byte[]> groups)
    {
        int capacity = 0;
        foreach (var group in groups)
            capacity = unchecked(capacity + (int)checked((uint)Wire.Num(group, 502)));
        return capacity;
    }

    private static readonly (string Code, string Title, string Detail)[] PendingRules =
    [
        ("SERVER-RESULT", "本次试玩的服务器校验明细", "服务器在试玩上传后返回本次明细。离线扫描未发送关卡；上方的配置引用预检仅来自本地存档。")
    ];
}
