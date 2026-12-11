internal static class TrialWidgetReferences
{
    internal readonly record struct ResourceKey(ulong Scope, ulong Type, ulong Subtype, ulong Id)
    {
        internal bool IsLocalWidget => Scope == 0 && Type == 1 && Subtype == 8;
        public override string ToString() => $"({Scope}, {Type}, {Subtype}, {Id})";
    }

    internal static void CheckChildKeys(IEnumerable<ulong> roots, IReadOnlyDictionary<ulong, byte[]> resources,
        Func<byte[], IEnumerable<ulong>> children, List<ValidationRow> rows)
    {
        if (resources.Count == 0)
        {
            rows.Add(new("playtest", "info", "7101", "子控件完整资源键", "当前关卡没有保存控件对象。"));
            return;
        }
        var rootsArray = roots.Where(id => id != 0).Distinct().ToArray();
        var queue = new Queue<ulong>(rootsArray);
        var seen = new HashSet<ulong>();
        var parentOf = new Dictionary<ulong, ulong>();
        var rootSet = rootsArray.ToHashSet();
        int dropped = 0, attached = 0, conflicts = 0;
        while (queue.TryDequeue(out ulong id))
        {
            if (!resources.TryGetValue(id, out var row) || !seen.Add(id)) continue;
            ulong declaredParent = Wire.Num(row, 504);
            if (declaredParent != 0 && (rootSet.Contains(id) ||
                !parentOf.TryGetValue(id, out ulong incoming) || incoming != declaredParent)) conflicts++;
            foreach (ulong child in children(row))
            {
                // 97178 only attaches the key of the successfully resolved child.
                // A missing serialized index goes back to the iterator at +0x195.
                if (child == 0 || !resources.ContainsKey(child)) { dropped++; continue; }
                if (rootSet.Contains(child) || (parentOf.TryGetValue(child, out ulong parent) && parent != id))
                    conflicts++;
                parentOf[child] = id;
                attached++;
                queue.Enqueue(child);
            }
        }
        bool complete = seen.Count == resources.Count && rootSet.All(resources.ContainsKey) && conflicts == 0;
        rows.Add(new("playtest", complete ? "passed" : "unavailable", "7101", "存档加载后的子控件资源键",
            $"从 {rootsArray.Length} 个根索引展开 {seen.Count}/{resources.Count} 个关卡控件，"
            + $"挂接 {attached} 条已解析的本关控件键，跳过 {dropped} 条未解析或零索引，发现 {conflicts} 条根或父级冲突。"
            + (complete ? "按本体读档的挂接条件，重建树内的子控件都能解析。"
                : "存档不足以确定这组控件的完整加载树。")));
    }

    // 452079 accepts DHIIGACPJIO style resources through CBNHAONIEBO and
    // PGLHDACFOCJ. These six property types are the 7.2 collectors that supply
    // that runtime type. The ClientUiroot collector supplies itself instead.
    internal static IEnumerable<ResourceKey> StyleKeys(byte[] component, ulong kind)
    {
        int detail = kind switch { 50 => 43, 58 => 48, 51 => 51, 66 => 58, 72 => 64, 77 => 69, _ => 0 };
        if (detail == 0) yield break;
        foreach (var property in Proto.Records(component, 503))
        {
            var value = Oneof(property, detail);
            if (value == null) continue;
            if (detail is 43 or 51 or 58 &&
                Proto.Fields(value).LastOrDefault(f => f.Field == 501 && f.Body == null).Number != 1) continue;
            IEnumerable<byte[]> paints = detail switch
            {
                43 => Paints(Merged(value, 503), 501, 502, 503, 504),
                51 => Paints(Merged(value, 503), 501, 502, 503, 504, 505, 506),
                58 => Paints([value], 504, 505),
                48 => Paints(Proto.Records(value, 501), 501, 502, 503, 504),
                64 => Paints(Proto.Records(value, 501), 503),
                69 => Paints(Proto.Records(value, 501), 501),
                _ => []
            };
            foreach (var paint in paints)
            {
                var pieces = Proto.Records(paint, 501).ToArray();
                if (pieces.Length == 0) continue;
                ulong[] key = new ulong[4];
                foreach (var piece in pieces)
                    foreach (var f in Proto.Fields(piece))
                        if (f.Body == null && f.Field is >= 1 and <= 4) key[f.Field - 1] = checked((uint)f.Number);
                yield return new(key[0], key[1], key[2], key[3]);
            }
        }
    }

    private static IEnumerable<byte[]> Paints(IEnumerable<byte[]> containers, params int[] fields)
    {
        foreach (var container in containers)
            foreach (int field in fields)
                foreach (var paint in Merged(container, field)) yield return paint;
    }

    private static IEnumerable<byte[]> Merged(byte[] message, int field)
    {
        var parts = Proto.Records(message, field).ToArray();
        if (parts.Length != 0) yield return parts.Length == 1 ? parts[0] : Wire.Join(parts);
    }

    private static byte[]? Oneof(byte[] property, int detail)
    {
        var parts = new List<byte[]>();
        foreach (var f in Proto.Fields(property))
        {
            if (f.Body == null || f.Field is < 11 or > 87) continue;
            if (f.Field != detail) parts.Clear(); else parts.Add(f.Body);
        }
        return parts.Count == 0 ? null : parts.Count == 1 ? parts[0] : Wire.Join(parts.ToArray());
    }
}
