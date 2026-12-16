using System.Globalization;
using System.Text;

// Reconstruct only the verified CN archive-load inputs. Runtime-only changes are
// reported separately and never inferred from WPF graph state or file timestamps.
internal sealed class RiskSavedConfig
{
    private readonly Dictionary<ulong, byte[]> owned = new();
    private readonly ILookup<ulong, byte[]> references;
    private readonly bool archiveComplete;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal RiskSavedConfig(byte[] root)
    {
        var sections = Proto.Fields(root).Where(f => f.Field is 15 or 16).ToArray();
        var prefabs = sections.Where(f => f.Field == 15).ToArray();
        var instances = sections.Where(f => f.Field == 16).ToArray();
        archiveComplete = prefabs.Length == 1 && prefabs[0].Body != null &&
            instances.Length == 1 && instances[0].Body != null;
        IEnumerable<byte[]> Rows(byte[]? section)
        {
            foreach (var field in Proto.Fields(section ?? []))
            {
                if (field.Field != 1) continue;
                if (field.Body == null) throw new InvalidDataException("配置表包含无效的行类型。");
                yield return field.Body;
            }
        }
        foreach (var section in prefabs)
        foreach (var row in Rows(section.Body))
        {
            // 187238 ignores flagged records and IDs already registered as built-ins.
            if (Wire.Num(row, 3) != 0) continue;
            ulong id = Wire.Num(row, 1);
            if (BuiltInType(id) != 0) continue;
            if (Wire.Num(row, 2) is 0 or > 37 || id == 0 || id > uint.MaxValue || !owned.TryAdd(id, row))
                archiveComplete = false;
        }
        var rows = instances.SelectMany(s => Rows(s.Body)).ToArray();
        if (rows.Any(r => Wire.Num(r, 1) is 0 or > uint.MaxValue || Wire.Num(r, 2) is 0 or > uint.MaxValue))
            archiveComplete = false;
        references = rows.ToLookup(r => Wire.Num(r, 2));
    }

    internal static bool Applies(string code) => code is "3" or "4" or "6" or "11";

    // Both dictionaries enumerated in the 7.2 snapshot by 187212 agree with the 45 registered base
    // objects. Only the 32 RoleStatus records pass one of 417208's four type tests.
    private static ulong BuiltInType(ulong id) => id switch
    {
        >= 10100002 and <= 10100017 or >= 10100101 and <= 10100116 => 1,
        10200001 or 10200002 => 3,
        100001 => 4,
        10000 or 10400001 or 10400002 => 5,
        10600002 or 10600003 => 8,
        10500001 or 10500003 or 10500004 or 10500005 or 10500006 => 19,
        _ => 0
    };

    private static string? Rule(ulong type) => type switch
    {
        6 or 36 => "3", 1 => "4", 9 or 10 => "6", 32 => "11", _ => null
    };

    internal List<ValidationRow> Evaluate(string code, string title, ValidationRow directoryStatus)
    {
        if (!archiveComplete) return [directoryStatus];
        var results = new List<ValidationRow>();
        ulong[] ids = owned.Where(p => Rule(Wire.Num(p.Value, 2)) == code).Select(p => p.Key).Order().ToArray();
        int baseline = code == "4" ? 32 : 0;
        if (ids.Length == 0 && baseline == 0)
            return [new("risk", "info", code, title, "当前离线基础资源与本关保存的配置预制体中均无适用对象。")];

        int pairs = 0;
        foreach (ulong id in ids)
        {
            var rows = references[id].ToArray();
            if (rows.Length == 0) continue;
            pairs++;
            if (rows.Length != 1)
            {
                results.Add(new("risk", "unavailable", code, title,
                    $"同一拥有者有 {rows.Length} 份参照，无法确定最终登记的比较对象。", id.ToString(CultureInfo.InvariantCulture)));
                continue;
            }
            var source = Proto.Records(owned[id], 4).ToArray();
            var target = Proto.Records(rows[0], 3).ToArray();
            var reasons = Differences(source, target, Wire.Num(owned[id], 2));
            if (reasons.Count > 0)
                results.Add(new("risk", "warning", code, title,
                    "按本体读档重算检测到已保存的差异。" + string.Join("；", reasons) + "。",
                    id.ToString(CultureInfo.InvariantCulture), Name(source)));
        }
        int builtinReferences = references.Count(g => Rule(BuiltInType(g.Key)) == code);
        string summary = $"按两张原生候选表核对，基础资源 {baseline} 个，自建资源 {ids.Length} 个。" +
            $"当前关卡含 {pairs} 个自建资源和 {builtinReferences} 个基础资源的编辑参照。";
        results.Add(new("risk", "unavailable", code, title, summary +
            "离线已核对可从存档还原的属性。其他组件比较及本体编辑会话中尚未提交的改动仍无法完整核验。"));
        return results;
    }

    private static byte[]? Component(byte[][] components, ulong type, int field)
    {
        var record = components.SingleOrDefault(c => Wire.Num(c, 1) == type);
        return record == null ? null : Proto.Records(record, field).SingleOrDefault();
    }

    private static string? Name(byte[][] source)
    {
        var info = Component(source, 1, 11);
        var name = info == null ? null : Proto.Records(info, 1).SingleOrDefault();
        return name == null ? null : Utf8.GetString(name);
    }

    private static List<string> Differences(byte[][] source, byte[][] target, ulong type)
    {
        var result = new List<string>();
        var a = Component(source, 1, 11);
        var b = Component(target, 1, 11);
        if (a != null && b != null && type is 1 or 6 or 9 or 10 or 32)
        {
            // CN 7.3 slot 738387 compares +0x44 first, then +0x40 for the config-prefab /
            // config-instance owners used here. The separate LPON owner compares a string.
            bool flagA = Wire.Num(a, 2) != 0, flagB = Wire.Num(b, 2) != 0;
            ulong valueA = Wire.Num(a, 3), valueB = Wire.Num(b, 3);
            if (flagA != flagB) result.Add($"基础信息布尔字段不同（{flagA} / {flagB}）");
            else if (valueA <= uint.MaxValue && valueB <= uint.MaxValue && valueA != valueB)
                result.Add($"基础信息数值字段不同（{valueA} / {valueB}）");
        }
        a = Component(source, 35, 45);
        b = Component(target, 35, 45);
        if (a != null && b != null && type == 6)
        {
            // 7.3 slots 134426 and 246687 map f45.f2/.f3/.f4 to +0x70/+0x6c/+0x58.
            // 572633 compares in that order after the primary timeline. Do not infer
            // differences in nested data from protobuf byte order or unknown fields.
            ulong typeA = Wire.Num(a, 2), typeB = Wire.Num(b, 2);
            ulong keyA = Wire.Num(a, 3), keyB = Wire.Num(b, 3);
            if (typeA > uint.MaxValue || typeB > uint.MaxValue || keyA > uint.MaxValue || keyB > uint.MaxValue)
                throw new InvalidDataException("技能时间线数值超出 UInt32 范围。");
            if (typeA != typeB)
                result.Add($"技能时间线类型原值不同（{typeA} / {typeB}）");
            else if (keyA != keyB)
                result.Add($"技能时间线字段 f45.f3 不同（{keyA} / {keyB}）");
            else if (Proto.Records(a, 4).Any() != Proto.Records(b, 4).Any())
                result.Add("技能时间线字段 f45.f4 仅在一份配置中存在。");
        }
        return result;
    }
}
