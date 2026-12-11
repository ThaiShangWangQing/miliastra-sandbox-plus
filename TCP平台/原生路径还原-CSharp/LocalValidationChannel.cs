using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record LocalValidationReceipt(string Source, Guid RequestId, int ProcessId, DateTimeOffset CheckedAt,
    string ExternalScriptsDigest);

// Private messages of the offline editor. They use the local editor's frame format and listener.
internal static class LocalValidationChannel
{
    internal const ushort RequestCommand = 0xff01, ReplyCommand = 0xff02;
    private const int MaxBody = 67108854;
    private const string Source = "offline-native-session";
    private static readonly SemaphoreSlim scanGate = new(1, 1);
    private sealed record Query(int Version, Guid RequestId, int ProcessId, string PathKey, string Revision);
    private sealed record Answer(int Version, Guid RequestId, string? Error, ValidationReport? Report);
    private static string Key(string path) => ContentValidation.Digest(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));

    private static string ExternalScriptsDigest(string path, byte[] file)
    {
        var folder = Path.Combine(Path.GetDirectoryName(path)!, "external_lua_file");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var names = Proto.Records(Snapshot.ReadRoot(file), 50).SelectMany(section => Proto.Records(section, 1))
            .SelectMany(script => Proto.Records(script, 3)).Select(Encoding.UTF8.GetString)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (string name in names)
        {
            string? source = LevelEdits.SafeLuaPath(folder, name);
            if (source == null) continue;
            hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
            if (!File.Exists(source)) { hash.AppendData(new byte[] { 0 }); continue; }
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            hash.AppendData(new byte[] { 1 });
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static async Task<ValidationReport> Request(string path, byte[] bytes, string revision, int port, int hostPid)
    {
        var query = new Query(1, Guid.NewGuid(), hostPid, Key(path), revision);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var connectDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await client.ConnectAsync(IPAddress.Loopback, port, connectDeadline.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stream = client.GetStream();
        var request = JsonSerializer.SerializeToUtf8Bytes(query, ContentValidation.Json);
        await stream.WriteAsync(SessionTransport.Frame(RequestCommand, request), timeout.Token);
        var header = new byte[12];
        await stream.ReadExactlyAsync(header, timeout.Token);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        if (length is < 2 or > MaxBody || size != length + 10 ||
            BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)) != 0x656 ||
            BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6)) != ReplyCommand)
            throw new InvalidDataException("本地校验应答帧不完整。");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, timeout.Token);
        var tail = new byte[2];
        await stream.ReadExactlyAsync(tail, timeout.Token);
        if (BinaryPrimitives.ReadUInt16BigEndian(tail) != 0x666) throw new InvalidDataException("本地校验应答结束标记错误。");
        for (int i = 0; i < body.Length; i++) body[i] ^= 0xea;
        var answer = JsonSerializer.Deserialize<Answer>(body, ContentValidation.Json);
        if (answer?.Version != 1 || answer.RequestId != query.RequestId)
            throw new InvalidDataException("本地应答与本次请求不匹配。");
        if (answer.Error != null) throw new InvalidDataException(answer.Error);
        var report = answer.Report;
        if (report?.Results == null || report.Revision != revision ||
            report.Receipt is not { Source: Source } receipt || receipt.ProcessId != hostPid ||
            receipt.RequestId != query.RequestId)
            throw new InvalidDataException("本地回执来源或存档修订不匹配。");
        using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(current, timeout.Token),
            Convert.FromHexString(revision)))
            throw new InvalidDataException("收到回执时，关卡已切换到另一版本。");
        if (receipt.ExternalScriptsDigest != ExternalScriptsDigest(path, bytes))
            throw new InvalidDataException("收到回执时，关卡关联的外部脚本已变化。");
        return report;
    }

    internal static async Task Reply(SessionTransport stream, byte[] body, string path, CancellationToken token)
    {
        Guid id = Guid.Empty;
        byte[] Encode(string? error, ValidationReport? report = null) =>
            JsonSerializer.SerializeToUtf8Bytes(new Answer(1, id, error, report), ContentValidation.Json);
        byte[] reply;
        try
        {
            if (body.Length > 2048) throw new InvalidDataException("请求超过本地校验报文上限。");
            var query = JsonSerializer.Deserialize<Query>(body, ContentValidation.Json);
            id = query?.RequestId ?? Guid.Empty;
            if (query?.Version != 1 || id == Guid.Empty || query.ProcessId != Environment.ProcessId || query.PathKey != Key(path))
                throw new InvalidDataException("本次请求与当前服务或关卡不匹配。");
            await scanGate.WaitAsync(token);
            try
            {
                reply = await Task.Run(() =>
                {
                    byte[] bytes = ContentValidation.ReadFile(path);
                    string revision = ContentValidation.Digest(bytes);
                    if (revision != query.Revision) return Encode("本地关卡版本已经变化。");
                    string scripts = ExternalScriptsDigest(path, bytes);
                    var report = ContentValidation.Scan(path, bytes, revision, Environment.ProcessId);
                    using var check = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(check), Convert.FromHexString(revision)))
                        return Encode("检查期间存档已更新。");
                    if (scripts != ExternalScriptsDigest(path, bytes)) return Encode("检查期间关联的外部脚本已变化。");
                    var receipt = new LocalValidationReceipt(Source, id, Environment.ProcessId, DateTimeOffset.UtcNow, scripts);
                    report.Results.Add(new("playtest", "info", "LOCAL-VALIDATION", "本地 TCP 校验回执",
                        $"离线平台已检查当前关卡，回执匹配存档 SHA-256 {revision[..12]}。请求 {id:N}。"));
                    return Encode(null, report with { Receipt = receipt });
                }, token);
            }
            finally { scanGate.Release(); }
            if (reply.Length > MaxBody) reply = Encode("本地报告超过单帧容量，请使用本地文件检查结果。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or ArgumentException or OverflowException or InvalidOperationException)
        { reply = Encode(ex.Message); }
        await stream.SendAsync(ReplyCommand, reply);
    }
}
