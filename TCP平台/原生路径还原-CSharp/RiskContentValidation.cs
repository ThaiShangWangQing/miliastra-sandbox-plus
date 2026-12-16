using System.Globalization;
using System.Text;

internal static class RiskContentValidation
{
    private static string ComboTitle => Rules73.Risk(2);

    internal static List<ValidationRow> Run(byte[] root, string levelPath)
    {
        var results = new List<ValidationRow>();
        try { CheckComboSkills(root, results); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException or DecoderFallbackException)
        {
            results.Add(new("risk", "unavailable", "2", ComboTitle, "无法完整读取当前关卡的技能时间线。" + ex.Message));
        }

        try
        {
            var inventory = new RiskResourceInventory(root);
            RiskSavedConfig? saved = null;
            string? failure = null;
            try { saved = new RiskSavedConfig(root); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
            { failure = ex.Message; }
            foreach (var (code, title, source) in EditStateRules)
            {
                var directory = inventory.Describe(code, title, source);
                if (!RiskSavedConfig.Applies(code)) { results.Add(directory); continue; }
                if (saved == null)
                {
                    results.Add(new("risk", "unavailable", code, title, "关卡参照数据无法完整读取。" + failure));
                    continue;
                }
                try { results.AddRange(saved.Evaluate(code, title, directory)); }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException or DecoderFallbackException)
                {
                    results.Add(new("risk", "unavailable", code, title, "关卡参照数据无法完整读取。" + ex.Message));
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        {
            foreach (var (code, title, source) in EditStateRules)
                results.Add(new("risk", "unavailable", code, title, $"无法完整读取当前关卡目录。{ex.Message} {source}"));
        }
        return results;
    }

    private static readonly (string Code, string Title, string Source)[] EditStateRules =
    [
        ("3", Rules73.Risk(3), "需按技能 ID 查询本体配置预制体编辑器的修改状态。当前离线会话未提供该状态表。"),
        ("4", Rules73.Risk(4), "需按单位状态 ID 查询本体配置预制体编辑器的修改状态。当前离线会话未提供该状态表。"),
        ("5", Rules73.Risk(5), "需比较投射物当前编辑对象与其参照对象。此对对象仅存在于本体编辑会话。"),
        ("6", Rules73.Risk(6), "需按道具自身的 ID 查询本体配置预制体编辑器的修改状态。当前离线会话未提供该状态表。"),
        ("7", Rules73.Risk(7), "需比较类别 6 的物件元件当前编辑对象、参照对象及其组件。当前离线会话未提供这对对象。"),
        ("8", Rules73.Risk(8), "需比较类别 18 的造物元件当前编辑对象、参照对象及其组件。当前离线会话未提供这对对象。"),
        ("9", Rules73.Risk(9), "需比较类别 21 的掉落物当前编辑对象、参照对象及其组件。当前离线会话未提供这对对象。"),
        ("10", Rules73.Risk(10), "需比较类别 51 的元件组当前编辑对象、参照对象及其组件。当前离线会话未提供这对对象。"),
        ("11", Rules73.Risk(11), "需按特效器 ID 查询本体配置预制体编辑器的修改状态。当前离线会话未提供该状态表。")
    ];

    private static void CheckComboSkills(byte[] root, List<ValidationRow> results)
    {
        int skills = 0, events = 0, cleanEvents = 0;
        foreach (var skill in Proto.Records(root, 15).SelectMany(s => Proto.Records(s, 1)))
        {
            if (Wire.Num(skill, 2) != 6) continue; // Beyond custom skill config prefab
            var components = Proto.Records(skill, 4).ToArray();
            foreach (var property in components.Where(c => Wire.Num(c, 1) == 35))
            foreach (var timeline in Proto.Records(property, 45))
            {
                // 217189 returns Combo (3) only at entry 25 of its two dispatch tables.
                if (Wire.Num(timeline, 2) != 25) continue;
                skills++;
                var id = Wire.Num(skill, 1).ToString(CultureInfo.InvariantCulture);
                var basic = components.FirstOrDefault(c => Wire.Num(c, 1) == 1);
                var name = basic == null ? null : Proto.Records(basic, 11)
                    .SelectMany(b => Proto.Records(b, 1)).Select(Encoding.UTF8.GetString).FirstOrDefault();
                var current = Proto.Records(timeline, 1).SingleOrDefault();
                if (current == null)
                {
                    results.Add(new("risk", "unavailable", "2", ComboTitle, "存档未含当前时间线正文，无法重建本体的段列表。", id, name));
                    continue;
                }
                var animationIds = Proto.Records(current, 3).Select(a => Wire.Num(a, 6)).Where(a => a != 0).ToHashSet();
                // 527255 first calls 527123, which registers two manager objects with
                // fixed keys 1 and 2. 527256 tests the value reference, without a type test.
                bool Resolves(ulong key) => key is 1 or 2 || (key >> 28 == 1 && animationIds.Contains(key));
                int index = 0;
                foreach (var obj in Proto.Records(current, 13))
                {
                    index++;
                    var jumps = Proto.Records(obj, 21).SelectMany(slot => Proto.Records(slot, 17));
                    foreach (var jump in jumps)
                    {
                        events++;
                        var refs = Proto.Records(jump, 2).Select(s => Wire.Num(s, 1)).ToArray();
                        if (refs.Any(key => key > uint.MaxValue))
                            results.Add(new("risk", "unavailable", "2", ComboTitle, $"第 {index} 个响应对象的引用超出 UInt32，无法确定原生解码结果。", id, name));
                        else if (refs.Contains(0UL))
                            results.Add(new("risk", "warning", "2", ComboTitle, $"当前时间线第 {index} 个响应对象包含动画 ID 为 0 的连段。", id, name));
                        else if (refs.FirstOrDefault(key => key >> 28 > 5) is var impossible && impossible != 0)
                            results.Add(new("risk", "warning", "2", ComboTitle,
                                $"第 {index} 个响应对象引用 ID {impossible}。其高四位为 {impossible >> 28}，超出原生时间线对象 ID 可登记的类别 0–5。", id, name));
                        else if (refs.FirstOrDefault(a => !Resolves(a)) is var missing && missing != 0)
                            results.Add(new("risk", "unavailable", "2", ComboTitle,
                                $"第 {index} 个响应对象引用 ID {missing}。存档中未找到可核实的同号项，本体还会注册和分配其他时间线对象 ID，当前无法核实最终查找结果。", id, name));
                        else cleanEvents++;
                    }
                }
            }
        }
        if (skills == 0)
            results.Add(new("risk", "info", "2", ComboTitle, "当前存档没有适用的自定义技能连段时间线。"));
        else if (events == 0)
            results.Add(new("risk", "info", "2", ComboTitle, $"在 {skills} 个连段时间线中未读到连段响应对象，没有可核对的动画引用。"));
        else
            results.Add(new("risk", cleanEvents == events && !results.Any(r => r.Status == "unavailable") ? "passed" : "info", "2", ComboTitle,
                $"当前存档内已检查 {skills} 个自定义技能连段时间线、{events} 个连段响应对象，其中 {cleanEvents} 个响应对象的全部引用可在原生时间线对象表中解析。"));
    }
}
