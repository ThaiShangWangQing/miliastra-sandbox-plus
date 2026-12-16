internal static class TrialModeValidation
{
    // 248456 copies PCFLPJIEIKL.+0x178 (root f42) into the editor manager's +0x68.
    internal static int Mode(byte[] root)
    {
        int mode = unchecked((int)Proto.Fields(root).LastOrDefault(f => f.Field == 42 && f.Body == null).Number);
        return mode == -1 ? 0 : mode; // 668393's uninitialized sentinel returns SelfDefineAvatar.
    }

    // 7.3 slots 728023 -> 628935 -> 239172 -> 239145: mode 1 uses 4, otherwise 16.
    internal static int Limit(int mode) => mode == 1 ? Rules73.ClassicPlayers : Rules73.MaxPlayers;
    internal static string ModeLabel(int mode) => mode switch {
        0 => "自定义角色模式", 1 => "原生角色模式", _ => $"模式值 {mode}" };

    internal enum GroupSource { Session, NativeDefault, MissingMatch, Explicit }
    internal static (GroupSource Source, byte[][] Groups) ReadMatchGroups(ILookup<int, byte[]> sections)
    {
        var config = sections[11].SingleOrDefault();
        if (config == null) return (GroupSource.Session, []);
        // 345592 checks five message references in order, *before* considering f6.
        // If any is absent it installs the complete 595495/605132 default configuration.
        var fields = Proto.Fields(config).Where(f => f.Body != null).ToLookup(f => f.Field, f => f.Body!);
        if (Enumerable.Range(1, 5).Any(f => !fields.Contains(f))) return (GroupSource.NativeDefault, []);
        var match = fields[6].SingleOrDefault();
        return match == null ? (GroupSource.MissingMatch, []) : (GroupSource.Explicit, Proto.Records(match, 1).ToArray());
    }

    internal static void Graphs(byte[] root, ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        const string title = "节点图适用玩法模式";
        int mode = Mode(root);
        if (mode is not (0 or 1))
        {
            rows.Add(new("playtest", "unavailable", "6109", title, $"关卡模式 {mode} 不在同版的两个具名模式中。"));
            return;
        }
        // Slot 728027 -> 627260 uses the low-byte flags assembled by 627251.
        // The allowed-mode sets below are from the 266 rows of 7.3 BeyondGlobal f10.f2.
        int graphs = 0, nodes = 0, failures = 0;
        foreach (var section in sections[10])
        foreach (var record in Proto.Fields(section).Where(f => f.Field is 1 or 4 && f.Body != null))
        {
            var graph = Proto.Records(record.Body!, 1).Single();
            var key = Proto.Records(graph, 1).Single();
            ulong family = Wire.Num(key, 2);
            if (family is not (20001 or 20002 or 20006 or 20007 or 20008 or 20009 or 20010)) continue;
            graphs++;
            var invalid = new List<string>();
            foreach (var node in Proto.Records(graph, 3))
            {
                nodes++;
                var type = Proto.Records(node, 3).SingleOrDefault();
                if (type == null) continue; // 737828 skips the numeric key when node.+0x20 is null.
                ulong id = Wire.Num(type, 5);
                bool denied = mode == 0 ? id is 1067 or 1069
                    : id is >= 140 and <= 143 or >= 1039 and <= 1042 or >= 1072 and <= 1091 or >= 3030 and <= 3036;
                if (denied) invalid.Add($"{Wire.Num(node, 1)}（类型 {id}）");
            }
            if (invalid.Count == 0) continue;
            failures++;
            rows.Add(new("playtest", "error", "6109", "节点图不适用于当前玩法模式",
                $"{ModeLabel(mode)}下，资源族 {family} 的以下节点命中 7.3 模式限制表：{string.Join("、", invalid)}。",
                Wire.Num(key, 5).ToString(), Proto.Records(graph, 2).LastOrDefault() is byte[] name
                    ? System.Text.Encoding.UTF8.GetString(name) : null,
                family.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        rows.Add(new("playtest", graphs == 0 || failures != 0 ? "info" : "passed", "6109", title,
            $"{ModeLabel(mode)}。按 7.3 适用的 7 个图族和 266 条模式配置检查 {graphs} 张图、{nodes} 个节点，{failures} 张包含不适用节点。"));
    }

    internal static void PlayerGroups(byte[] root, ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        void Result(string status, string detail) => rows.Add(new("playtest", status, "6108", "当前人数设置的分组", detail));
        int mode = Mode(root);
        if (mode is not (0 or 1)) { Result("unavailable", $"未知玩法模式 {mode}，无法确定本次人数上限。"); return; }
        var (source, groups) = ReadMatchGroups(sections);
        if (source == GroupSource.Session)
        {
            Result("unavailable", "关卡缺少整个 f11，普通加载器会跳过本次匹配配置装入，当前会话先前的分组未知。");
            return;
        }
        if (source == GroupSource.NativeDefault)
        {
            Result("passed", $"关卡配置的五个必需子消息未齐，本体使用默认匹配组。{ModeLabel(mode)}的默认组容量为 {Limit(mode)}，含玩家 1 至 {Limit(mode)}。");
            return;
        }
        if (source == GroupSource.MissingMatch)
        {
            Result("info", "关卡配置含五个必需子消息，省略匹配数据。本体清空既有组或按模式构造默认组；两条路径均不会产生玩家未分组错误。");
            return;
        }
        var ids = new HashSet<ulong>();
        foreach (var group in groups)
            foreach (var field in Proto.Fields(group).Where(f => f.Field == 4))
            {
                if (field.Body == null) { ids.Add(checked((uint)field.Number)); continue; }
                for (int offset = 0; offset < field.Body.Length;)
                    ids.Add(checked((uint)Proto.ReadUInt(field.Body, ref offset)));
            }
        int capacity = TrialContentValidation.PlayerCapacity(groups);
        int required = Math.Max(0, Math.Min(capacity, Limit(mode)));
        var missing = Enumerable.Range(1, required).Where(i => !ids.Contains((ulong)i)).ToArray();
        var detail = $"{ModeLabel(mode)}，模式人数上限 {Limit(mode)}，{groups.Length} 个分组容量合计 {capacity}。";
        Result(missing.Length != 0 ? "error" : required == 0 ? "info" : "passed", detail + (missing.Length != 0
            ? $"缺少分组的玩家编号：{string.Join("、", missing)}。" : required == 0 ? "要求人数不大于零，原生跳过编号检查。"
            : $"已核对编号 1 至 {required} 的玩家分组。"));
    }
}
