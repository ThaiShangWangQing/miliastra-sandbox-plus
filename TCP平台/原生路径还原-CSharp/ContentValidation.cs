using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record ValidationReport(string LevelId, string? SaveId, string LevelName, string Revision,
    List<ValidationRow> Results, LocalValidationReceipt? Receipt = null);

internal static class ContentValidation
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<int> Command(string path, int? port = null, int? hostPid = null, bool onlineRead = false)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            bool requireServer = port.HasValue;
            int exitCode = 0;
            path = Path.GetFullPath(path);
            var bytes = ReadFile(path);
            string revision = Digest(bytes);
            if (onlineRead)
            {
                Console.WriteLine(JsonSerializer.Serialize(Scan(path,bytes,revision,null,onlineRead:true),Json));
                return 0;
            }
            if (!hostPid.HasValue && int.TryParse(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_HOST_PID"), out int pid))
                hostPid = pid;
            if (!port.HasValue && int.TryParse(Environment.GetEnvironmentVariable("BEYOND_OFFLINE_HOST_PORT"), out int listener))
                port = listener;
            ValidationReport report;
            if (port is >= 1 and <= 65535 && hostPid is > 0)
            {
                try
                {
                    report = await LocalValidationChannel.Request(path, bytes, revision, port.Value, hostPid.Value);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or
                    System.Net.Sockets.SocketException or OperationCanceledException or InvalidOperationException or ArgumentException or OverflowException)
                {
                    // A save can race the request. Scan the file as it is now; never attach an old receipt.
                    bytes = ReadFile(path);
                    report = Scan(path, bytes, Digest(bytes), hostPid);
                    report.Results.Add(new("playtest", "unavailable", "LOCAL-VALIDATION", "本地 TCP 校验回执",
                        "本轮回执未核实，已从当前存档重新检查。" + ex.Message));
                    if (requireServer) exitCode = 3;
                }
            }
            else report = Scan(path, bytes, revision, hostPid);
            Console.WriteLine(JsonSerializer.Serialize(report, Json));
            return exitCode;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or OverflowException)
        {
            Console.Error.WriteLine($"无法读取当前关卡：{error.Message}");
            return 1;
        }
    }

    internal static byte[] ReadFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)file.Length));
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static ValidationReport Scan(string path, byte[] bytes, string revision, int? hostPid, bool onlineRead = false)
    {
        var root = Snapshot.ReadRoot(bytes);
        ulong id = 0;
        string? name = null;
        foreach (var field in Proto.Fields(root))
        {
            if (field.Field == 1 && field.Body is null) id = field.Number;
            if (field.Field == 2 && field.Body is not null) name = Encoding.UTF8.GetString(field.Body);
        }
        if (id == 0 && !ulong.TryParse(Path.GetFileNameWithoutExtension(path), out id))
            throw new InvalidDataException("存档省略关卡编号，需要保留原始数字文件名。");
        if (root.Length == 0) throw new InvalidDataException("存档正文为空。");
        var results = new List<ValidationRow>();
        Collect("playtest", TrialContentValidation.Run);
        results.Add(new("playtest", "unavailable", "RenderOutOfRange", "试玩准备时的动态对象数量",
            "7.3 本体在保存前检查动态对象计数，达到 180000 时停止试玩准备。性能报告中的采样窗口无法替代这次运行时计数。"));
        results.Add(new("playtest", "info", "SinglePlayer", "普通试玩的房间状态",
            "本体在保存前检查房间状态，多人试玩中会阻止单人试玩。本次检查只读取已保存关卡，没有建立试玩房间。"));
        Collect("risk", RiskContentValidation.Run);
        // The offline replacement probe opens the file with DELETE access. Never request that from the game.
        results.Add(onlineRead
            ? new("playtest", "unavailable", "6103", "关卡保存结果", "在线只读检查没有请求保存或检查替换权限，无法确认游戏的保存结果。")
            : SaveSessionReceipt.Check(path, revision, hostPid));
        var stem = Path.GetFileNameWithoutExtension(path);
        string? saveId = uint.TryParse(stem, out _) ? stem : null;
        return new ValidationReport(id.ToString(), saveId, string.IsNullOrWhiteSpace(name) ? id.ToString() : name,
            revision, results);

        void Collect(string category, Func<byte[], string, List<ValidationRow>> scan)
        {
            try { results.AddRange(scan(root, path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or OverflowException or InvalidDataException)
            {
                results.Add(new(category, "unavailable", "读取失败", "此组检查未完成", error.Message));
            }
        }
    }
}
