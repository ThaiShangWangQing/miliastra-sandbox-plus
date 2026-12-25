using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed partial class LevelEdits
{
    private readonly McpBackups projectBackups = new(Path.GetFullPath(path));

    internal void RecoverRestore() => WithFileLock(() => { projectBackups.Recover(); return true; });
    internal JsonObject BackupCatalog(string? id) => WithFileLock(() => projectBackups.List(backups, id));
    internal JsonObject Backup(string revision, string label) =>
        WithFileLock(() => projectBackups.Create(revision, label));
    internal JsonObject Restore(string revision, string id, bool preview, Action<byte[]>? inspect=null, string? confirmed=null) => WithFileLock(() =>
    {
        lock (gate)
        {
            var result = projectBackups.Restore(backups, revision, id, preview,inspect,confirmed);
            if (!preview) History.Clear();
            if (!preview)
                SaveObservation?.Publish(Convert.FromHexString(result["candidateRevision"]!.GetValue<string>()),
                    true, "已恢复备份并校验关卡内容。");
            return result;
        }
    });
}

// A snapshot is scoped to this level. Client input is an opaque catalogue ID, never a path.
internal sealed class McpBackups(string level)
{
    private readonly string parent = Path.GetDirectoryName(level)!;
    private readonly string root = Path.Combine(Path.GetDirectoryName(level)!, "TCP平台备份");
    private readonly string prefix = Path.GetFileName(level) + ".mcp-";
    private string Pending => Path.Combine(root, prefix + "pending");
    private string Stage() => Directory.CreateDirectory(Path.Combine(root, prefix + Guid.NewGuid().ToString("N"))).FullName;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Entry(string Path, long Size, string Sha256);
    private sealed record Manifest(string Level, DateTimeOffset Created, string Label, List<Entry> Files,
        bool HasScriptDirectory = false);
    private sealed record Recovery(string Level, string SafetyId, bool Full);

    private static void RequireLocal(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("备份范围内不支持符号链接或目录联接。");
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static void Copy(string source, string target)
    {
        RequireLocal(source);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var input = File.OpenRead(source);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    private static IEnumerable<string> Tree(string directory)
    {
        RequireLocal(directory);
        foreach (var item in Directory.EnumerateFileSystemEntries(directory))
        {
            RequireLocal(item);
            if (Directory.Exists(item))
            {
                foreach (var child in Tree(item)) yield return child;
            }
            else yield return item;
        }
    }

    private IEnumerable<string> Inputs()
    {
        yield return level;
        foreach (string suffix in new[] { ".comments.json", ".logsettings.pb" })
            if (File.Exists(level + suffix)) yield return level + suffix;
        var scripts = Path.Combine(parent, "external_lua_file");
        if (Directory.Exists(scripts))
            foreach (string item in Tree(scripts)) yield return item;
    }

    private void CheckRevision(string expected)
    {
        if (!Hash(level).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("关卡已被另一会话修改，请重新载入");
    }

    internal JsonObject Create(string revision, string label)
    {
        CheckRevision(revision);
        Directory.CreateDirectory(root);
        RequireLocal(root);
        var temp = Stage();
        try
        {
            var entries = new List<Entry>();
            foreach (string source in Inputs())
            {
                string name = Path.GetRelativePath(parent, source);
                string target = Path.Combine(temp, "files", name);
                Copy(source, target);
                entries.Add(new(name, new FileInfo(target).Length, Hash(target)));
            }
            var current = Inputs().Select(p => Path.GetRelativePath(parent, p)).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in entries)
                if (!current.Remove(entry.Path) || entry.Sha256 != Hash(Path.Combine(parent, entry.Path)))
                    throw new IOException("备份过程中关联文件已变化，请重试。");
            if (current.Count != 0) throw new IOException("备份过程中新增了关联文件，请重试。");
            CheckRevision(revision);
            var manifest = new Manifest(Path.GetFileName(level), DateTimeOffset.UtcNow, label, entries,
                Directory.Exists(Path.Combine(parent, "external_lua_file")));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
            string id = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using (var manifestFile = new FileStream(Path.Combine(temp, "manifest.json"), FileMode.CreateNew, FileAccess.Write))
            {
                manifestFile.Write(bytes);
                manifestFile.Flush(true);
            }
            Directory.Move(temp, Path.Combine(root, prefix + id));
            return Describe(id, manifest, false);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    private static JsonObject Describe(string id, Manifest m, bool detail)
    {
        var row = new JsonObject {
            ["id"] = id, ["type"] = "snapshot", ["created"] = m.Created, ["label"] = m.Label,
            ["revision"] = m.Files.Single(f => f.Path == m.Level).Sha256, ["files"] = m.Files.Count,
            ["bytes"] = m.Files.Sum(f => f.Size)
        };
        if (detail) row["entries"] = JsonSerializer.SerializeToNode(m.Files, Json);
        return row;
    }

    private Manifest Read(string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("未知备份编号。");
        string dir = Path.Combine(root, prefix + id);
        RequireLocal(dir);
        string path = Path.Combine(dir, "manifest.json");
        RequireLocal(path);
        byte[] data = File.ReadAllBytes(path);
        if (ContentValidation.Digest(data) != id) throw new InvalidDataException("备份清单校验失败。");
        var m = JsonSerializer.Deserialize<Manifest>(data, Json);
        if (m == null || m.Level != Path.GetFileName(level) || m.Files == null ||
            m.Files.Count(f => f.Path == m.Level) != 1)
            throw new InvalidDataException("备份与当前关卡不匹配。");
        return m;
    }

    private IEnumerable<(string Id, string Path, DateTimeOffset Saved)> Originals(LevelBackups auto)
    {
        foreach (var entry in auto.Files())
            yield return ("auto-" + Path.GetFileName(entry.Path).Split('.')[^2], entry.Path, entry.Saved);
        foreach (string path in Directory.EnumerateFiles(root, "*.gil"))
        {
            RequireLocal(path);
            yield return ("manual-" + Hash(path), path, File.GetLastWriteTimeUtc(path));
        }
    }
    internal JsonObject List(LevelBackups auto, string? id)
    {
        var rows = new List<JsonObject>();
        if (Directory.Exists(root))
        {
            RequireLocal(root);
            foreach (string dir in Directory.EnumerateDirectories(root, prefix + "*"))
            {
                string key = Path.GetFileName(dir)[prefix.Length..];
                if (key.Length != 64 || !key.All(Uri.IsHexDigit) || id != null && id != key) continue;
                try { rows.Add(Describe(key, Read(key), id != null)); }
                catch (Exception ex) when (id == null && ex is IOException or InvalidDataException or JsonException)
                {
                    rows.Add(new JsonObject { ["id"] = key, ["type"] = "damaged", ["error"] = ex.Message });
                }
            }
            foreach (var entry in Originals(auto).DistinctBy(e => e.Id))
            {
                var key = entry.Id;
                if (id != null && id != key) continue;
                rows.Add(new JsonObject { ["id"] = key, ["type"] = "gil", ["created"] = entry.Saved,
                    ["label"] = Path.GetFileName(entry.Path),
                    ["files"] = 1, ["bytes"] = new FileInfo(entry.Path).Length,
                    ["revision"] = id == null ? null : Hash(entry.Path) });
            }
        }
        if (id != null) return rows.SingleOrDefault() ?? throw new InvalidDataException("当前关卡没有该备份。");
        return new JsonObject { ["items"] = new JsonArray(rows.OrderByDescending(r =>
            r["created"]?.GetValue<DateTimeOffset>()).ToArray()), ["total"] = rows.Count };
    }

    // Restore only the four managed targets. The renamed originals make rollback restartable.
    private string[] Targets(bool full) => full
        ? [level, level + ".comments.json", level + ".logsettings.pb", Path.Combine(parent, "external_lua_file")]
        : [level];

    private static void Move(string from, string to)
    {
        RequireLocal(from);
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    internal void Recover()
    {
        if (!Directory.Exists(Pending)) return;
        RequireLocal(root);
        RequireLocal(Pending);
        string marker = Path.Combine(Pending, "restore.json");
        if (!File.Exists(marker)) throw new InvalidDataException("发现未识别的恢复目录，已保留原件，请先核对该目录。");
        RequireLocal(marker);
        var recovery = JsonSerializer.Deserialize<Recovery>(File.ReadAllBytes(marker), Json);
        if (recovery == null || recovery.Level != Path.GetFileName(level) || string.IsNullOrEmpty(recovery.SafetyId))
            throw new InvalidDataException("恢复标记不属于当前关卡。");
        var safety = Read(recovery.SafetyId);
        var targets = Targets(recovery.Full);
        var allowed = targets.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        allowed.Add("restore.json");
        for (int i = 0; i < targets.Length; ++i)
        {
            allowed.Add("original-" + i);
            allowed.Add("rollback-" + i);
            if (i > 0 && (i == 3 ? !safety.HasScriptDirectory :
                !safety.Files.Any(f => f.Path == Path.GetFileName(targets[i]))))
                allowed.Add("absent-" + i);
        }
        foreach (string entry in Directory.EnumerateFileSystemEntries(Pending))
        {
            RequireLocal(entry);
            if (!allowed.Contains(Path.GetFileName(entry)))
                throw new InvalidDataException("恢复目录包含未知文件，已保留原件。");
        }
        for (int i = targets.Length - 1; i >= 0; --i)
        {
            var path = targets[i];
            string old = Path.Combine(Pending, "original-" + i);
            if (!Path.Exists(old) && !File.Exists(Path.Combine(Pending, "absent-" + i))) continue;
            if (Path.Exists(path)) Move(path, Path.Combine(Pending, "rollback-" + i));
            if (Path.Exists(old)) Move(old, path);
        }
        Finish();
    }

    private void Finish()
    {
        string done = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        Directory.Move(Pending, done);
        try { Directory.Delete(done, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("已完成恢复，暂存文件清理失败：" + ex.Message); }
    }

    internal JsonObject Restore(LevelBackups auto, string revision, string id, bool preview, Action<byte[]>? inspect, string? confirmed)
    {
        Recover();
        CheckRevision(revision);
        RequireLocal(root);
        bool full = !id.StartsWith("auto-", StringComparison.Ordinal) && !id.StartsWith("manual-", StringComparison.Ordinal);
        string stage = Stage();
        try
        {
            if (full)
            {
                var m = Read(id);
                string folder = Path.Combine(root, prefix + id, "files");
                var sources = Tree(folder).ToDictionary(f => Path.GetRelativePath(folder, f), StringComparer.Ordinal);
                foreach (var entry in m.Files)
                {
                    if (!sources.Remove(entry.Path, out var source) ||
                        !(entry.Path == m.Level || entry.Path == m.Level + ".comments.json" ||
                          entry.Path == m.Level + ".logsettings.pb" ||
                          entry.Path.StartsWith("external_lua_file" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                        throw new InvalidDataException("备份资源清单不完整或存在非法路径。");
                    string staged = Path.Combine(stage, entry.Path);
                    Copy(source, staged);
                    if (new FileInfo(staged).Length != entry.Size || Hash(staged) != entry.Sha256)
                        throw new InvalidDataException("备份内容哈希不匹配：" + entry.Path);
                }
                if (sources.Count != 0) throw new InvalidDataException("备份含清单外文件。");
                if (m.HasScriptDirectory) Directory.CreateDirectory(Path.Combine(stage,"external_lua_file"));
            }
            else
            {
                string? source = Originals(auto).FirstOrDefault(e => e.Id == id).Path;
                if (source == null) throw new InvalidDataException("没有该关卡备份。");
                Copy(source, Path.Combine(stage, Path.GetFileName(level)));
            }
            byte[] bytes = File.ReadAllBytes(Path.Combine(stage, Path.GetFileName(level)));
            _ = Snapshot.Load(level, bytes);
            string next = ContentValidation.Digest(bytes);
            if (id.StartsWith("manual-",StringComparison.Ordinal) && "manual-" + next != id)
                throw new InvalidDataException("备份在复制期间已变化。");
            ulong currentLevel = Wire.Num(Snapshot.ReadRoot(File.ReadAllBytes(level)),1);
            if (currentLevel == 0 || currentLevel != Wire.Num(Snapshot.ReadRoot(bytes),1))
                throw new InvalidDataException("备份的内部关卡编号缺失或不一致。");
            var result = new JsonObject { ["id"] = id, ["candidateRevision"] = next,
                ["scope"] = full ? "level+comments+logsettings+external_lua_file" : "level", ["committed"] = !preview };
            if(confirmed!=null && next!=confirmed) throw new InvalidDataException("检查画布期间备份内容已改变，请重新选择。");
            if (preview) { inspect?.Invoke(bytes); return result; }
            result["beforeRestore"] = Create(revision, "恢复前 " + id[..12]);
            var targets = Targets(full);
            var journal = new Recovery(Path.GetFileName(level), result["beforeRestore"]!["id"]!.GetValue<string>(), full);
            using (var marker = new FileStream(Path.Combine(stage,"restore.json"), FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(marker, journal, Json);
                marker.Flush(true);
            }
            Directory.Move(stage, Pending);
            try
            {
                for (int i = targets.Length - 1; i >= 0; --i)
                {
                    string path = targets[i], incoming = Path.Combine(Pending, Path.GetFileName(path));
                    string old = Path.Combine(Pending, "original-" + i);
                    if (i == 0) { CheckRevision(revision); File.Replace(incoming, path, old); }
                    else
                    {
                        if (Path.Exists(path)) Move(path, old);
                        else File.WriteAllText(Path.Combine(Pending, "absent-" + i), "");
                        if (Path.Exists(incoming)) Move(incoming, path);
                    }
                }
                CheckRevision(next);
                Finish();
            }
            catch { Recover(); throw; }
            return result;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }
}
