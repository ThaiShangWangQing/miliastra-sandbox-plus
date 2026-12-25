using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using static EditorCommands;

// CN 7.3.0.49816948. The WPF 1020 sequence is authoritative for import.
// A disk listing can never supply an import index. Never issue DoImport here:
// only the original WPF dialog can confirm the target and submit to the game.
internal static class OnlineImport
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string EntryType = "aTtoeaihv6I8e5M3UZsv.KxUFoaihuEkTSIB86yEZ";
    private const string DialogType = "H29YZWiF7FgMfJ9EFFif.lxhCfkiFGKyMVpZlWkHM";
    private sealed record Row(uint Index, string Name, string Title, bool Multi, object Model);

    private static Delegate Api(string type, string member) =>
        (Delegate)(Assembly.Load("BeyondEditor").GetType(type,true)!.GetField(member,Static)?.GetValue(null)
            ?? throw new MissingMemberException(type,member));

    private static void RequireLocal(FileSystemInfo item)
    {
        if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("目录或文件不存在，或包含符号链接、目录联接");
    }

    private static void CheckGia(FileStream stream)
    {
        Span<byte> header = stackalloc byte[20];
        Span<byte> tail = stackalloc byte[4];
        if (stream.Length < 24 || stream.Length > int.MaxValue) throw new InvalidDataException("无效 GIA 长度");
        stream.ReadExactly(header);
        stream.Seek(-4,SeekOrigin.End);
        stream.ReadExactly(tail);
        stream.Position = 0;
        if (BinaryPrimitives.ReadInt32BigEndian(header) != stream.Length-4 ||
            BinaryPrimitives.ReadInt32BigEndian(header[8..]) != 806 ||
            BinaryPrimitives.ReadInt32BigEndian(header[16..]) != stream.Length-24 ||
            BinaryPrimitives.ReadInt32BigEndian(tail) != 1657)
            throw new InvalidDataException("GIA 文件头或长度与原生封装不符");
    }

    // Match OnlineRead.Catalog's serialization exactly, including sorting and
    // casing. Derive the directory from the checked session, never caller input.
    private static void Resolve(OnlineSession.Current current, string package, string sha, string revision, CancellationToken token)
    {
        if (current.FileName == null || current.FileName.StartsWith(@"\\"))
            throw new InvalidOperationException("此会话没有匹配的本机关卡");
        var level = new FileInfo(current.FileName);
        RequireLocal(level);
        var account = level.Directory?.Parent?.Parent;
        if (account?.Parent == null || account.Name != current.Uid.ToString() ||
            level.Directory!.Parent!.Name != "Beyond_Local_Save_Level" || level.Directory.Name != current.Level.ToString()
            || level.Name != current.Level + ".gil")
            throw new InvalidOperationException("当前账号或关卡存档位置已变化");
        for (var part=level.Directory; part!=null; part=part.Parent) RequireLocal(part);
        var folder = new DirectoryInfo(Path.Combine(account.Parent.FullName,"Beyond_Local_Export"));
        RequireLocal(folder);
        var files = folder.EnumerateFiles("*.gia",SearchOption.TopDirectoryOnly)
            .OrderBy(f => f.FullName,StringComparer.OrdinalIgnoreCase).Select(file =>
        {
            token.ThrowIfCancellationRequested();
            RequireLocal(file);
            using var stream = new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (file.Name == package) CheckGia(stream);
            return new {name=file.Name,sha256=Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(),size=stream.Length};
        }).ToArray();
        var selected = files.SingleOrDefault(f => f.name == package);
        if (selected == null || !sha.Equals(selected.sha256,StringComparison.OrdinalIgnoreCase) ||
            !revision.Equals(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(files))),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GIA 或导出目录版本已变化，请重新查询 asset.catalog");
    }

    private static IEnumerable<Row> Rows(string stem)
    {
        // wbvjo3rMHXq / fJgjolP0fig split the 1020 entries among resource
        // categories while preserving item2.Item1 as the original global index.
        var registry = OnlineQueries.Loaded("onlineRegistry");
        var branch = Api("VU1R0KPrOr6ThdkTW6pG","iUpPrm8bja0");
        var lookup = Api("JM3E2KP9aHGUFRiJh3gD","HXcPrBvXZXg");
        var filename = Api("fQwCdbPtC8qWH5T4uqGF","CSYP1wFAqWJ");
        var groupKeys = new[]
        {
            ("S4jJHbPIGnMV1DlB11kU","fF1PI562Aad"), ("S4jJHbPIGnMV1DlB11kU","oX3P6kMQBMj"),
            ("VeqAawPXpWI73UjvF4JX","uCIPIlUG0VQ"), ("S4jJHbPIGnMV1DlB11kU","Wg2P6sYqDtZ")
        };
        foreach (var (type,key) in groupKeys)
        {
            var path = branch.DynamicInvoke(Api(type,key).DynamicInvoke(),40004u);
            if (lookup.DynamicInvoke(registry,path) is not IEnumerable children) continue;
            foreach (object child in children)
            {
                var item = Call(child,"kjCjuPRiGow");
                if (item?.GetType().FullName != EntryType) continue;
                string name = (string)Property(filename.DynamicInvoke(item)!, "Value");
                if (name != stem) continue;
                uint index = (uint)Property(Call(item,"jbaihn256x3")!, "Value");
                bool multi = Convert.ToInt32(Property(Call(item,"h06ihGbej5v")!, "Value"))==2;
                string title = Property(item, "resourceItemName").GetType().GetProperty("Value")!
                    .GetValue(Property(item,"resourceItemName")) as string ?? "";
                yield return new(index,name,title,multi,item);
            }
        }
    }

    internal static async Task<object> Invoke(JsonElement args, CancellationToken token)
    {
        var current = OnlineSession.Read() ?? throw new InvalidOperationException("请先连接在线 WPF");
        var package = Text(args,"package") ?? "";
        string sha = Text(args,"sha256") ?? "", revision = Text(args,"catalogRevision") ?? "";
        bool preview = !args.TryGetProperty("preview",out var mode) || mode.GetBoolean();
        uint? index = args.TryGetProperty("index",out var row) ? row.GetUInt32() : null;
        if (!preview && !index.HasValue) throw new ArgumentException("请先预览并传入原生目录 index");
        if (package.Length<=4 || package.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            !package.EndsWith(".gia",StringComparison.OrdinalIgnoreCase) || package != Path.GetFileName(package)
            || sha.Length!=64 || revision.Length!=64 || !sha.All(Uri.IsHexDigit) || !revision.All(Uri.IsHexDigit))
            throw new ArgumentException("只接受 asset.catalog 返回的 GIA 文件名、sha256 和 catalogRevision");
        await Task.Run(()=>Resolve(current,package,sha,revision,token),token);
        token.ThrowIfCancellationRequested();
        if (OnlineSession.Read()!=current) throw new InvalidOperationException("会话已切换，请重新查询资产");
        var matches = Rows(Path.GetFileNameWithoutExtension(package)).OrderBy(r=>r.Index).ToArray();
        if (matches.Length==0) throw new InvalidOperationException("本地文件未在当前 WPF 导入目录中找到，请在游戏刷新导入目录后重试");
        if (matches.Select(r=>r.Index).Distinct().Count()!=matches.Length)
            throw new InvalidOperationException("原生目录有重复索引，请先刷新");
        if (index.HasValue && matches.All(r=>r.Index!=index.Value))
            throw new InvalidOperationException("原生目录索引已变化，请重新预览");
        if (!preview)
        {
            OnlineCanvasEdits.RequireEditable();
            var selected = matches.Single(r=>r.Index==index!.Value);
            var window = ContentValidation.MainWindow();
            if (Application.Current.Windows.Cast<Window>().Where(w=>w.IsVisible).SelectMany(GraphPicture.Children<FrameworkElement>)
                .Any(e=>e.IsVisible && e.DataContext?.GetType().FullName==DialogType))
                throw new InvalidOperationException("已有导入对话框，请先完成或取消");
            var factory = Api("MTsUFdyB1SvwG4hLmZ3K","CNlyBe4rue5");
            var ownerType = factory.GetType().GetMethod("Invoke")!.GetParameters()[0].ParameterType;
            var owner = GraphPicture.Children<Menu>(window)
                .FirstOrDefault(m=>m.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path?.Path=="vmMenu.vmItems")
                ?.DataContext;
            if (!ownerType.IsInstanceOfType(owner)) throw new InvalidOperationException("找不到原生导入窗口所属的 WPF 主视图");
            var dialog = factory.DynamicInvoke(owner,selected.Model);
            if (dialog?.GetType().FullName!=DialogType ||
                !ReferenceEquals(dialog.GetType().GetField("R2yiFEgr92R",Instance)!.GetValue(dialog),selected.Model))
                throw new InvalidOperationException("未能核对原生导入界面，请在 WPF 检查后再试");
        }
        return new {package,sha256=sha,catalogRevision=revision,preview,index,
            items=matches.Select(r=>new { index=r.Index, name=r.Name, title=r.Title, multi=r.Multi }).ToArray(),
            opened=!preview,submitted=false,saved=false,
            detail=preview ? "已核对本地目录和原生 WPF 索引，尚未打开界面" : "请在 WPF 中核对资产及目标目录，再确认或取消导入"};
    }
}
