using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Security.Cryptography;
using static EditorCommands;

internal static class CanvasComments
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Comment(string Id, uint? NodeId, object Owner, string Key, double X, double Y)
    {
        public object Record => Call(Property(Owner, "vmText"), EditorProfile.Get("commentRecord"))
            ?? throw new InvalidOperationException("当前注释的内容模型尚未初始化");
        public object Wrapper => Call(Record, EditorProfile.Get("commentText"))!;
        public string Plain => Wrapper.GetType().GetProperty("Value")!.GetValue(Wrapper)?.ToString() ?? "";
        public List<NoteRun> Runs => NoteStyles.Read(Key, Plain) ?? [new NoteRun(Plain)];
        public string Version => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Id, Plain, Runs, X, Y, frame=NoteStyles.ReadFrame(Key)?.ToString() }))).ToLowerInvariant();
        public object Describe()
        {
            var frame = NoteStyles.ReadFrame(Key);
            return new { commentId = Id, version=Version, nodeId = NodeId?.ToString(), x = X, y = Y,
                text = Plain, width = frame?.Width, height = frame?.Height,
                runs = JsonSerializer.SerializeToElement(Runs, Json) };
        }
    }

    private static IEnumerable<Comment> Comments(object graph, object canvas, Dictionary<uint,object> nodes)
    {
        foreach (var item in Collection(canvas, "vmFreeComments"))
        {
            var id = (uint)Call(item, "GetKey")!;
            var x = (double)Property(item, "xPos");
            var y = (double)Property(item, "yPos");
            yield return new Comment($"free:{id}", null, item, CommentView.CommentKey(graph, null, x, y), x, y);
        }
        foreach (var (nodeId, node) in nodes)
        {
            var item = Property(node, "vmComment");
            if (Call(Property(item, "vmText"), EditorProfile.Get("commentRecord")) == null) continue;
            yield return new Comment($"node:{nodeId}", nodeId, item, CommentView.CommentKey(graph, nodeId),
                (double)Property(item,"xPos"), (double)Property(item,"yPos"));
        }
    }

    private static List<NoteRun> DecodeRuns(JsonElement args, List<NoteRun>? before)
    {
        bool rich = args.TryGetProperty("runs", out var input);
        string? text = Text(args, "text");
        if (rich && text != null) throw new ArgumentException("text 和 runs 请任选一项");
        if (!rich && text == null && before != null) return before;
        var runs = rich ? input.Deserialize<List<NoteRun>>(Json) : text == null ? null : [new NoteRun(text)];
        if (runs is not {Count: >0}) throw new ArgumentException("缺少注释正文");
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i] ?? throw new ArgumentException("注释片段不能为空");
            if (run.Size is < 1 or > 35791 || run.ImageWidth is <= 0 || run.ImageHeight is <= 0)
                throw new ArgumentException("注释字号或媒体尺寸无效");
            foreach (var color in new[]{run.Color, run.Highlight})
                if (color != null && !Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) throw new ArgumentException("颜色格式应为 #RRGGBB");
            if (run.Href != null && !NoteRun.Web(run.Href, out _)) throw new ArgumentException("仅支持 HTTP 和 HTTPS 链接");
            if (run.ImageData != null)
            {
                using var image = new MemoryStream(Convert.FromBase64String(run.ImageData));
                _ = BitmapDecoder.Create(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            if (run.VideoPath != null)
            {
                if (run.ImageData != null) throw new ArgumentException("同一片段不能同时包含视频和图片");
                if (!Path.IsPathFullyQualified(run.VideoPath) || !File.Exists(run.VideoPath))
                    throw new ArgumentException("视频需要现有文件的绝对路径");
                run = run with { VideoPath = NoteVideo.Store(run.VideoPath) };
            }
            runs[i] = run with { Text = NoteRun.Normalize(run.Text ?? run.Label ?? "") };
        }
        if (string.IsNullOrWhiteSpace(NoteRun.NativeText(runs))) throw new ArgumentException("注释内容为空，请用删除操作移除注释");
        return runs;
    }

    internal static object Execute(string action, object canvas, Dictionary<uint,object> nodes, JsonElement args)
    {
        var graph = EditorProfile.Graph(canvas)!;
        var anchorGraph = CommentView.CommentGraph(canvas)!;
        var list = Comments(anchorGraph, canvas, nodes).ToArray();
        if (action == "graph.comment.list")
        {
            var comments = list.Where(x => x.NodeId == null || x.Plain.Length > 0).Select(x => x.Describe()).ToArray();
            return new { comments, total = comments.Length };
        }
        if (action is not ("graph.comment.create" or "graph.comment.update" or "graph.comment.delete"))
            throw new ArgumentException("未知的注释操作");
        bool creating = action == "graph.comment.create", deleting = action == "graph.comment.delete";
        string? requested = creating ? null : Text(args, "commentId") ?? throw new ArgumentException("缺少 commentId");
        if (creating && Text(args,"nodeId") is {} node)
        {
            if (args.TryGetProperty("x", out _) || args.TryGetProperty("y", out _))
                throw new ArgumentException("请只指定 nodeId 或自由注释的 x 和 y 坐标");
            requested = "node:" + Id(node);
        }
        var item = requested == null ? null : list.SingleOrDefault(c => c.Id == requested)
            ?? throw new ArgumentException($"该图没有对应的节点或注释 {requested}");
        if (item != null && creating != (item.NodeId != null && item.Plain.Length == 0))
            throw new ArgumentException(creating ? "该节点已有注释，请使用更新操作" : "该节点没有注释");
        if (item != null && (Property(Property(item.Owner, "vmText"), "isEditing") is true ||
            (Text(args,"expectedCommentVersion") is {} expected && !expected.Equals(item.Version,StringComparison.OrdinalIgnoreCase))))
            throw CollaborationNotice.Conflict($"注释 {item.Id} 正在编辑或已变化。已暂停本次修改，请重新读取注释。");
        double Coordinate(string key)
        {
            if (!args.TryGetProperty(key, out var input) || !input.TryGetSingle(out var value) || !float.IsFinite(value))
                throw new ArgumentException("自由注释需要有限的 x 和 y 画布坐标");
            return value;
        }
        double x = item?.X ?? Coordinate("x"), y = item?.Y ?? Coordinate("y");
        string anchor = item?.Key ?? CommentView.CommentKey(anchorGraph, null, x, y);
        if (list.Any(c => c.Key == anchor && c != item))
            throw new InvalidOperationException("此位置有共享同一坐标的自由注释，请先移开重叠的注释");
        var before = creating ? null : item!.Runs;
        var previousFrame = creating ? null : NoteStyles.ReadFrame(anchor);
        var frame = previousFrame;
        if (args.TryGetProperty("width", out var width) | args.TryGetProperty("height", out var height))
        {
            var w = width.ValueKind == JsonValueKind.Undefined ? frame?.Width ?? 300 : width.GetDouble();
            var h = height.ValueKind == JsonValueKind.Undefined ? frame?.Height ?? 120 : height.GetDouble();
            if (!double.IsFinite(w+h) || w < 120 || h < 60) throw new ArgumentException("注释宽度至少为 120，高度至少为 60");
            frame = (w,h);
        }
        var runs = deleting ? null : DecodeRuns(args,before);
        if (runs != null && before != null && runs.SequenceEqual(before) && previousFrame == frame)
            return new { changed = false, comment = item!.Describe() };
        var change = new CommentHistory.CommentChange(anchor, before, runs, previousFrame, deleting ? null : frame);
        var history = History(canvas);
        var label = creating ? "新建注释" : deleting ? "删除注释" : "编辑注释";
        string content = runs == null ? "" : NoteRun.NativeText(runs);
        CommentHistory.CommitRemote(history, label, change, () =>
        {
            if (item == null) Call(graph, EditorProfile.Get("newFreeComment"), x, y, content, false, history);
            else if (deleting && item.NodeId == null)
                Call(graph, EditorProfile.Get("deleteFreeComment"), (uint)Call(item.Owner, "GetKey")!, history);
            else
            {
                var wrapper = item.Wrapper;
                var value = wrapper.GetType().GetProperty("Value")!;
                // Recording the property is enough for a style-only undo step.
                Call(history, EditorProfile.Get("recordProperty"), item.Record, wrapper);
                if (content != item.Plain) value.SetValue(wrapper, content);
                if (item.Plain != content) throw new InvalidOperationException("原生注释正文回读失败");
            }
        });
        if (deleting) return new { changed = true, deleted = requested, historyIndex = Index(history) };
        var updated = Comments(anchorGraph, canvas, nodes).Single(c => c.Key == anchor);
        return new { changed = true, commentId = updated.Id, comment = updated.Describe(), historyIndex = Index(history) };
    }
}
