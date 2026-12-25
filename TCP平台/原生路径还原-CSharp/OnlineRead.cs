using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// A single request from the online MCP adapter. The adapter checks the WPF session
// immediately before and after this process. Never start an offline host for a game save.
internal static class OnlineRead
{
    private static object Error(string code, string message) => new { status="error", error=new { code, message } };

    internal static int Command(string[] args)
    {
        object reply;
        try
        {
            var request = JsonNode.Parse(Console.OpenStandardInput())?.AsObject()
                ?? throw new ArgumentException("缺少查询参数。");
            if (args is [_,var path] && Path.IsPathFullyQualified(path))
                reply = Query(Path.GetFullPath(path), request, args[0]=="--online-backup");
            else if (args is [_] && request["action"]?.ToString()=="graph.project" &&
                request.All(p=>p.Key is "action" or "session" or "nativeGraphBase64" or "changes"))
                reply = new {status="ok",session=McpControl.Text(request,"session"),data=Project([],request)};
            else if (args is [_] && request["action"]?.ToString()=="pin.list" && request["view"]?.ToString()=="live"
                && request["nativeGraphBase64"]!=null && request["expectedRevision"]==null &&
                request.All(p=>p.Key is "action" or "session" or "family" or "id" or "nodeId" or "view" or "nativeGraphBase64"))
                reply = new {status="ok",session=McpControl.Text(request,"session"),data=Pins([],request)};
            else throw new ArgumentException("请指定本机关卡或仅提供实时图引脚查询。");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or JsonException)
        {
            reply = Error("INVALID_ARGUMENT", e.Message);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or OverflowException or KeyNotFoundException or NotSupportedException)
        {
            reply = Error("OPERATION_FAILED", e.Message);
        }
        JsonSerializer.Serialize(Console.OpenStandardOutput(), reply);
        return 0;
    }

    private static string Number(JsonObject request, string key)
    {
        string text = McpControl.Text(request, key);
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
            text != id.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException("无效的 " + key);
        return text;
    }

    private static void RequireLocal(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("在线查询不读取符号链接或目录联接。");
    }

    // Do not keep a handle that prevents the game from writing or replacing its GIL.
    private static FileStream Open(string path)
    {
        RequireLocal(path);
        return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static string Digest(string path)
    {
        using var input = Open(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static byte[] ReadBytes(string path)
    {
        using var input = Open(path);
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)input.Length));
        input.ReadExactly(bytes);
        return bytes;
    }

    private static object Project(byte[] root, JsonObject req)
    {
        var before=Convert.FromBase64String(McpControl.Text(req,"nativeGraphBase64"));
        var changes=req["changes"]?.AsArray()??throw new ArgumentException("缺少编辑操作");
        var results=new JsonArray();
        var after=LevelEdits.ProjectCanvas(root,before,changes,results);
        return new { nativeGraphBase64=after,results };
    }

    private static object Query(string path, JsonObject req, bool backup)
    {
        string action = McpControl.Text(req, "action");
        if (backup != (action=="backup.create"))
            return Error("UNSUPPORTED_OPERATION","只读请求不能创建备份");
        string[]? parameters = action switch
        {
            "info" => ["withLoadLimits"],
            "graph.project" => ["nativeGraphBase64","changes"],
            "backup.create" => ["label"],
            "pin.list" => ["family", "id", "nodeId", "view", "nativeGraphBase64"],
            "backup.get" or "prefabPreview" or "script.package" => ["id"],
            "snapshot" or "graph.inventory" or "validation.run" or "backup.list" or "logSettings" or "catalog" => [],
            _ => null
        };
        if (parameters == null)
            return Error("UNSUPPORTED_OPERATION", "在线只读查询不支持 " + action);
        foreach (var key in req.Select(p => p.Key))
            if (key is not ("session" or "uid" or "levelId" or "action" or "expectedRevision") && !parameters.Contains(key))
                return Error("INVALID_ARGUMENT", "在线只读查询不接受参数 " + key);
        string session = McpControl.Text(req, "session");
        if (session.Length != 32 || !session.All(char.IsAsciiHexDigitLower))
            return Error("INVALID_ARGUMENT", "请提供当前在线会话。");
        string uid = Number(req, "uid"), levelId = Number(req, "levelId");
        var file = new FileInfo(path);
        var account = file.Directory?.Parent?.Parent;
        if (path.StartsWith(@"\\") || account?.Parent == null || account.Name != uid ||
            file.Directory!.Parent!.Name != "Beyond_Local_Save_Level" || file.Directory.Name != levelId ||
            file.Name != levelId + ".gil")
            return Error("SESSION_MISMATCH", "存档路径与当前在线账号或关卡不匹配。");
        for (var part = file.Directory; part != null; part = part.Parent) RequireLocal(part.FullName);

        var gil = ReadBytes(path);
        string revision = ContentValidation.Digest(gil);
        if (req["expectedRevision"] is {} expected &&
            !revision.Equals(expected.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
            return Error("REVISION_CONFLICT", "当前修订为 " + revision);
        var root = Snapshot.ReadRoot(gil);
        ulong internalId = Wire.Num(root, 1);
        if (root.Length == 0 || internalId != 0 && internalId.ToString(CultureInfo.InvariantCulture) != levelId)
            return Error("SESSION_MISMATCH", "存档中的关卡编号与在线会话不匹配。");

        object data;
        switch (action)
        {
            case "backup.create":
                if (req["expectedRevision"]==null) throw new ArgumentException("在线备份需要已保存关卡的修订号");
                data=new McpBackups(path).Create(revision,req["label"]?.GetValue<string>()??"在线 MCP");
                break;
            case "graph.project":
                data=Project(root,req);
                break;
            case "info":
                var info = new JsonObject {
                    ["instance"]=session, ["levelPath"]=path, ["accountDirectory"]=account.FullName,
                    ["levelId"]=levelId, ["saveId"]=levelId, ["uid"]=uid, ["readOnly"]=true,
                    ["pinProtocol"]=2, ["graphInventory"]=true, ["backend"]="r3.25"
                };
                if (req["withLoadLimits"]?.GetValue<bool>() == true)
                    info["loadLimits"] = JsonSerializer.SerializeToNode(LoadLimits.Read(gil).Describe());
                data = info;
                break;
            case "snapshot":
                var packets = Snapshot.Load(path, gil);
                data = new { packets=packets.Select(p => new { command=p.Command, body=p.Body }) };
                break;
            case "graph.inventory":
                data = GraphInventory(root);
                break;
            case "pin.list":
                data = Pins(root, req);
                break;
            case "validation.run":
                data = JsonSerializer.SerializeToNode(ContentValidation.Scan(path, gil, revision, null,
                    onlineRead:true), ContentValidation.Json)!;
                break;
            case "backup.list":
            case "backup.get":
                data = new McpBackups(path).List(new LevelBackups(path),
                    action == "backup.get" ? McpControl.Text(req, "id") : null);
                break;
            case "logSettings":
                var sidecar = path + ".logsettings.pb";
                bool exists = File.Exists(sidecar);
                byte[] settings = Wire.Blob(1, exists ? ReadBytes(sidecar) : []);
                EditorWire.Check(3003, settings);
                data = new { requestBase64=settings, settingsRevision=ContentValidation.Digest(settings),
                    source=exists ? "sidecar" : "default" };
                break;
            case "prefabPreview":
                var snapshot = Snapshot.Load(path, gil).Single(p => p.Command == 1017).Body;
                var preview = new PrefabPreview().Request(snapshot, ulong.Parse(Number(req, "id"), CultureInfo.InvariantCulture));
                data = new { updateBase64=preview.Update };
                break;
            case "script.package":
                string id = Number(req, "id");
                var script = Proto.Records(root, 50).SelectMany(s => Proto.Records(s, 1))
                    .SingleOrDefault(s => Proto.Number(s, 1).ToString(CultureInfo.InvariantCulture) == id);
                if (script == null) return Error("NOT_FOUND", "未知客户端脚本。");
                data = new { scriptPackageBase64=AssetLibrary.ScriptPackage(script,
                    uint.Parse(uid, CultureInfo.InvariantCulture), uint.Parse(levelId, CultureInfo.InvariantCulture),
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), id+".gia") };
                break;
            case "catalog":
                data = Catalog(Path.Combine(account.Parent.FullName, "Beyond_Local_Export"));
                break;
            default:
                return Error("UNSUPPORTED_OPERATION", action);
        }
        if (Digest(path) != revision)
            return Error("REVISION_CONFLICT", "查询期间游戏存档已变化，请重新读取。");
        return new { status="ok", session, revision, data };
    }

    private static object Catalog(string folder)
    {
        if (Directory.Exists(folder)) RequireLocal(folder);
        var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.gia")
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(f => new { name=Path.GetFileName(f), sha256=Digest(f), size=new FileInfo(f).Length })
            .ToArray() : [];
        return new { catalogRevision=ContentValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(files)), files };
    }

    private static object GraphInventory(byte[] root)
    {
        var rows = new JsonArray();
        foreach (var section in Proto.Records(root, 10))
        foreach (var row in Proto.Records(section, 1))
        {
            var graph = Wire.One(row, 1);
            var key = Wire.One(graph, 1);
            rows.Add(new JsonObject {
                ["slot"]=1, ["family"]=Wire.Num(key, 2).ToString(), ["kind"]=Wire.Num(key, 3).ToString(),
                ["id"]=Wire.Num(key, 5).ToString(), ["name"]=Encoding.UTF8.GetString(Proto.Records(graph, 2).FirstOrDefault() ?? [])
            });
        }
        return new { items=rows };
    }

    private static JsonObject Pins(byte[] root, JsonObject req)
    {
        string view = req["view"]?.GetValue<string>() ?? "auto";
        bool live = req["nativeGraphBase64"] != null;
        if (view is not ("auto" or "live" or "saved") || (view == "live" && !live) || (view == "saved" && live))
            throw new ArgumentException("引脚查询的数据来源与 view 不匹配。");
        if (live)
        {
            var graph = Convert.FromBase64String(McpControl.Text(req, "nativeGraphBase64"));
            var key = LevelEdits.Key(Wire.Blob(1, graph));
            if (key.Family.ToString() != McpControl.Text(req, "family") || key.Id.ToString() != McpControl.Text(req, "id"))
                throw new InvalidDataException("画布图号已变化，请重新读取。");
            // Only the selected native graph and the saved compound definitions are
            // required by ListPins. A newly opened graph might have no saved row yet.
            using var section = new MemoryStream();
            Proto.Blob(section, 1, Wire.Blob(1, graph));
            foreach (var definition in Proto.Records(root, 10).SelectMany(s => Proto.Records(s, 2)))
                Proto.Blob(section, 2, definition);
            root = Wire.Blob(10, section.ToArray());
        }
        var pins = LevelEdits.ListPins(root, req);
        pins["source"] = live ? "live" : "saved";
        return pins;
    }
}
