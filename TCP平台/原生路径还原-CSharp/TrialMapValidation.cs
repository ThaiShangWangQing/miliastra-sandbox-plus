using System.Text;

internal static class TrialMapValidation
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // CN 7.3 slot 374205 reads the map limit using
    // key 2843, array index 0, with a fallback of 20 MiB. Slot 374199 uses signed >.
    private const long VerifiedLimit = (long)Rules73.MapMiB << 20;
    private static ValidationRow Result(string status, string message) =>
        new("playtest", status, "6110", "地图图片资源总量", message);

    internal static ValidationRow Check(byte[] root)
    {
        // 248456 reads the root's +0x108 table whenever it has rows and otherwise uses
        // +0x100. 341463 writes them as fields 49 and 47, respectively.
        var sections = Proto.Fields(root).Where(f => f.Field is 47 or 49 && f.Body != null)
            .ToLookup(f => f.Field, f => f.Body!);
        var entries = sections[49].SelectMany(s => Proto.Records(s, 1)).ToArray();
        bool textForm = entries.Length != 0;
        if (!textForm) entries = sections[47].SelectMany(s => Proto.Records(s, 1)).ToArray();
        if (entries.Length == 0) return Result("info", "关卡未包含自定义地图图片。原生图片集合为空时跳过 6110。");

        var ids = new HashSet<ulong>();
        long length = 0;
        foreach (var entry in entries)
        {
            var kind = Wire.Num(entry, 2);
            var payload = Proto.Records(entry, 100).SingleOrDefault();
            if (kind != 1)
            {
                if (payload != null) return Result("unavailable", "存档图片条目的类型与载荷不一致，无法确认本体会登记哪些图片。");
                continue;
            }
            var id = Wire.Num(entry, 1);
            if (id == 0 || !ids.Add(id) || payload == null)
                return Result("unavailable", "存档图片条目缺少有效标识、图片载荷或与另一条 ID 重复，无法重建完整图片集合。");
            var data = Proto.Records(payload, 1).SingleOrDefault() ?? [];
            // 643323 -> 403163 copies the first managed string; 654890 adds its UTF-16
            // length. 643315 -> 609169 widens each byte of the legacy image to one char.
            length = checked(length + (textForm ? Utf8.GetCharCount(data) : data.Length));
        }
        if (ids.Count == 0) return Result("info", "关卡资源表内没有 MapImage 类型的图片，原生图片集合为空时跳过 6110。");
        string amount = $"按存档还原 {ids.Count} 张地图图片，原生计量合计 {length:N0}。国服 7.3 基础表上限为 {Rules73.MapMiB} MiB。";
        if (length <= VerifiedLimit) return Result("passed", amount + "未超过上限，按该项比较不会触发 6110。");
        return Result("unavailable", amount + $"超出 {length - VerifiedLimit:N0} 个计量单位。是否触发 6110 还需本体开关 6630 及本轮配置标志。");
    }
}
