using System.Globalization;
using System.Text;

internal static class TrialChipTemplateValidation
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static string Text(byte[] record, int field) =>
        Utf8.GetString(Proto.Records(record, field).LastOrDefault() ?? []);

    internal static void Check(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        const string title = "当前启用的局内存档模板用量";
        void Result(string status, string detail, ulong? id = null, string? name = null) =>
            rows.Add(new("playtest", status, "6101", title, detail, id?.ToString(CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(name) ? null : name));

        // The native loader passes root.+0x128 even when null. 241561 clears the
        // registry before enumerating f31.f1, so an omitted/empty section means no templates.
        var section = sections[31].SingleOrDefault();
        var entries = section == null ? [] : Proto.Records(section, 1).ToArray();
        var active = new List<(ulong Id, string Name, byte[][] Items)>();
        foreach (var entry in entries)
        {
            var body = Proto.Records(entry, 2).SingleOrDefault();
            if (body == null)
            {
                Result("unavailable", "模板条目缺少属性正文，无法确认其启用标记与结构用量。", Wire.Num(entry, 1));
                return;
            }
            // 542494 writes f1 from +0x3c. 403777 copies it to +0x38, tested by 333977.
            if (Wire.Num(body, 1) != 0)
                active.Add((Wire.Num(entry, 1), Text(body, 501), Proto.Records(body, 2).ToArray()));
        }
        if (active.Count == 0)
        {
            Result("info", $"本关有 {entries.Length} 条局内存档模板，没有启用的模板。原生按用量 0 比较上限。");
            return;
        }
        if (active.Select(x => x.Id).Distinct().Count() != active.Count)
        {
            Result("unavailable", "多个启用条目使用相同的模板编号，无法确定字典最终登记的内容。");
            return;
        }
        if (active.Count > 1)
            rows.Add(new("playtest", "warning", "2000158", "只能启用一个局内存档，当前存在多个",
                $"按本关的启用标记预检，共 {active.Count} 个不同模板：{string.Join("、", active.Select(x => string.IsNullOrWhiteSpace(x.Name) ? x.Id.ToString(CultureInfo.InvariantCulture) : $"{x.Name}（{x.Id}）"))}。"));

        var structs = sections[10].SelectMany(s => Proto.Records(s, 6)).SelectMany(w => Proto.Records(w, 1))
            .ToLookup(r => Wire.Num(r, 1));
        var totals = new List<uint>(active.Count);
        foreach (var (id, name, items) in active)
        {
            uint total = 0;
            var absent = new HashSet<ulong>();
            foreach (var item in items)
            {
                uint multiplicity = (uint)Wire.Num(item, 3);
                if (multiplicity == 0) continue;
                var key = Proto.Records(item, 2).SingleOrDefault();
                ulong target = key == null ? 0 : Wire.Num(key, 2);
                var structure = target == 0 ? null : structs[target].SingleOrDefault();
                if (structure == null)
                {
                    // 248448 -> 240234 clears the registry and loads the current archive's f10.f6.
                    // 240245 returns null for an absent ID and 241566 returns zero at +0x86.
                    if (absent.Add(target))
                        rows.Add(new("playtest", "warning", "2000206", "局内存档对应结构体不存在",
                            $"本地引用预检：模板 {name}（{id}）引用结构 {target}，本关结构注册表没有该项。6101 对该项计零。",
                            id.ToString(CultureInfo.InvariantCulture), string.IsNullOrWhiteSpace(name) ? null : name));
                    continue;
                }
                if (Proto.Records(structure, 3).Any(m => !KnownMemberType(Wire.Num(m, 502))))
                {
                    Result("unavailable", $"模板 {id} 的结构体 {target} 含缺失或超出 7.3 已核对范围的成员类型。", id, name);
                    return;
                }
                // 7.3 slots 460702 and 522776 use the low 32 bits (imul/add).
                total = unchecked(total + multiplicity * StructureSize(structure));
            }
            totals.Add(total);
        }
        if (active.Count == 1)
        {
            var (id, name, items) = active[0];
            Result(totals[0] > Rules73.ChipBudget ? "error" : "passed", items.Length == 0
                ? "已启用的模板无结构成员，原生累加用量为 0。"
                : $"启用模板 {name}（{id}）有 {items.Length} 项结构成员，按 7.3 结构计量表计算用量 {totals[0]}，上限 {Rules73.ChipBudget}。", id, name);
            return;
        }
        string details = string.Join("、", active.Select((item, i) =>
            $"{(string.IsNullOrWhiteSpace(item.Name) ? item.Id.ToString(CultureInfo.InvariantCulture) : $"{item.Name}（{item.Id}）")}（{totals[i]}）"));
        bool everyOver = totals.All(n => n > Rules73.ChipBudget), everyWithin = totals.All(n => n <= Rules73.ChipBudget);
        Result(everyOver ? "error" : everyWithin ? "passed" : "unavailable", $"各启用模板及用量：{details}，上限 {Rules73.ChipBudget}。"
            + (everyOver ? "任一候选作为首个启用模板都超限。" : everyWithin ? "任一候选作为首个启用模板都未超限。"
               : "候选在上限两侧，实际结果取决于运行时模板字典中首个启用对象。"));
    }

    internal const uint Int32Cost = 18;
    // Slots 92780 and 460701 skip 7.3 members whose key is absent from the 18-entry table.
    // Missing or out-of-build discriminators stay unverified at the archive boundary.
    internal static bool KnownMemberType(ulong type) => type is >= 1 and <= 31;
    internal static uint StructureSize(byte[] structure)
    {
        // BeyondChipDataSizeConfig.structBaseSize and the 18 valueTypeConfigList entries
        // come from CN 7.3 object SHA-256 7ad1fc472777728ec7faaeb42cc37ac8ee38b6d2302eccd54f574ad8bc81f480.
        uint result = 24;
        foreach (var member in Proto.Records(structure, 3))
        {
            // 7.3 slot 246976 loads f1, then 737466 overwrites type.+0x20 from
            // f502 at RVA 0x0CE70365. Keep the latter even if the fields disagree.
            int type = unchecked((int)Wire.Num(member, 502));
            (int size, int unit) = type switch {
                2 => (14, 0), 3 => ((int)Int32Cost, 0), 4 => (10, 0), 5 => (13, 0), 6 => (1013, 0),
                12 => (26, 0), 17 or 20 or 21 => (15, 0),
                7 or 22 or 23 or 24 => (10, 6), 8 => (10, 12), 9 => (10, 2), 10 => (10, 5),
                11 => (11, 1003), 15 => (10, 17), _ => (0, 0)
            };
            // 460701 skips types absent in the table. For lists, 328061 switches on
            // the *default value's* type, which can differ from the member's declared type.
            var value = unit == 0 ? null : Proto.Records(member, 3).SingleOrDefault();
            int count = value == null ? 0 : ListLength(value);
            result = unchecked(result + (uint)size + (uint)unit * (uint)count);
        }
        return result;
    }

    private static int ListLength(byte[] value)
    {
        int type = checked((int)Wire.Num(value, 1));
        int tag = type switch { 7 => 17, 8 => 18, 9 => 19, 10 => 20, 11 => 21,
            13 => 23, 15 => 25, 22 => 32, 23 => 33, 24 => 34, 31 => 41, _ => 0 };
        if (tag == 0) return 0;
        // 246779 selects f41 for type 31. Its 256635 decoder accepts tags 8 and 10 for f1.
        bool varints = type is 7 or 8 or 9 or 13 or 24 or 31;
        var payload = Proto.Records(value, tag).SingleOrDefault() ?? [];
        int count = 0;
        for (int offset = 0; offset < payload.Length;)
        {
            ulong key = Proto.ReadUInt(payload, ref offset);
            int wire = (int)(key & 7), field = checked((int)(key >> 3));
            if (field == 0) throw new InvalidDataException("列表含字段号 0");
            if (wire == 0)
            {
                Proto.ReadUInt(payload, ref offset);
                if (field == 1)
                {
                    if (!varints) throw new InvalidDataException("列表元素与声明的类型不符");
                    count++;
                }
                continue;
            }
            int length = wire switch { 1 => 8, 5 => 4, 2 => checked((int)Proto.ReadUInt(payload, ref offset)),
                _ => throw new InvalidDataException("列表编码无效") };
            if (length > payload.Length - offset) throw new InvalidDataException("列表字段不完整");
            int end = offset + length;
            if (field == 1)
            {
                if (wire == 2 && varints)
                {
                    while (offset < end) { Proto.ReadUInt(payload, ref offset); count++; }
                    if (offset != end) throw new InvalidDataException("列表元素越界");
                }
                else if (wire == 2 && type == 10)
                {
                    if (length % 4 != 0) throw new InvalidDataException("浮点列表长度无效");
                    count += length / 4;
                }
                else if (wire == 5 && type == 10 || wire == 2 && type is 11 or 15 or 22 or 23) count++;
                else throw new InvalidDataException("列表元素与声明的类型不符");
            }
            offset = end;
        }
        return count;
    }
}
