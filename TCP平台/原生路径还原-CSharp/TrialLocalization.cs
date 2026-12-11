using System.Text;

internal static class TrialLocalization
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] LanguageNames = ["未指定", "英语", "简体中文", "繁体中文", "法语", "德语",
        "西班牙语", "葡萄牙语", "俄语", "日语", "韩语", "泰语", "越南语", "印度尼西亚语", "土耳其语", "意大利语"];

    internal static void Check(IEnumerable<byte[]> sections, List<ValidationRow> rows)
    {
        var config = sections.SelectMany(s => Proto.Records(s, 1)).SingleOrDefault();
        if (config == null)
        {
            rows.Add(new("playtest", "info", "6102", "多语言配置", "当前关卡未保存多语言配置，没有可供离线核对的词条。"));
            return;
        }
        var source = Proto.Records(config, 1).SingleOrDefault();
        var keyed = Proto.Records(config, 2).SingleOrDefault();
        CheckTable(source, false, rows);
        CheckTable(keyed, true, rows);
    }

    // 100085/294613 return the first row for the requested language. Whitespace is nonempty.
    private static void CheckTable(byte[]? table, bool keyed, List<ValidationRow> rows)
    {
        string title = keyed ? "多语言键词条" : "多语言原文词条";
        if (table == null)
        {
            rows.Add(new("playtest", "info", "6102", title, "当前关卡没有保存这类词条表。"));
            return;
        }
        ulong primary = Wire.Num(table, 2);
        var secondary = Languages(table).Where(id => id != primary).Distinct().Order().ToArray();
        var records = Proto.Records(table, 1).ToArray();
        if (!keyed && secondary.Length == 0)
        {
            rows.Add(new("playtest", "passed", "6102", title, $"存档含 {records.Length} 条原文，未配置基准语言以外的目标语言。此分支对目标语言的循环为空。"));
            return;
        }
        int inspected = 0, issues = 0;
        foreach (var record in records)
        {
            string name = Text(record, 1);
            if (name.Length == 0) continue;
            bool enabled = Wire.Num(record, 4) != 0;
            if (!keyed && !enabled) continue; // Additional source rows may be selected during the live refresh.
            var translations = new Dictionary<ulong, string>();
            foreach (var tr in Proto.Records(record, 3))
                translations.TryAdd(Wire.Num(tr, 1), Text(tr, 2));
            var required = keyed ? (enabled ? secondary.Append(primary) : new[]{primary}) : secondary;
            var missing = required.Where(id => !translations.TryGetValue(id, out var text) || text.Length == 0).ToArray();
            inspected++;
            if (missing.Length == 0) continue;
            issues++;
            var id = Wire.Num(record, 2);
            string scope = keyed ? "键词条按本体的首条匹配规则查询" : "已保存并启用的原文词条预检";
            rows.Add(new("playtest", keyed ? "error" : "warning", "6102", title + "缺少译文",
                $"{scope}。词条「{name}」缺少{string.Join("、", missing.Select(Language))}的非空译文。",
                id == 0 ? null : id.ToString(System.Globalization.CultureInfo.InvariantCulture), name));
        }
        if (issues == 0)
            rows.Add(new("playtest", inspected == 0 ? "info" : "passed", "6102", title,
                $"核对 {inspected} 条{(keyed ? "非空键" : "已保存且启用的原文")}词条，未检出缺译。基准语言为{Language(primary)}。"));
        if (!keyed)
            rows.Add(new("playtest", "unavailable", "6102", "运行时收集的原文词条",
                $"配置了 {secondary.Length} 种目标语言。423815 在试玩前按当前关卡实际使用的原文重建词条集合，本次只复核已保存且启用的词条。"));
    }

    private static string Text(byte[] record, int field) =>
        Utf8.GetString(Proto.Records(record, field).LastOrDefault() ?? []);

    private static string Language(ulong id) =>
        id < (ulong)LanguageNames.Length ? LanguageNames[(int)id] : $"语言编号 {id}";

    private static IEnumerable<ulong> Languages(byte[] table)
    {
        foreach (var part in Proto.Fields(table).Where(p => p.Field == 3))
        {
            if (part.Body == null) yield return part.Number;
            else
                for (int offset = 0; offset < part.Body.Length;)
                    yield return Proto.ReadUInt(part.Body, ref offset);
        }
    }
}
