internal sealed class RiskResourceInventory
{
    private readonly Dictionary<ulong, HashSet<ulong>> byCategory = new();
    private readonly HashSet<ulong> incomplete = new();
    private readonly RiskNameIndex names;
    private static readonly HashSet<ulong> Relevant = [6, 11, 12, 17, 18, 19, 21, 51, 113];

    internal RiskResourceInventory(byte[] root)
    {
        foreach (var group in Proto.Records(root, 6).SelectMany(section => Proto.Records(section, 1)))
        {
            var category = Wire.Num(group, 1);
            if (!Relevant.Contains(category)) continue;
            if (!byCategory.TryAdd(category, [])) incomplete.Add(category);
            var ids = byCategory[category];
            var pending = new Stack<byte[]>(Proto.Records(group, 2).Concat(Proto.Records(group, 3)));
            if (pending.Count == 0) incomplete.Add(category);
            while (pending.TryPop(out var folder))
            {
                foreach (var field in Proto.Fields(folder))
                {
                    if (field.Field is not (4 or 5)) continue;
                    if (field.Body == null) { incomplete.Add(category); continue; }
                    if (field.Field == 4) { pending.Push(field.Body); continue; }
                    var id = Wire.Num(field.Body, 2);
                    if (id == 0 || id > uint.MaxValue) incomplete.Add(category);
                    else ids.Add(id);
                }
            }
        }
        names = new RiskNameIndex(root, byCategory.Values.SelectMany(ids => ids)
            .Where(id => id is > 0 and <= uint.MaxValue).Select(id => (uint)id).ToHashSet());
    }

    internal ValidationRow Describe(string code, string title, string source)
    {
        var category = code switch
        {
            "3" => 12UL, "4" => 11UL, "5" => 17UL, "6" => 19UL, "7" => 6UL,
            "8" => 18UL, "9" => 21UL, "10" => 51UL, "11" => 113UL,
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        if (!byCategory.TryGetValue(category, out var ids) || incomplete.Contains(category))
            return new("risk", "unavailable", code, title, $"存档缺少可完整读取的分类 {category} 目录。{source}");

        // Only these native detectors start from the category's directory leaves. The
        // four 417208 specializations also enumerate a second config-object dictionary.
        bool fromDirectory = code is "5" or "7" or "8" or "9" or "10";
        if (ids.Count == 0 && fromDirectory)
            return new("risk", "info", code, title, $"当前关卡分类 {category} 的目录为空，此规则没有要比较的编辑对象。");
        string sample = ids.Count == 0 ? "" :
            $"（{string.Join("、", ids.Order().Take(6).Select(names.Label))}{(ids.Count > 6 ? " 等" : "")}）";
        return new("risk", "unavailable", code, title, $"关卡分类 {category} 的目录含 {ids.Count} 个资源{sample}。{source}");
    }
}
