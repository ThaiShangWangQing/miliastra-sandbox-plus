using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

internal static class TrialRuntimeArchive
{
    internal static void CheckSizeBounds(ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        var config = sections[25].SingleOrDefault();
        var rank = config == null ? null : Proto.Records(config, 2).SingleOrDefault();
        // 670880 emits one non-null f6.f3 record for each runtime rank group. Its
        // serializer uses tag 0x1a; even an empty child has a tag and a length byte.
        long groups = rank != null ? Proto.Records(rank, 501).LongCount() : config != null ? 1 : 0;
        long floor = RankWireFloor(groups);
        foreach (var (code, limit, title) in new[] {
            ("6106", (long)Rules73.ServerMiB << 20, "默认载荷参与的试玩关卡消息"),
            ("6105", (long)Rules73.RuntimeMiB << 20, "含原载荷的试玩关卡消息") })
        {
            string prefix = config == null ? "本关省略段位配置表，不能由存档确定当前计分组数。"
                : $"本关普通试玩收集 {groups} 个段位计分组，仅计这些嵌套记录及其容器，消息已至少占 {floor} 字节。";
            bool reaches = floor >= limit;
            rows.Add(new("playtest", reaches ? "error" : "unavailable", code, title, prefix + (reaches
                ? $"此下界已达到 {limit} 字节上限。"
                : $"上限为 {limit} 字节。其余运行时收集内容尚未完整生成，当前无法确认整条消息的实际长度。")));
        }
    }

    internal static long RankWireFloor(long groups)
    {
        if (groups == 0) return 0;
        long children = checked(groups * 2);
        int lengthPrefix = 1;
        for (long value = children; value >= 128; value >>= 7) lengthPrefix++;
        return checked(1 + lengthPrefix + children); // f6 tag 0x32 and its length
    }

    // Inspect the archived wire bytes without deserializing/re-encoding the nested
    // runtime objects. Neither the installed game nor a connected editor is needed.
    internal static int Command(string path)
    {
        try
        {
            byte[] file = File.ReadAllBytes(Path.GetFullPath(path));
            uint Word(int offset) => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(offset, 4));
            if (file.Length < 24 || Word(0) != file.Length - 4 || Word(4) != 1 ||
                Word(8) != 806 || Word(12) != 4 || Word(16) != file.Length - 24 || Word(file.Length - 4) != 1657)
                throw new InvalidDataException("文件头、尾或内层长度未匹配已核实的 GIR 类型 4 归档。");
            int end = file.Length - 4, offset = 20, payloadWire = 0, payloadBytes = 0;
            ulong? levelId = null, version = null;
            var seen = new HashSet<int>();
            ulong ReadNumber() {
                ulong n = Proto.ReadUInt(file, ref offset);
                if (offset > end) throw new InvalidDataException("消息数值越界。");
                return n;
            }
            while (offset < end)
            {
                int start = offset;
                ulong key = ReadNumber();
                int tag = checked((int)(key >> 3)), wire = (int)(key & 7);
                if (!seen.Add(tag)) throw new InvalidDataException($"顶层 f{tag} 重复，归档并非已核实的普通单值布局。");
                switch (tag, wire)
                {
                    case (1, 0): levelId = ReadNumber(); break;
                    case (2, 0): version = checked((uint)ReadNumber()); break;
                    case (6 or 7 or 8, 2):
                        int size = checked((int)ReadNumber());
                        if (size > end - offset) throw new InvalidDataException($"顶层 f{tag} 内容越界。");
                        offset += size;
                        if (tag == 8) { payloadBytes = size; payloadWire = offset - start; }
                        break;
                    default: throw new InvalidDataException($"未核实的顶层字段或 wire 类型（{tag}/{wire}）。");
                }
            }
            if (levelId is not > 0 || version is null)
                throw new InvalidDataException("归档未提供可追溯的远端关卡编号和版本。");
            int archiveLength = end - 20;
            int withoutPayload = archiveLength - payloadWire;
            Console.WriteLine(JsonSerializer.Serialize(new {
                archiveKind = "GIR", scope = "archived-runtime-wire", remoteLevelId = levelId.Value.ToString(),
                remoteVersion = version.Value, sha256 = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(),
                archiveFileBytes = file.Length, archiveBodyBytes = archiveLength,
                payloadContentBytes = payloadBytes, payloadWireBytes = payloadWire, bodyWithoutPayloadFieldBytes = withoutPayload,
                comparisons = new[] {
                    new { code = "6106", bytes = withoutPayload, limitBytes = Rules73.ServerMiB * 1024 * 1024, atOrAboveLimit = withoutPayload >= Rules73.ServerMiB * 1024 * 1024 },
                    new { code = "6105", bytes = archiveLength, limitBytes = Rules73.RuntimeMiB * 1024 * 1024, atOrAboveLimit = archiveLength >= Rules73.RuntimeMiB * 1024 * 1024 }
                },
                note = "测量指定远端版本归档中的 wire 字节。6106 对照移除完整 f8，6105 对照保留 f8。当前本地关卡的原生试玩构建及两遍序列化需独立核验。"
            }));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            OverflowException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
