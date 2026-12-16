using System.Text.Json;

// 7.3 slot 491298 assembles the 1022 context. +0x20 (f19) uses the same
// account directory and suffix as slot 750757, the report enumerator's path.
// Other optional context fields are supplied only by explicit local configuration.
internal static class Context73
{
    const string Version = "7.3.0.49816948";
    static readonly Lazy<(ulong? Level, byte[] Body)> source = new(Read);

    internal static void Append(Stream target, ulong levelId, string? reportFolder)
    {
        var (level, body) = source.Value;
        if (level.HasValue && level != levelId)
            throw new InvalidDataException("1022 上下文的关卡编号与当前存档不符。");
        target.Write(body);
        if (reportFolder != null && !Proto.Records(body, 19).Any())
            Proto.Text(target, 19, reportFolder.Replace('\\', '/'));
    }

    static (ulong?, byte[]) Read()
    {
        var path = Environment.GetEnvironmentVariable("BEYOND_WPF_CONTEXT_73");
        if (string.IsNullOrWhiteSpace(path)) return (null, []);
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//"))
            throw new InvalidDataException("1022 扩展上下文须指定本机绝对路径。");
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("1022 扩展配置过大。");
        using var doc = JsonDocument.Parse(file);
        var root = doc.RootElement;
        if (root.GetProperty("wpfVersion").GetString() != Version)
            throw new InvalidDataException("1022 扩展上下文的 WPF 版本不匹配。");
        ulong level = root.GetProperty("levelId").GetUInt64();
        var entries = root.GetProperty("fields");
        var seen = new HashSet<int>();
        using var result = new MemoryStream();
        foreach (var p in entries.EnumerateObject())
        {
            if (!int.TryParse(p.Name, out var tag) || tag is < 12 or > 19 || !seen.Add(tag))
                throw new InvalidDataException("1022 扩展字段编号未知或重复。");
            if (tag is 15 or 18)
            {
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException($"1022.f1.f{tag} 必须是布尔值。");
                Proto.UInt(result, tag, p.Value.GetBoolean() ? 1UL : 0UL);
            }
            else
            {
                if (p.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"1022.f1.f{tag} 必须是字符串。");
                Proto.Text(result, tag, p.Value.GetString()!);
            }
        }
        return (level,result.ToArray());
    }
}
